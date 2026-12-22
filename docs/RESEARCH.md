# Research — what's inside this build, room by room

This document answers three questions: **what is this**, **which rooms does it
contain**, and **how does each room play**. Everything below was extracted from
the repository's own data with `tools/` (reproducible), plus cited public
sources where noted.

---

## 1. Provenance chain

```
bins/ep1cv0.part001-006.bin.txt  ─┐  SHA-256 verified against
bins/op07q8.part001-006.bin.txt  ─┘  *_CHECKSUMS.txt (12/12 match)
        │  cat
        ▼
public.data.unityweb        263,601,861 bytes   ← exact match for TOTAL in the
        │  gzip                                  attached split-data.js
        ▼
UnityWebData1.0 container   311,679,929 bytes   ← parsed the same way Unity's
        │  tools/extract_unityweb.py             UnityLoader.js does (processDataJob)
        ▼
├─ data.unity3d             217,197,206 bytes   UnityFS asset bundle (all rooms)
├─ Il2CppData/Metadata/global-metadata.dat  5,619,544 bytes  IL2CPP class/string tables
├─ resources.resource, sharedassets*.resource  streamed asset data
└─ boot.config, methods_pointedto_by_uievents.xml, preserved_derived_types.xml, …
```

The two attached files corroborate this: `split-data.js` wraps
`UnityLoader.downloadJob` to fetch the two Catbox halves (`ep1cv0`, `op07q8`)
and join them into `public.data.unityweb`; `UnityLoader.js` is Unity's stock
WebGL loader, whose `processDataJob` confirms the container layout
(`UnityWebData1.0\0`, then per-file offset/length/path triples).

## 2. Identification: this is **Rec Room**

Decisive strings inside `global-metadata.dat` and the bundle:

* `Failed to upload Rec Room player avatar changes`, `RecRoom`, `Welcome to Rec Room!  Be excellent to each other!`
* Official API paths: `api/avatar/{0}`, `v2/gifts/create`, `v2/gifts/consume`
* Full activity roster: Dodgeball, Paddleball, Paintball, Shield Soccer,
  Disc Golf, 3D Charades, Quest, Dorm Room, Locker Room, Event Room
* Photon **PUN 2.5.4.7** multiplayer (`PhotonView`, `PunRPC`, room join/leave coroutines)
* Analytics: Amplitude + Google Analytics; `ProgressionManager`, `GiftManager`, `OutfitManager`

**Build profile**

| property | value |
|---|---|
| Unity editor | **2017.4.40f1** (bundle header) |
| Scripting | IL2CPP (global-metadata.dat present; the wasm/js half of the WebGL build is *not* in this repo, so the build is not runnable as-is) |
| Networking | Photon PUN 2.5.4.7 → must be re-implemented on VRChat Udon sync |
| VR backends | Oculus (`OVRPlayerController`), SteamVR, GVR Audio Spatializer; level2 shows *"Rec Room requires a VR headset and controllers."* |
| Content era | **≈ Rec Room spring 2017** (see §4) |

## 3. The room inventory (the deliverable list)

`data.unity3d` contains 21 scenes (`level0`–`level20`). Display names come from
each scene's own activity config MonoBehaviour; scene-manager markers are
literal GameObjects in the scene. (`manifest.json` from `tools/export_bundle.py`
carries the same table.)

