# Plan — implementing the Rec Room rooms in VRChat

Goal: rebuild the 21 scenes documented in `docs/RESEARCH.md` as VRChat worlds
with working multiplayer gameplay, using this repository's extraction pipeline
and the UdonSharp scripts in `vrchat-world/`.

---

## 1. Hard constraints (VRChat platform facts, current as of SDK 3.10.x)

| constraint | value | consequence for this project |
|---|---|---|
| Editor / SDK | Unity **2022.3.22f1**, Worlds SDK 3.10.x, UdonSharp bundled (`com.vrchat.worlds`) | the Unity 2017 project itself cannot be uploaded; geometry/data must be re-imported |
| Udon runtime | **`Awake` never runs**; no generics/LINQ/delegates; limited C# | all gameplay in simple UdonSharp behaviours, `Start()` + delayed events |
| Networking | only `UdonSynced` fields, ownership, `SendCustomNetworkEvent`; instance **master** = authority | replaces Photon PUN (RPCs → network events, room props → synced fields) |
| Scenes | one Unity scene per world — **no runtime scene loading** | rooms become separate world uploads (or zones inside one world) |
| Performance budget | ≈ **250 000 triangles** per world total, minimal materials, baked lighting, occlusion culling | raw Rec Room geometry (hundreds of thousands of tris) must be merged/decimated per room |
| Size | ≤ **100 MB** compressed for Android/Quest; PC has no hard limit but should stay small | textures downscaled; Quest variant optional and cut first |
| Component caps | 1024 active PhysBones/Contacts | decorative physics only where needed |
| Content policy | VRChat forbids infringing content; Rec Room assets © Against Gravity | see §3 |

### 1b. VRChat API research (fetched from creators.vrchat.com, Dec 2026)

**`VRC_SceneDescriptor`** (required on exactly one object; adding it via the SDK
Builder also spawns the `[VRCWorld]` object):

| field | notes for this project |
|---|---|
| `Spawns` (Transform[]) + `Spawn Radius` / `Spawn Order` / `Spawn Orientation` | SceneBuilder's *Create Spawn Points* menu builds the pads; Sequential/Random per room feel |
| `Reference Camera` | camera whose clipping/post-fx apply to players — our export keeps scene cameras disabled, add one dedicated |
| `Respawn Height -Y` (default −100) | set per room (e.g. −50 for gym courts) |
| `Object Behaviour At Respawn` | **Respawn** so `VRCObjectSync` balls/flags return to start |
| `Forbid Free Modification` / `Forbid User Portals` | enable for gameplay worlds |
| `Interact Passthrough` | layer mask for interactions (SDK 3.9+; Item layer) |
| capacity | `Maximum Capacity` (hard cap) + `Recommended Capacity` (public-list soft cap) — set to original player counts (6–8) |

**Lighting / culling** (VRChat worlds use the Built-in RP, Unity 2022.3.22f1):

* Baked lightmaps + light probes + reflection probes are the expected setup;
  Android guidance calls baked lighting *essential* (baked GI, extensive
  probes, low lightmap resolution).
* Occlusion culling is supported and recommended (`Window → Rendering →
  Occlusion Culling`, bake before upload; Far plane capped at 50 000). Clear
  the bake while editing static geometry, re-bake before upload.
* Skybox/ambient/fog live in the scene's RenderSettings + Lighting window —
  exactly what our export now transfers (`settings.render` / `settings.lightmap`).
* Static flags (Contribute GI / Batching / Occluder / Occludee / Reflection
  Probe Static) drive all of the above; they are editor-only data, so the
  SceneBuilder re-applies them heuristically from lightmap assignments.

**Pipeline capability this unlocks:** the export now carries baked lightmaps,
per-renderer lightmap index/offset, mesh UV1 sidecars, skybox material
(shader + floats + colors + textures), ambient SH probe, fog, GI config, light
bake modes, probe positions and occlusion-area volumes → a rebuilt room keeps
its original *look* with **one** Generate-Lighting pass (probes only), instead
of a full re-bake from scratch.

