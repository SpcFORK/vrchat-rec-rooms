# tools — data pipeline for the archived Rec Room build

Everything needed to go from the split parts in `bins/` to room data that can be
rebuilt inside a Unity/VRChat project.

```
bins/*.partNNN.bin.txt  ──cat──►  public.data.unityweb  ──extract_unityweb.py──►
    data.unity3d (UnityFS bundle)  ──export_bundle.py──►  scenes/*.json + meshes + textures
    Il2CppData/Metadata/global-metadata.dat  (class/string names, used for research)
```

## 1. Reassemble the data file

The parts are raw binary with a `.txt` suffix (upload-filter workaround). Their
SHA-256 sums must match the manifests:

```sh
cat bins/ep1cv0.part00*.bin.txt > ep1cv0.bin
cat bins/op07q8.part00*.bin.txt > op07q8.bin
sha256sum ep1cv0.bin   # af7771978ccf723a173effdca0a31594070b476896ad9e341513af2b79f25268
sha256sum op07q8.bin   # 00856935d90580303d915d4561c1f5f614538f6d780cbbc7121aa21e0bd72f76
cat ep1cv0.bin op07q8.bin > public.data.unityweb   # 263,601,861 bytes = TOTAL in split-data.js
```

## 2. Extract the UnityWebData container

```sh
python -m venv .venv && .venv/bin/pip install -r tools/requirements.txt
.venv/bin/python tools/extract_unityweb.py public.data.unityweb work/extracted
```

Output: `data.unity3d` (the asset bundle), `Il2CppData/Metadata/global-metadata.dat`
(IL2CPP string/class tables), `.resource` stream files, etc. The container format
(`UnityWebData1.0\0` + offset/length/path entries) is the one parsed by Unity's
own `UnityLoader.js` (`processDataJob`).

## 3. Export rooms, meshes, textures

```sh
.venv/bin/python tools/export_bundle.py work/extracted/data.unity3d work/export \
    [--scenes level4,level7]   # default: every level
    [--meshes] [--textures] [--audio]
```

| output | contents |
|---|---|
| `scenes/levelNN.json` | full hierarchy per scene: transforms, mesh/material/texture refs, colliders, lights, text, rigidbodies, and resolved gameplay script class names |
| `manifest.json` | room inventory: level → player-facing name (`Paintball: Homestead`), scene-manager marker, counts |
| `meshes/*.obj` | OBJ per referenced mesh (Unity left-handed → OBJ: Z mirrored) |
| `textures/*.png` | textures referenced by scene materials |
| `audio/*.wav` | clips referenced by scene `AudioSource`s (best effort) |

A full export of all 21 scenes takes ~1 minute and produces ≈530 MB.

### Scene JSON schema (per object)

```jsonc
{
  "name": "DodgeballCourt", "parent": 12,           // index into objects[], -1 = root
  "position": [x,y,z], "rotation": [x,y,z,w], "scale": [x,y,z],
  "active": true, "layer": 0, "tag": "0",
  "meshfilter": { "type": "MeshFilter", "mesh": "DodgeBall" },
  "meshrenderer": { "type": "MeshRenderer",
                    "materials": [ { "material": "…", "texture": "…" } ] },
  "boxcollider": { "type": "BoxCollider", "center": […], "size": […], "is_trigger": false },
  "light": { "light_type": 1, "color": [r,g,b,a], "intensity": 1, … },
  "textmesh": { "text": "EXIT", "font_size": 1, … },
  "rigidbody": { "mass": 1, "drag": 0, "is_kinematic": false },
  "audiosource": { "clip": "…", "volume": 1, … },
  "scripts": ["DodgeballManager", "TeleportationPortal", …]   // MonoBehaviours by class name
}
```

This is the hand-off format consumed by `vrchat-world/Assets/RecRoomRecreation/Editor/SceneBuilder.cs`.

## Notes & known limitations

* The build ships **without type trees**, so MonoBehaviour bodies are parsed
  manually (Unity 2017.4 header layout) and only class names are recovered —
  field values of gameplay scripts stay in the IL2CPP binary (not in this repo).
* One texture (`Font Texture`) fails to export: its stream-data dependency
  confuses UnityPy's file loader. 134/135 otherwise export.
* Default Unity primitives (Cube/Quad/…) live in the player executable, not the
  bundle; they are recognised by their stable path IDs and named for the
  SceneBuilder, which substitutes Unity primitives.
* Static-batched meshes appear as `Combined Mesh (root_ scene)_N` — these bake
  many props into one mesh; the SceneBuilder imports them as-is.