| # | Room (display name) | Scene manager | Objects | What it is |
|---|---|---|---|---|
| 0 | *(Boot)* | — | 81 | Core systems: PUNNetworkManager, SessionManager, TutorialManager, Gift/Outfit/Progression managers, activity registry |
| 1 | *(Splash)* | — | 6 | Rec Room logo splash (`SplashScreenManager`) |
| 2 | *(Loading)* | — | 2 | "requires a VR headset and controllers" screen |
| 3 | *(Empty)* | — | 0 | placeholder (`EMPTY_SCENE_NAME`) |
| 4 | **Dodgeball** | `[Dodgeball_SceneManager]` | 538 | Gym court, teams, balls, bleachers, jumbotron |
| 5 | **Paddleball** | `[Paddleball_SceneManager]` | 485 | Standard court, two ball spawners, front/back goals |
| 6 | **Paddleball** (wide) | `[Paddleball_SceneManager]` | 571 | Wide-court variant (`[PaddleballCourt]_Wide`) |
| 7 | **Locker Room** | `[LockerRoom_SceneManager]` | 2 324 | The social hub: Reception, Lounge, Loft, Nook, lockers, ping-pong, basketball, darts, punching bag, boombox, TVs, activity posters, an **Under Construction** zone, OOBE spawns |
| 8 | **3D Charades** | `[Charades_SceneManager]` | 587 | Theater: stage, curtains, podiums, card deck, 3D-pen (MeshExtruderTool) |
| 9 | **Paintball: River** | `[Paintball_River_SceneManager]` | 6 286 | CTF map with river, bridge, ship doors, containers, fort |
| 10 | **Dorm Room** | `[DormRoom_SceneManager]` | 885 | Your room: bed, bulletin board, campus map, **avatar customization** (hair/skin/shirts/hats/accessories buttons), locker |
| 11 | **Shield Soccer** | `[Soccer_SceneManager]` | 905 | Cage field, blue/red teams, goals with housings, star powerup, bleachers |
| 12 | **Paintball: Homestead** | `[Paintball_Construction_SceneManager]` | 8 430 | Farm map: center house, silos, lake, water tower, construction props |
| 13 | **Kart Racing** | `[Kart_Racing_SceneManager]` | 2 204 | ⚠️ *Not a shipped Rec Room activity* — kart venue with karts, cones, backstops, lap scoreboard (see §7) |
| 14 | **Paintball: Quarry** | `[Paintball_Castle_SceneManager]` | 9 388 | Quarry walls, blue/red castle bases, crane, cliffs, sniper perch, grenade boxes |
| 15 | **Event Room** | `[Eventroom_SceneManager]` | 4 020 | Party space: poker table, bar, stage, theater arch, couches, playing cards, Picasso painting |
| 16 | **Epic Quest** | `[Quest_LockerRoom_SceneManager]` | 1 531 | Quest lobby ("Starting Room", "Hallway 1") + dungeon rooms: encounter spaces, enemy spawns, swords/bows/crossbows, quest doors |
| 17 | **Disc Golf** | `[DiscGolf_SceneManager]` | 3 143 | 9-hole course: cliffs, bridge, concession, practice discs, tees/baskets |
| 18 | **Disc Golf 2** *(registry: "Mini Disc Golf")* | `[DiscGolf_SceneManager]` | 522 | Compact windmill course (8 holes, team discs) |
| 19 | *(Template Activity)* | `[Template_SceneManager]` | 14 | blank scene template |
| 20 | *(Template Game)* | `[Template_SceneManager]` | 136 | quest-room template (doors, encounter, scoreboard) |

## 4. Era dating — why "spring 2017"

| evidence | implies |
|---|---|
| Hub is still the **Locker Room**, and contains an *Under Construction* zone | before the "Rec Center" rename/reveal (June 8, 2017) |
| Only **one quest** ("Epic Quest" = *Quest for the Golden Trophy*, goblin/knight/boss enemies, `Coach` strings) | after Feb 10, 2017; before *Rise of Jumbotron* (Apr 10, 2017) |
| Paintball maps = River / Homestead / Quarry, weapons = pistol, shotgun, shield, grenade, **scoped rifle** | rifle≈ burst-rifle era (Mar 2017+); no Jumbotron/Clearcut/Spillway naming |
| No Maker Pen, no Laser Tag, no Rec Royale, no Sandbox Machine strings | before Oct–Nov 2017 features |
| Discord-golf **powerups**, team/co-op play | May 2017 powerup update present |
| `20170118_EAButton` asset name | Early Access UI from Jan 2017 still in use |

