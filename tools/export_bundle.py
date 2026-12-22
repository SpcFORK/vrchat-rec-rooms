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
import json
import re
import struct
import sys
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
        "detail_note": "grass/detail prototypes not exported; re-paint after import",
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
    for obj in _iter(sf):
        t = obj.type.name
        if t == "MonoBehaviour":
            info = parse_monobehaviour(obj.get_raw_data(), sf, index)
            if info:
                mb_names[obj.path_id] = info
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
        for _src, tex in stats["_textures"]:
            used_texture_names.add(tex)
        (scenes_dir / f"{level}.json").write_text(_dump(data))
        st = data.get("settings") or {}
        n_lm = len((st.get("lightmap") or {}).get("lightmaps") or [])
        n_pr = ((st.get("lightmap") or {}).get("probes") or {}).get("count", 0)
        scene_meta.append({
            "level": level,
            "display_name": data["display_name"],
            "scene_manager": data["scene_manager"],
            "object_count": data["object_count"],
            "root_count": len(data["roots"]),
            "lightmaps": n_lm,
            "light_probes": n_pr,
            "scripts": data["scripts_used"],
        })
        print(f"{level}: {data['object_count']} objects, "
              f"display={data['display_name']!r}, manager={data['scene_manager']!r}, "
              f"lightmaps={n_lm}, probes={n_pr}",
              file=sys.stderr)

    manifest = {
        "bundle": args.bundle.name,
        "unity_version": getattr(bundle, "version_engine", None) or getattr(bundle, "version", None),
        "color_space": color_space,  # 0=Gamma, 1=Linear (VRChat worlds: Linear)
        "scene_count": len(scene_meta),
        "scenes": scene_meta,
        "mesh_references": len(all_meshes),
        "texture_references": len(used_texture_names),
        "notes": [
            "static flags (m_StaticEditorFlags) are editor-only and absent from "
            "the player build — SceneBuilder applies heuristic static flags",
            "OcclusionCullingSettings absent from player build — re-bake "
            "occlusion using exported OcclusionArea volumes",
            "light probe SH coefficients exported for reference; re-bake "
            "probes after import (positions are exported and re-applied)",
        ],
    }
    (args.out_dir / "manifest.json").write_text(_dump(manifest))

    dup_types = sorted(stats.get("_dup_types", ()))
    if dup_types:
        print(f"duplicate component types routed to extra_* arrays: {', '.join(dup_types)}",
              file=sys.stderr)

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
                continue
            try:
                text = hits[0][1].read().export()
            except Exception as e:
                print(f"mesh {nm!r} failed: {e}", file=sys.stderr)
                continue
            if not text or "\nv " not in text:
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
        for nm in sorted(used_texture_names):
            hits = by_tname.get(nm)
            if not hits:
                continue
            try:
                img = hits[0].read().image
                img.save(out / f"{safe_name(nm)}.png")
                n += 1
            except Exception as e:
                fails.append(nm)
                print(f"texture {nm!r} failed: {e}", file=sys.stderr)
        print(f"exported {n}/{len(used_texture_names)} textures -> {out}"
              + (f" (failed: {', '.join(fails[:6])})" if fails else ""),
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
