#!/usr/bin/env python3
"""Export the Rec Room `data.unity3d` bundle into rebuild-ready room data.

Produces, under OUT_DIR:

  scenes/levelNN.json   Hierarchy + components of every scene ("level") in the
                        bundle: transforms (incl. RectTransform layout), meshes,
                        materials/textures, colliders, lights (with bake mode),
                        text, rigidbodies, audio, cameras, and the extended
                        component set (LODGroup, Animator, SkinnedMeshRenderer,
                        ReflectionProbe, WindZone, ParticleSystem(+Renderer),
                        TrailRenderer, Cloth, Terrain, ConfigurableJoint,
                        NavMeshObstacle, AudioLowPassFilter, OcclusionArea,
                        Canvas, LightProbeGroup) — plus a `settings` block with
                        RenderSettings (skybox/ambient/fog/reflection/SH probe),
                        LightmapSettings (lightmaps, GI config, baked light
                        probe positions + SH coefficients), and NavMesh state.
  terrains/<name>.json  Heightmaps (base64 uint16), splat layers, alphamap
                        textures for every TerrainData referenced by scenes.
  manifest.json         Room inventory + player color space + notes.
  meshes/*.obj          (--meshes) OBJ copies of every mesh referenced by the
                        exported scenes (Unity coords converted to OBJ: -Z).
  meshes/*.uv1.json     (--meshes) lightmap UV channel (UV1) sidecars for the
                        same meshes, so Unity can re-apply lightmaps without a
                        re-bake (set mesh.uv1 from these in SceneBuilder).
  textures/*.png        (--textures) textures referenced by scene materials,
                        lightmaps, terrain splats/alphamaps, skyboxes and
                        reflection probes (Cubemaps best-effort).
  audio/*.wav           (--audio) audio clips referenced by scene AudioSources
                        (best effort, FSB-decoded by UnityPy).

The JSON is deliberately plain so that vrchat-world's Unity Editor
`SceneBuilder` (or any DCC) can rebuild the room without this repo's Python.

Usage:
    python tools/export_bundle.py work/extracted/data.unity3d OUT \
        [--scenes level4,level7] [--meshes] [--textures] [--audio]
"""
from __future__ import annotations

import argparse
import base64
import io
import json
import re
import struct
import sys
import zlib
from collections import defaultdict
from pathlib import Path

import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler

NAME_TYPES = ("Mesh", "Texture2D", "Material", "AudioClip", "Font", "Shader",
              "AnimatorController", "Cubemap", "TerrainData", "LightProbes",
              "NavMeshData")
# Fallback titles for scenes whose config lacks a "<verb> <title> with you" line
SCENE_MANAGER_TITLES = {
    "[Eventroom_SceneManager]": "Event Room",
    "[Quest_LockerRoom_SceneManager]": "Quest",
    "[Kart_Racing_SceneManager]": "Kart Racing",
    "[Template_SceneManager]": "Template",
}
# Unity's default-resources mesh IDs (stable across Unity 5.x-2017.x builds)
BUILTIN_MESHES = {
    10202: "Cube",
    10206: "Cylinder",
    10207: "Sphere",
    10208: "Capsule",
    10209: "Plane",
    10210: "Quad",
}
# Shader-name patterns found in raw Shader blobs (m_Name is often empty).
SHADER_NAME_RE = re.compile(
    rb"(Skybox/[A-Za-z0-9 /]+|Standard|Standard \(Specular setup\)|"
    rb"Legacy Shaders/[A-Za-z0-9 /]+|Mobile/[A-Za-z0-9 /]+|"
    rb"Particles/[A-Za-z0-9 /]+|Unlit/[A-Za-z0-9 /]+|UI/[A-Za-z0-9 /]+|"
    rb"VRChat/[A-Za-z0-9 /]+|Nature/[A-Za-z0-9 /]+|Terrain/[A-Za-z0-9 /]+)"
)


def _iter(sf):
    objs = sf.objects
    return objs.values() if isinstance(objs, dict) else objs


def _vec(d, *keys):
    for k in keys:
        if k in d and d[k] is not None:
            v = d[k]
            return [v.get("x", 0.0), v.get("y", 0.0), v.get("z", 0.0)]
    return None


def _vec2(d, *keys):
    for k in keys:
        if k in d and d[k] is not None:
            v = d[k]
            return [v.get("x", 0.0), v.get("y", 0.0)]
    return None


def _quat(d, *keys):
    for k in keys:
        if k in d and d[k] is not None:
            v = d[k]
            return [v.get("x", 0.0), v.get("y", 0.0), v.get("z", 0.0), v.get("w", 1.0)]
    return None


def _rgba(c, default=(1.0, 1.0, 1.0, 1.0)):
    if not isinstance(c, dict):
        return list(default)
    return [c.get("r", default[0]), c.get("g", default[1]),
            c.get("b", default[2]), c.get("a", default[3])]


def _f(v, default=0.0):
    try:
        return float(v)
    except (TypeError, ValueError):
        return default


def _r(v, nd=5):
    return round(float(v), nd)


class BundleIndex:
    """Name/typetree index over every serialized file inside the UnityFS bundle."""

    def __init__(self, bundle):
        self.files = bundle.files  # file name -> SerializedFile
        self.names: dict[tuple[str, int], str] = {}
        self.scripts: dict[tuple[str, int], str] = {}
        self._mat_tex: dict[tuple[str, int], str | None] = {}
        self._build()

    def _build(self) -> None:
        for fname, sf in self.files.items():
            for obj in _iter(sf):
                t = obj.type.name
                if t in NAME_TYPES:
                    try:
                        name = obj.read_typetree().get("m_Name") or ""
                    except Exception:
                        name = ""
                    if name:
                        self.names[(fname, obj.path_id)] = name
                elif t == "MonoScript":
                    try:
                        d = obj.read_typetree()
                        ns = d.get("m_Namespace") or ""
                        cls = d.get("m_ClassName") or "?"
                        self.scripts[(fname, obj.path_id)] = f"{ns}.{cls}" if ns else cls
                    except Exception:
                        pass

    def resolve(self, sf, pptr) -> tuple[str, int] | None:
        """Map a serialized PPtr to (file_name, path_id) inside this bundle.

        Accepts both raw-field style ({file_id, path_id}) and typetree style
        ({m_FileID, m_PathID}).
        """
        if not isinstance(pptr, dict):
            return None
        pid = pptr.get("path_id")
        if pid is None:
            pid = pptr.get("m_PathID")
        fid = pptr.get("file_id")
        if fid is None:
            fid = pptr.get("m_FileID")
        pid = pid or 0
        fid = fid or 0
        if pid == 0:
            return None
        if fid == 0:
            return (sf.name, pid)
        exts = getattr(sf, "externals", None) or []
        if not (1 <= fid <= len(exts)):
            return None
        path = exts[fid - 1].path or exts[fid - 1].name or ""
        path = path.rsplit("/", 1)[-1]
        # Built-in primitives (Cube/Quad/...) live in the player executable, not
        # in this bundle; map their well-known path IDs to Unity primitive names.
        if path == "library/unity default resources":
            name = BUILTIN_MESHES.get(pid)
            if name:
                return ("__builtin__", pid)
            return None
        # Normalize "unity_builtin_extra" -> the bundle's actual file key.
        if path not in self.files and f"Resources/{path}" in self.files:
            path = f"Resources/{path}"
        return (path, pid)

    def name_of(self, key) -> str | None:
        if key and key[0] == "__builtin__":
            return BUILTIN_MESHES.get(key[1])
        return self.names.get(key) if key else None

    def _object(self, key):
        fname, pid = key
        sf = self.files.get(fname)
        if sf is None:
            return None, None
        objs = sf.objects
        if isinstance(objs, dict):
            return sf, objs.get(pid)
        for o in objs:
            if o.path_id == pid:
                return sf, o
        return sf, None

    def object_of(self, sf, pptr):
        """Resolve a PPtr to its ObjectReader (or None)."""
        key = self.resolve(sf, pptr)
        if not key:
            return None
        _, obj = self._object(key)
        return obj

    def shader_name(self, sf, pptr) -> str | None:
        """Shader display name: typetree m_Name, else regex over raw bytes."""
        obj = self.object_of(sf, pptr)
        if obj is None:
            return None
        try:
            nm = obj.read_typetree().get("m_Name") or ""
            if nm:
                return nm
        except Exception:
            pass
        try:
            raw = obj.get_raw_data()
            m = SHADER_NAME_RE.search(raw)
            if m:
                return m.group(0).decode("utf-8", "replace")
        except Exception:
            pass
        return None

    def texture_of_material(self, mat_key) -> str | None:
        """Name of the primary texture of a Material asset, if any."""
        if not mat_key:
            return None
        if mat_key in self._mat_tex:
            return self._mat_tex[mat_key]
        tex_name = None
        sf, obj = self._object(mat_key)
        if obj is not None:
            try:
                d = obj.read_typetree()
                envs = (d.get("m_SavedProperties") or {}).get("m_TexEnvs") or []
                best = None
                for e in envs:
                    if isinstance(e, (list, tuple)) and len(e) == 2:
                        prop, second = e[0], e[1]
                    elif isinstance(e, dict):
                        prop = e.get("first") or ""
                        second = e.get("second") or {}
                    else:
                        continue
                    if not isinstance(second, dict):
                        continue
                    tp = second.get("m_Texture")
                    if not isinstance(tp, dict) or not (tp.get("path_id") or tp.get("m_PathID")):
                        continue
                    if prop in ("_MainTex", "_BaseMap"):
                        best = tp
                        break
                    if best is None:
                        best = tp
                if best is not None and sf is not None:
                    tex_name = self.name_of(self.resolve(sf, best))
            except Exception:
                tex_name = None
        self._mat_tex[mat_key] = tex_name
        return tex_name

    def material_props(self, sf, pptr) -> dict | None:
        """Full material payload: name, shader, floats, colors, texture names."""
        obj = self.object_of(sf, pptr)
        if obj is None:
            return None
        try:
            d = obj.read_typetree()
        except Exception:
            return None
        props = d.get("m_SavedProperties") or {}
        floats = {k: _f(v) for k, v in (props.get("m_Floats") or [])}
        colors = {k: _rgba(v) for k, v in (props.get("m_Colors") or [])}
        textures = {}
        for e in props.get("m_TexEnvs") or []:
            if isinstance(e, (list, tuple)) and len(e) == 2:
                prop, second = e[0], e[1]
            elif isinstance(e, dict):
                prop = e.get("first") or ""
                second = e.get("second") or {}
            else:
                continue
            if not isinstance(second, dict):
                continue
            tp = second.get("m_Texture")
            if isinstance(tp, dict) and (tp.get("path_id") or tp.get("m_PathID")):
                nm = self.name_of(self.resolve(sf, tp))
                if nm:
                    textures[prop] = nm
        # Key/value lists (not dicts) so Unity's JsonUtility can parse them.
        return {
            "material": d.get("m_Name") or "",
            "shader": self.shader_name(sf, d.get("m_Shader")),
            "keywords": d.get("m_ShaderKeywords") or "",
            "floats": [{"key": k, "value": v} for k, v in floats.items()],
            "colors": [{"key": k, "value": v} for k, v in colors.items()],
            "textures": [{"key": k, "texture": nm} for k, nm in textures.items()],
        }


def first_ustring(raw: bytes, maxlen: int = 40) -> str | None:
    """First plausible length-prefixed UTF-8 string field in a MonoBehaviour."""
    i = 0
    n_raw = len(raw)
    while i < n_raw - 4:
        n = struct.unpack_from("<i", raw, i)[0]
        if 3 <= n <= maxlen and i + 4 + n <= n_raw:
            s = raw[i + 4 : i + 4 + n]
            if (
                all(32 <= c < 127 for c in s)
                and (65 <= s[0] <= 90 or 48 <= s[0] <= 57)  # starts upper/digit
                and any(65 <= c <= 90 or 97 <= c <= 122 for c in s)  # has a letter
            ):
                return s.decode("utf-8", "replace")
        i += 1
    return None


def parse_monobehaviour(raw: bytes, sf, index: BundleIndex) -> dict | None:
    """Parse a type-tree-less MonoBehaviour header (Unity 2017.4 / format 17):

    PPtr m_GameObject (i32 file_id, i64 path_id) | i32 m_Enabled |
    PPtr m_Script     (i32 file_id, i64 path_id) | string m_Name
    """
    if len(raw) < 32:
        return None
    try:
        sc_fid, sc_pid = struct.unpack_from("<iq", raw, 16)
        name_len = struct.unpack_from("<i", raw, 28)[0]
        if not (0 <= name_len <= 400) or 32 + name_len > len(raw):
            return None
        name = raw[32 : 32 + name_len].decode("utf-8", "replace")
    except struct.error:
        return None
    cls = None
    exts = getattr(sf, "externals", None) or []
    if 1 <= sc_fid <= len(exts):
        fname = (exts[sc_fid - 1].path or exts[sc_fid - 1].name or "").rsplit("/", 1)[-1]
        cls = index.scripts.get((fname, sc_pid))
    if cls is None:
        cls = index.scripts.get((sf.name, sc_pid))
    return {"class": cls or "MonoBehaviour", "name": name}


# ------------------------------------------------------------ uGUI payloads --
# Type-tree-less UnityEngine.UI.* component payloads. Field layouts are
# derived from Unity-Technologies/uGUI @ tag 2017.4.16f1 (the UI assembly
# shipped with this build's Unity 2017.4.x) and the UnityEvent wire format
# from UnityCsReference 2019.1 (m_TypeName still serialized there; later
# releases dropped it). Every parse is validated by full consumption of the
# payload (<=3 bytes of trailing alignment slack), and the m_EditorClassIdentifier
# presence is decided per payload by trying both offsets.