The editor string says Unity **2017.4.40f1** (a late-2017-LTS patch released
well after that content), so the archive is best described as *a later rebuild
of the spring-2017 Rec Room project as a WebGL player*.

## 5. Gameplay systems per room (from IL2CPP class names)

Every activity follows the same skeleton, visible in `global-metadata.dat`:
`<Activity>Manager` + `<Activity>GameStates` state machine + `GameScoreboardView`
(its UI handlers are preserved verbatim in `methods_pointedto_by_uievents.xml`:
`OnJoinGameButtonPress`, `OnStartGameButtonPress`, `OnSwitchModeButtonPress`,
`OnSwitchTeamButtonPress`, `OnViewResultsButtonPress`) + per-player stats
(`…Games`, `…Wins`, `…Hits` for XP/progression).

* **Dodgeball** — `DodgeballManager`, `DodgeballCatch/CatchEvent`,
  `DodgeballHitPlayer`, `DodgeballOut/OutEvent`, `DodgeballSpawnPointTags`,
  `DodgeballTeleportRegionTags`; competitive & cooperative scoreboards; UI text
  *"Round Starting", "You're Out!", "Hit by", "Catch!"*.
* **Paddleball** — `PaddleballPaddle(+Collider)`, `PaddleballBall(+SpawnPoint)`,
  `PaddleballGoal`, `PaddleballScore/ScoreEvent`; two spawners (Team1/Team2),
  goals with fire-burst/landmine VFX; per the 2017 community docs: 1v1, first
  to 5.
