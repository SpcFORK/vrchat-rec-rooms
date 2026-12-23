# Scene script ablation — Mono vs Udon

Every Rec Room behaviour in the archived build is a **Mono**behaviour.
VRChat runs worlds through **Udon** only — at build time VRChat strips all
non-Unity MonoBehaviours (see [`UDON_VS_MONO.md`](UDON_VS_MONO.md) for the
runtime/ablation background). This document walks the **actual script
inventory of the 21 exported scenes** (15,808 component instances,
231 distinct scripts) and assigns each group a verdict: what survives
import as plain Unity data, what maps onto the VRChat SDK, what needs a
Udon port, and what is dropped outright.

Source of the inventory: `scripts` arrays in `export/scenes/*.json`
(class names recovered from the build's MonoScript table).

## Summary

| group | scripts | instances | verdict |
|---|---:|---:|---|
| Unity built-in uGUI (`UnityEngine.UI.*`) | 15 | 2084 | survives natively in VRChat — **now exported** (2,082 instances as `ui` arrays, source-derived layouts; `EventSystem`/`StandaloneInputModule` log-only since VRChat owns input) |
| Photon/PUN networking | 8 | 2591 | drop PUN — VRChat networking is `UdonSynced` Udon where sync is needed |
| Standard-Assets image effects | 9 | 94 | drop — VRChat controls the camera; use VRChat-approved post processing if desired |
| Rec Room client/platform shell | 38 | 122 | drop — analytics, boot, debug, settings, input managers are app-specific |
| Editor-only helpers (`StaticBatch`, ProBuilder `pb_*`) | 4 | 478 | drop — geometry is already exported as meshes |
| Gameplay, tools, sports, quest, props | 157 | 10439 | per-subsystem verdicts below — mostly Udon ports, several SDK equivalents |
| **total** | **231** | **15808** | |

## 1. Unity built-in uGUI — survives, now exported

15 scripts / 2084 instances:

```
UnityEngine.UI.Image, UnityEngine.UI.Text, UnityEngine.UI.LayoutElement, UnityEngine.UI.Button, UnityEngine.UI.CanvasScaler, UnityEngine.UI.Outline, UnityEngine.UI.HorizontalLayoutGroup, UnityEngine.UI.VerticalLayoutGroup, UnityEngine.UI.Slider, UnityEngine.UI.GraphicRaycaster, UnityEngine.UI.Mask, UnityEngine.UI.RawImage, UnityEngine.UI.InputField, UnityEngine.EventSystems.EventSystem, UnityEngine.EventSystems.StandaloneInputModule
```

uGUI is a Unity built-in assembly, so VRChat runs it natively (world-space
Canvas + Text/Image render; **Buttons/Sliders only *function* when driven
by Udon**). The exporter now parses the components' serialized fields —
which ship type-tree-less — using layouts derived from Unity-Technologies/uGUI
tag `2017.4.16f1` (this build's Unity 2017.4.x UI assembly) and writes them
per object as `ui` arrays; the SceneBuilder rebuilds Image/Text/Button/…,
reconstructs sprites from atlas rects and loads the exported `fonts/*.ttf`.
UnityEvent listeners are exported for reference and must be re-bound via
Udon (`uGUI listeners (port via Udon)` in the import summary).
`EventSystem`/`StandaloneInputModule` remain name-only — VRChat owns input.
`Canvas`/`RectTransform` layout *is* exported.

## 2. Networking (Photon PUN) — drop, replace with UdonSynced

8 scripts / 2591 instances:

- `PhotonView` — 1136 instances, 17 scenes
- `NetworkData` — 764 instances, 16 scenes
- `PUNNetworkTransform` — 657 instances, 15 scenes
- `NetworkDataManager` — 17 instances, 16 scenes
- `Interpolator` — 14 instances, 2 scenes
- `PUNNetworkManager` — 1 instances, 1 scenes
- `PhotonVoiceSettings` — 1 instances, 1 scenes
- `PhotonLagSimulationGui` — 1 instances, 1 scenes

Rec Room ran on Photon; VRChat provides its own sync. Anything that must
stay in sync (scores, round state, moving platforms) becomes a small Udon
behaviour with `[UdonSynced]` fields — no Photon code carries over.

## 3. Post-processing — drop

`UnityStandardAssets.CinematicEffects.TonemappingColorGrading`, `FlushOnPostRender`, `UnityStandardAssets.CinematicEffects.Bloom`, `UnityStandardAssets.CinematicEffects.AntiAliasing`, `CameraFade`, `PostEffectsMaterial`, `FadeImageEffect`, `VignetteImageEffect`, `MonochromeImageEffect`

Camera image effects are MonoBehaviours on the player/camera rigs; VRChat
owns the camera. Bloom/tonemapping can be approximated with VRChat's
supported post-processing volumes if desired — none of these scripts run.

## 4. Rec Room client shell — drop

38 scripts / 122 instances — the app
around the rooms: boot/platform/session/tutorial managers, analytics
(Google/Amplitude), debug/performance monitors, outfit & gift systems,
input/vive rigs, notifications. They drive the Rec Room *client*, not the
room; VRChat's own SDK replaces every concern they cover.

```
WakeupOnStart, DebugAutoLoadCurrentActivity, Tooltip, TooltipUI, ScreenSpaceNotification, MenuNotification, FollowTarget, ColorVault, ControllerIO, ViveControllerInput, AudioListenerSingleton, CameraRig, HeadGestureDetect, AnimateInOutManager, ChildControlManager, SessionManager, BootSequence, TutorialManager, PlatformManagerBootstrapper, OutfitManager, PlayerInputManager, PerformanceCounters, SettingsManager, DebugManager, ScreenSpaceNotificationManager, GoogleAnalytics, CrashOnExitWorkaround, AmplitudeAnalytics.AmplitudeAnalyticsClient, AmplitudeAnalytics.AGAmplitudeAnalyticsSettings, RecNetMessageReceivedAnalytics, GiftManager, GiftSpawner, DebugCameraControl, WorldSpaceCameraBlinders, FrameBudgetMonitor, SplashScreenManager, MessageOfTheDay, InviteOnlyReminderVO
```

## 5. Editor-only helpers — drop

`StaticBatch` (396), `StaticBatchManager` (38), `pb_Entity` (22), `pb_Object` (22)

`StaticBatch*` merged props at build time (the baked `Combined Mesh`
outputs are already exported); ProBuilder `pb_*` objects are editor
geometry whose meshes come across as regular meshes.

## 6. Gameplay — the actual port surface

157 scripts / 10439 instances, split by
subsystem. Verdicts per subsystem:

- **sports** (32 scripts, 318 instances) — Udon port — per-game managers, scoring, round flow
- **quest** (9 scripts, 164 instances) — Udon port — encounters, doors, loot (largest single port)
- **tools** (26 scripts, 3782 instances) — Udon port — tool spawn/cleanup/interaction loops
- **weapons** (14 scripts, 1854 instances) — Udon port — firing, damage, projectile sync (VRC_Pickup for held items)
- **scoreboard** (7 scripts, 101 instances) — Udon port — scoreboard text (VRCUiAPI or world-space Text)
- **world** (16 scripts, 1566 instances) — mixed — many map to VRChat SDK (VRCPortalMarker, VRC_Pickup, spawns); triggers/killzones need small Udon
- **managers** (6 scripts, 21 instances) — Udon port — scene/activity orchestration
- **props** (37 scripts, 2583 instances) — mixed — visuals already imported (meshes/animators/particles/audio); scripts that add behaviour (pickup, collision audio) map to Udon or SDK components
- **misc** (10 scripts, 50 instances) — Udon port (case by case)

### Already covered *without* any script (import does the work)

These read as MonoBehaviours but their visible behaviour comes from data
the pipeline already imports:

- `AnimateInOut` (566) — fades driven by the exported AnimatorControllers/AnimationClips.
- `CollisionAudio` (446) — one-shots: the `AudioSource`s + colliders import; a one-line Udon `OnCollisionEnter → Play()` covers the rest.
- `TreeLeafTrigger` (307), `TriggerListener`, `OverlapVolume`, `ActivityBounds` — trigger volumes: colliders import (`is_trigger`); add Udon only where gameplay reacts.
- `PulsingBeam` (199) — particle/transform pulses: ParticleSystems and Animators import.
- `OutlineRenderer` (100), `Cutout`, `MainTextureOverride` — renderer/material state; materials and textures import.

### Maps to the VRChat SDK (no or trivial Udon)

| Rec Room script | VRChat equivalent |
|---|---|
| `TeleportationPortal` (257) | `VRCPortalMarker` |
| `Mirror` | `VRCMirror` |
| `SceneSpawnPoint` (123), `GameSpawnPoint` (226) | VRCSceneDescriptor spawn points — **RecRoom → Create Spawn Points** menu already places them |
| `RigidbodyPickup` (625) | `VRC_Pickup` on the rigidbody object |
| `PhysicalButton`, `PhysicsButtonVisual` | uGUI Button / trigger + small Udon |
| `Killzone` | trigger collider + Udon (respawn/damage) |
| `PlayerFollowCameraTV`, `PlayerFollowCameraManager` | drop (client camera rigs) |

### Needs a Udon port (the bulk)

Per-sport managers and scoring (`*Manager`, `GameScoreboard*`), the tool
ecosystem (`Tool*`, drawing/whiteboard, cameras), weapons
(`GunRenderer/GunAudio`, `Pistol/Shotgun/Crossbow`, `MeleeWeapon*`), the
quest stack (`QuestManager/QuestDoor/QuestEncounter*`, `pb_*` geometry is
fine, loot/enemy spawns need Udon), and prop interactions (`Bucket`,
`LaundryBin`, `PlayingCard*`, `PokerChip`, `Radio`, `Dartboard`, …).
Full inventory with instance counts:

<details><summary><b>sports</b> — 32 scripts / 318 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `DiscGolfTee` | 68 | Disc Golf, Disc Golf 2 |
| `PaddleballPaddleCollider` | 42 | Paddleball |
| `DiscGolfDisc` | 38 | Disc Golf, Disc Golf 2, Dorm Room, Event Room, +1 |
| `Dart` | 20 | Dorm Room, Event Room, Locker Room |
| `DiscGolfGoal` | 17 | Disc Golf, Disc Golf 2 |
| `SoccerShield` | 16 | Shield Soccer |
| `Ball` | 12 | Dorm Room, Event Room, Locker Room |
| `SoloCup` | 11 | Dorm Room, Event Room, Locker Room |
| `Basketball` | 10 | Dorm Room, Event Room, Locker Room |
| `Dodgeball` | 9 | Dodgeball, Locker Room |
| `PingPongPaddle` | 8 | Dorm Room, Event Room, Locker Room |
| `CharadesPodium` | 8 | 3D Charades |
| `PaddleballPaddle` | 6 | Paddleball |
| `KartSteeringWheel` | 6 | Kart Racing |
| `Kart` | 6 | Kart Racing |
| `PaddleballBall` | 4 | Paddleball |
| `PaddleballBallSpawnPoint` | 4 | Paddleball |
| `PaddleballGoal` | 4 | Paddleball |
| `SoccerPowerup` | 4 | Shield Soccer |
| `BasketballRim` | 3 | Dorm Room, Locker Room |
| `PaintballManager` | 3 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `PaintballWindmillRotate` | 3 | Disc Golf 2, Paintball: Homestead |
| `DiscGolfPowerUp` | 3 | Disc Golf |
| `PaddleballManager` | 2 | Paddleball |
| `SoccerGoal` | 2 | Shield Soccer |
| `SoccerBall` | 2 | Shield Soccer |
| `DiscGolfManager` | 2 | Disc Golf, Disc Golf 2 |
| `DodgeballManager` | 1 | Dodgeball |
| `CharadesRoundTimer` | 1 | 3D Charades |
| `CharadesManager` | 1 | 3D Charades |
| `SoccerManager` | 1 | Shield Soccer |
| `SoccerGarageDoor` | 1 | Shield Soccer |

</details>

<details><summary><b>quest</b> — 9 scripts / 164 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `EnemySpawnPoint` | 99 | Epic Quest, Template Game |
| `QuestEncounterTrigger` | 18 | Epic Quest, Template Game |
| `QuestEncounterSpace` | 17 | Epic Quest, Template Game |
| `QuestRoom` | 8 | Epic Quest, Template Game |
| `QuestRoomDoorTrigger` | 7 | Epic Quest, Template Game |
| `QuestDoor` | 7 | Epic Quest, Template Game |
| `BreakableLootContainer` | 3 | Epic Quest |
| `LootDropper` | 3 | Epic Quest |
| `QuestManager` | 2 | Epic Quest, Template Game |

</details>

<details><summary><b>tools</b> — 26 scripts / 3782 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `ToolCollider` | 2394 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `ToolRenderer` | 348 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +10 |
| `ToolCleanup` | 315 | 3D Charades, Disc Golf, Dodgeball, Dorm Room, +10 |
| `ToolAudio` | 290 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +9 |
| `ToolPlayerAttractor` | 192 | 3D Charades, Disc Golf, Dorm Room, Epic Quest, +8 |
| `ToolTrail` | 58 | Dodgeball, Dorm Room, Event Room, Kart Racing, +5 |
| `HandheldCameraTool` | 30 | 3D Charades, Disc Golf, Dodgeball, Event Room, +6 |
| `HelpClipboard` | 20 | 3D Charades, Disc Golf, Dorm Room, Locker Room, +4 |
| `ToolCleanupManager` | 17 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +12 |
| `GifCapture` | 16 | 3D Charades, Disc Golf, Dodgeball, Event Room, +6 |
| `DrawingToolRigidbodyPickup` | 15 | Dorm Room, Event Room |
| `MP4Capture` | 14 | 3D Charades, Disc Golf, Dodgeball, Event Room, +6 |
| `WhiteboardPenDrawingTool` | 11 | Dorm Room, Event Room |
| `AdjustablePodiumTool` | 8 | 3D Charades |
| `AdjustablePodiumPickup` | 8 | 3D Charades |
| `PlayerSpawnToolPool` | 7 | 3D Charades, Paddleball, Paintball: Homestead, Paintball: Quarry, +2 |
| `FlagToolRenderer` | 6 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `FlagTool` | 6 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `FlagInteractionRestrictions` | 6 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `SniperScope` | 6 | Paintball: Quarry |
| `MeshExtruderTool` | 4 | 3D Charades, Dorm Room, Event Room |
| `EraserDrawingTool` | 4 | Dorm Room, Event Room |
| `DrawingSurface` | 4 | Dorm Room, Event Room |
| `BoxTool` | 1 | 3D Charades |
| `OutfitToolSpawner` | 1 | Dorm Room |
| `ToolPool` | 1 | Event Room |

</details>

<details><summary><b>weapons</b> — 14 scripts / 1854 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `CastCollisionRigidbody` | 656 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `TrackedVelocity` | 482 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `GunRenderer` | 202 | Epic Quest, Event Room, Kart Racing, Locker Room, +4 |
| `GunAudio` | 193 | Epic Quest, Event Room, Kart Racing, Locker Room, +3 |
| `Pistol` | 140 | Event Room, Locker Room, Paintball: Homestead, Paintball: Quarry, +1 |
| `MeleeWeaponCollider` | 99 | Epic Quest, Locker Room, Template Game |
| `PaintballGrenade` | 37 | Kart Racing, Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `Shotgun` | 12 | Kart Racing, Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `MeleeWeaponAudio` | 9 | Epic Quest, Template Game |
| `PaintballShield` | 7 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `MeleeWeaponV2` | 6 | Epic Quest, Template Game |
| `MeleeWeaponTrail` | 4 | Epic Quest, Locker Room |
| `MeleeWeapon` | 4 | Epic Quest, Locker Room |
| `Crossbow` | 3 | Epic Quest |

</details>

<details><summary><b>scoreboard</b> — 7 scripts / 101 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `GameScoreboardProjector` | 29 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +7 |
| `GameScoreboardTeamHeaderView` | 14 | 3D Charades, Dodgeball, Paintball: Homestead, Paintball: Quarry, +2 |
| `GameScoreboardFooterView` | 14 | 3D Charades, Dodgeball, Paintball: Homestead, Paintball: Quarry, +2 |
| `GameScoreboardBodyView` | 14 | 3D Charades, Dodgeball, Paintball: Homestead, Paintball: Quarry, +2 |
| `GameScoreboardHeaderView` | 14 | 3D Charades, Dodgeball, Paintball: Homestead, Paintball: Quarry, +2 |
| `GameScoreboardView` | 14 | 3D Charades, Dodgeball, Paintball: Homestead, Paintball: Quarry, +2 |
| `TimerText` | 2 | Shield Soccer |

</details>

<details><summary><b>world</b> — 16 scripts / 1566 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `PlayerInteractionRestriction` | 353 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `TreeLeafTrigger` | 307 | Disc Golf, Kart Racing, Locker Room, Paintball: Homestead, +2 |
| `TeleportationPortal` | 257 | 3D Charades, Dodgeball, Dorm Room, Epic Quest, +6 |
| `GameSpawnPoint` | 226 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +9 |
| `SceneSpawnPoint` | 123 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +12 |
| `GamePracticeObject` | 120 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +8 |
| `GameTeleportRestriction` | 42 | 3D Charades, Dodgeball, Paddleball, Shield Soccer |
| `Killzone` | 41 | Disc Golf, Disc Golf 2, Dodgeball, Epic Quest |
| `ActivityBounds` | 26 | Epic Quest, Locker Room, Paintball: Homestead, Paintball: Quarry, +1 |
| `OverlapVolume` | 26 | Epic Quest, Locker Room, Paintball: Homestead, Paintball: Quarry, +1 |
| `TeleportChargeVisual` | 23 | Paintball: Homestead, Paintball: Quarry, Paintball: River, Shield Soccer |
| `SinglePlayerInteractionRestriction` | 8 | 3D Charades |
| `GameInvisibleWall` | 6 | Dodgeball, Paddleball, Shield Soccer |
| `TriggerListener` | 4 | Dorm Room, Event Room |
| `PhysicalButton` | 2 | 3D Charades, Event Room |
| `PhysicsButtonVisual` | 2 | 3D Charades, Event Room |

</details>

<details><summary><b>managers</b> — 6 scripts / 21 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `RecRoomSceneManager` | 16 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `ProgressionManager` | 1 | level0 |
| `AudioManager` | 1 | level0 |
| `TestManager` | 1 | level0 |
| `PlayerFollowCameraManager` | 1 | Locker Room |
| `DormroomSceneManager` | 1 | Dorm Room |

</details>

<details><summary><b>props</b> — 37 scripts / 2583 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `RigidbodyPickup` | 625 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +11 |
| `AnimateInOut` | 566 | 3D Charades, Disc Golf, Disc Golf 2, Dodgeball, +12 |
| `CollisionAudio` | 446 | 3D Charades, Disc Golf, Dodgeball, Dorm Room, +10 |
| `GroupSearchBoxCollider` | 248 | Event Room |
| `PulsingBeam` | 199 | 3D Charades, Disc Golf, Dorm Room, Epic Quest, +8 |
| `OutlineRenderer` | 100 | Event Room |
| `PlayingCardVisual` | 52 | Event Room |
| `PlayingCard` | 52 | Event Room |
| `PokerChipVisual` | 48 | Event Room |
| `PokerChip` | 48 | Event Room |
| `Cutout` | 35 | 3D Charades, Disc Golf, Dodgeball, Kart Racing, +4 |
| `WaterBottle` | 35 | Disc Golf, Dorm Room, Event Room, Kart Racing, +5 |
| `MainTextureOverride` | 30 | 3D Charades, Disc Golf, Dorm Room, Locker Room, +4 |
| `CollisionForwarder` | 15 | Disc Golf, Dorm Room, Kart Racing, Locker Room |
| `StickyNote` | 11 | Dorm Room |
| `Cone` | 8 | Kart Racing, Locker Room |
| `WaterJug` | 7 | Kart Racing, Locker Room, Shield Soccer |
| `WheelConstraintRigidbodyPickup` | 6 | Kart Racing |
| `ConcaveCollider` | 5 | Kart Racing |
| `Bucket` | 4 | Dorm Room, Locker Room |
| `JointMaxStretch` | 4 | Locker Room |
| `CollisionVibration` | 4 | Locker Room |
| `Card` | 4 | 3D Charades, Event Room |
| `Die` | 4 | Event Room |
| `GoldenBucket` | 3 | Locker Room |
| `Radio` | 3 | Dorm Room, Event Room, Locker Room |
| `Mirror` | 3 | Dorm Room, Locker Room |
| `BobbingMotion` | 3 | Disc Golf |
| `PooledParticle` | 3 | Disc Golf |
| `LaundryBin` | 2 | Disc Golf, Locker Room |
| `LaundryBinPickup` | 2 | Disc Golf, Locker Room |
| `Dartboard` | 2 | Event Room, Locker Room |
| `CardBox` | 2 | 3D Charades, Event Room |
| `ReceptionBell` | 1 | Locker Room |
| `StickyNoteBoard` | 1 | Dorm Room |
| `FollowBall` | 1 | Shield Soccer |
| `PlayingCardDeck` | 1 | Event Room |

</details>

<details><summary><b>misc</b> — 10 scripts / 50 instances</summary>

| script | instances | scenes |
|---|---:|---|
| `AvatarColor` | 10 | Dorm Room |
| `OutfitDrawer` | 9 | Dorm Room |
| `PlayerFollowCameraTV` | 8 | Locker Room |
| `RegistrationKiosk` | 8 | Dorm Room, Event Room, Locker Room |
| `FlagGoal` | 6 | Paintball: Homestead, Paintball: Quarry, Paintball: River |
| `MonoBehaviour` | 4 | Dodgeball, Kart Racing, Shield Soccer |
| `ButtonCollider` | 2 | Dorm Room |
| `LockerroomOOBEFlow` | 1 | Locker Room |
| `ChangingRoomMenu` | 1 | Dorm Room |
| `DormroomOOBEFlow` | 1 | Dorm Room |

</details>

## Animation curves that target scripts

The face emotes (`Idle`, `Smile`, `Hit`, `Talking`, … —13 clips,24 curves)
animate two fields on **`PlayerFacialAnimator`**: `mouthSprite` and
`eyeSprite` (names recovered from IL2CPP `global-metadata.dat`; the
exporter records them as `attr_name` + `script_class` in the clip JSON).
The class doesn't exist in Unity, so the importer logs and skips each
curve. To keep faces alive in VRChat, port `PlayerFacialAnimator` to Udon
(swap sprite/texture on a renderer, or drive BlendShapes) and re-target the
same timing data — the keyframes are preserved in
`animations/clips/*.json`.

## What SceneBuilder does today

- Scene JSON keeps every script as a **class name** on the object (`scripts`
  array) — never instantiated, so imports stay SDK-clean.
- At import, script components are logged with the object path and skipped;
  type-114 *animation* curves additionally log their field + class
  (`mouthSprite (PlayerFacialAnimator)`) and point here.
- Everything data-driven (meshes, materials, lights, colliders, particles,
  animators, audio, terrain incl. grass, lighting settings) imports for real.

