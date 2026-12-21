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

   Then copy `work/export/meshes/*.obj` → `Assets/ImportedMeshes/`,
   `work/export/textures/*.png` → `Assets/ImportedTextures/`,
   `work/export/audio/*` → `Assets/ImportedAudio/`. Let Unity import them.
4. **Build the room**: menu **RecRoom → Import Scene JSON…** → pick
   `work/export/scenes/level7.json` (the Locker Room hub) etc.
   The builder creates the full hierarchy, meshes, materials, colliders,
   lights, text and rigidbodies, and logs which gameplay scripts the original
   scene used (so you know where to attach the UdonSharp equivalents).
5. **Wire the VRChat side**:
   * **RecRoom → Add VRC Scene Descriptor**, assign the spawn points
     (**RecRoom → Create Spawn Points**), set locomotion to **Teleport**
     (matches Rec Room's original comfort mode).
   * Add one `ActivityScoreboard` per activity; set `modeNames`,
     `activityName`, and drag the game behaviour into `game`.
   * Add the game behaviour (e.g. `DodgeballGame`), fill `scoreboard`,
     spawns, balls (`ThrownBall` + Rigidbody + VRCObjectSync + trigger
     collider + `listener` = the game).
   * Wire world-space UI buttons to the scoreboard's
     `OnJoinGameButtonPress / OnStartGameButtonPress /
     OnSwitchTeamButtonPress / OnSwitchModeButtonPress` — same names as the
     original `GameScoreboardView` handlers.
6. **Build & Publish** from the SDK control panel.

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