class _UIR:
    """Cursor reader over a type-tree-less MonoBehaviour payload (format 17).

    Alignment: every field aligns to min(4, natural size); bool/byte are 1,
    strings align their content to 4 afterwards, PPtrs are i32+i64 at align 4.
    """

    __slots__ = ("b", "o", "end")

    def __init__(self, b: bytes, o: int, end: int | None = None):
        self.b = b
        self.o = o
        self.end = len(b) if end is None else end

    def _al(self, a: int) -> None:
        r = self.o % a
        if r:
            self.o += a - r
        if self.o > self.end:
            raise EOFError

    def i32(self) -> int:
        self._al(4)
        if self.o + 4 > self.end:
            raise EOFError
        v = struct.unpack_from("<i", self.b, self.o)[0]
        self.o += 4
        return v

    def f32(self) -> float:
        self._al(4)
        if self.o + 4 > self.end:
            raise EOFError
        v = struct.unpack_from("<f", self.b, self.o)[0]
        self.o += 4
        return v

    def byte(self) -> int:
        if self.o >= self.end:
            raise EOFError
        v = self.b[self.o]
        self.o += 1
        return v

    def boolean(self) -> bool:
        # Unity's binary format aligns bool fields to 4 (size 1, align 4):
        # consecutive bools land 4 bytes apart, confirmed against raw payloads.
        self._al(4)
        v = self.byte()
        return v != 0

    def u16(self) -> int:
        self._al(2)
        if self.o + 2 > self.end:
            raise EOFError
        v = struct.unpack_from("<H", self.b, self.o)[0]
        self.o += 2
        return v

    def string(self) -> str:
        n = self.i32()
        if n < 0 or self.o + n > self.end:
            raise ValueError(f"bad string length {n}")
        v = self.b[self.o:self.o + n].decode("utf-8", "replace")
        self.o += n
        self._al(4)
        return v

    def pptr(self) -> dict:
        fid = self.i32()
        if self.o + 8 > self.end:
            raise EOFError
        pid = struct.unpack_from("<q", self.b, self.o)[0]
        self.o += 8
        return {"file_id": fid, "path_id": pid}

    def color(self) -> list:
        return [self.f32(), self.f32(), self.f32(), self.f32()]

    def vec2(self) -> list:
        return [self.f32(), self.f32()]

    def rect(self) -> list:
        return [self.f32(), self.f32(), self.f32(), self.f32()]


def _ui_go(ctx: dict, pptr: dict) -> int:
    """Resolve any component/GameObject PPtr to its scene record index.

    Returns -1 for null/unresolvable references so the JSON carries a plain
    int (JsonUtility cannot represent nullable ints).
    """
    key = ctx["index"].resolve(ctx["sf"], pptr)
    if not key:
        return -1
    pid = key[1]
    gpid = ctx["comp_to_go"].get(pid)
    if gpid is None and pid in ctx["gos"]:
        gpid = pid
    idx = ctx["index_of"].get(gpid) if gpid is not None else None
    return idx if idx is not None else -1


def _ui_name(ctx: dict, pptr: dict) -> str | None:
    key = ctx["index"].resolve(ctx["sf"], pptr)
    return ctx["index"].name_of(key) if key else None


def _ui_sprite(ctx: dict, pptr: dict) -> dict | None:
    """Resolve a Sprite PPtr to importable metadata (texture + atlas rect)."""
    key = ctx["index"].resolve(ctx["sf"], pptr)
    if not key:
        return None
    cache = ctx.setdefault("_sprite_cache", {})
    if key in cache:
        return cache[key]
    info = None
    ssf, obj = ctx["index"]._object(key)
    if obj is not None:
        try:
            d = obj.read_typetree()
        except Exception:
            d = None
        if d is not None:
            # UnityPy typetrees use bare keys (x/y/width/...), some builds m_*.
            rect = d.get("m_Rect") or {}
            piv = d.get("m_Pivot") or {}
            bord = d.get("m_Border") or {}

            def _k(v, a, b):
                return _f(v.get(a, v.get(b)))

            rd = d.get("m_RD") or {}
            tex = None
            if ssf is not None:
                tp = (d.get("m_Texture") or d.get("m_AtlasTexture")
                      or (rd.get("texture") if isinstance(rd, dict) else None))
                tex = ctx["index"].name_of(ctx["index"].resolve(ssf, tp))
            info = {
                "texture": tex,
                "rect": [_k(rect, "x", "m_X"), _k(rect, "y", "m_Y"),
                         _k(rect, "width", "m_Width"), _k(rect, "height", "m_Height")],
                "pivot": [_k(piv, "x", "m_X"), _k(piv, "y", "m_Y")],
                "ppu": _f(d.get("m_PixelsToUnits", d.get("m_PixelsPerUnit")), 100.0),
                "border": [_k(bord, "x", "m_X"), _k(bord, "y", "m_Y"),
                           _k(bord, "z", "m_Z"), _k(bord, "w", "m_W")],
            }
    cache[key] = info
    return info


def _ui_uevent(r: "_UIR", ctx: dict) -> dict:
    """UnityEvent: PersistentCallGroup { m_Calls: [...] } + m_TypeName."""
    n = r.i32()
    if not 0 <= n <= 256:
        raise ValueError(f"bad persistent call count {n}")
    calls = []
    for _ in range(n):
        tgt = r.pptr()
        method = r.string()
        mode = r.i32()
        ao = r.pptr()
        aat = r.string()
        ai = r.i32()
        af = r.f32()
        ass = r.string()
        ab = r.boolean()
        state = r.i32()
        calls.append({
            "target": _ui_go(ctx, tgt),
            "method": method,
            "mode": mode,
            "arg_object": _ui_go(ctx, ao),
            "arg_type": aat,
            "arg_int": ai,
            "arg_float": af,
            "arg_string": ass,
            "arg_bool": ab,
            "state": state,
        })
    return {"calls": calls, "type_name": r.string()}


def _ui_selectable(r: "_UIR", ctx: dict) -> dict:
    nav_mode = r.i32()
    nav = [_ui_go(ctx, r.pptr()) for _ in range(4)]  # up, down, left, right
    return {
        "navigation": {"mode": nav_mode, "select": nav},
        "transition": r.i32(),
        # ColorBlock: normal, highlighted, pressed, disabled + multiplier, fade
        "colors": [r.color() for _ in range(4)] + [r.f32(), r.f32()],
        # SpriteState: highlighted, pressed, disabled sprites
        "sprite_state": [_ui_sprite(ctx, r.pptr()) for _ in range(3)],
        "anim_triggers": [r.string() for _ in range(4)],
        "interactable": r.boolean(),
        "target_graphic": _ui_go(ctx, r.pptr()),
    }


def _ui_graphic(r: "_UIR", ctx: dict) -> dict:
    """Graphic + MaskableGraphic prefix shared by Image/Text/RawImage."""
    mat = _ui_name(ctx, r.pptr())
    if mat:
        ctx["stats"].setdefault("_materials", set()).add(mat)
    return {
        "material": mat,
        "color": r.color(),
        "raycast_target": r.boolean(),
        "on_cull": _ui_uevent(r, ctx),  # MaskableGraphic.m_OnCullStateChanged
    }


def _ui_image(r: "_UIR", ctx: dict) -> dict:
    d = _ui_graphic(r, ctx)
    sp = _ui_sprite(ctx, r.pptr())
    d["sprite"] = sp
    if sp and sp.get("texture"):
        ctx["stats"].setdefault("_textures", set()).add(("ui", sp["texture"]))
    d["image_type"] = r.i32()
    d["preserve_aspect"] = r.boolean()
    d["fill_center"] = r.boolean()
    d["fill_method"] = r.i32()
    d["fill_amount"] = r.f32()
    d["fill_clockwise"] = r.boolean()
    d["fill_origin"] = r.i32()
    return d


def _ui_text(r: "_UIR", ctx: dict) -> dict:
    d = _ui_graphic(r, ctx)
    font = _ui_name(ctx, r.pptr())
    if font:
        ctx["stats"].setdefault("_fonts", set()).add(font)
    d.update({
        "font": font,
        "font_size": r.i32(),
        "font_style": r.i32(),
        "best_fit": r.boolean(),
        "min_size": r.i32(),
        "max_size": r.i32(),
        "alignment": r.i32(),
        "align_by_geometry": r.boolean(),
        "rich_text": r.boolean(),
        "horizontal_overflow": r.i32(),
        "vertical_overflow": r.i32(),
        "line_spacing": r.f32(),
        "text": r.string(),
    })
    return d


def _ui_rawimage(r: "_UIR", ctx: dict) -> dict:
    d = _ui_graphic(r, ctx)
    tex = _ui_name(ctx, r.pptr())
    if tex:
        ctx["stats"].setdefault("_textures", set()).add(("ui", tex))
    d.update({"texture": tex, "uv_rect": r.rect()})
    return d


def _ui_button(r: "_UIR", ctx: dict) -> dict:
    d = _ui_selectable(r, ctx)
    d["on_click"] = _ui_uevent(r, ctx)
    return d


def _ui_slider(r: "_UIR", ctx: dict) -> dict:
    d = _ui_selectable(r, ctx)
    d["fill_rect"] = _ui_go(ctx, r.pptr())
    d["handle_rect"] = _ui_go(ctx, r.pptr())
    d["direction"] = r.i32()
    d["min_value"] = r.f32()
    d["max_value"] = r.f32()
    d["whole_numbers"] = r.boolean()
    d["value"] = r.f32()
    d["on_value_changed"] = _ui_uevent(r, ctx)
    return d


def _ui_layoutelement(r: "_UIR", ctx: dict) -> dict:
    return {
        "ignore_layout": r.boolean(),
        "min_width": r.f32(), "min_height": r.f32(),
        "preferred_width": r.f32(), "preferred_height": r.f32(),
        "flexible_width": r.f32(), "flexible_height": r.f32(),
        "layout_priority": r.i32(),
    }


def _ui_shadow(r: "_UIR", ctx: dict) -> dict:
    """Shadow and Outline (Outline adds no serialized fields)."""
    return {
        "effect_color": r.color(),
        "effect_distance": r.vec2(),
        "use_graphic_alpha": r.boolean(),
    }


def _ui_mask(r: "_UIR", ctx: dict) -> dict:
    return {"show_mask_graphic": r.boolean()}


def _ui_canvas_scaler(r: "_UIR", ctx: dict) -> dict:
    return {
        "scale_mode": r.i32(),
        "reference_pixels_per_unit": r.f32(),
        "scale_factor": r.f32(),
        "reference_resolution": r.vec2(),
        "screen_match_mode": r.i32(),
        "match_width_or_height": r.f32(),
        "physical_unit": r.i32(),
        "fallback_screen_dpi": r.f32(),
        "default_sprite_dpi": r.f32(),
        "dynamic_pixels_per_unit": r.f32(),
    }


def _ui_graphic_raycaster(r: "_UIR", ctx: dict) -> dict:
    return {
        "ignore_reversed_graphics": r.boolean(),
        "blocking_objects": r.i32(),
        "blocking_mask": r.i32(),
    }


def _ui_layoutgroup(r: "_UIR", ctx: dict) -> dict:
    # RectOffset serializes inline as m_Left, m_Right, m_Top, m_Bottom.
    return {
        "padding": [r.i32(), r.i32(), r.i32(), r.i32()],
        "child_alignment": r.i32(),
    }


def _ui_layout_group_hv(r: "_UIR", ctx: dict) -> dict:
    d = _ui_layoutgroup(r, ctx)
    d.update({
        "spacing": r.f32(),
        "child_force_expand_width": r.boolean(),
        "child_force_expand_height": r.boolean(),
        "child_control_width": r.boolean(),
        "child_control_height": r.boolean(),
    })
    return d


def _ui_inputfield(r: "_UIR", ctx: dict, char16: bool = True) -> dict:
    d = _ui_selectable(r, ctx)
    d["text_component"] = _ui_go(ctx, r.pptr())
    d["placeholder"] = _ui_go(ctx, r.pptr())
    d["content_type"] = r.i32()
    d["input_type"] = r.i32()
    # m_AsteriskChar (System.Char): serialized width is build-tested below.
    d["asterisk_char"] = r.u16() if char16 else r.byte()
    d["keyboard_type"] = r.i32()
    d["line_type"] = r.i32()
    d["hide_mobile_input"] = r.boolean()
    d["character_validation"] = r.i32()
    d["character_limit"] = r.i32()
    d["on_end_edit"] = _ui_uevent(r, ctx)
    d["on_value_changed"] = _ui_uevent(r, ctx)
    # m_OnValidateInput is a delegate — never serialized.
    d["caret_color"] = r.color()
    d["custom_caret_color"] = r.boolean()
    d["selection_color"] = r.color()
    d["text"] = r.string()
    d["caret_blink_rate"] = r.f32()
    d["caret_width"] = r.i32()
    d["read_only"] = r.boolean()
    return d


_UI_PARSE = {
    "Image": lambda r, ctx: _ui_image(r, ctx),
    "Text": lambda r, ctx: _ui_text(r, ctx),
    "RawImage": lambda r, ctx: _ui_rawimage(r, ctx),
    "Button": lambda r, ctx: _ui_button(r, ctx),
    "Slider": lambda r, ctx: _ui_slider(r, ctx),
    "LayoutElement": lambda r, ctx: _ui_layoutelement(r, ctx),
    "Outline": lambda r, ctx: _ui_shadow(r, ctx),
    "Shadow": lambda r, ctx: _ui_shadow(r, ctx),
    "Mask": lambda r, ctx: _ui_mask(r, ctx),
    "CanvasScaler": lambda r, ctx: _ui_canvas_scaler(r, ctx),
    "GraphicRaycaster": lambda r, ctx: _ui_graphic_raycaster(r, ctx),
    "HorizontalLayoutGroup": lambda r, ctx: _ui_layout_group_hv(r, ctx),
    "VerticalLayoutGroup": lambda r, ctx: _ui_layout_group_hv(r, ctx),
    "InputField": lambda r, ctx: _ui_inputfield(r, ctx, char16=True),
    "InputField8": lambda r, ctx: _ui_inputfield(r, ctx, char16=False),
}


