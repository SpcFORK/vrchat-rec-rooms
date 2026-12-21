#!/usr/bin/env python3
"""Export the Rec Room `data.unity3d` bundle into rebuild-ready room data.

Produces, under OUT_DIR:

  scenes/levelNN.json   Hierarchy + components of every scene ("level") in the
                        bundle: transforms, meshes, materials/textures, box/
                        sphere/capsule/mesh colliders, lights, text, rigidbodies
                        and the Udon-era gameplay MonoBehaviours (class names).
  manifest.json         Room inventory: level -> player-facing room name
                        (e.g. "Paintball: Homestead"), scene-manager marker,
                        object/script counts.
  meshes/*.obj          (--meshes) OBJ copies of every mesh referenced by the
                        exported scenes (Unity coords converted to OBJ: -Z).
  textures/*.png        (--textures) textures referenced by scene materials.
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
import json
import re
import struct
import sys
from pathlib import Path

import UnityPy

NAME_TYPES = ("Mesh", "Texture2D", "Material", "AudioClip", "Font", "Shader")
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


def _iter(sf):
    objs = sf.objects
    return objs.values() if isinstance(objs, dict) else objs


def _vec(d, *keys):
    for k in keys:
        if k in d and d[k] is not None:
            v = d[k]
            return [v.get("x", 0.0), v.get("y", 0.0), v.get("z", 0.0)]
    return None


def _quat(d, *keys):
    for k in keys:
        if k in d and d[k] is not None:
            v = d[k]
            return [v.get("x", 0.0), v.get("y", 0.0), v.get("z", 0.0), v.get("w", 1.0)]
    return None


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


def export_scene(level: str, sf, index: BundleIndex, stats: dict) -> dict:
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
        except Exception:
            continue

    # component payload pass (only for objects referenced by a GameObject)
    wanted_types = {
        "BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider",
        "MeshFilter", "MeshRenderer", "Light", "TextMesh", "Rigidbody",
        "AudioSource", "Camera", "LODGroup", "Animator", "SkinnedMeshRenderer",
    }
    go_component_pids = {p for g in gos.values() for p in g["components"]}
    for obj in _iter(sf):
        t = obj.type.name
        if t == "MonoBehaviour":
            info = parse_monobehaviour(obj.get_raw_data(), sf, index)
            if info:
                mb_names[obj.path_id] = info
                if display_name is None and info["name"] and len(info["name"]) < 60:
                    # keep only plausible activity titles (checked against regex below)
                    pass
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
        elif t in ("MeshRenderer", "SkinnedMeshRenderer"):
            if t == "SkinnedMeshRenderer":
                mesh_key = index.resolve(sf, d.get("m_Mesh"))
                payload.update(mesh=index.name_of(mesh_key))
            mats = []
            for m in d.get("m_Materials") or []:
                mk = index.resolve(sf, m)
                mats.append({
                    "material": index.name_of(mk),
                    "texture": index.texture_of_material(mk),
                })
            payload.update(materials=mats)
        elif t == "Light":
            payload.update(light_type=d.get("m_Type", 1),
                           color=[d.get("m_Color", {}).get(k, 1.0) for k in ("r", "g", "b", "a")],
                           intensity=d.get("m_Intensity", 1.0),
                           range=d.get("m_Range", 10.0),
                           spot_angle=d.get("m_SpotAngle", 30.0),
                           shadows=d.get("m_Shadows", {}).get("m_Type", 0) if isinstance(d.get("m_Shadows"), dict) else 0)
        elif t == "TextMesh":
            payload.update(text=d.get("m_Text", ""),
                           font_size=d.get("m_FontSize", 1),
                           character_size=d.get("m_CharacterSize", 0.1))
        elif t == "Rigidbody":
            payload.update(mass=d.get("m_Mass", 1.0),
                           drag=d.get("m_Drag", 0.0),
                           is_kinematic=bool(d.get("m_IsKinematic")))
        elif t == "AudioSource":
            clip_key = index.resolve(sf, d.get("m_audioClip"))
            payload.update(clip=index.name_of(clip_key),
                           play_on_awake=bool(d.get("m_PlayOnAwake")),
                           loop=bool(d.get("m_Loop")),
                           volume=d.get("m_Volume", 1.0))
        elif t == "Camera":
            payload.update(camera=True, fov=d.get("field_of_view", 60.0))
        elif t in ("Animator", "LODGroup"):
            payload[ "note"] = t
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

    order = list(gos.keys())
    index_of = {pid: i for i, pid in enumerate(order)}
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
        # transform
        tr_pid = next((c for c in g["components"] if comp_types.get(c) in ("Transform", "RectTransform")), None)
        if tr_pid and tr_pid in transforms:
            tr = transforms[tr_pid]
            rec["position"] = tr["pos"]
            rec["rotation"] = tr["rot"]
            rec["scale"] = tr["scale"]
            father_tr = tr["father"]
            if father_tr and father_tr in tr_go:
                rec["parent"] = index_of.get(tr_go[father_tr], -1)
        # components
        for cp in g["components"]:
            payload = comps.get(cp)
            if payload:
                key = payload["type"].lower()
                if key in rec:
                    rec.setdefault("extra", []).append(payload)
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
    return {
        "level": level,
        "display_name": display_name,
        "scene_manager": scene_manager,
        "object_count": len(objects),
        "roots": roots,
        "scripts_used": dict(sorted(scripts_used.items(), key=lambda kv: -kv[1])),
        "meshes_used": dict(sorted(mesh_used.items(), key=lambda kv: -kv[1])),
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


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("bundle", type=Path, help="data.unity3d (UnityFS bundle)")
    ap.add_argument("out_dir", type=Path)
    ap.add_argument("--scenes", default="", help="comma list, e.g. level4,level7 (default: all levels)")
    ap.add_argument("--meshes", action="store_true", help="export referenced meshes as OBJ")
    ap.add_argument("--textures", action="store_true", help="export material textures as PNG")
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

    for level in levels:
        data = export_scene(level, bundle.files[level], index, stats)
        for m, c in data.pop("meshes_used").items():
            all_meshes[m] = all_meshes.get(m, 0) + c
        for _mat, tex in stats["_textures"]:
            used_texture_names.add(tex)
        (scenes_dir / f"{level}.json").write_text(json.dumps(data, indent=1))
        scene_meta.append({
            "level": level,
            "display_name": data["display_name"],
            "scene_manager": data["scene_manager"],
            "object_count": data["object_count"],
            "root_count": len(data["roots"]),
            "scripts": data["scripts_used"],
        })
        print(f"{level}: {data['object_count']} objects, "
              f"display={data['display_name']!r}, manager={data['scene_manager']!r}",
              file=sys.stderr)

    manifest = {
        "bundle": args.bundle.name,
        "unity_version": getattr(bundle, "version_engine", None) or getattr(bundle, "version", None),
        "scene_count": len(scene_meta),
        "scenes": scene_meta,
        "mesh_references": len(all_meshes),
        "texture_references": len(used_texture_names),
    }
    (args.out_dir / "manifest.json").write_text(json.dumps(manifest, indent=1))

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
        print(f"exported {n}/{len(all_meshes)} meshes -> {out}", file=sys.stderr)

    if args.textures:
        out = args.out_dir / "textures"
        out.mkdir(exist_ok=True)
        by_tname: dict[str, list] = {}
        for fname, sf in bundle.files.items():
            for obj in _iter(sf):
                if obj.type.name == "Texture2D":
                    try:
                        nm = obj.read_typetree().get("m_Name") or ""
                    except Exception:
                        continue
                    if nm:
                        by_tname.setdefault(nm, []).append(obj)
        n = 0
        for nm in sorted(used_texture_names):
            hits = by_tname.get(nm)
            if not hits:
                continue
            try:
                img = hits[0].read().image
                img.save(out / f"{safe_name(nm)}.png")
                n += 1
            except Exception as e:
                print(f"texture {nm!r} failed: {e}", file=sys.stderr)
        print(f"exported {n}/{len(used_texture_names)} textures -> {out}", file=sys.stderr)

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
