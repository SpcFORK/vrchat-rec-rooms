# vrchat-world — Rec Room rooms as VRChat worlds

Unity/VRChat project content for rebuilding the rooms documented in
`docs/RESEARCH.md`, following `docs/PLAN.md`.

```
Assets/RecRoomRecreation/
├── Editor/SceneBuilder.cs        Rebuilds a room hierarchy from tools' JSON
└── Scripts/
    ├── Core/      ActivityScoreboard, RoomTeleporter, ActivityPortal, ThrownBall
    ├── Shared/    GoalZone, GoalReport, BallResetZone
    ├── Dodgeball/ DodgeballGame
    ├── Paddleball/PaddleballGame
    ├── Soccer/    ShieldSoccerGame, StarZone
    ├── Paintball/ PaintballCTF, PaintballFlag, FlagBase, PaintballGun
    ├── DiscGolf/  DiscGolfCourse, DiscGolfBasket
    ├── Charades/  CharadesGame
    └── Quest/     QuestDungeon, QuestRoom, QuestEnemy
```

## Setup

1. **Create the project** with the VRChat Creator Companion
   (Unity **2022.3.22f1**, Worlds SDK 3.x — UdonSharp is bundled).
2. **Copy** `Assets/RecRoomRecreation/` into the project's `Assets/`.
3. **Export the assets** (from the repo root, ~1 min):

   ```sh
   .venv/bin/python tools/export_bundle.py work/extracted/data.unity3d work/export \
       --meshes --textures --audio
   ```

   Then copy `work/export/meshes/*.obj` **and `work/export/meshes/*.uv1.json`**
   → `Assets/ImportedMeshes/` (sidecars must sit next to their OBJ — they
   restore lightmap UVs), `work/export/textures/*.png` →
   `Assets/ImportedTextures/`, `work/export/fonts/*.ttf|.otf` →
   `Assets/ImportedFonts/` (uGUI `Text` components load these instead of the
   Arial fallback), `work/export/audio/*` → `Assets/ImportedAudio/`,
   and `work/export/terrains/` → keep next to your `scenes/` JSON folder (the
   builder finds `../terrains/<name>.json`). Let Unity import them.
4. **Import the animations first**: menu **RecRoom → Import Animations…** →
   pick any file under `work/export/animations/clips/` (or `controllers/`).
   This rebuilds all 63 AnimationClips (decoded from the build's streamed
   muscle-clip data, binding paths resolved against scene + prefab
   hierarchies) and all 16 AnimatorControllers (parameters, layers, states,
   transitions, blend trees) into
   `Assets/RecRoomRecreation/Animations/`. Run it **before** the scene import
   below so the Animator components find their controllers.
5. **Build the room**: menu **RecRoom → Import Scene JSON…** → pick
   `work/export/scenes/level7.json` (the Locker Room hub) etc.
   The builder creates the full hierarchy, meshes, materials, colliders,
   lights, text, rigidbodies, **rebuilds the uGUI** (Image/Text/Button/Slider/
   CanvasScaler/LayoutGroups — sprites reconstructed from atlas rects, fonts
   from `ImportedFonts/`) **and applies the exported lighting settings**
   (skybox, ambient + SH probe, fog, baked lightmaps + UV1 sidecars, light
   bake modes, static-flag heuristic, light-probe positions, occlusion-area
   volumes, terrain heightmaps/splats). It logs which gameplay scripts the
   original scene used (so you know where to attach the UdonSharp equivalents)
   plus every exported uGUI event listener you need to re-bind via Udon.
6. **Lighting follow-up** (details below): run *Window → Rendering →
   Lighting → Generate Lighting* **once** (probes only — lightmaps are already
   assigned), then bake occlusion if the room has `OcclusionArea`s.