def parse_ui_payload(cls: str, raw: bytes, ctx: dict) -> dict | None:
    """Parse a uGUI component's fields after m_Name.

    Tries both candidate offsets (with/without the editor-only
    m_EditorClassIdentifier string that may or may not ship in player builds)
    and keeps only parses that consume the payload exactly (<=3 bytes slack).
    For InputField the System.Char width is build-tested the same way.
    """
    short = cls.rsplit(".", 1)[-1]
    fn = _UI_PARSE.get(short)
    if fn is None or len(raw) < 36:
        return None
    try:
        name_len = struct.unpack_from("<i", raw, 28)[0]
    except struct.error:
        return None
    if not (0 <= name_len <= 400) or 32 + name_len > len(raw):
        return None
    r0 = (32 + name_len + 3) & ~3
    variants = [fn]
    if short == "InputField":
        variants.append(_UI_PARSE["InputField8"])
    best = None
    best_mode = None
    for vfn in variants:
        for mode in ("a", "b"):
            r = _UIR(raw, r0)
            try:
                if mode == "b":
                    r.string()  # skip m_EditorClassIdentifier
                d = vfn(r, ctx)
            except Exception:
                continue
            if 0 <= r.end - r.o <= 3:
                # Prefer "b" on a tie: with the identifier present both offsets
                # can land on the same end, and only "b" reads real field bytes.
                if best is None or mode == "b":
                    best, best_mode = d, mode
        if best is not None:
            break
    if best is None:
        return None
    best["type"] = short
    best["_mode"] = best_mode
    return best


# --------------------------------------------------------------- scene pieces --

def _renderer_payload(d, sf, index, go_index_of) -> dict:
    """Shared fields of MeshRenderer / SkinnedMeshRenderer / ParticleSystemRenderer."""
    mats = []
    for m in d.get("m_Materials") or []:
        mk = index.resolve(sf, m)
        mats.append({
            "material": index.name_of(mk),
            "texture": index.texture_of_material(mk),
        })
    payload: dict = {"materials": mats}
    lmo = d.get("m_LightmapTilingOffset") or {}
    payload["lightmap_index"] = d.get("m_LightmapIndex", 65535)
    payload["lightmap_offset"] = [lmo.get("x", 1.0), lmo.get("y", 1.0),
                                  lmo.get("z", 0.0), lmo.get("w", 0.0)]
    payload["reflection_probe_usage"] = d.get("m_ReflectionProbeUsage", 1)
    payload["light_probe_usage"] = d.get("m_LightProbeUsage", 1)
    pa = index.resolve(sf, d.get("m_ProbeAnchor"))
    payload["probe_anchor"] = go_index_of(pa) if pa else None
    return payload


def _sanitize(obj):
    """Replace non-finite floats so Unity's JsonUtility can parse the output."""
    if isinstance(obj, float):
        if obj != obj:            # NaN
            return 0.0
        if obj == float("inf"):   # +inf
            return 3.4e38
        if obj == float("-inf"):  # -inf
            return -3.4e38
        return obj
    if isinstance(obj, dict):
        return {k: _sanitize(v) for k, v in obj.items()}
    if isinstance(obj, list):
        return [_sanitize(v) for v in obj]
    return obj


def _dump(obj) -> str:
    return json.dumps(_sanitize(obj), indent=1)


def export_terrain_data(obj, sf, index, stats, out_dir: Path) -> str | None:
    """Write terrains/<name>.json for a TerrainData asset; return its name."""
    try:
        d = obj.read_typetree()
    except Exception:
        return None
    name = d.get("m_Name") or ""
    if not name:
        return None
    dest = out_dir / "terrains" / f"{_safe(name)}.json"
    if dest.exists():
        return name
    hm = d.get("m_Heightmap") or {}
    scale = hm.get("m_Scale") or {"x": 1.0, "y": 1.0, "z": 1.0}
    w = int(hm.get("m_Width", 513))
    h = int(hm.get("m_Height", 513))
    heights = hm.get("m_Heights") or []
    packed = struct.pack(f"<{len(heights)}H", *[max(0, min(65535, int(v))) for v in heights])
    splatdb = d.get("m_SplatDatabase") or {}
    splats = []
    for s in splatdb.get("m_Splats") or []:
        tk = index.resolve(sf, s.get("texture"))
        nk = index.resolve(sf, s.get("normalMap"))
        splats.append({
            "texture": index.name_of(tk),
            "normal_map": index.name_of(nk),
            "tile_size": _vec2(s, "tileSize") or [1.0, 1.0],
            "tile_offset": _vec2(s, "tileOffset") or [0.0, 0.0],
            "smoothness": _f(s.get("smoothness")),
        })
        if tk:
            nm = index.name_of(tk)
            if nm:
                stats.setdefault("_textures", set()).add(("_terrain", nm))
    alpha_tex = []
    for a in splatdb.get("m_AlphaTextures") or []:
        ak = index.resolve(sf, a)
        nm = index.name_of(ak)
        if nm:
            alpha_tex.append(nm)
            stats.setdefault("_textures", set()).add(("_terrain", nm))
    detail = d.get("m_DetailDatabase") or {}

    # -- vegetation: grass/detail prototypes + painted placement (sparse
    #    patches) + terrain trees (Unity stores trees inside the detail db).
    def _proto_entry(p: dict) -> dict:
        entry = {
            "name": None,
            "mesh": None,
            "materials": [],
            "texture": None,
            "min_width": _f(p.get("minWidth"), 1.0),
            "max_width": _f(p.get("maxWidth"), 1.0),
            "min_height": _f(p.get("minHeight"), 1.0),
            "max_height": _f(p.get("maxHeight"), 1.0),
            "noise_spread": _f(p.get("noiseSpread")),
            "bend_factor": _f(p.get("bendFactor")),
            "lightmap_factor": _f(p.get("lightmapFactor"), 1.0),
            "healthy_color": [_rgba(p.get("healthyColor"))[i] for i in range(4)],
            "dry_color": [_rgba(p.get("dryColor"))[i] for i in range(4)],
            "render_mode": int(p.get("renderMode") or 0),
            "use_prototype_mesh": bool(p.get("usePrototypeMesh")),
        }
        # prototype GameObject -> mesh + renderer materials
        pkey = index.resolve(sf, p.get("prototype"))
        if pkey:
            gsf, gobj = index._object(pkey)
            if gobj is not None:
                try:
                    go = gobj.read_typetree()
                    entry["name"] = go.get("m_Name")
                    for comp in go.get("m_Component") or []:
                        ckey = index.resolve(gsf, comp.get("component"))
                        if not ckey:
                            continue
                        csf, cobj = index._object(ckey)
                        if cobj is None:
                            continue
                        ct = cobj.type.name
                        if ct == "MeshFilter":
                            cd = cobj.read_typetree()
                            mkey = index.resolve(csf, cd.get("m_Mesh"))
                            entry["mesh"] = index.name_of(mkey)
                        elif ct == "MeshRenderer":
                            cd = cobj.read_typetree()
                            mats = []
                            for mp in cd.get("m_Materials") or []:
                                matkey = index.resolve(csf, mp)
                                if not matkey:
                                    continue
                                mn = index.name_of(matkey)
                                if mn:
                                    mats.append(mn)
                                    stats.setdefault("_materials", set()).add(mn)
                                    tex = index.texture_of_material(matkey)
                                    if tex:
                                        entry["texture"] = tex
                                        stats.setdefault("_textures", set()).add(
                                            ("terrain_detail", tex))
                            entry["materials"] = mats
                except Exception:
                    pass
            if entry["mesh"]:
                stats.setdefault("_extra_meshes", set()).add(entry["mesh"])
        return entry

    detail_protos = [_proto_entry(p) for p in (detail.get("m_DetailPrototypes") or [])]

    patch_count = int(detail.get("m_PatchCount") or 0)
    patch_samples = int(detail.get("m_PatchSamples") or 0)
    patch_entries = []
    for i, pt in enumerate(detail.get("m_Patches") or []):
        layers = list(pt.get("layerIndices") or [])
        counts = list(pt.get("numberOfObjects") or [])
        if layers or counts:
            patch_entries.append({"index": i, "layers": layers, "counts": counts})

    tree_protos = []
    for t in detail.get("m_TreePrototypes") or []:
        tkey = index.resolve(sf, t.get("prefab"))
        tree_protos.append({"name": index.name_of(tkey) if tkey else None})

    payload = {
        "name": name,
        "size": [_f(scale.get("x")) * (w - 1), _f(scale.get("y")), _f(scale.get("z")) * (h - 1)],
        "heightmap_resolution": w,
        "heightmap_thickness": _f(hm.get("m_Thickness"), 1.0),
        "heights_encoding": "uint16le",
        "heights_divisor": 65535,
        "heights_b64": base64.b64encode(packed).decode("ascii"),
        "splats": splats,
        "alphamap": {
            "textures": alpha_tex,
            "resolution": int(splatdb.get("m_AlphamapResolution", 512)),
            "base_map_resolution": int(splatdb.get("m_BaseMapResolution", 1024)),
            "color_space": int(splatdb.get("m_ColorSpace", 1)),
        },
        "tree_instance_count": len(detail.get("m_TreeInstances") or []),
        "tree_prototypes": tree_protos,
        "detail": {
            "prototypes": detail_protos,
            "patches": {
                "count": patch_count,
                "samples": patch_samples,
                "entries": patch_entries,
            },
            "waving": {
                "amount": _f(detail.get("m_WavingGrassAmount")),
                "speed": _f(detail.get("m_WavingGrassSpeed")),
                "strength": _f(detail.get("m_WavingGrassStrength")),
                "tint": [_rgba(detail.get("WavingGrassTint"))[i] for i in range(4)],
            },
        },
    }
    dest.parent.mkdir(parents=True, exist_ok=True)
    dest.write_text(_dump(payload))
    return name


def export_settings(sf, index, comp_to_go, index_of, gos, stats) -> dict:
    """Scene-level RenderSettings / LightmapSettings / NavMeshSettings."""
    out: dict = {}
    for obj in _iter(sf):
        t = obj.type.name
        if t not in ("RenderSettings", "LightmapSettings", "NavMeshSettings"):
            continue
        try:
            d = obj.read_typetree()
        except Exception:
            continue
        if t == "RenderSettings":
            sky = None
            sky_pptr = d.get("m_SkyboxMaterial")
            if isinstance(sky_pptr, dict) and (sky_pptr.get("m_PathID") or sky_pptr.get("path_id")):
                sky = index.material_props(sf, sky_pptr)
                if sky:
                    for t in sky.get("textures") or []:
                        if t.get("texture"):
                            stats.setdefault("_textures", set()).add(("skybox", t["texture"]))
            sun_key = index.resolve(sf, d.get("m_Sun"))
            sun = None
            if sun_key and sun_key[1] in comp_to_go:
                sun = gos.get(comp_to_go[sun_key[1]], {}).get("name")
            sh = d.get("m_AmbientProbe") or {}
            ambient_probe = [_f(sh.get(f"sh[{i:2d}]")) for i in range(27)]
            out["render"] = {
                "fog": bool(d.get("m_Fog")),
                "fog_color": _rgba(d.get("m_FogColor")),
                "fog_mode": int(d.get("m_FogMode", 3)),
                "fog_density": _f(d.get("m_FogDensity"), 0.01),
                "linear_fog_start": _f(d.get("m_LinearFogStart")),
                "linear_fog_end": _f(d.get("m_LinearFogEnd"), 300.0),
                "ambient_sky_color": _rgba(d.get("m_AmbientSkyColor")),
                "ambient_equator_color": _rgba(d.get("m_AmbientEquatorColor")),
                "ambient_ground_color": _rgba(d.get("m_AmbientGroundColor")),
                "ambient_intensity": _f(d.get("m_AmbientIntensity"), 1.0),
                "ambient_mode": int(d.get("m_AmbientMode", 0)),
                "subtractive_shadow_color": _rgba(d.get("m_SubtractiveShadowColor"),
                                                  (0.42, 0.478, 0.627, 1.0)),
                "skybox": sky,
                "halo_strength": _f(d.get("m_HaloStrength"), 0.5),
                "flare_strength": _f(d.get("m_FlareStrength"), 1.0),
                "flare_fade_speed": _f(d.get("m_FlareFadeSpeed"), 3.0),
                "default_reflection_mode": int(d.get("m_DefaultReflectionMode", 0)),
                "default_reflection_resolution": int(d.get("m_DefaultReflectionResolution", 128)),
                "reflection_bounces": int(d.get("m_ReflectionBounces", 1)),
                "reflection_intensity": _f(d.get("m_ReflectionIntensity"), 1.0),
                "ambient_probe": ambient_probe,
                "indirect_specular_color": _rgba(d.get("m_IndirectSpecularColor")),
                "sun": sun,
            }
        elif t == "LightmapSettings":
            lightmaps = []
            for lm in d.get("m_Lightmaps") or []:
                lp = lm.get("m_Lightmap") or {}
                key = index.resolve(sf, lp)
                nm = index.name_of(key)
                if not nm:
                    continue
                w = h = None
                cs = None
                obj2 = index.object_of(sf, lp)
                if obj2 is not None:
                    try:
                        td = obj2.read_typetree()
                        w, h, cs = td.get("m_Width"), td.get("m_Height"), td.get("m_ColorSpace")
                    except Exception:
                        pass
                lightmaps.append({"name": nm, "width": w, "height": h, "color_space": cs})
                stats.setdefault("_textures", set()).add(("lightmap", nm))
            probes = None
            lp_ptr = d.get("m_LightProbes")
            lp_obj = index.object_of(sf, lp_ptr) if isinstance(lp_ptr, dict) else None
            if lp_obj is not None and lp_obj.type.name == "LightProbes":
                try:
                    pd = lp_obj.read_typetree()
                    data = pd.get("m_Data") or {}
                    positions = [[_r(p.get("x")), _r(p.get("y")), _r(p.get("z"))]
                                for p in (data.get("m_Positions") or [])]
                    flat = [c for p in positions for c in p]
                    coefs = []
                    for c in pd.get("m_BakedCoefficients") or []:
                        coefs.append([_f(c.get(f"sh[{i:2d}]")) for i in range(27)])
                    probes = {
                        "count": len(positions),
                        "positions_flat": flat,
                        "coefficients": coefs,
                    }
                except Exception:
                    probes = None
            gi = d.get("m_GISettings") or {}
            out["lightmap"] = {
                "lightmaps": lightmaps,
                "mode": int(d.get("m_LightmapsMode", 0)),
                "use_shadowmask": bool(d.get("m_UseShadowmask")),
                "gi": {
                    "bounce_scale": _f(gi.get("m_BounceScale"), 1.0),
                    "indirect_output_scale": _f(gi.get("m_IndirectOutputScale"), 1.0),
                    "albedo_boost": _f(gi.get("m_AlbedoBoost"), 1.0),
                    "environment_lighting_mode": int(gi.get("m_EnvironmentLightingMode", 0)),
                    "enable_baked_lightmaps": bool(gi.get("m_EnableBakedLightmaps")),
                    "enable_realtime_lightmaps": bool(gi.get("m_EnableRealtimeLightmaps")),
                },
                "probes": probes,
            }
        elif t == "NavMeshSettings":
            nd = d.get("m_NavMeshData") or {}
            has_data = bool(nd.get("m_PathID") or nd.get("path_id"))
            out["navmesh"] = {"has_data": has_data}
    # This build carries no OcclusionCullingSettings object (player builds strip
    # editor-only data), so bake parameters are unrecoverable — only the
    # OcclusionArea volumes (component payloads) survive.
    out.setdefault("navmesh", {"has_data": False})
    out["occlusion"] = {
        "settings_found": False,
        "note": "occlusion bake settings not present in player build; "
                "re-bake in Unity using the exported OcclusionArea volumes",
    }
    return out