* **Shield Soccer** — `SoccerBall`, `SoccerShield`, `SoccerGoal/GoalEvent`,
  `SoccerPowerup_Star`, `SoccerGarageDoor`, `SoccerManager`; teleport-run
  locomotion + shield to smack the ball (no kicking — VR feet aren't tracked).
* **Paintball** — `PaintballManager`, `PaintballMode` with **CTF** and **Team
  Battle** (`PaintballCTF{Games,Hits,Wins}`, `PaintballTeamBattle{…}`,
  `PaintballFlagCapture/Event`), `PaintballGrenade`, `PaintballShield`,
  `PaintballWindmillRotate`; guns: pistol, shotgun, scoped rifle
  (`PaintballRifleScoped`), grenade; 9:00 match timer (UI shows `8:50`).
* **Disc Golf** — `DiscGolfHole/Tee/Goal/Disc/PowerUp`, `DiscGolfCompletedHole(Event)`,
  `DiscGolfHolesUnderPar`; scoring vocabulary: *Hole in One, Albatross, Eagle,
  Birdie, Par, Bogey, Double/Triple Bogey*; modes: individual + team/co-op.
* **3D Charades** — `CharadesManager`, `CharadesPodium`, `CharadesRoundTimer`,
  `CharadesCardSet`, `MeshExtruderTool` (the 3D pen), `CharadesWinsGuesser/Performer`;
  modes: Teams / Together / Team Lightning (mode switcher on the scoreboard).
* **Epic Quest** — `QuestManager`, `QuestRoom/Door/Encounter/EncounterSpace`,
  `QuestEnemy` subtypes `QUEST_KNIGHT`, `QUEST_GROUND`, `QUEST_FLYING`,
  `QUEST_BOSS`, weapons `Sword_Medium`/`Bow`/`Crossbow`, `QuestPortalTarget`,
  `ScoreboardProjector`.
* **Locker Room (hub)** — `TeleportationPortal`, `GameSpawnPoint`,
  `ToolCollider/RigidbodyPickup/ToolRenderer` (the prop/pickup layer), activity
  posters → per-activity doors, OOBE spawn flow (`DormroomOOBEFlow`).
* **Dorm Room** — avatar editor buttons (`Button_Hair`, `Button_SkinColor`,
  `Button_Shirts`, `Button_Hats`, `Button_Accessory`, `Button_Randomize` …),
  `DormroomSceneManager`, OOBE.

## 6. Networking model (original → VRChat)

The original client is Photon PUN: `PhotonView` + `[PunRPC]` events
(`RpcOnFinishHole`, `RpcOnPlayerCatch`, `RpcMasterFinishHole`, …), room
properties for matchmaking (`CreateRoom`, `JoinRandomRoom`, `roomOptions`),
master-client authority (`RpcMaster…`), and `PUNNetworkTransform` for object
position. Voice chat is PUN Voice (`PUNVoice`, `VOIP_Master` volume prefs).

In VRChat none of that exists: the equivalent stack is **UdonSynced fields +
ownership transfer + `SendCustomNetworkEvent`**, with the instance master
playing the role of Photon's master client. `docs/PLAN.md` maps each pattern.

## 7. Notable oddities & cut content

1. **Kart Racing** (level13) — a complete venue (`[Kart_Racing_SceneManager]`,
   karts, `Kart_Racing_BackStop` ×38, construction cones, lap scoreboard) for an
   activity that never shipped under that name in 2017 (RC Cars arrived Nov
   2017). Looks like internal/prototype content.
2. **"Double-ball"** — the boot activity registry (level0) lists
   `doubleball → "Double-ball"` next to `paddleball → "Paddleball"`, suggesting
   an alternate paddleball variant/mode.
3. **Internal vs. player-facing map names diverge**: scene managers say
   `Paintball_Construction` / `Paintball_Castle`, while configs & map-select
   icons say *Paintball: Homestead* / *Paintball: Quarry* / *Paintball: River* —
   the internal names are leftovers from earlier iterations of those maps.
4. **Two disc golf courses**: registry calls level18 `Discgolf2 → "Mini Disc Golf"`
   (its config says "Disc Golf 2").
5. **Templates** (level19/20) still carry Locker Room presence strings — they
   were cloned from the hub scene.
6. The activity registry also maps grouping keys (`any_activity`,
   `any_paintball`, `any_paintball2_open`) used by the join system.

## 8. Asset inventory (measured)

| kind | count | notes |
|---|---|---|
| GameObjects (bundle-wide) | 47 112 | across 21 levels + shared assets |
| Meshes | 1 168 | incl. static-batched `Combined Mesh (root_ scene)_N` |
| Materials | 583 | lightmapped + LUT-based look (`*_LUT` color textures) |
| Textures | 441 | incl. `Lightmap-0..5_comp_light/_dir`, activity icons, posters |
| AudioClips | 280 | |
| Shaders / Animations / Particles | 133 / 63+ / 350 | post-effects from `UnityStandardAssets.CinematicEffects` |
| Lightmaps | 6 pairs (dir+light) | per-scene baked lighting |

`tools/export_bundle.py` turns this into 21 scene JSONs + 863 OBJs + 134 PNGs +
7 WAVs (~530 MB) for the VRChat rebuild.

## 9. What is *not* in the repo

No `index.html`, no `framework.js`/`wasm`/`.asm.*.unityweb` — i.e. the code
half of the WebGL build is absent, so the game cannot be launched from this
repository; only the asset/data half (everything above) survives. That is also
why gameplay logic is recovered from IL2CPP metadata rather than decompiled
source.

## 10. External sources

* Rec Room Wiki — [Timeline](https://rec-room.fandom.com/wiki/Timeline),
  [News Archive 2017](https://rec-room.fandom.com/wiki/News_Archive_2017)
  (activity/map release dates used for §4).
* VRPlayin, *[Rec Room – Multiplayer Content Series](https://blog.vrplayin.ca/rec-room-multiplayer-content-series)*
  (Dec 2017) — player-facing descriptions of Dodgeball/Soccer/Paddleball/Disc
  Golf/Charades/Quest rules used in §5.
* Unity 2017.4 manual — WebGL build contents & `UnityWebData` container.
