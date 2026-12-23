# Udon vs Mono — runtime ablation (online research)

**Why this exists.** Three different code runtimes are in play for this project, and it is easy to
conflate them. This document ablates (breaks down feature-by-feature) **Udon** against **Mono**,
records where each one actually executes in this repo, and captures the online sources behind it.
Verified against the current VRChat Worlds SDK generation (3.10.x / 3.11.0-beta) on 2026-12-21.

**Companion document:** [`SCRIPT_ABLATION.md`](SCRIPT_ABLATION.md) applies this
Mono-vs-Udon framing to the *actual* inventory of the archived build — all 231
scripts / 15,808 component instances across the 21 exported scenes, with a
verdict per group (survives as Unity data / VRChat SDK equivalent / Udon port /
drop).

---

## 1. The three runtimes

| Runtime | What it is | Where it runs in this project |
|---|---|---|
| **Udon** (Udon VM + UdonSharp front-end) | A register-based virtual machine that executes *Udon Assembly* bytecode **in-client**, inside a sandboxed .NET environment with an **allowlist** of callable APIs. UdonSharp is the Roslyn-based C#-subset → Udon Assembly compiler bundled with the SDK. | All **23 gameplay scripts** under `vrchat-world/Assets/RecRoomRecreation/Scripts/` — once the UdonSharp compiler has run, a *hidden* backing `UdonBehaviour` executes them in the published world. |
| **Mono** | Unity's fork of the open-source Mono project: a **JIT** .NET runtime. Ships inside the Unity Editor (and on platforms where Unity defaults to it). Full C# language surface, full .NET class library, AppDomain reloads on script change. | **Editor-only tooling**: `vrchat-world/Assets/RecRoomRecreation/Editor/SceneBuilder.cs` (menu items, `System.IO`, `JsonUtility`, `AssetDatabase` — none of which exist inside Udon). Never executes in VRChat. |
| **IL2CPP** (contrast case) | Unity's AOT backend: C# → .NET DLLs → managed stripping → C++ → native code. Required on iOS/consoles; best runtime performance; no dynamic codegen. | The **original Rec Room build** we extract from shipped IL2CPP — that is why `Il2CppData/Metadata/global-metadata.dat` exists in `public.data.unityweb`. Its Photon PUN gameplay ran as compiled C#; in our recreation the same logic runs on the Udon VM instead. |

**Pipeline contrast**

```
UdonSharp:   C# (subset) ──Roslyn──► Udon Program Asset ──► Udon Assembly ──► Udon VM (interpreter, in-client)
Mono:        C# ──Roslyn──► IL ──Mono JIT──► native (at runtime; Editor play mode uses this)
IL2CPP:      C# ──Roslyn──► IL ──stripping──► C++ ──native compiler──► native (AOT, at build time)
```