def export_scene(level: str, sf, index: BundleIndex, stats: dict, out_dir: Path) -> dict:
    gos: dict[int, dict] = {}
    transforms: dict[int, dict] = {}
    comp_types: dict[int, str] = {}
    comps: dict[int, dict] = {}
    mb_names: dict[int, dict] = {}
    display_name = None
    scene_manager = None

    for obj in _iter(sf):
        t = obj.type.name
        pid = obj.path_id
        comp_types[pid] = t
        try:
            if t == "GameObject":
                d = obj.read_typetree()
                comps_list = []
                for c in d.get("m_Component") or []:
                    p = c.get("component") if isinstance(c, dict) else None
                    if isinstance(p, dict):
                        fid = p.get("m_FileID", p.get("file_id", 0)) or 0
                        if fid == 0:
                            comps_list.append(p.get("m_PathID", p.get("path_id", 0)) or 0)
                gos[pid] = {
                    "name": d.get("m_Name") or "",
                    "layer": d.get("m_Layer", 0),
                    "tag": d.get("m_TagString") or str(d.get("m_Tag", 0)),
                    "active": bool(d.get("m_IsActive", 1)),
                    "components": comps_list,
                }
                nm = gos[pid]["name"]
                if "_SceneManager" in nm and scene_manager is None:
                    scene_manager = nm
            elif t in ("Transform", "RectTransform"):
                d = obj.read_typetree()
                father = d.get("m_Father") or {}
                transforms[pid] = {
                    "go": None,  # filled below
                    "pos": _vec(d, "m_LocalPosition") or [0, 0, 0],
                    "rot": _quat(d, "m_LocalRotation") or [0, 0, 0, 1],
                    "scale": _vec(d, "m_LocalScale") or [1, 1, 1],
                    "father": father.get("m_PathID", father.get("path_id", 0)) or 0,
                }
                if t == "RectTransform":
                    transforms[pid]["rect"] = {
                        "anchor_min": _vec2(d, "m_AnchorMin") or [0.5, 0.5],
                        "anchor_max": _vec2(d, "m_AnchorMax") or [0.5, 0.5],
                        "anchored_position": _vec2(d, "m_AnchoredPosition") or [0.0, 0.0],
                        "size_delta": _vec2(d, "m_SizeDelta") or [0.0, 0.0],
                        "pivot": _vec2(d, "m_Pivot") or [0.5, 0.5],
                    }
        except Exception:
            continue

    # component pid -> owning game object pid, plus record order
    comp_to_go: dict[int, int] = {}
    for gpid, g in gos.items():
        for cp in g["components"]:
            comp_to_go[cp] = gpid
    order = list(gos.keys())
    index_of = {pid: i for i, pid in enumerate(order)}

    def go_index_of(key):
        """(file, pid) -> GO record index for scene-local component PPtrs."""
        if not key:
            return None
        gpid = comp_to_go.get(key[1])
        return index_of.get(gpid) if gpid is not None else None

    # component payload pass (only for objects referenced by a GameObject)
    wanted_types = {
        "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider",
        "MeshFilter", "MeshRenderer", "Light", "TextMesh", "Rigidbody",
        "AudioSource", "Camera", "LODGroup", "Animator", "SkinnedMeshRenderer",
        "ReflectionProbe", "WindZone", "ParticleSystem", "ParticleSystemRenderer",
        "TrailRenderer", "Cloth", "Terrain", "TerrainCollider",
        "ConfigurableJoint", "NavMeshObstacle", "AudioLowPassFilter",
        "OcclusionArea", "Canvas", "CanvasRenderer", "LightProbeGroup",
    }
    go_component_pids = {p for g in gos.values() for p in g["components"]}
    ui_ctx: dict = {"sf": sf, "index": index, "comp_to_go": comp_to_go,
                    "index_of": index_of, "gos": gos, "stats": stats}
    ui_payloads: dict[int, dict] = {}
    for obj in _iter(sf):
        t = obj.type.name
        if t == "MonoBehaviour":
            info = parse_monobehaviour(obj.get_raw_data(), sf, index)
            if info:
                mb_names[obj.path_id] = info
                cls = info.get("class") or ""
                if cls.startswith("UnityEngine.UI."):
                    up = parse_ui_payload(cls, obj.get_raw_data(), ui_ctx)
                    if up is not None:
                        ui_payloads[obj.path_id] = up
                        short = cls.rsplit(".", 1)[-1]
                        ok = stats.setdefault("_ui_ok", {})
                        ok[short] = ok.get(short, 0) + 1
                        mh = stats.setdefault("_ui_modes", {})
                        mode = up.get("_mode", "?")
                        mh[mode] = mh.get(mode, 0) + 1
                    else:
                        short = cls.rsplit(".", 1)[-1]
                        bad = stats.setdefault("_ui_fail", {})
                        bad[short] = bad.get(short, 0) + 1
            continue
        if t not in wanted_types or obj.path_id not in go_component_pids:
            continue
        try:
            d = obj.read_typetree()
        except Exception:
            continue
        payload: dict = {"type": t}
        if t == "BoxCollider":
            payload.update(center=_vec(d, "m_Center") or [0, 0, 0],
                           size=_vec(d, "m_Size") or [1, 1, 1],
                           is_trigger=bool(d.get("m_IsTrigger")))
        elif t == "SphereCollider":
            payload.update(center=_vec(d, "m_Center") or [0, 0, 0],
                           radius=d.get("m_Radius", 0.5),
                           is_trigger=bool(d.get("m_IsTrigger")))
        elif t == "CapsuleCollider":
            payload.update(center=_vec(d, "m_Center") or [0, 0, 0],
                           radius=d.get("m_Radius", 0.5),
                           height=d.get("m_Height", 2.0),
                           direction=d.get("m_Direction", 1),
                           is_trigger=bool(d.get("m_IsTrigger")))
        elif t == "MeshCollider":
            mesh_key = index.resolve(sf, d.get("m_Mesh"))
            payload.update(mesh=index.name_of(mesh_key),
                           convex=bool(d.get("m_Convex")),
                           is_trigger=bool(d.get("m_IsTrigger")))
        elif t == "MeshFilter":
            mesh_key = index.resolve(sf, d.get("m_Mesh"))
            payload.update(mesh=index.name_of(mesh_key))
        elif t in ("MeshRenderer", "SkinnedMeshRenderer", "ParticleSystemRenderer"):
            payload.update(_renderer_payload(d, sf, index, go_index_of))
            if t == "SkinnedMeshRenderer":
                mesh_key = index.resolve(sf, d.get("m_Mesh"))
                payload["mesh"] = index.name_of(mesh_key)
                bones = []
                for b in d.get("m_Bones") or []:
                    idx = go_index_of(index.resolve(sf, b))
                    if idx is not None:
                        bones.append(idx)
                payload["bones"] = bones
                rb = go_index_of(index.resolve(sf, d.get("m_RootBone")))
                payload["root_bone"] = rb
                payload["update_when_offscreen"] = bool(d.get("m_UpdateWhenOffscreen"))
                payload["quality"] = int(d.get("m_Quality", 0))
            if t == "ParticleSystemRenderer":
                mesh_key = index.resolve(sf, d.get("m_Mesh"))
                payload.update(
                    render_mode=int(d.get("m_RenderMode", 0)),
                    sort_mode=int(d.get("m_SortMode", 0)),
                    mesh=index.name_of(mesh_key),
                    min_particle_size=_f(d.get("m_MinParticleSize")),
                    max_particle_size=_f(d.get("m_MaxParticleSize"), 1.0),
                    pivot=_vec(d, "m_Pivot") or [0, 0, 0],
                    alignment=int(d.get("m_RenderAlignment", 0)),
                    sorting_fudge=_f(d.get("m_SortingFudge")),
                )
        elif t == "Light":
            bake_out = d.get("m_BakingOutput") or {}
            payload.update(
                light_type=d.get("m_Type", 1),
                color=_rgba(d.get("m_Color")),
                intensity=_f(d.get("m_Intensity"), 1.0),
                range=_f(d.get("m_Range"), 10.0),
                spot_angle=_f(d.get("m_SpotAngle"), 30.0),
                shadows=(d.get("m_Shadows", {}).get("m_Type", 0)
                         if isinstance(d.get("m_Shadows"), dict) else 0),
                bake_mode=int(d.get("m_Lightmapping", 4)),
                is_baked=bool(bake_out.get("isBaked")),
                baking_output_type=int((bake_out.get("lightmapBakeMode") or {})
                                       .get("lightmapBakeType", 0)),
                culling_mask=int((d.get("m_CullingMask") or {}).get("m_Bits", 4294967295)),
                bounce_intensity=_f(d.get("m_BounceIntensity"), 1.0),
                area_size=_vec2(d, "m_AreaSize") or [1.0, 1.0],
            )
        elif t == "TextMesh":
            payload.update(text=d.get("m_Text", ""),
                           font_size=d.get("m_FontSize", 1),
                           character_size=d.get("m_CharacterSize", 0.1))
        elif t == "Rigidbody":
            payload.update(mass=_f(d.get("m_Mass"), 1.0),
                           drag=_f(d.get("m_Drag"), 0.0),
                           is_kinematic=bool(d.get("m_IsKinematic")))
        elif t == "AudioSource":
            clip_key = index.resolve(sf, d.get("m_audioClip"))
            payload.update(clip=index.name_of(clip_key),
                           play_on_awake=bool(d.get("m_PlayOnAwake")),
                           loop=bool(d.get("m_Loop")),
                           volume=_f(d.get("m_Volume"), 1.0))
        elif t == "AudioLowPassFilter":
            curve = (d.get("lowpassLevelCustomCurve") or {}).get("m_Curve") or []
            v = _f(curve[0].get("value"), 0.2) if curve else 0.2
            payload.update(cutoff_frequency=round(v * 22050.0, 1),
                           resonance_q=_f(d.get("m_LowpassResonanceQ"), 1.0))
        elif t == "Camera":
            payload.update(camera=True, fov=_f(d.get("field_of_view"), 60.0))
        elif t == "LODGroup":
            lods = []
            for lod in d.get("m_LODs") or []:
                ridx = []
                for r in lod.get("renderers") or []:
                    idx = go_index_of(index.resolve(sf, r.get("renderer")))
                    if idx is not None:
                        ridx.append(idx)
                lods.append({
                    "screen_height": _f(lod.get("screenRelativeHeight")),
                    "fade_width": _f(lod.get("fadeTransitionWidth")),
                    "renderers": ridx,
                })
            payload.update(
                fade_mode=int(d.get("m_FadeMode", 0)),
                animate_cross_fading=bool(d.get("m_AnimateCrossFading")),
                size=_f(d.get("m_Size"), 1.0),
                reference_point=_vec(d, "m_LocalReferencePoint") or [0, 0, 0],
                lods=lods,
            )
        elif t == "Animator":
            ctrl = index.resolve(sf, d.get("m_Controller"))
            payload.update(controller=index.name_of(ctrl),
                           apply_root_motion=bool(d.get("m_ApplyRootMotion")),
                           culling_mode=int(d.get("m_CullingMode", 0)),
                           update_mode=int(d.get("m_UpdateMode", 0)))
        elif t == "ReflectionProbe":
            bt = index.resolve(sf, d.get("m_BakedTexture"))
            ct = index.resolve(sf, d.get("m_CustomBakedTexture"))
            baked = index.name_of(bt) or index.name_of(ct)
            if baked:
                stats.setdefault("_textures", set()).add(("probe", baked))
            payload.update(
                mode=int(d.get("m_Mode", 0)),
                resolution=int(d.get("m_Resolution", 128)),
                box_size=_vec(d, "m_BoxSize") or [10, 10, 10],
                box_offset=_vec(d, "m_BoxOffset") or [0, 0, 0],
                near_clip=_f(d.get("m_NearClip"), 0.3),
                far_clip=_f(d.get("m_FarClip"), 1000.0),
                clear_flags=int(d.get("m_ClearFlags", 1)),
                background_color=_rgba(d.get("m_BackGroundColor"), (0.19, 0.3, 0.47, 0.0)),
                intensity=_f(d.get("m_IntensityMultiplier"), 1.0),
                blend_distance=_f(d.get("m_BlendDistance")),
                hdr=bool(d.get("m_HDR", True)),
                box_projection=bool(d.get("m_BoxProjection")),
                render_dynamic_objects=bool(d.get("m_RenderDynamicObjects")),
                use_occlusion_culling=bool(d.get("m_UseOcclusionCulling", True)),
                importance=int(d.get("m_Importance", 1)),
                baked_texture=baked,
            )
        elif t == "WindZone":
            payload.update(mode=int(d.get("m_Mode", 0)),
                           radius=_f(d.get("m_Radius"), 20.0),
                           wind_main=_f(d.get("m_WindMain")),
                           wind_turbulence=_f(d.get("m_WindTurbulence")),
                           wind_pulse_magnitude=_f(d.get("m_WindPulseMagnitude"), 1.0),
                           wind_pulse_frequency=_f(d.get("m_WindPulseFrequency")))
        elif t == "ParticleSystem":
            init = d.get("InitialModule") or {}
            emis = d.get("EmissionModule") or {}
            shape = d.get("ShapeModule") or {}

            def scalar(mod, key, default=0.0):
                v = mod.get(key)
                if isinstance(v, dict):
                    return _f(v.get("scalar"), default)
                return _f(v, default)

            sc = init.get("startColor") or {}
            payload.update(
                length=_f(d.get("lengthInSec"), 5.0),
                simulation_speed=_f(d.get("simulationSpeed"), 1.0),
                looping=bool(d.get("looping")),
                prewarm=bool(d.get("prewarm")),
                play_on_awake=bool(d.get("playOnAwake")),
                stop_action=int(d.get("stopAction", 0)),
                move_with_transform=int(d.get("moveWithTransform", 1)),
                scaling_mode=int(d.get("scalingMode", 1)),
                start_delay=scalar(d, "startDelay"),
                start_lifetime=scalar(init, "startLifetime", 5.0),
                start_speed=scalar(init, "startSpeed", 5.0),
                start_size=scalar(init, "startSize", 1.0),
                start_color_min=_rgba(sc.get("minColor")),
                start_color_max=_rgba(sc.get("maxColor")),
                gravity_modifier=scalar(init, "gravityModifier"),
                max_particles=int(init.get("maxNumParticles", 1000)),
                emission_enabled=bool(emis.get("enabled")),
                emission_rate=scalar(emis, "rateOverTime"),
                shape_enabled=bool(shape.get("enabled")),
                shape_type=int(shape.get("type", 0)),
                shape_angle=_f(shape.get("angle"), 25.0),
                shape_radius=_f((shape.get("radius") or {}).get("value"), 1.0),
            )
        elif t == "TrailRenderer":
            params = d.get("m_Parameters") or {}
            width_curve = (params.get("widthCurve") or {}).get("m_Curve") or []
            grad = params.get("colorGradient") or {}
            nck = int(grad.get("m_NumColorKeys", 0))
            nak = int(grad.get("m_NumAlphaKeys", 0))
            ckeys = []
            for i in range(min(nck, 8)):
                ckeys.append(_rgba(grad.get(f"key{i}")))
            akeys = []
            for i in range(min(nak, 8)):
                # alpha keys live in ctime/atime pairs + key values as colors;
                # Unity serializes gradient keys as RGBA entries — alpha key i
                # uses key{i} too, so derive from color key alpha where present.
                c = grad.get(f"key{i}")
                akeys.append(_f(c.get("a")) if isinstance(c, dict) else 0.0)
            payload.update(
                time=_f(d.get("m_Time")),
                min_vertex_distance=_f(d.get("m_MinVertexDistance"), 0.1),
                width_multiplier=_f(params.get("widthMultiplier"), 1.0),
                width_curve=[[ _f(k.get("time")), _f(k.get("value")) ] for k in width_curve],
                color_keys=ckeys,
                alpha_keys=akeys,
                alignment=int(params.get("alignment", 0)),
                texture_mode=int(params.get("textureMode", 0)),
                autodestruct=bool(d.get("m_Autodestruct")),
            )
        elif t == "Cloth":
            payload.update(
                stretching_stiffness=_f(d.get("m_StretchingStiffness"), 0.9),
                bending_stiffness=_f(d.get("m_BendingStiffness"), 0.7),
                use_gravity=bool(d.get("m_UseGravity", True)),
                damping=_f(d.get("m_Damping"), 0.2),
                external_acceleration=_vec(d, "m_ExternalAcceleration") or [0, 0, 0],
                random_acceleration=_vec(d, "m_RandomAcceleration") or [0, 0, 0],
                world_velocity_scale=_f(d.get("m_WorldVelocityScale"), 0.5),
                world_acceleration_scale=_f(d.get("m_WorldAccelerationScale"), 1.0),
                friction=_f(d.get("m_Friction")),
                solver_frequency=_f(d.get("m_SolverFrequency"), 120.0),
                use_continuous_collision=bool(d.get("m_UseContinuousCollision")),
                coefficient_count=len(d.get("m_Coefficients") or []),
            )
        elif t == "Terrain":
            td_key = index.resolve(sf, d.get("m_TerrainData"))
            mt_key = index.resolve(sf, d.get("m_MaterialTemplate"))
            payload.update(
                terrain_data=index.name_of(td_key),
                material_type=int(d.get("m_MaterialType", 0)),
                material_template=index.name_of(mt_key),
                tree_distance=_f(d.get("m_TreeDistance"), 2000.0),
                tree_billboard_distance=_f(d.get("m_TreeBillboardDistance"), 50.0),
                detail_object_distance=_f(d.get("m_DetailObjectDistance"), 80.0),
                detail_object_density=_f(d.get("m_DetailObjectDensity"), 1.0),
                heightmap_pixel_error=_f(d.get("m_HeightmapPixelError"), 5.0),
                splat_map_distance=_f(d.get("m_SplatMapDistance"), 1000.0),
                cast_shadows=bool(d.get("m_CastShadows")),
                draw_heightmap=bool(d.get("m_DrawHeightmap", True)),
                draw_trees_and_foliage=bool(d.get("m_DrawTreesAndFoliage", True)),
                reflection_probe_usage=int(d.get("m_ReflectionProbeUsage", 1)),
                lightmap_index=int(d.get("m_LightmapIndex", 65535)),
                heightmap_maximum_lod=int(d.get("m_HeightmapMaximumLOD", 0)),
            )
            if td_key:
                tsf, tobj = index._object(td_key)
                if tobj is not None and out_dir is not None:
                    tname = export_terrain_data(tobj, tsf, index, stats, out_dir)
                    if tname:
                        payload["terrain_data"] = tname
        elif t == "TerrainCollider":
            td_key = index.resolve(sf, d.get("m_TerrainData"))
            payload.update(terrain_data=index.name_of(td_key),
                           enable_tree_colliders=bool(d.get("m_EnableTreeColliders", True)))
        elif t == "ConfigurableJoint":
            cb = go_index_of(index.resolve(sf, d.get("m_ConnectedBody")))
            payload.update(
                connected_body=cb,
                anchor=_vec(d, "m_Anchor") or [0, 0, 0],
                axis=_vec(d, "m_Axis") or [1, 0, 0],
                secondary_axis=_vec(d, "m_SecondaryAxis") or [0, 1, 0],
                auto_configure_connected_anchor=bool(d.get("m_AutoConfigureConnectedAnchor", True)),
                connected_anchor=_vec(d, "m_ConnectedAnchor") or [0, 0, 0],
                x_motion=int(d.get("m_XMotion", 0)),
                y_motion=int(d.get("m_YMotion", 0)),
                z_motion=int(d.get("m_ZMotion", 0)),
                angular_x_motion=int(d.get("m_AngularXMotion", 0)),
                angular_y_motion=int(d.get("m_AngularYMotion", 0)),
                angular_z_motion=int(d.get("m_AngularZMotion", 0)),
                linear_limit=_f((d.get("m_LinearLimit") or {}).get("limit")),
                low_angular_x_limit=_f((d.get("m_LowAngularXLimit") or {}).get("limit")),
                high_angular_x_limit=_f((d.get("m_HighAngularXLimit") or {}).get("limit")),
                angular_y_limit=_f((d.get("m_AngularYLimit") or {}).get("limit")),
                angular_z_limit=_f((d.get("m_AngularZLimit") or {}).get("limit")),
                x_drive_spring=_f((d.get("m_XDrive") or {}).get("positionSpring")),
                x_drive_damper=_f((d.get("m_XDrive") or {}).get("positionDamper")),
                y_drive_spring=_f((d.get("m_YDrive") or {}).get("positionSpring")),
                y_drive_damper=_f((d.get("m_YDrive") or {}).get("positionDamper")),
                z_drive_spring=_f((d.get("m_ZDrive") or {}).get("positionSpring")),
                z_drive_damper=_f((d.get("m_ZDrive") or {}).get("positionDamper")),
                projection_mode=int(d.get("m_ProjectionMode", 0)),
                projection_distance=_f(d.get("m_ProjectionDistance"), 0.1),
                projection_angle=_f(d.get("m_ProjectionAngle"), 180.0),
                configured_in_world_space=bool(d.get("m_ConfiguredInWorldSpace")),
                swap_bodies=bool(d.get("m_SwapBodies")),
                enable_collision=bool(d.get("m_EnableCollision")),
                break_force=_sanitize(_f(d.get("m_BreakForce"), 3.4e38)),
                break_torque=_sanitize(_f(d.get("m_BreakTorque"), 3.4e38)),
                mass_scale=_f(d.get("m_MassScale"), 1.0),
                connected_mass_scale=_f(d.get("m_ConnectedMassScale"), 1.0),
            )
        elif t == "NavMeshObstacle":
            payload.update(shape=int(d.get("m_Shape", 1)),
                           extents=_vec(d, "m_Extents") or [0.5, 0.5, 0.5],
                           center=_vec(d, "m_Center") or [0, 0, 0],
                           move_threshold=_f(d.get("m_MoveThreshold"), 0.1),
                           carve=bool(d.get("m_Carve")),
                           carve_only_stationary=bool(d.get("m_CarveOnlyStationary", True)),
                           time_to_stationary=_f(d.get("m_TimeToStationary"), 0.5))
        elif t == "OcclusionArea":
            payload.update(center=_vec(d, "m_Center") or [0, 0, 0],
                           size=_vec(d, "m_Size") or [10, 10, 10],
                           is_view_volume=bool(d.get("m_IsViewVolume", True)))
        elif t == "Canvas":
            payload.update(render_mode=int(d.get("m_RenderMode", 0)),
                           plane_distance=_f(d.get("m_PlaneDistance"), 100.0),
                           sorting_order=int(d.get("m_SortingOrder")),
                           sorting_layer_id=int(d.get("m_SortingLayerID")),
                           pixel_perfect=bool(d.get("m_PixelPerfect")),
                           target_display=int(d.get("m_TargetDisplay")))
        elif t == "CanvasRenderer":
            payload.update(cull=bool(d.get("m_Cull")),
                           cull_transparent_mesh=bool(d.get("m_CullTransparentMesh")))
        elif t == "LightProbeGroup":
            # Positions live in the scene's LightProbes data (settings.lightmap
            # .probes); the component itself only marks where a group sits.
            payload.update(is_light_probe_group=True,
                           has_baked_data=True)
        comps[obj.path_id] = payload

    # Display name: the activity config MonoBehaviour carries a title string
    # field ("Paintball: River", "Shield Soccer", "3D Charades", ...) and
    # presence text ("<verb> <title> with you"). Pick the longest title among
    # config-like MonoBehaviours; fall back to a scene-manager name table.
    if scene_manager:
        for obj in _iter(sf):
            if obj.type.name != "MonoBehaviour":
                continue
            raw = obj.get_raw_data()
            if b"with you" not in raw.lower():
                continue
            cand = first_ustring(raw)
            if cand and (display_name is None or len(cand) > len(display_name)):
                display_name = cand
        if display_name is None:
            display_name = SCENE_MANAGER_TITLES.get(scene_manager)

    # map transform -> game object, resolve parents
    tr_go: dict[int, int] = {}
    for gpid, g in gos.items():
        for cp in g["components"]:
            if comp_types.get(cp) in ("Transform", "RectTransform") and cp in transforms:
                tr_go[cp] = gpid
                transforms[cp]["go"] = gpid

    objects = []
    scripts_used: dict[str, int] = {}
    mesh_used: dict[str, int] = {}
    for gpid in order:
        g = gos[gpid]
        rec: dict = {
            "name": g["name"],
            "parent": -1,
            "position": [0, 0, 0],
            "rotation": [0, 0, 0, 1],
            "scale": [1, 1, 1],
            "active": g["active"],
            "layer": g["layer"],
            "tag": g["tag"],
        }
        # transform (incl. RectTransform layout)
        tr_pid = next((c for c in g["components"] if comp_types.get(c) in ("Transform", "RectTransform")), None)
        if tr_pid and tr_pid in transforms:
            tr = transforms[tr_pid]
            rec["position"] = tr["pos"]
            rec["rotation"] = tr["rot"]
            rec["scale"] = tr["scale"]
            if "rect" in tr:
                rec["rect"] = tr["rect"]
            father_tr = tr["father"]
            if father_tr and father_tr in tr_go:
                rec["parent"] = index_of.get(tr_go[father_tr], -1)
        # components
        for cp in g["components"]:
            payload = comps.get(cp)
            if payload:
                key = payload["type"].lower()
                if key in rec:
                    # Second component of the same type (e.g. door = solid box
                    # collider + trigger box collider) — typed arrays so the
                    # Unity builder can recreate every instance.
                    rec.setdefault("extra_" + key, []).append(payload)
                    stats.setdefault("_dup_types", set()).add(payload["type"])
                else:
                    rec[key] = payload
                    if payload.get("mesh"):
                        mesh_used[payload["mesh"]] = mesh_used.get(payload["mesh"], 0) + 1
                    for mat in payload.get("materials") or []:
                        if mat.get("texture"):
                            stats.setdefault("_textures", set()).add((mat["material"], mat["texture"]))
                        if mat.get("material"):
                            stats.setdefault("_materials", set()).add(mat["material"])
            elif comp_types.get(cp) == "MonoBehaviour" and cp in mb_names:
                info = mb_names[cp]
                rec.setdefault("scripts", []).append(info["class"])
                scripts_used[info["class"]] = scripts_used.get(info["class"], 0) + 1
                up = ui_payloads.get(cp)
                if up is not None:
                    up.pop("_mode", None)
                    rec.setdefault("ui", []).append(up)
            elif comp_types.get(cp) == "AudioSource":
                pass
        objects.append(rec)

    roots = [i for i, o in enumerate(objects) if o["parent"] == -1]
    settings = export_settings(sf, index, comp_to_go, index_of, gos, stats)
    return {
        "level": level,
        "display_name": display_name,
        "scene_manager": scene_manager,
        "object_count": len(objects),
        "roots": roots,
        "scripts_used": dict(sorted(scripts_used.items(), key=lambda kv: -kv[1])),
        "meshes_used": dict(sorted(mesh_used.items(), key=lambda kv: -kv[1])),
        "settings": settings,
        "objects": objects,
    }


