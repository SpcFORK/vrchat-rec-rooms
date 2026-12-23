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
| `scenes/levelNN.json` | full hierarchy per scene: transforms (+ RectTransform layout), mesh/material/texture refs, colliders (incl. **duplicate** colliders as `extra_*` arrays), lights (with **bake mode**), text, rigidbodies, cameras, the extended component set (LODGroup, Animator, SkinnedMeshRenderer bones, ReflectionProbe, WindZone, ParticleSystem(+Renderer), TrailRenderer, Cloth, Terrain, ConfigurableJoint, NavMeshObstacle, AudioLowPassFilter, OcclusionArea, Canvas, LightProbeGroup), **uGUI component fields as per-object `ui` arrays** (2,082 instances — Image/Text/Button/… parsed from source-derived layouts), resolved gameplay script class names, **plus a `settings` block** (RenderSettings / LightmapSettings / NavMesh) |
| `terrains/<name>.json` | per-TerrainData: size, 513² heightmap (base64 uint16), splat layers, alphamap texture refs, **grass/detail prototypes + painted placement patches + waving-grass params** (`detail` block), terrain tree prototypes/instances |
| `manifest.json` | room inventory (level → player-facing name), per-scene lightmap/probe counts, **player color space**, export notes |
| `meshes/*.obj` | OBJ per referenced mesh (Unity left-handed → OBJ: Z mirrored) — 865/866: the one skip (`BoxCollideGuide.112`) carries no vertex data; terrain grass prototypes (`Grass01`, `GrassClump.Baked`) are included |
| `meshes/*.uv1.json` | **lightmap UV channel (UV1) sidecar** per mesh that has one — lets Unity re-apply baked lightmaps without re-baking |
| `textures/*.png` | scene material textures **+ lightmaps + terrain splats/alphamaps + skybox textures + reflection-probe cubemaps + uGUI sprite textures** (186/186; Cubemaps best-effort). Zero-sized runtime atlases (`Font Texture`) are written as 1×1 white placeholders so materials import cleanly |
| `fonts/*.ttf`, `fonts/*.otf` | embedded font files (`m_FontData`) for every font referenced by a uGUI `Text` — 3/3 (`FuturaT_Bold`, `Futura-T-OT-Bold-Oblique_19061`, `Diggity`); copy into the Unity project so `Text` components load the real face instead of the Arial fallback |
| `audio/*.wav` | clips referenced by scene `AudioSource`s (best effort) |
| `animations/clips/*.json` | every `AnimationClip`: decoded curve keys (`[time, value, inTangent, outTangent]` quadruplets) with resolved binding paths (CRC32 → path, resolved against scene **and prefab** hierarchies) — 63 clips / 2,057 curves |
| `animations/controllers/*.json` | every `AnimatorController` in runtime form: parameters (+defaults), layers, state machines, states, transitions + conditions, blend-tree node graphs, clip tables — 16 controllers |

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
  "scripts": ["DodgeballManager", "TeleportationPortal", …],  // MonoBehaviours by class name
  "ui": [ { …uGUI component… }, … ]                           // see below (1–6 per object)
}
```

### Scene JSON schema (`ui` entries)

`UnityEngine.UI.*` components ship without type trees, so their fields are
parsed with layouts derived from Unity-Technologies/uGUI **tag
`2017.4.16f1`** (the UI assembly of this build's Unity 2017.4.x; the
UnityEvent wire format comes from UnityCsReference 2019.1). Every parse is
validated by full payload consumption. The `ui` array lists the object's UI
components in component order; `type` selects the branch:

```jsonc
{
  "type": "Image",                     // Image|Text|RawImage|Button|Slider|InputField|
                                       // Outline|Mask|CanvasScaler|GraphicRaycaster|
                                       // LayoutElement|HorizontalLayoutGroup|VerticalLayoutGroup
  "material": "MatName|null", "color": [r,g,b,a], "raycast_target": true,
  "on_cull": { "type_name": "…", "calls": [ … ] },          // UnityEvent (reference only)

  // Image
  "sprite": { "texture": "SquareBorder", "rect": [x,y,w,h], "pivot": [x,y],
              "ppu": 100, "border": [l,r,t,b] },            // null = plain color
  "image_type": 1, "preserve_aspect": false, "fill_center": true,
  "fill_method": 4, "fill_amount": 1, "fill_clockwise": true, "fill_origin": 0,

  // Text
  "font": "FuturaT_Bold", "font_size": 80, "font_style": 0, "best_fit": false,
  "min_size": 10, "max_size": 40, "alignment": 0, "align_by_geometry": false,
  "rich_text": true, "horizontal_overflow": 0, "vertical_overflow": 1,
  "line_spacing": 1, "text": "PLAYER",

  // RawImage          // Slider adds: fill_rect/handle_rect (scene indices),
  "texture": "…", "uv_rect": [x,y,w,h],  //  direction, min_value, max_value,
                                          //  whole_numbers, value, on_value_changed

  // Selectable prefix (Button/Slider/InputField)
  "navigation": { "mode": 0, "select": [up,down,left,right] },   // scene indices, -1 = none
  "transition": 1, "colors": [18 floats],                        // 4x(Color) + multiplier + fade
  "sprite_state": [ { sprite }, { sprite }, { sprite } ],        // highlighted/pressed/disabled
  "anim_triggers": ["Normal","Highlighted","Pressed","Disabled"],
  "interactable": true, "target_graphic": 47,                    // scene index, -1 = none
  "on_click": { "type_name": "…", "calls": [                     // Button
      { "target": 47, "method": "OnStartGameButtonPress", "mode": 1, "state": 2, … } ] },

  // LayoutElement / Outline / Mask / CanvasScaler / GraphicRaycaster / LayoutGroup
  "ignore_layout": false, "min_width": 0, "layout_priority": 1,
  "effect_color": [r,g,b,a], "effect_distance": [x,y], "use_graphic_alpha": true,
  "show_mask_graphic": true,
  "scale_mode": 0, "reference_resolution": [800,600], "match_width_or_height": 0, …,
  "ignore_reversed_graphics": true, "blocking_objects": 0, "blocking_mask": -1,
  "padding": [left,right,top,bottom], "child_alignment": 0, "spacing": 0,
  "child_force_expand_width": true, "child_control_width": true, …
}
```

Scene references (sprites, listeners, fill/handle rects, target graphics) are
pre-resolved to **indices into `objects[]`** (`-1` = null). UnityEvents are
exported for reference — editor code cannot rebind them; the SceneBuilder
logs every persistent call (`uGUI listeners (port via Udon)` in the summary).
`EventSystem`/`StandaloneInputModule` stay name-only: VRChat owns input.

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

### Animation JSON schema

`animations/clips/<name>_<path_id>.json` — decoded from the player build's
`m_MuscleClip` streams (streamed keyframes + dense samples + constants) and
`m_ClipBindingConstant` bindings:

```jsonc
{
  "path_id": 43, "file": "sharedassets5.assets", "name": "Open",
  "sample_rate": 24, "start_time": 0, "stop_time": 0.3333,
  "loop": false, "mirror": false, "cycle_offset": 0, "curve_count": 9,
  "curves": [
    { "type": 4,               // 4=Transform, 1=GameObject, 23/137=renderer,
                               // 95=Animator(muscle index), 114=MonoBehaviour
      "attr_index": 4,         // Transform: 1 pos, 2 rot(quat), 3 scale, 4 euler
      "attr_name": "",         // resolved property name for non-Transform targets:
                               //   "m_IsActive", "_TintColor.r/.g/.b/.a" (material
                               //   color channels — Unity packs the channel into the
                               //   top byte of crc32(name)), "mouthSprite"… (script
                               //   fields from IL2CPP metadata)
      "script_class": "",      // type-114 only: originating MonoScript class
      "attr_crc": 0,
      "path_hash": 718797587,  // CRC32 of the binding path (0 = animator root)
      "path": "Door",          // resolved path relative to the Animator (null = unresolved)
      "paths": ["Door"],       // candidates: scene instances first, then prefab sources
      "component": 0,          // which curve within the binding (x/y/z/w)
      "keys": [t, v, inTangent, outTangent, …] }   // flat quadruplets (JsonUtility-safe)
  ]
}
```

`animations/controllers/<name>.json` — the runtime controller form
(`m_TOS` hash→name table already applied):

```jsonc
{
  "name": "DoorController",
  "parameters": [ { "name": "Open", "type": "Bool", "index": 0,
                    "default_float": 0, "default_int": 0, "default_bool": false } ],
  "layers": [ { "name": "Base Layer", "state_machine": 0, "weight": 0,
                "blend": 0, "ik": false, "synced": false } ],
  "clip_table": [ { "index": 0, "path_id": 42, "file": "…", "name": "CloseIdle" } ],
  "state_machines": [ {
    "default_state": 0,
    "states": [ { "name": "CloseIdle", "speed": 1, "loop": false,
                  "write_default": true, "cycle_offset": 0, "mirror": false,
                  "tag": "", "speed_param": "",
                  "motion": { "kind": "clip", "clip": 0 },   // none | clip | tree
                  "transitions": [ { "to": 2, "has_exit_time": true,
                      "exit_time": 1, "duration": 0, "offset": 0,
                      "fixed_duration": true, "interruption": 0,
                      "ordered": true, "can_self": true,
                      "conditions": [ { "mode": 1, "param": "Open",
                                        "threshold": 0 } ] } ] } ],
    "any_state_transitions": [ /* same shape */ ],
    "selector_state_count": 0 } ],
  "state_machine_behaviour_count": 0
}
```

`"kind": "tree"` motions carry a flat node graph (`root` + per-node
`blend_type`, a leaf `clip` index or `children` indices with `thresholds`,
`positions`, `direct_params`) — the SceneBuilder rebuilds nested `BlendTree`
sub-assets from it.

Consumed by **RecRoom → Import Animations…** in the SceneBuilder, which
creates `Assets/RecRoomRecreation/Animations/{Clips,Controllers}` — run it
**before** importing scenes so the Animator wiring finds the controllers.

This is the hand-off format consumed by `vrchat-world/Assets/RecRoomRecreation/Editor/SceneBuilder.cs`.

## 4. Persisting the export (workspace resets)

`work/` (the extracted bundle, the export, `.venv/`) is **gitignored and does
not survive workspace resets**. The canonical export therefore lives in git as
chunked archive parts under **`export-snapshot/`** (two `tar.xz` parts ≤ 60 MB
each — GitHub hard-limits files at 100 MB), with SHA-256 in
`export-snapshot/SHA256SUMS` and unpack/regeneration commands in
`export-snapshot/README.md`. After a reset: unpack the snapshot instead of
re-running the pipeline, or reassemble the bundle from `bins/` (§1–2) and
re-export (§3).

To refresh the snapshot after changing the exporter, regenerate and re-split
per the commands in `export-snapshot/README.md`, then commit the parts.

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
* Zero-sized textures (the six `Font Texture` objects are runtime font-atlas
  placeholders with no pixel data in the build) are exported as **1×1 white
  placeholders** — materials referencing them import without missing textures.
  Textures: 171/171.
* Default Unity primitives (Cube/Quad/…) live in the player executable, not the
  bundle; they are recognised by their stable path IDs and named for the
  SceneBuilder, which substitutes Unity primitives.
* Static-batched meshes appear as `Combined Mesh (root_ scene)_N` — these bake
  many props into one mesh; the SceneBuilder imports them as-is.
* Terrain **grass** is fully exported: the `detail` block in each terrain JSON
  carries prototypes (mesh + material + texture + size/color parameters),
  the sparse painted placement (`patches`: patch grid index → per-cell object
  counts per layer) and waving-grass parameters. The SceneBuilder rebuilds
  them as `DetailPrototype`s (grass meshes → prefabs under
  `Assets/ImportedTerrain/Prototypes/`) + `SetDetailLayer` grids. Patch sample
  order inside a patch is assumed row-major (`x = i % samples`,
  `y = i / samples`); terrain trees are empty in this build (all Rec Room
  "trees" are regular scene objects, already exported as meshes).
* The source build is **Linear** color space (`manifest.color_space = 1`),
  matching VRChat's default project settings.
* **Script-targeted animation curves** (24 curves across the face emotes) bind
  CRC32s of fields on original MonoBehaviours. The names are recovered from
  IL2CPP `global-metadata.dat` — they are `mouthSprite`/`eyeSprite` on
  `PlayerFacialAnimator` — but the scripts themselves don't exist in Unity, so
  the importer logs each curve (with field + class) and skips it;
  `docs/SCRIPT_ABLATION.md` classifies what to do with them in VRChat (Udon
  port vs drop).
* **Material color channels** (the old "glow trio" — 9 curves) resolve to
  `_TintColor.r/.g/.b/.a`: Unity packs the channel into the top byte of the
  attribute CRC (`0x41/0x51/0x61/0x71` ↔ r/g/b/a over `crc32(name) &
  0x00FFFFFF`), which is why plain CRC lookups missed them. The importer binds
  them as `EditorCurveBinding.FloatCurve(path, typeof(Material), "_TintColor.r")`
  — the same string form Unity writes into `.anim` assets.
* **uGUI `EventSystem`/`StandaloneInputModule` are name-only**: VRChat owns
  input, so those two scripts are logged but never re-created. Every other
  `UnityEngine.UI.*` component (2,082 instances) *is* exported as `ui` arrays
  (source-derived layouts — see the schema section above) and rebuilt by the
  SceneBuilder, including sprite atlases and font files; UnityEvent callbacks
  are exported as reference and must be re-bound via Udon.
* **Numeric Animator bindings** (42 curves on hand/camera clips) are exported
  as raw indices and re-imported as humanoid muscle indices
  (`HumanTrait.MuscleName[i]`); curves whose paths don't exist under the
  Animator (e.g. avatar `Hand.Rig` parts, which aren't in any scene) bind
  silently to nothing — the data is preserved in JSON either way.
