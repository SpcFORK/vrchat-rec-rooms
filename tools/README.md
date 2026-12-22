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
| `scenes/levelNN.json` | full hierarchy per scene: transforms (+ RectTransform layout), mesh/material/texture refs, colliders (incl. **duplicate** colliders as `extra_*` arrays), lights (with **bake mode**), text, rigidbodies, cameras, the extended component set (LODGroup, Animator, SkinnedMeshRenderer bones, ReflectionProbe, WindZone, ParticleSystem(+Renderer), TrailRenderer, Cloth, Terrain, ConfigurableJoint, NavMeshObstacle, AudioLowPassFilter, OcclusionArea, Canvas, LightProbeGroup), resolved gameplay script class names, **plus a `settings` block** (RenderSettings / LightmapSettings / NavMesh) |
| `terrains/<name>.json` | per-TerrainData: size, 513² heightmap (base64 uint16), splat layers, alphamap texture refs |
| `manifest.json` | room inventory (level → player-facing name), per-scene lightmap/probe counts, **player color space**, export notes |
| `meshes/*.obj` | OBJ per referenced mesh (Unity left-handed → OBJ: Z mirrored) |
| `meshes/*.uv1.json` | **lightmap UV channel (UV1) sidecar** per mesh that has one — lets Unity re-apply baked lightmaps without re-baking |
| `textures/*.png` | scene material textures **+ lightmaps + terrain splats/alphamaps + skybox textures + reflection-probe cubemaps** (169/170; Cubemaps best-effort) |
| `audio/*.wav` | clips referenced by scene `AudioSource`s (best effort) |

A full export of all 21 scenes takes ~1 minute and produces ≈630 MB.

### Scene JSON schema (per object)

```jsonc
{
  "name": "DodgeballCourt", "parent": 12,           // index into objects[], -1 = root
  "position": [x,y,z], "rotation": [x,y,z,w], "scale": [x,y,z],
  "active": true, "layer": 0, "tag": "0",
  "rect": { "anchor_min": […], "anchor_max": […], "anchored_position": […],   // UI only
            "size_delta": […], "pivot": […] },
  "meshfilter": { "type": "MeshFilter", "mesh": "DodgeBall" },
  "meshrenderer": { "type": "MeshRenderer",
                    "materials": [ { "material": "…", "texture": "…" } ],
                    "lightmap_index": 0, "lightmap_offset": [sx,sy,tx,ty],
                    "reflection_probe_usage": 1, "light_probe_usage": 1,
                    "probe_anchor": 41 },
  "boxcollider": { "type": "BoxCollider", "center": […], "size": […], "is_trigger": false },
  "extra_boxcollider": [ { …second collider… } ],    // duplicate components (door solid+trigger)
  "light": { "light_type": 1, "color": [r,g,b,a], "intensity": 1,
             "bake_mode": 2, "is_baked": true, "culling_mask": 4294967295, … },
  "lodgroup": { "lods": [ { "screen_height": 0.028, "renderers": [7, 9] } ], … },
  "animator": { "controller": "HandheldCamera", "apply_root_motion": false, … },
  "reflectionprobe": { "mode": 0, "box_size": […], "box_projection": false,
                       "baked_texture": "ReflectionProbe-0", … },
  "particlesystem": { "length": 5, "looping": true, "start_lifetime": 0.58, … },
  "terrain": { "terrain_data": "Paintball_River_Terrain", "heightmap_pixel_error": 5, … },
  "textmesh": { "text": "EXIT", "font_size": 1, … },
  "rigidbody": { "mass": 1, "drag": 0, "is_kinematic": false },
  "audiosource": { "clip": "…", "volume": 1, … },
  "scripts": ["DodgeballManager", "TeleportationPortal", …]   // MonoBehaviours by class name
}
```

### Scene JSON schema (`settings` block)

```jsonc
"settings": {
  "render": {                                    // → UnityEngine.RenderSettings
    "fog": true, "fog_color": [r,g,b,a], "fog_mode": 3, "fog_density": 0.02, …,
    "ambient_mode": 1, "ambient_sky_color": […], "ambient_equator_color": […],
    "ambient_ground_color": […], "ambient_intensity": 1, "subtractive_shadow_color": […],
    "skybox": { "material": "SkyboxLockerRoom", "shader": "Skybox/Procedural",
                "floats": [ { "key": "_Exposure", "value": 1.13 } ],
                "colors":  [ { "key": "_GroundColor", "value": [r,g,b,a] } ],
                "textures": [ { "key": "_MainTex", "texture": "…" } ] },
    "ambient_probe": [27 floats],                // baked SH — reapplied to RenderSettings
    "reflection_intensity": 1, "sun": "Directional Light" },
  "lightmap": {
    "lightmaps": [ { "name": "Lightmap-0_comp_light", "width": 2048, "height": 2048,
                     "color_space": 1 } ],        // imported linear, no re-bake needed
    "mode": 0, "use_shadowmask": false,
    "gi": { "bounce_scale": 1, "indirect_output_scale": 1.1, … },
    "probes": { "count": 843,
                "positions_flat": [x,y,z, …],     // reapplied to a LightProbeGroup
                "coefficients": [[27 floats], …] } },  // original SH, reference only
  "navmesh": { "has_data": false },
  "occlusion": { "settings_found": false, "note": "…re-bake using exported OcclusionArea volumes" }
}
```

Key/value pairs are exported as **lists of structs, never JSON objects** —
Unity's `JsonUtility` cannot parse dictionaries or jagged arrays.

This is the hand-off format consumed by `vrchat-world/Assets/RecRoomRecreation/Editor/SceneBuilder.cs`.

## Notes & known limitations

* Engine classes ship with type trees; **MonoBehaviours don't** (user scripts),
  so their bodies are parsed manually (Unity 2017.4 header layout) and only
  class names are recovered — field values of gameplay scripts stay in the
  IL2CPP binary (not in this repo).
* **Static flags** (`m_StaticEditorFlags`) are editor-only and absent from the
  player build → the SceneBuilder applies a heuristic (lightmapped renderers →
  ContributeGI/Batching/Occluder/ReflectionProbe static).
* **OcclusionCullingSettings** is absent from the player build → bake params
  are unrecoverable; the `OcclusionArea` volumes are exported so you can re-bake
  (Window → Rendering → Occlusion Culling).
* **Light probe SH coefficients** are exported for reference, but Unity has no
  public API to inject baked probe data — probe *positions* are re-applied and
  you run Generate Lighting once after import.
* One texture (`Font Texture`) fails to export: its stream-data dependency
  confuses UnityPy's file loader. 169/170 otherwise export.
* Default Unity primitives (Cube/Quad/…) live in the player executable, not the
  bundle; they are recognised by their stable path IDs and named for the
  SceneBuilder, which substitutes Unity primitives.
* Static-batched meshes appear as `Combined Mesh (root_ scene)_N` — these bake
  many props into one mesh; the SceneBuilder imports them as-is.
* Terrain grass/detail prototypes and tree instances are not exported
  (`detail_note` in the terrain JSON) — re-paint after import.
* The source build is **Linear** color space (`manifest.color_space = 1`),
  matching VRChat's default project settings.