def fix_obj(obj_text: str) -> str:
    """Convert Unity-space OBJ (left-handed) to OBJ convention (right-handed).

    Mirrors Z on vertices/normals; the mirror itself flips winding, so face
    index order is left untouched.
    """
    out = []
    for line in obj_text.splitlines():
        if line.startswith("v ") or line.startswith("vn "):
            parts = line.split()
            try:
                x, y, z = float(parts[1]), float(parts[2]), float(parts[3])
            except (IndexError, ValueError):
                out.append(line)
                continue
            out.append(f"{parts[0]} {x:.6f} {y:.6f} {-z:.6f}")
        else:
            out.append(line)
    return "\n".join(out) + "\n"


def safe_name(name: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]+", "_", name).strip("_") or "unnamed"


_safe = safe_name


def export_mesh_uv1(mesh_obj, dest: Path) -> bool:
    """Write a mesh's UV1 (lightmap) channel as a JSON sidecar."""
    try:
        reader = mesh_obj.read()
        handler = MeshHandler(reader)
        handler.process()
        uv1 = getattr(handler, "m_UV1", None)
        if not uv1:
            return False
        flat = [round(_f(c), 6) for tup in uv1 for c in tup]
        dest.write_text(_dump({
            "channel": 1,
            "count": len(uv1),
            "uv": flat,
        }))
        return True
    except Exception:
        return False