Key Udon runtime facts (from [udon-reference](https://github.com/thevoidwolf/udon-reference),
[DeepWiki: Udon Scripting](https://deepwiki.com/vrchat-community/creator-docs/11-udon-scripting),
[uhiyama-lab UdonSharp notes](https://uhiyama-lab.com/en/notes/vrchat/udonsharp-csharp-features/)):

- The VM has **no local variables** — all state lives as fields on the object (the "Udon Heap");
  method calls share stack variables. Instructions are integer opcodes (JUMP/JUMP_INDIRECT/…)
  over an integer operand stack, with calls into C# **externs**.
- UdonSharp scripts **derive from `UdonSharpBehaviour`** (not `MonoBehaviour`); the C# class is an
  *editor-only proxy* — a hidden `UdonBehaviour` runs the compiled program at runtime
  (proxy ↔ backing duality). **`Awake` never runs**; use `_start`, `_onEnable`, or field
  initializers (compile-time) for init.
- Networking model: `[UdonSynced]` fields + manual `RequestSerialization()`;
  `SendCustomNetworkEvent` fan-out **takes no arguments** (use scratch fields + owner guards —
  exactly the GoalReport pattern used in this repo).
- API availability is an **allowlist** — inspect it in-editor via
  **VRChat SDK → Utilities → Class Exposure Tree**.
- Security/VM blocks fall into three buckets: *security* (I/O, threads, reflection, native),
  *VM limits* (generics, lambdas, async, exceptions), and *VRChat safety*
  (`AddComponent`, `Resources.Load`, `SceneManager` — worlds are fixed at publish).

---

## 2. Feature ablation: UdonSharp vs Mono C#

Legend: ✅ supported · ❌ not supported · ⚠️ conditional. "UdonSharp" column checked against
[supported-features.md](https://github.com/thevoidwolf/udon-reference/blob/main/docs/compiler/supported-features.md)
and
[unsupported-features.md](https://github.com/thevoidwolf/udon-reference/blob/main/docs/compiler/unsupported-features.md)
(source-checked against the compiler bundled in SDK 3.10.3–3.11.0-beta), cross-checked with the
official docs ([udonsharp.docs.vrchat.com](https://udonsharp.docs.vrchat.com/),
[creators.vrchat.com UdonSharp](https://creators.vrchat.com/worlds/udon/udonsharp/)). "Mono" =
standard C# / .NET as Unity's Editor runtime provides it.

| Capability | UdonSharp (in-world) | Mono (Editor tooling) | Notes / workaround |
|---|---|---|---|
| Collections | ✅ arrays only (`T[]`, jagged arrays) | ✅ full | `List<T>`/`Dictionary<…>`/`HashSet<…>` are blocked → `DataList`/`DataDictionary`+`DataToken` or arrays |
| Method overloads | ⚠️ claimed supported by community reference; official docs still list it as unsupported | ✅ | **We renamed `GetTeamOf(int)` → `GetTeamOfId(int)` to be safe on every SDK** |
| `out`/`ref` params | ✅ (incl. `Physics.Raycast(..., out hit, …)`) | ✅ | confirmed in official feature list |
| Generics (methods/classes) | ❌ on behaviours; ✅ generic *static* helpers in a separate static class; `GetComponent<T>()` OK | ✅ | |
| LINQ | ❌ | ✅ | write `for` loops |
| `try`/`catch`/`finally`/`throw` | ❌ — *no exception handling at all* | ✅ | pre-check null/ranges yourself |
| `async`/`await`, threads, `lock`, coroutines (`StartCoroutine`) | ❌ | ✅ | use `SendCustomEventDelayedFrames/Seconds` |
| Reflection | ❌ | ✅ | `typeof()` only on extern types, compile-time |
| `System.IO`, sockets, `UnityWebRequest`, `WWW`, `PlayerPrefs` | ❌ | ✅ | `VRCStringDownloader`/`VRCImageDownloader`/`PlayerData` instead |
| `AddComponent<T>()`, `new GameObject(...)` | ❌ | ✅ | worlds can't grow at runtime; use `VRCObjectPool`/`Instantiate` of prefab references |
| `Resources.Load`, `SceneManager` | ❌ | ✅ | reference assets directly; VRChat owns scene boundaries |
| Static **fields** (even `static readonly`) | ❌ | ✅ | `const` OK; static **methods** OK |
| Lambdas / delegates / `event` | ❌ | ✅ | `SendCustomEvent` or direct calls |
| Properties (incl. auto-properties) | ✅ | ✅ | |
| `out`/`ref` on user methods, `params`, default args, named args | ✅ (named args skipping a default need **SDK 3.10.6+**) | ✅ | |
| String interpolation `$"…"`, `string.Format` | ✅ | ✅ | but per-frame concatenation is expensive — cache and set text on change only |
| Object initializers `new Foo { X = 1 }` | ❌ | ✅ | array initializers `int[] a = {1,2}` are fine |
| Local functions, nested types, partial methods, records, tuples | ❌ | ✅ | **found & fixed: `Hole` was nested inside `DiscGolfCourse` → moved to namespace scope** |
| Constructors on behaviours | ❌ | ✅ | use field initializers / `_start` |
| `is`/`as`, `?.`, pattern matching, `switch` expressions | ❌ | ✅ | `!= null` / `Utilities.IsValid` |
| Recursion | ⚠️ needs `[RecursiveMethod]` | ✅ | |
| Numeric casts | ✅ but **always overflow-checked** (VM limitation) | ✅ (unchecked by default) | `unchecked((int))` used in SceneBuilder is fine — that script is Mono |
| Enum relational ops (`<`,`>=`…) | ⚠️ own enums **SDK 3.10.6+**; Unity/VRC enums **3.11+** (else cast to `int`) | ✅ | |
| Struct mutation (`v.Normalize()` in place) | ❌ — mutating struct methods don't modify the receiver | ✅ | assign the returned value (`v = v.normalized`) |
| Inheritance | ✅ only through `UdonSharpBehaviour` subclasses; virtual/override OK; class name = file name | ✅ | |
| Full .NET + `UnityEditor.*` | ❌ (stripped; editor-only code needs `#if !COMPILER_UDONSHARP` / `#if UNITY_EDITOR`) | ✅ | |
| Execution model | Interpreted VM — ~10–100× slower per op than native; state on heap; garbage from struct copies | JIT-compiled, AppDomain reload on edit (fast iteration), Boehm GC | IL2CPP sits beyond Mono: AOT, faster runtime, slower builds |

---

## 3. How this repo maps onto the ablation

| Layer | File(s) | Runtime | Why it can't be the other one |
|---|---|---|---|
| Scene reconstruction (menu-driven, reads `work/export/*.json`, writes prefabs/lighting) | `Editor/SceneBuilder.cs` | **Mono** (Editor) | Needs `System.IO`, `JsonUtility`, `AssetDatabase`, menu items — all unavailable to Udon |
| Asset pipeline (extract → OBJ/PNG/WAV/JSON) | `tools/export_bundle.py`, `tools/extract_unityweb.py` | **Python, outside Unity entirely** | Reads raw UnityWeb/IL2CPP bytes — no runtime involved |
| Gameplay (11 activities, scoreboard, pickups, physics, UI) | `Scripts/**` (23 files) | **Udon** (UdonSharp-compiled) | Must run in-client, networked, sandboxed — the only option VRChat worlds have |
| Original Rec Room code | inside `public.data.unityweb` | **IL2CPP + Photon PUN** | The archive we decompile; replaced wholesale by the Udon layer above |

**Audit of the 23 Udon scripts against the limits above** (run 2026-12-21, all clean after fixes):

- ❌→✅ fixed: nested class `Hole` (U# rejects nested type declarations) → moved to namespace scope.
- ❌→✅ fixed: `GetTeamOf` overload pair → `GetTeamOf(VRCPlayerApi)` / `GetTeamOfId(int)`.
- Verified absent: `List<>`/`Dictionary<>`, LINQ, `try`/`throw`, lambdas, `?.`, `is`/`as`,
  object initializers, static fields, local functions, constructors, `async`, `typeof`,
  `AddComponent`/`new GameObject`/`SceneManager`/`Resources.Load`/`WWW`/`PlayerPrefs`,
  `MonoBehaviour` inheritance, per-file method overloads.
- Deliberately used (all ✅): `out` raycasts, `nameof`, `[UdonSynced]`, delayed events,
  `SendCustomNetworkEvent` fan-out via scratch fields, arrays + packed strings for sync
  (avoids `DataList` entirely), field initializers for constants.

---

## 4. Runtime gotchas worth remembering (all sourced online)

1. **`Awake`/`OnEnable` C# conventions don't apply** — U# event entry points are `_start`,
   `_onEnable`, …; `Awake` never runs ([wiki.vrchat.com](https://wiki.vrchat.com/wiki/Guides:Intro_to_Programming)).
2. **Heap init timing** — freshly instantiated/disabled `UdonBehaviour`s return `null` for field
   reads until the next frame (bdunderscore/UdonSharp notes).
3. **No exceptions** means every index/`GetComponent` result must be pre-checked — our
   `holes != null && i < holes.Length` style is mandatory, not defensive style.
4. **Manual sync** needs explicit `RequestSerialization()`; reducing synced-field count is the
   documented fix for silent sync failures (VRChat Canny Udon bug tracker).
5. **Check the allowlist before assuming an API exists** — SDK 3.10.2, e.g., only then added
   `Behaviour.enabled` access; community advice often lags release notes.
6. **Compiler version matters**: enum relational comparisons and named-argument fixes landed in
   SDK 3.10.6 / 3.11 — pin the SDK version when the world is built.

---

## 5. Sources

| Source | Takeaway used here |
|---|---|
| [thevoidwolf/udon-reference](https://github.com/thevoidwolf/udon-reference) (`docs/compiler/*`) | Source-checked supported/unsupported feature lists vs SDK 3.10.3–3.11.0-beta; workarounds |
| [udonsharp.docs.vrchat.com](https://udonsharp.docs.vrchat.com/) | Official U# feature list (out/ref, interpolation, recursion, field initializers) |
| [creators.vrchat.com — UdonSharp](https://creators.vrchat.com/worlds/udon/udonsharp/) | Official "doesn't work yet" list (overloads, properties, generics); updated Oct 2026 |
| [DeepWiki — Udon Scripting](https://deepwiki.com/vrchat-community/creator-docs/11-udon-scripting) | VM = register machine, no locals, Udon Heap, extern allowlist |
| [bdunderscore/UdonSharp](https://github.com/bdunderscore/UdonSharp) | Original compiler scope; struct-copy garbage; shared stack variables |
| [uhiyama-lab — UdonSharp C# features](https://uhiyama-lab.com/en/notes/vrchat/udonsharp-csharp-features/) | DataList/DataDictionary instead of generics; UdonSharp bundled with SDK ≥3.4.0 |
| [wiki.vrchat.com — Intro to Programming](https://wiki.vrchat.com/wiki/Guides:Intro_to_Programming) | `_start` event names, field-based state |
| [Unity — Scripting backends](https://docs.unity3d.com/Manual/scripting-backends.html) | Mono = JIT, default where available, Editor runtime; IL2CPP = AOT, all platforms, stripping |
| [Unity — IL2CPP overview](https://docs.unity3d.com/Manual/IL2CPPOverview.html) | C++→native pipeline, managed stripping, no dynamic codegen |
| [CyanTrigger wiki](https://github.com/Encephalon-Studios/CyanTrigger/wiki) | Deprecated in-scene Udon compiler — glue only |
| [UdonVR/Udon](https://github.com/UdonVR/Udon) | Community UdonSharp script/prefab library |