### 1c. Ecosystem tools researched

* **[CyanTrigger](https://github.com/CyanLaser/CyanTrigger)** — in-scene Udon
  compiler with an SDK2-Trigger-style interface; works with UdonGraph and
  UdonSharp, full access to the Udon API (variables, networking, custom
  actions; wiki covers Networking/Variables/Best-Practices). Useful for
  wiring quick scene logic (doors, buttons, portals) **without writing code**
  — e.g. per-room interaction polish where a full UdonSharp behaviour is
  overkill. ⚠ The project is **deprecated** (no new features; author points to
  official tools), so it still works today but shouldn't be a load-bearing
  dependency: core gameplay stays in the repo's UdonSharp scripts.
* **[UdonVR/Udon](https://github.com/UdonVR/Udon)** — community compilation of
  ready-made UdonSharp scripts/prefabs (Basics / Games / Toys) with a link-back
  request. Good reference implementations for common patterns (scoreboards,
  doors, pickups) and a source of vetted prefabs to compare our wiring against.
* Official docs: [Worlds components](https://creators.vrchat.com/worlds/components/),
  [VRC Scene Descriptor](https://creators.vrchat.com/worlds/components/vrc_scenedescriptor/),
  [UdonSharp](https://creators.vrchat.com/worlds/udon/udonsharp/) (Awake note),
  [first world](https://creators.vrchat.com/worlds/creating-your-first-world/).
* **Runtime ablation**: [`docs/UDON_VS_MONO.md`](UDON_VS_MONO.md) — Udon vs Mono
  broken down feature-by-feature from online sources: which runtime executes which
  file in this repo (23 gameplay scripts → Udon VM, SceneBuilder → Editor Mono,
  source game → IL2CPP), the full UdonSharp supported/unsupported table checked
  against SDK 3.10.x, audit results of our scripts against those limits, and
  version-pinned gotchas (enum comparisons, named args, no exceptions).

## 2. Target architecture

**Decision: hub world + one world per activity family** (VRChat cannot load
scenes at runtime, and one mega-world would blow the triangle/size budgets).

```
                    ┌──────────────────────────┐
                    │  WORLD 1: Locker Room    │  social hub + portals
                    │  (level7 blockout)       │  (VRCPortalMarker → worlds 2-7)
                    └──────────────────────────┘
        ┌──────────────┬──────────────┬───────────────┬──────────────┬─────────────┐
        ▼              ▼              ▼               ▼              ▼             ▼
 WORLD 2: Gym     WORLD 3: Paintball  WORLD 4:      WORLD 5:      WORLD 6:     WORLD 7:
 Dodgeball (4)    River(9)           Disc Golf      3D Charades   Epic Quest   Dorm Room
 Paddleball(5,6)  Homestead(12)      17 + Mini 18   (8) + Event   (16+20)      (10)
 Shield Soccer(11) Quarry(14)                        Room (15)
```

*Grouping rationale:* worlds 2/4/5/6/7 are small; Paintball gets its own world
per map *or* one world with a map-vote scoreboard (Phase-3 stretch: all three
maps as sub-zones, chosen pre-game — matches the original's map autocycle).
Kart Racing (13) is prototype content → backlog, optional.

**Per-room data flow** (already built):

```
bins/ → tools/extract_unityweb.py → data.unity3d
      → tools/export_bundle.py --meshes --textures --audio
      → export/scenes/*.json (+ settings block) + terrains/*.json
        + meshes/*.obj + meshes/*.uv1.json + textures/*.png
      → Unity: SceneBuilder menu rebuilds hierarchy, components AND lighting
               (RenderSettings, lightmaps, probes, static flags, occlusion areas)
      → merge meshes, Generate Lighting (probes only), add VRC_SceneDescriptor + spawns
      → attach UdonSharp gameplay scripts (vrchat-world/Assets/.../Scripts)
        (optional: CyanTrigger for quick in-scene wiring; UdonVR/Udon as prefab reference)
```

## 3. Legal / content-policy track (decide before uploading)

Rec Room's names, art, and layout are © Against Gravity. Three viable tracks:

1. **Personal/educational** — run the pipeline locally, never upload. Zero risk.
2. **Transformative rebuild** (recommended if publishing): keep the *layouts and
   gameplay* (room dimensions, game rules — not copyrightable facts/ideas),
   replace all extracted meshes/textures/audio with original or licensed assets
   (blockout from the JSON, then re-art). Credit the inspiration.
3. **Ask permission** — contact Against Gravity for a fan-content license.

This plan proceeds on track 2: the JSON gives structure; the OBJ/PNG exports
serve as *reference*, and the shipped world uses original art.

## 4. Gameplay mapping (original → VRChat/Udon)

| Rec Room mechanism | VRChat implementation | in-repo script |
|---|---|---|
| Photon RPC (`RpcMasterFinishHole`, …) | instance master runs logic; `SendCustomNetworkEvent` for remote VFX/sfx; `[UdonSynced]` state for scores/phase | `ActivityScoreboard` (synced hub) |
| Photon `PUNNetworkTransform` | `VRCObjectSync` on moving props, ownership on grab | `ThrownBall`, `PaintballGun` |
| Master-client checks (`RpcMaster…`) | `Networking.IsOwner(gameObject)` + `Networking.SetOwner(LocalPlayer, …)` before writes | all games |
| Teleport locomotion (original) | world descriptor locomotion = **Teleport** (matches Rec Room feel) | `RoomTeleporter` |
| Player hit/out (distance + triggers) | trigger colliders + `Networking.GetOwner(collider.gameObject)` to identify players | `ThrownBall`, `PaintballGun` |
| Scoreboard UI (Join/Start/Switch Team/Mode buttons) | world-space Canvas + TMP buttons calling the same-named public methods | `ActivityScoreboard` |
| Activity doors / portals | in-world zones: `RoomTeleporter`; cross-world: `VRCPortalMarker` (SDK component, no code) | `ActivityPortal`, `RoomTeleporter` |
| Respawn regions / spectator bleachers | `VRC_SceneDescriptor` respawn + explicit `player.TeleportTo` | `RoomTeleporter`, games |
| Voice (PUN Voice) | built-in VRChat voice (nothing to do) | — |

**Authority model:** each activity has exactly one synced
`ActivityScoreboard` object (scores/phase/mode/teams). Whoever presses *Start*
becomes owner of the scoreboard and the master game loop for that match;
possession-based objects (balls, flags, guns) transfer ownership on grab.

## 5. Phases

| phase | deliverable | repo assets used |
|---|---|---|
| **0 — pipeline** ✅ | reassembly + extraction + export tools, research doc | `tools/`, `docs/RESEARCH.md` |
| **1 — Hub** | Locker Room (7) blockout via SceneBuilder, spawn points, portals to other worlds, TMP scoreboard shell | `export/scenes/level7.json`, `ActivityScoreboard`, `ActivityPortal` |
| **2 — Gym sports** | Dodgeball (4), Paddleball (5/6), Shield Soccer (11) fully playable: rounds, catches, goals, star powerup | `DodgeballGame`, `PaddleballGame`, `ShieldSoccerGame`, `ThrownBall`, `GoalZone` |
| **3 — Paintball** | one map first (River), CTF flags + grenades + shields + guns, 9:00 timer, Team Battle mode; then Homestead & Quarry | `PaintballCTF`, `PaintballFlag`, `PaintballGun` |
| **4 — leisure** | Disc Golf (17/18): holes, par scoring, powerups; 3D Charades (8): cards, timer, 3D-pen stand-in; Event Room (15) social | `DiscGolfCourse`, `DiscGolfBasket`, `CharadesGame` |
| **5 — Quest** | Epic Quest (16): rooms, doors, encounters, knight/ground/flying enemies, swords/bow, checkpoint respawn | `QuestDungeon`, `QuestEnemy` |
| **6 — polish & ship** | Dorm Room (10) avatar-mirror area, light-probe bake (lightmaps transfer as-is), mesh merge, occlusion re-bake (exported areas), perf pass (≤250k tris), SDK validate, Android cut, upload | SceneBuilder + manual |

Each phase ends with: SDK **Build & Validate** clean, ClientSim playtest of the
game loop, triangle/material count logged, and (for Android) size < 100 MB.

## 6. Room-by-room technical notes

* **Dodgeball (4)** — balls are `VRC_Pickup` + rigidbody + trigger;
  catch = pressing grab while ball is slow nearby (simplified); out = teleport
  to sideline (`DodgeballTeleportRegionTags` in original); rounds reset spawns.
* **Paddleball (5/6)** — keep the original's tube-court feel: two spawners,
  `GoalZone` triggers with fire VFX, first-to-5 via scoreboard mode field.
  Import both court variants as *one* scene each (they are separate worlds only
  if triangle budget demands; otherwise wide court = variant toggle object).
* **Shield Soccer (11)** — ball `Rigidbody` + `VRCObjectSync`; shield is a
  pickup whose collider impulse pushes the ball; star powerup = respawn timer +
  speed boost region; goals are `GoalZone`s with teleport regions behind them
  (as in the original `Team1GoalTeleportRegion`).
* **Paintball (9/12/14)** — hitscan guns (raycast on trigger, master validates),
  paintball splat decal = simple quad; grenade = synced rigidbody with
  `SendCustomNetworkEvent` explosion; flag = `PaintballFlag` pickup that
  follows owner and is capturable in own-base trigger. Map select via scoreboard
  `modeIndex` before Start (mirrors original map autocycle).
* **Disc Golf (17/18)** — holes = tee + basket triggers; strokes counted per
  player on master; results text uses the original vocabulary (Birdie/Par/…).
  Keep teleport-to-tee to stay inside VRChat locomotion rules.
* **3D Charades (8)** — the 3D pen becomes a Maker-Pen-style stand-in: card
  text shown to performer only (local UI), timer on scoreboard, guess scoring
  on word-submit buttons. (True extrusion needs a mesh tool — Phase 4 stretch.)
* **Epic Quest (16)** — linear room graph from `QuestRoom`/`QuestDoor`
  references in the JSON; enemies are animated meshes with proximity damage
  (master-driven); `ScoreboardProjector` → world-space TMP.
* **Hub (7)** — OOBE spawn → dorm; posters/doors = `ActivityPortal` (zone
  teleport now, `VRCPortalMarker` once the other worlds are uploaded).

## 7. Testing checklist

- [ ] UdonSharp compiles with no errors; no `Awake` usage; no unsupported C#.
- [ ] SDK Build & Validate: no missing descriptors, spawn count/radius set,
      world ≤250k tris (log the number), material count sane.
- [ ] ClientSim: start → play → results loop for each game with 2+ clients.
- [ ] Two-client sync test (editor + VR or ClientSim): scores/phase/ownership
      converge; no ownership deadlock on pickups.
- [ ] Real-headset pass: teleport locomotion comfort, pickup reach, UI laser.
- [ ] Android build: size, lightmap compression, shader check (`Mobile/VRChat/Lit`).

## 8. Risks / open questions

1. **Copyright** (§3) — the only blocker to *publishing*; everything else is engineering.
2. **Triangle budget** — original meshes are far over budget; expect aggressive
   merging + decimation, or ship blockout-quality rooms first (Phase 1-2 style).
3. **Locomotion mismatch** — original is teleport-only with snap turns; VRChat
   players may enable other locomotion in their settings; design arenas so
   smooth locomotion can't leave bounds (add wall colliders).
4. **Player identification** — relying on `Networking.GetOwner(collider)`
   assumes default avatar colliders; document as a known dependency.
5. **Kart Racing (13)** — no public spec exists; only rebuild if desired.