# --------------------------------------------------------------------------
# Animation export (AnimatorControllers + AnimationClips)
#
# Player-build AnimationClips store their curves inside m_MuscleClip.m_Clip as
# three streams (streamed key frames / dense samples / constant values) that
# index into m_ClipBindingConstant.genericBindings. Bindings carry a CRC32 of
# the transform path relative to the Animator, or a property name CRC for
# non-Transform targets. Controllers serialize in runtime form: m_TOS maps
# hashes to names, m_AnimationClips is the motion table, states/transitions/
# blend trees are index-based constant arrays. See docs + AssetStudio for the
# frame layout reference.
# --------------------------------------------------------------------------

def _crc32(s: str) -> int:
    return zlib.crc32(s.encode("utf8"))


def _binding_curve_count(b: dict) -> int:
    """Curves a binding occupies (matches AssetStudio's FindBinding walk)."""
    if b.get("typeID") == 4:  # Transform
        a = b.get("attribute")
        if a == 2:      # rotation (quaternion x4)
            return 4
        if a in (1, 3, 4):  # position / scale / euler (x3)
            return 3
    return 1


def _rec_paths(data: dict) -> list[str]:
    """Full scene-root-relative path for every object record (index-aligned)."""
    objs = data.get("objects") or []
    paths = [""] * len(objs)
    for i, rec in enumerate(objs):
        name = rec.get("name") or ""
        p = rec.get("parent", -1)
        if 0 <= p < len(objs) and paths[p]:
            paths[i] = paths[p] + "/" + name
        else:
            paths[i] = name
    return paths


def _decode_clip(d: dict, index: "BundleIndex | None" = None, sf=None) -> dict:
    """Decode one AnimationClip typetree into flat per-curve key lists.

    `index`/`sf` (optional) let type-114 bindings recover the target
    MonoScript class name for diagnostics.
    """
    mc = d.get("m_MuscleClip") or {}
    clip = mc.get("m_Clip") or {}
    if isinstance(clip, dict) and isinstance(clip.get("data"), dict):
        clip = clip["data"]
    streamed = clip.get("m_StreamedClip") or {}
    dense = clip.get("m_DenseClip") or {}
    const = clip.get("m_ConstantClip") or {}
    sdata = list(streamed.get("data") or [])
    scount = int(streamed.get("curveCount") or 0)

    bindings = (d.get("m_ClipBindingConstant") or {}).get("genericBindings") or []
    counts = [_binding_curve_count(b) for b in bindings]
    total = sum(counts)

    def locate(index: int):
        cur = 0
        for bi, n in enumerate(counts):
            if index < cur + n:
                return bi, index - cur
            cur += n
        return None, None

    # global curve index -> keys [t, value, inSlope, outSlope]
    curves: dict[int, list] = defaultdict(list)

    # -- streamed frames: {float time; int n; n x {int index; float[4] coeff}} --
    frames: list[tuple[float, list]] = []
    if sdata:
        br = io.BytesIO(struct.pack("<%dI" % len(sdata), *sdata))
        raw = br.getvalue()
        pos = 0
        try:
            while pos < len(raw):
                t = struct.unpack_from("<f", raw, pos)[0]; pos += 4
                n = struct.unpack_from("<i", raw, pos)[0]; pos += 4
                if n < 0 or n > 10000:
                    raise ValueError("bad key count")
                keys = []
                for _ in range(n):
                    idx = struct.unpack_from("<i", raw, pos)[0]; pos += 4
                    coeff = struct.unpack_from("<4f", raw, pos); pos += 16
                    keys.append((idx, list(coeff)))
                frames.append((t, keys))
        except (struct.error, ValueError):
            frames = []  # truncated stream — fall back to what parsed

    def _next_in_slope(pre_coeff, dx, rhs_value, rhs_coeff):
        # Port of AssetStudio StreamedCurveKey.CalculateNextInSlope.
        if pre_coeff[0] == 0.0 and pre_coeff[1] == 0.0 and pre_coeff[2] == 0.0:
            return float("inf")  # stepped
        dx = max(dx, 0.0001)
        dy = rhs_value - pre_coeff[3]
        length = 1.0 / (dx * dx)
        d1 = pre_coeff[2] * dx
        d2 = dy + dy + dy - d1 - d1 - pre_coeff[1] / length
        return d2 / dx

    for fi in range(1, len(frames) - 1):  # skip sentinel frames (0 and last)
        t, keys = frames[fi]
        for idx, coeff in keys:
            value, out_s = coeff[3], coeff[2]
            in_s = 0.0
            if fi >= 2:
                for pj in range(fi - 1, -1, -1):
                    hit = next((k for k in frames[pj][1] if k[0] == idx), None)
                    if hit is not None:
                        in_s = _next_in_slope(hit[1], t - frames[pj][0], value, coeff)
                        break
            curves[idx].append([t, value, in_s, out_s])

    # -- dense samples --
    d_frames = int(dense.get("m_FrameCount") or 0)
    d_curves = int(dense.get("m_CurveCount") or 0)
    d_rate = _f(dense.get("m_SampleRate"), 30.0) or 30.0
    d_begin = _f(dense.get("m_BeginTime"), 0.0)
    d_samples = list(dense.get("m_SampleArray") or [])
    for fi in range(d_frames):
        t = d_begin + fi / d_rate
        base = fi * d_curves
        for j in range(d_curves):
            if base + j < len(d_samples):
                curves[scount + j].append([t, d_samples[base + j], 0.0, 0.0])

    # -- constant clip: one value per curve, keys at t=0 and t=stopTime --
    c_data = list(const.get("data") or []) if isinstance(const, dict) else []
    stop_time = _f(mc.get("m_StopTime"), 0.0)
    for j in range(len(c_data)):
        gi = scount + d_curves + j
        curves[gi].append([0.0, c_data[j], 0.0, 0.0])
        curves[gi].append([stop_time, c_data[j], 0.0, 0.0])

    # -- assemble flat curve records --
    out_curves = []
    for gi in sorted(curves):
        bi, local = locate(gi)
        if bi is None:
            continue
        b = bindings[bi]
        tid = int(b.get("typeID") or 0)
        keys = sorted(curves[gi], key=lambda k: k[0])
        # drop duplicate times (keep the later key)
        dedup: list = []
        for k in keys:
            if dedup and k[0] == dedup[-1][0]:
                dedup[-1] = k
            else:
                dedup.append(k)
        flat: list = []
        for t, v, i_s, o_s in dedup:
            if i_s == float("inf"):
                i_s = 1.0e6
            elif i_s == float("-inf"):
                i_s = -1.0e6
            flat.extend([_r(t, 6), _r(v, 5), _r(i_s, 5), _r(o_s, 5)])
        rec = {
            "type": tid,
            "attr_index": -1,
            "attr_name": "",
            "attr_crc": 0,
            "path_hash": int(b.get("path") or 0),
            "path": None,
            "paths": [],
            "component": int(local),
            "keys": flat,
        }
        if tid == 4:
            rec["attr_index"] = int(b.get("attribute") or 0)
        elif tid == 95:
            rec["attr_index"] = int(b.get("attribute") or 0)  # numeric (muscle idx)
        else:
            crc = int(b.get("attribute") or 0)
            rec["attr_crc"] = crc
            top = (crc >> 24) & 0xFF
            low = crc & 0xFFFFFF
            channel = CHANNEL_TOPS.get(top)
            low_name = KNOWN_LOW24.get(low)
            if (channel and low_name
                    and PROP_IS_COLOR.get(low_name)
                    and (_crc32(low_name) & 0xFFFFFF) == low):
                # Material color channel: Unity packs the channel into the top
                # byte of crc32(name) — editor-side attribute string is
                # "name.r/.g/.b/.a" (confirmed from Unity-authored .anim files).
                rec["attr_name"] = f"{low_name}.{channel}"
            elif tid == 1 and crc == _crc32("m_IsActive"):
                rec["attr_name"] = "m_IsActive"
            elif crc in KNOWN_PROP_NAMES:
                rec["attr_name"] = KNOWN_PROP_NAMES[crc]
            elif tid == 114:
                # Rec Room script fields: names survive only in the IL2CPP
                # global metadata; the MonoScript class names in the binding
                # say which script they belonged to.
                rec["attr_name"] = SCRIPT_FIELD_NAMES.get(crc, "")
                if index is not None and sf is not None:
                    skey = index.resolve(sf, b.get("script"))
                    cls = index.scripts.get(skey) if skey else None
                    if cls:
                        rec["script_class"] = cls
        out_curves.append(rec)
    return out_curves


# Material/renderer property names collected from every shader in the bundle
# (used to resolve non-Transform binding CRCs at export time).
KNOWN_PROP_NAMES: dict[int, str] = {}
# crc32(name) & 0x00FFFFFF -> name, and name -> ShaderPropertyType, for
# decoding material color-channel bindings (top byte = channel code).
KNOWN_LOW24: dict[int, str] = {}
PROP_IS_COLOR: dict[str, bool] = {}
# Material color-channel codes observed in this build (and Unity's editor):
# top byte = 0x41 + 0x10 * channel index over (r, g, b, a).
CHANNEL_TOPS = {0x41: "r", 0x51: "g", 0x61: "b", 0x71: "a"}
# Script field-name hashes recovered from IL2CPP global-metadata.dat
# (type-114 bindings store only the CRC of the field name).
SCRIPT_FIELD_NAMES: dict[int, str] = {}


def _collect_script_fields(meta_path: Path) -> None:
    """Index every identifier in global-metadata.dat by CRC32.

    MonoBehaviour field names are stripped from scene data in player builds,
    but IL2CPP metadata keeps them — this resolves type-114 attribute CRCs
    (e.g. Rec Room's face-script `mouthSprite`/`eyeSprite` curves).
    """
    if SCRIPT_FIELD_NAMES:
        return
    try:
        data = meta_path.read_bytes()
    except OSError as e:
        print(f"script field metadata unavailable: {e}", file=sys.stderr)
        return
    for m in re.finditer(rb"[A-Za-z_][A-Za-z0-9_]{2,63}", data):
        s = m.group().decode("ascii", "ignore")
        SCRIPT_FIELD_NAMES.setdefault(_crc32(s), s)
    print(f"indexed {len(SCRIPT_FIELD_NAMES)} script field name hashes "
          f"from {meta_path}", file=sys.stderr)


def _collect_shader_props(bundle):
    for _fname, sf in bundle.files.items():
        for obj in _iter(sf):
            if obj.type.name != "Shader":
                continue
            try:
                d = obj.read_typetree()
                pi = (d.get("m_ParsedForm") or {}).get("m_PropInfo") or {}
                for p in pi.get("m_Props") or []:
                    nm = p.get("m_Name")
                    if nm:
                        crc = _crc32(nm)
                        KNOWN_PROP_NAMES.setdefault(crc, nm)
                        KNOWN_LOW24.setdefault(crc & 0xFFFFFF, nm)
                        PROP_IS_COLOR[nm] = p.get("m_Type") == 0  # ShaderPropertyType.Color
            except Exception:
                continue


def _asset_hierarchy(sf, index) -> tuple[list[str], list[tuple]]:
    """Transform paths + Animator instances inside a non-level serialized file.

    Clips are authored against prefab source hierarchies (hand rigs, weapon
    rigs, scoreboard arms), which scene instances may rename or omit — so the
    asset files are indexed alongside the scenes for binding-path resolution.
    """
    gos: dict[int, dict] = {}
    trs: dict[int, dict] = {}
    ctypes: dict[int, str] = {}
    animator_ctrl: dict[int, object] = {}
    animator_gos: list[int] = []
    for obj in _iter(sf):
        t = obj.type.name
        ctypes[obj.path_id] = t
        if t == "GameObject":
            try:
                d = obj.read_typetree()
            except Exception:
                continue
            comps = []
            for c in d.get("m_Component") or []:
                p = c.get("component") if isinstance(c, dict) else None
                if isinstance(p, dict) and not (p.get("m_FileID") or 0):
                    comps.append(p.get("m_PathID") or 0)
            gos[obj.path_id] = {"name": d.get("m_Name") or "", "comps": comps}
        elif t in ("Transform", "RectTransform"):
            try:
                d = obj.read_typetree()
            except Exception:
                continue
            father = d.get("m_Father") or {}
            trs[obj.path_id] = {"go": None, "father": father.get("m_PathID") or 0}
        elif t == "Animator":
            try:
                d = obj.read_typetree()
                animator_ctrl[obj.path_id] = d.get("m_Controller")
            except Exception:
                pass
    tr_go: dict[int, int] = {}
    for gpid, g in gos.items():
        for c in g["comps"]:
            if c in trs:
                trs[c]["go"] = gpid
                tr_go[c] = gpid
                if c in animator_ctrl:
                    animator_gos.append(gpid)

    def full_path(tr_pid: int) -> str:
        segs: list[str] = []
        cur, guard = tr_pid, 0
        while cur and cur in trs and guard < 64:
            g = trs[cur].get("go")
            segs.append(gos[g]["name"] if g in gos else "?")
            cur = trs[cur]["father"]
            guard += 1
        return "/".join(reversed(segs))

    paths = [p for p in (full_path(tp) for tp in trs) if p]
    go_path = {}
    for tp, trec in trs.items():
        if trec["go"] is not None:
            go_path[trec["go"]] = full_path(tp)
    insts: list[tuple] = []
    for gpid in animator_gos:
        an = None
        for c in gos[gpid]["comps"]:
            if c not in animator_ctrl:
                continue
            key = index.resolve(sf, animator_ctrl[c])
            nm = index.name_of(key) if key else None
            if nm:
                an = nm
            break
        if an and gpid in go_path:
            insts.append((an, go_path[gpid], paths))
    return paths, insts