7. **Wire the VRChat side**:
   * **RecRoom → Add VRC Scene Descriptor**, assign the spawn points
     (**RecRoom → Create Spawn Points**), set locomotion to **Teleport**
     (matches Rec Room's original comfort mode); set Respawn Height and
     Object-Behaviour-at-Respawn = Respawn (balls/flags), capacities to the
     original player counts (6–8).
   * Add one `ActivityScoreboard` per activity; set `modeNames`,
     `activityName`, and drag the game behaviour into `game`.
   * Add the game behaviour (e.g. `DodgeballGame`), fill `scoreboard`,
     spawns, balls (`ThrownBall` + Rigidbody + VRCObjectSync + trigger
     collider + `listener` = the game).
   * Wire world-space UI buttons to the scoreboard's
     `OnJoinGameButtonPress / OnStartGameButtonPress /
     OnSwitchTeamButtonPress / OnSwitchModeButtonPress` — same names as the
     original `GameScoreboardView` handlers. The scene import log already
     lists each button and its original method name
     (`uGUI event: Button … -> …`), so you know exactly what to re-bind.
8. **Build & Publish** from the SDK control panel.

## Object checklist (per interactive prop)

| object | components |
|---|---|
| ball / disc | `Rigidbody`, `VRCObjectSync`, trigger `Collider`, `ThrownBall`, `VRC_Pickup` |
| gun | `VRC_Pickup`, `PaintballGun` (+ `muzzle`) |
| goal | trigger collider + `GoalZone` + shared `GoalReport` |
| flag | kinematic `Rigidbody` (so its trigger fires against base triggers), `VRCObjectSync`, `PaintballFlag`, trigger collider; bases = `FlagBase` |
| door | plain `GameObject`, referenced by `QuestRoom.door` |
| teleport region | trigger collider + `RoomTeleporter` (target assigned) |
| activity poster | `ActivityPortal` (+ optional `VRCPortalMarker` for cross-world links) |
| scene camera (disabled) | candidate for the descriptor's *Reference Camera* (clip planes / post-fx) |
| world-space UI | rebuilt automatically from `ui` arrays: `Image`/`Text`/`RawImage` visuals, `Button`/`Slider` states, layout groups, `CanvasScaler` — re-bind `onClick`/`onValueChanged` handlers via Udon (the import log lists every original listener) |

## Lighting & culling (what the import gives you, what to run once)

The exporter recovers the original's lighting **config and data**; the builder
applies it automatically:

| recovered | applied as | your one-time follow-up |
|---|---|---|
| Skybox material (shader + floats + colors + textures) | recreated material → `RenderSettings.skybox` | — |
| Ambient mode/colors/intensity + baked SH probe | `RenderSettings.ambient*` / `ambientProbe` | — |
| Fog (mode/color/density/range) | `RenderSettings.fog*` | — |
| Baked lightmap textures (linear) + per-renderer `lightmapIndex`/`ScaleOffset` | `LightmapSettings.lightmaps` + renderer UVs; **UV1 sidecars** restore mesh lightmap UVs | textures import as linear automatically (SceneBuilder flips `sRGBTexture`) |
| Light bake modes (`m_Lightmapping`/baking output) | `Light.lightmapBakeType` (Baked/Mixed/Realtime) | — |
| Light-probe positions + original SH coefficients | positions → `LightProbeGroup` (coefficients exported as reference) | **Generate Lighting once** — Unity has no API to inject baked probe SH, so probes re-bake fast (geometry only) |
| `OcclusionArea` volumes | recreated components | **bake occlusion**: Window → Rendering → Occlusion Culling (bake params aren't in player builds — set smallest-occluder ≈ 0.05, far ≈ 50000, then Bake) |
| GI config (bounce/indirect/albedo, baked on/off) | logged by the builder | enter in the Lighting window **only if** you re-bake |
| Static flags | heuristic: lightmapped renderers → ContributeGI + Batching + Occluder/Occludee + ReflectionProbeStatic | review; mark any extra static geo you add |
| Terrain heightmaps/splats/alphamaps (5 terrains) | `TerrainData` assets in `Assets/ImportedTerrain/` | grass/detail + trees not exported — re-paint if needed |
| NavMesh data presence | logged | bake via Window → AI → Navigation only if a room needs it (rare for VRChat) |

VRChat expects baked lighting (especially on Android), reflection probes baked
*after* geometry, and occlusion baked *last*, before upload.

## Ecosystem tools (optional)

* **[CyanTrigger](https://github.com/CyanLaser/CyanTrigger)** — visual, in-scene
  Udon compiler (SDK2-Trigger-like UI, works with UdonGraph/UdonSharp). Handy
  for quick per-room wiring (doors, buttons, posters) without writing a
  behaviour. Deprecated by its author — keep core gameplay in the repo's
  UdonSharp scripts; use CyanTrigger only for glue.
* **[UdonVR/Udon](https://github.com/UdonVR/Udon)** — community library of
  ready-made UdonSharp scripts/prefabs (Basics/Games/Toys) to crib patterns
  from or drop in as-is (link back if you use it in a world).

## Design notes (why the code looks like this)

* **No `Awake`** — Udon never calls it (SDK note); everything uses `Start`,
  delayed events and polling.
* **Master/ownership authority** — every gameplay write first ensures
  `Networking.IsOwner`; ball/flag/gun ownership follows the grabber, exactly
  like Photon's ownership transfer in the original.
* **No arguments over the network** — Udon network events are parameterless;
  scripts stash state in public fields (`GoalReport`, `pendingTargetId`,
  `ThrownBall.lastHitPlayer`) *before* fanning the event, and only the owner
  reads it.
* **Adaptations** are marked in file headers (e.g. Soccer's Star powerup,
  Charades' synced word, Quest melee-only combat). See `docs/PLAN.md` §6.

## Known gaps (tracked in docs/PLAN.md phases)

* Paintball grenades & paint splats (Phase 3 stretch), charades 3D pen
  extrusion (Phase 4 stretch), quest bows/ranged AI, Kart Racing prototype,
  Quest `RemoteReset` uses last-writer-wins ownership (fine for identical
  writes, revisit if flaky).
* The word "Font Texture" fails to export (1 of 135) — rebuild that font
  material by hand.
* Rec Room geometry exceeds VRChat's ~250k triangle budget per world — merge
  and decimate per room before upload (phase 6).