def _build_rel_index(anim_insts: list) -> dict[int, list[str]]:
    """crc32(relative path) -> distinct relative paths, across all Animator
    instances in the exported scenes (built once; lookups are O(1))."""
    rel_index: dict[int, list[str]] = defaultdict(list)
    for _ctrl, at, all_paths in anim_insts:
        for tp in all_paths:
            if tp == at:
                rel = ""
            elif at and tp.startswith(at + "/"):
                rel = tp[len(at) + 1:]
            else:
                continue
            h = _crc32(rel)
            if rel not in rel_index[h]:
                rel_index[h].append(rel)
    return rel_index


def _resolve_paths(path_hash: int, suffix_map: dict, rel_index: dict) -> tuple[str | None, list[str]]:
    """Candidate binding paths: exact relative-to-animator matches first."""
    if not path_hash:
        return "", [""]
    cands: list[str] = list(rel_index.get(path_hash, ()))
    if not cands:
        for s in sorted(suffix_map.get(path_hash, ())):
            if s not in cands:
                cands.append(s)
    if not cands:
        return None, []
    return cands[0], cands


def export_animations(bundle, index, anim_insts, suffix_map, out_dir: Path, stats: dict,
                      meta_path: Path | None = None) -> dict:
    """Write animations/clips/*.json and animations/controllers/*.json."""
    if meta_path is not None:
        _collect_script_fields(meta_path)
    clip_objs: dict[tuple, object] = {}
    ctrl_objs: list[tuple] = []
    for fname, sf in bundle.files.items():
        for obj in _iter(sf):
            t = obj.type.name
            if t == "AnimationClip":
                clip_objs[(fname, obj.path_id)] = obj
            elif t == "AnimatorController":
                ctrl_objs.append((fname, obj))
    if not ctrl_objs and not clip_objs:
        return {"clips": 0, "controllers": 0, "curves": 0}

    clip_names: dict[tuple, str] = {}
    for key, obj in clip_objs.items():
        try:
            clip_names[key] = obj.read_typetree().get("m_Name") or ""
        except Exception:
            clip_names[key] = ""

    clips_dir = out_dir / "animations" / "clips"
    ctrls_dir = out_dir / "animations" / "controllers"
    clips_dir.mkdir(parents=True, exist_ok=True)
    ctrls_dir.mkdir(parents=True, exist_ok=True)

    # Prefab/asset hierarchies: clips are authored against prefab source roots
    # (weapon rigs, hand rigs, scoreboard arms) that scene instances may rename
    # or prune — index those paths and Animator instances as well.
    for fname, sf in bundle.files.items():
        if re.fullmatch(r"level\d+", fname) or fname == "globalgamemanagers":
            continue
        try:
            a_paths, a_insts = _asset_hierarchy(sf, index)
        except Exception as e:
            print(f"asset hierarchy index {fname} failed: {e}", file=sys.stderr)
            continue
        for p in a_paths:
            segs = p.split("/")
            for i in range(len(segs)):
                suffix = "/".join(segs[i:])
                suffix_map[_crc32(suffix)].add(suffix)
        anim_insts = anim_insts + a_insts
    rel_index = _build_rel_index(anim_insts)

    # -- controllers first (they define the clip tables) --
    controller_jsons = []
    for fname, obj in ctrl_objs:
        sf = bundle.files[fname]
        try:
            d = obj.read_typetree()
        except Exception as e:
            print(f"controller {obj.path_id} unreadable: {e}", file=sys.stderr)
            continue
        controller_jsons.append(_export_controller(d, sf, index, clip_names))

    # -- clips (decoded curves + path candidates) --
    n_clips = 0
    n_curves = 0
    skipped = 0
    for (fname, pid), obj in sorted(clip_objs.items(), key=lambda kv: (clip_names.get(kv[0], ""), kv[0][1])):
        try:
            d = obj.read_typetree()
        except Exception as e:
            print(f"clip {pid} unreadable: {e}", file=sys.stderr)
            skipped += 1
            continue
        try:
            curves = _decode_clip(d, index, bundle.files[fname])
        except Exception as e:
            print(f"clip {d.get('m_Name')!r} ({pid}) decode failed: {e}", file=sys.stderr)
            skipped += 1
            continue
        for c in curves:
            primary, cands = _resolve_paths(c["path_hash"], suffix_map, rel_index)
            c["path"] = primary
            c["paths"] = cands
            if c["path"] is None and c["type"] in (1, 4, 23, 137):
                stats.setdefault("_unresolved_anim_paths", set()).add(c["path_hash"])
        mc = d.get("m_MuscleClip") or {}
        payload = {
            "path_id": pid,
            "file": fname,
            "name": d.get("m_Name") or "",
            "sample_rate": _f(d.get("m_SampleRate"), 30.0),
            "start_time": _f(mc.get("m_StartTime"), 0.0),
            "stop_time": _f(mc.get("m_StopTime"), 0.0),
            "loop": bool(mc.get("m_LoopTime")),
            "mirror": bool(mc.get("m_Mirror")),
            "cycle_offset": _f(mc.get("m_CycleOffset"), 0.0),
            "curve_count": len(curves),
            "curves": curves,
        }
        (clips_dir / f"{safe_name(payload['name'])}_{pid}.json").write_text(_dump(payload))
        n_clips += 1
        n_curves += len(curves)

    for cj in controller_jsons:
        (ctrls_dir / f"{safe_name(cj['name'])}.json").write_text(_dump(cj))

    unresolved = stats.get("_unresolved_anim_paths") or set()
    if unresolved:
        print(f"animation path hashes unresolved: {len(unresolved)}", file=sys.stderr)
    print(f"exported {n_clips} clips ({n_curves} curves) + {len(controller_jsons)} controllers"
          + (f", skipped {skipped}" if skipped else ""), file=sys.stderr)
    return {"clips": n_clips, "controllers": len(controller_jsons), "curves": n_curves,
            "skipped": skipped, "unresolved_paths": len(unresolved)}


PARAM_TYPES = {1: "Float", 2: "Trigger", 3: "Int", 4: "Bool"}


def _export_transition(td: dict, tos: dict) -> dict:
    t = td.get("data", td)
    conds = []
    for cd in t.get("m_ConditionConstantArray") or []:
        c = cd.get("data", cd)
        eid = int(c.get("m_EventID") or 0)
        conds.append({
            "mode": int(c.get("m_ConditionMode") or 0),
            "param": tos.get(eid, ""),
            "threshold": _f(c.get("m_EventThreshold"), 0.0),
        })
    return {
        "to": int(t.get("m_DestinationState") or 0),
        "has_exit_time": bool(t.get("m_HasExitTime")),
        "exit_time": _f(t.get("m_ExitTime"), 0.0),
        "duration": _f(t.get("m_TransitionDuration"), 0.0),
        "offset": _f(t.get("m_TransitionOffset"), 0.0),
        "fixed_duration": bool(t.get("m_HasFixedDuration")),
        "interruption": int(t.get("m_InterruptionSource") or 0),
        "ordered": bool(t.get("m_OrderedInterruption", True)),
        "can_self": bool(t.get("m_CanTransitionToSelf", True)),
        "conditions": conds,
    }


def _export_motion(trees: list, tos: dict) -> dict:
    """State motion: single-clip fast path, else the full node graph."""
    if not trees:
        return {"kind": "none"}
    if len(trees) == 1:
        nodes = [n.get("data", n) for n in trees[0].get("m_NodeArray") or []]
        if len(nodes) == 1 and not nodes[0].get("m_ChildIndices"):
            cid = int(nodes[0].get("m_ClipID", -1))
            if 0 <= cid < 0xFFFFFFFF and cid >= 0:
                return {"kind": "clip", "clip": cid, "trees": []}
    out_trees = []
    for tr in trees:
        nodes_raw = [n.get("data", n) for n in tr.get("m_NodeArray") or []]
        nodes = []
        referenced: set[int] = set()
        for i, n in enumerate(nodes_raw):
            children = [int(c) for c in n.get("m_ChildIndices") or []]
            referenced.update(children)
            cid = int(n.get("m_ClipID", -1))
            b1 = ((n.get("m_Blend1dData") or {}).get("data") or {})
            b2 = ((n.get("m_Blend2dData") or {}).get("data") or {})
            bd = ((n.get("m_BlendDirectData") or {}).get("data") or {})
            thresholds = [_f(x, 0.0) for x in (b1.get("m_ChildThresholdArray") or [])]
            positions: list[float] = []
            for p in b2.get("m_ChildPositionArray") or []:
                positions.extend([_f(p.get("x"), 0.0), _f(p.get("y"), 0.0)])
            direct = [tos.get(int(x), "") for x in (bd.get("m_ChildBlendEventIDArray") or [])]
            nodes.append({
                "blend_type": int(n.get("m_BlendType") or 0),
                "clip": cid if 0 <= cid < 0xFFFFFFFF else -1,
                "children": children,
                "thresholds": thresholds,
                "positions": positions,
                "direct_params": direct,
                "normalized": bool(bd.get("m_NormalizedBlendValues")),
                "duration": _f(n.get("m_Duration"), 1.0),
                "mirror": bool(n.get("m_Mirror")),
                "cycle_offset": _f(n.get("m_CycleOffset"), 0.0),
                "blend_event": tos.get(int(n.get("m_BlendEventID") or 0), ""),
                "blend_event_y": tos.get(int(n.get("m_BlendEventYID") or 0), ""),
            })
        roots = [i for i in range(len(nodes)) if i not in referenced]
        out_trees.append({"root": roots[0] if roots else 0, "nodes": nodes})
    return {"kind": "tree", "clip": -1, "trees": out_trees}


def _export_controller(d: dict, sf, index, clip_names: dict) -> dict:
    tos = {a: b for a, b in d.get("m_TOS") or []}
    c = d.get("m_Controller") or {}

    defaults = (c.get("m_DefaultValues") or {}).get("data") or {}
    fv = defaults.get("m_FloatValues") or []
    iv = defaults.get("m_IntValues") or []
    bv = defaults.get("m_BoolValues") or []
    params = []
    for v in ((c.get("m_Values") or {}).get("data") or {}).get("m_ValueArray") or []:
        idx = int(v.get("m_Index") or 0)
        typ = int(v.get("m_Type") or 0)
        p = {
            "name": tos.get(int(v.get("m_ID") or 0), ""),
            "type": PARAM_TYPES.get(typ, "Bool"),
            "index": idx,
            "default_float": 0.0,
            "default_int": 0,
            "default_bool": False,
        }
        if typ == 1 and idx < len(fv):
            p["default_float"] = _f(fv[idx])
        elif typ == 3 and idx < len(iv):
            p["default_int"] = int(iv[idx])
        elif typ in (2, 4) and idx < len(bv):
            p["default_bool"] = bool(bv[idx])
        params.append(p)

    layers = []
    for ld0 in c.get("m_LayerArray") or []:
        ld = ld0.get("data", ld0)
        layers.append({
            "name": tos.get(int(ld.get("m_Binding") or 0), ""),
            "state_machine": int(ld.get("m_StateMachineIndex") or 0),
            "weight": _f(ld.get("m_DefaultWeight"), 0.0),
            "blend": int(ld.get("(int&)m_LayerBlendingMode") or 0),
            "ik": bool(ld.get("m_IKPass")),
            "synced": bool(ld.get("m_SyncedLayerAffectsTiming")),
        })

    clip_table = []
    for i, pptr in enumerate(d.get("m_AnimationClips") or []):
        key = index.resolve(sf, pptr)
        clip_table.append({
            "index": i,
            "path_id": key[1] if key else 0,
            "file": key[0] if key else "",
            "name": clip_names.get(key, "") if key else "",
        })

    state_machines = []
    for smd0 in c.get("m_StateMachineArray") or []:
        sm = smd0.get("data", smd0)
        states = []
        name_ids = []
        for std0 in sm.get("m_StateConstantArray") or []:
            st = std0.get("data", std0)
            name_ids.append(int(st.get("m_NameID") or 0))
            trees = [t.get("data", t) for t in st.get("m_BlendTreeConstantArray") or []]
            states.append({
                "name": tos.get(int(st.get("m_NameID") or 0), ""),
                "speed": _f(st.get("m_Speed"), 1.0),
                "loop": bool(st.get("m_Loop")),
                "write_default": bool(st.get("m_WriteDefaultValues", True)),
                "cycle_offset": _f(st.get("m_CycleOffset"), 0.0),
                "mirror": bool(st.get("m_Mirror")),
                "ik_on_feet": bool(st.get("m_IKOnFeet")),
                "tag": tos.get(int(st.get("m_TagID") or 0), ""),
                "speed_param": tos.get(int(st.get("m_SpeedParamID") or 0), ""),
                "motion": _export_motion(trees, tos),
                "transitions": [_export_transition(t, tos)
                                for t in st.get("m_TransitionConstantArray") or []],
            })
        ds = sm.get("m_DefaultState", 0)
        if isinstance(ds, int) and 0 <= ds < len(states):
            default_state = ds
        elif isinstance(ds, int) and ds in name_ids:
            default_state = name_ids.index(ds)
        else:
            default_state = 0
        selectors = sm.get("m_SelectorStateConstantArray") or []
        state_machines.append({
            "default_state": default_state,
            "states": states,
            "any_state_transitions": [_export_transition(t, tos)
                                      for t in sm.get("m_AnyStateTransitionConstantArray") or []],
            "selector_state_count": len(selectors),
        })

    behaviours = d.get("m_StateMachineBehaviours") or []
    return {
        "name": d.get("m_Name") or "",
        "parameters": params,
        "layers": layers,
        "clip_table": clip_table,
        "state_machines": state_machines,
        "state_machine_behaviour_count": len(behaviours),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("bundle", type=Path, help="data.unity3d (UnityFS bundle)")
    ap.add_argument("out_dir", type=Path)
    ap.add_argument("--scenes", default="", help="comma list, e.g. level4,level7 (default: all levels)")
    ap.add_argument("--meshes", action="store_true", help="export referenced meshes as OBJ (+ UV1 sidecars)")
    ap.add_argument("--textures", action="store_true", help="export material/lightmap/terrain/probe textures as PNG")
    ap.add_argument("--audio", action="store_true", help="export clips referenced by AudioSources")
    args = ap.parse_args()

    env = UnityPy.load(str(args.bundle))
    bundle = list(env.files.values())[0]
    index = BundleIndex(bundle)
    print(f"indexed {len(index.names)} asset names, {len(index.scripts)} MonoScripts", file=sys.stderr)

    wanted = [s.strip() for s in args.scenes.split(",") if s.strip()]
    levels = sorted(
        (n for n in bundle.files if re.fullmatch(r"level\d+", n)),
        key=lambda n: int(n[5:]),
    )
    if wanted:
        missing = [w for w in wanted if w not in bundle.files]
        if missing:
            raise SystemExit(f"unknown scenes: {missing} (have: {levels})")
        levels = wanted

    scenes_dir = args.out_dir / "scenes"
    scenes_dir.mkdir(parents=True, exist_ok=True)
    stats: dict = {"_textures": set(), "_materials": set()}
    scene_meta = []
    all_meshes: dict[str, int] = {}
    used_texture_names: set[str] = set()
    color_space = None
    all_paths: list[str] = []          # every transform path across scenes
    anim_insts: list[tuple] = []       # (controller name, animator path, scene paths)

    # player color space (Linear for VRChat worlds)
    gg = bundle.files.get("globalgamemanagers")
    if gg is not None:
        for obj in _iter(gg):
            if obj.type.name == "PlayerSettings":
                try:
                    color_space = obj.read_typetree().get("m_ActiveColorSpace")
                except Exception:
                    pass
                break

    for level in levels:
        data = export_scene(level, bundle.files[level], index, stats, args.out_dir)
        for m, c in data.pop("meshes_used").items():
            all_meshes[m] = all_meshes.get(m, 0) + c
        scene_paths = _rec_paths(data)
        all_paths.extend(p for p in scene_paths if p)
        for i, rec in enumerate(data.get("objects") or []):
            an = rec.get("animator")
            if isinstance(an, dict) and an.get("controller"):
                anim_insts.append((an["controller"],
                                   scene_paths[i] if i < len(scene_paths) else "",
                                   scene_paths))
        for _src, tex in stats["_textures"]:
            used_texture_names.add(tex)
        (scenes_dir / f"{level}.json").write_text(_dump(data))
        st = data.get("settings") or {}
        n_lm = len((st.get("lightmap") or {}).get("lightmaps") or [])
        n_pr = ((st.get("lightmap") or {}).get("probes") or {}).get("count", 0)
        n_ui = sum(len(o.get("ui") or []) for o in data.get("objects") or [])
        scene_meta.append({
            "level": level,
            "display_name": data["display_name"],
            "scene_manager": data["scene_manager"],
            "object_count": data["object_count"],
            "root_count": len(data["roots"]),
            "lightmaps": n_lm,
            "light_probes": n_pr,
            "ui_components": n_ui,
            "scripts": data["scripts_used"],
        })
        print(f"{level}: {data['object_count']} objects, "
              f"display={data['display_name']!r}, manager={data['scene_manager']!r}, "
              f"lightmaps={n_lm}, probes={n_pr}, ui={n_ui}",
              file=sys.stderr)

    # animation assets (clips + controllers), with binding paths resolved
    # against the exported scene hierarchies
    suffix_map: dict[int, set] = defaultdict(set)
    for p in all_paths:
        segs = p.split("/")
        for i in range(len(segs)):
            suffix = "/".join(segs[i:])
            suffix_map[_crc32(suffix)].add(suffix)
    # terrain grass/detail prototype meshes aren't referenced by scene
    # renderers — include them in the mesh export as well
    for m in stats.get("_extra_meshes") or ():
        all_meshes.setdefault(m, 1)

    _collect_shader_props(bundle)
    anim_stats = export_animations(
        bundle, index, anim_insts, suffix_map, args.out_dir, stats,
        args.bundle.parent / "Il2CppData" / "Metadata" / "global-metadata.dat")

    manifest = {
        "bundle": args.bundle.name,
        "unity_version": getattr(bundle, "version_engine", None) or getattr(bundle, "version", None),
        "color_space": color_space,  # 0=Gamma, 1=Linear (VRChat worlds: Linear)
        "scene_count": len(scene_meta),
        "scenes": scene_meta,
        "mesh_references": len(all_meshes),
        "texture_references": len(used_texture_names),
        "ui_components": sum(stats.get("_ui_ok", {}).values()),
        "ui_parse_failures": sum(stats.get("_ui_fail", {}).values()),
        "fonts": len(stats.get("_fonts") or ()),
        "animation_clips": anim_stats.get("clips", 0),
        "animation_controllers": anim_stats.get("controllers", 0),
        "animation_curves": anim_stats.get("curves", 0),
        "animation_unresolved_paths": anim_stats.get("unresolved_paths", 0),
        "notes": [
            "static flags (m_StaticEditorFlags) are editor-only and absent from "
            "the player build — SceneBuilder applies heuristic static flags",
            "OcclusionCullingSettings absent from player build — re-bake "
            "occlusion using exported OcclusionArea volumes",
            "light probe SH coefficients exported for reference; re-bake "
            "probes after import (positions are exported and re-applied)",
            "animation clips/controllers exported to animations/ — MonoBehaviour-"
            "targeted clip curves keep their script class + field names (from "
            "IL2CPP metadata) but cannot be re-imported without the original "
            "scripts; the importer logs and skips them",
            "zero-sized textures (runtime font atlases, e.g. 'Font Texture') "
            "are exported as 1x1 white placeholders",
            "terrain grass/detail prototypes, painted placement patches and "
            "waving-grass settings are exported to terrains/*.json",
            "UnityEngine.UI.* component fields (Image/Text/Button/...) are "
            "exported per object as 'ui' arrays from source-derived layouts "
            "(uGUI tag 2017.4.16f1); EventSystem/StandaloneInputModule are "
            "VRChat-owned and not re-created",
        ],
    }
    (args.out_dir / "manifest.json").write_text(_dump(manifest))

    dup_types = sorted(stats.get("_dup_types", ()))
    if dup_types:
        print(f"duplicate component types routed to extra_* arrays: {', '.join(dup_types)}",
              file=sys.stderr)

    ui_ok = stats.get("_ui_ok") or {}
    ui_fail = stats.get("_ui_fail") or {}
    if ui_ok or ui_fail:
        modes = stats.get("_ui_modes") or {}
        print(f"uGUI parsed: {sum(ui_ok.values())} components "
              f"({', '.join(f'{k}={v}' for k, v in sorted(ui_ok.items()))})",
              file=sys.stderr)
        if ui_fail:
            print(f"uGUI FAILED: {sum(ui_fail.values())} "
                  f"({', '.join(f'{k}={v}' for k, v in sorted(ui_fail.items()))})",
                  file=sys.stderr)
        if modes:
            print(f"uGUI offset modes: {modes}", file=sys.stderr)

    if args.meshes:
        out = args.out_dir / "meshes"
        out.mkdir(exist_ok=True)
        # locate mesh objects by name across files
        by_name: dict[str, list] = {}
        for fname, sf in bundle.files.items():
            for obj in _iter(sf):
                if obj.type.name == "Mesh":
                    try:
                        nm = obj.read_typetree().get("m_Name") or ""
                    except Exception:
                        continue
                    if nm:
                        by_name.setdefault(nm, []).append((fname, obj))
        n = 0
        n_uv1 = 0
        for nm in sorted(all_meshes):
            hits = by_name.get(nm)
            if not hits:
                print(f"mesh {nm!r} not found in bundle — skipped", file=sys.stderr)
                continue
            try:
                text = hits[0][1].read().export()
            except Exception as e:
                print(f"mesh {nm!r} failed: {e}", file=sys.stderr)
                continue
            if not text or "\nv " not in text:
                print(f"mesh {nm!r} has no vertex data — skipped", file=sys.stderr)
                continue
            (out / f"{safe_name(nm)}.obj").write_text(fix_obj(text))
            n += 1
            if export_mesh_uv1(hits[0][1], out / f"{safe_name(nm)}.uv1.json"):
                n_uv1 += 1
        print(f"exported {n}/{len(all_meshes)} meshes (+{n_uv1} UV1 sidecars) -> {out}",
              file=sys.stderr)

    if args.textures:
        out = args.out_dir / "textures"
        out.mkdir(exist_ok=True)
        by_tname: dict[str, list] = {}
        for fname, sf in bundle.files.items():
            for obj in _iter(sf):
                if obj.type.name in ("Texture2D", "Cubemap"):
                    try:
                        nm = obj.read_typetree().get("m_Name") or ""
                    except Exception:
                        continue
                    if nm:
                        by_tname.setdefault(nm, []).append(obj)
        n = 0
        fails = []
        placeholders = []
        for nm in sorted(used_texture_names):
            hits = by_tname.get(nm)
            if not hits:
                continue
            done = False
            last_err: Exception | None = None
            for hit in hits:
                try:
                    td = hit.read_typetree()
                    if int(td.get("m_Width") or 0) <= 0 or int(td.get("m_Height") or 0) <= 0:
                        continue  # zero-sized placeholder (runtime font atlas)
                    img = hit.read().image
                    img.save(out / f"{safe_name(nm)}.png")
                    n += 1
                    done = True
                    break
                except Exception as e:
                    last_err = e
                    continue
            if done:
                continue
            if last_err is None:
                # No variant carries pixels (e.g. "Font Texture": dynamic font
                # atlases are generated at runtime and ship empty). Write a
                # 1x1 white stand-in so materials still import cleanly.
                try:
                    from PIL import Image
                    Image.new("RGBA", (1, 1), (255, 255, 255, 255)).save(
                        out / f"{safe_name(nm)}.png")
                    placeholders.append(nm)
                    n += 1
                    continue
                except Exception as e:
                    last_err = e
            fails.append(nm)
            print(f"texture {nm!r} failed: {last_err}", file=sys.stderr)
        if placeholders:
            print(f"zero-sized textures replaced with 1x1 white placeholders: "
                  f"{', '.join(placeholders[:6])}", file=sys.stderr)
        print(f"exported {n}/{len(used_texture_names)} textures -> {out}"
              + (f" (failed: {', '.join(fails[:6])})" if fails else ""),
              file=sys.stderr)

        # dynamic-font files referenced by uGUI Text components (m_FontData)
        fonts_ref: set[str] = set(stats.get("_fonts") or ())
        if fonts_ref:
            fdir = args.out_dir / "fonts"
            fdir.mkdir(exist_ok=True)
            by_font: dict[str, list] = {}
            for fname, sf in bundle.files.items():
                for obj in _iter(sf):
                    if obj.type.name == "Font":
                        try:
                            nm = obj.read_typetree().get("m_Name") or ""
                        except Exception:
                            continue
                        if nm:
                            by_font.setdefault(nm, []).append(obj)
            nf = 0
            fmiss: list[str] = []
            for nm in sorted(fonts_ref):
                hits = by_font.get(nm)
                if not hits:
                    fmiss.append(nm)
                    continue
                try:
                    fd = hits[0].read_typetree().get("m_FontData") or b""
                    if isinstance(fd, (list, tuple, bytearray)):
                        fd = bytes(fd)
                    if not fd:
                        fmiss.append(nm)
                        continue
                    ext = ".otf" if fd[:4] == b"OTTO" else ".ttf"
                    (fdir / f"{safe_name(nm)}{ext}").write_bytes(fd)
                    nf += 1
                except Exception as e:
                    print(f"font {nm!r} failed: {e}", file=sys.stderr)
            print(f"exported {nf}/{len(fonts_ref)} fonts -> {fdir}"
                  + (f" (missing/empty: {', '.join(fmiss[:6])})" if fmiss else ""),
                  file=sys.stderr)

    if args.audio:
        out = args.out_dir / "audio"
        out.mkdir(exist_ok=True)
        clips: set[str] = set()
        for level in levels:
            for obj in _iter(bundle.files[level]):
                if obj.type.name == "AudioSource":
                    try:
                        d = obj.read_typetree()
                    except Exception:
                        continue
                    key = index.resolve(bundle.files[level], d.get("m_audioClip"))
                    nm = index.name_of(key)
                    if nm:
                        clips.add(nm)
        by_aname: dict[str, list] = {}
        for fname, sf in bundle.files.items():
            for obj in _iter(sf):
                if obj.type.name == "AudioClip":
                    try:
                        nm = obj.read_typetree().get("m_Name") or ""
                    except Exception:
                        continue
                    if nm:
                        by_aname.setdefault(nm, []).append(obj)
        n = 0
        for nm in sorted(clips):
            hits = by_aname.get(nm)
            if not hits:
                continue
            try:
                clip = hits[0].read()
                samples = getattr(clip, "samples", None) or {}
                for sname, data in samples.items():
                    (out / f"{safe_name(nm)}.wav").write_bytes(data)
                    n += 1
                    break
            except Exception as e:
                print(f"audio {nm!r} failed: {e}", file=sys.stderr)
        print(f"exported {n}/{len(clips)} audio clips -> {out}", file=sys.stderr)

    print(f"done -> {args.out_dir}/manifest.json", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
