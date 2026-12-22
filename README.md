# vrchat-rec-rooms

Recovering the rooms of an archived **Rec Room** (≈ spring 2017) Unity WebGL
build from this repository's split data files, and implementing them as
**VRChat worlds**.

```
bins/  ──rebuild──►  public.data.unityweb  ──extract──►  data.unity3d bundle
                                                              │
                     ┌─────────────────────────────────────────┤
                     ▼                                         ▼
              docs/RESEARCH.md                          tools/export_bundle.py
              (21 rooms, gameplay,                      scenes/*.json + OBJ/PNG/WAV
               networking, assets)                        + animation JSON (63 clips,
                                                           16 controllers)    │
                                                               ▼
                                        vrchat-world/ (UdonSharp gameplay +
                                        Unity SceneBuilder editor tooling)
                                        docs/PLAN.md (phased roadmap)
```

## Findings (short version)

The data reassembles byte-exactly (SHA-256 verified, `TOTAL = 263,601,861` in
the attached `split-data.js`) into a Unity 2017.4.40f1 IL2CPP WebGL build of
Rec Room with **21 scenes**:

| room | level | | room | level |
|---|---|---|---|---|
| Dodgeball | 4 | | Paintball: Quarry | 14 |
| Paddleball ×2 courts | 5, 6 | | Event Room | 15 |
| Locker Room (hub) | 7 | | Epic Quest | 16 |
| 3D Charades | 8 | | Disc Golf (9 holes) | 17 |
| Paintball: River | 9 | | Disc Golf 2 / "Mini" | 18 |
| Dorm Room | 10 | | templates | 19, 20 |
| Shield Soccer | 11 | | boot/splash/loading/empty | 0–3 |
| Paintball: Homestead | 12 | | ⚠ Kart Racing (prototype) | 13 |

Full details, per-room gameplay systems, era dating and cut content:
**[docs/RESEARCH.md](docs/RESEARCH.md)**.

## Repository layout

| path | what |
|---|---|
| `bins/` | split halves of `public.data.unityweb` + SHA-256 manifests (pre-existing) |
| `tools/` | reassembly instructions + `extract_unityweb.py` + `export_bundle.py` (tested; see `tools/README.md`) |
| `docs/RESEARCH.md` | what the build is, room-by-room |
| `docs/PLAN.md` | how those rooms become VRChat worlds (phases, mapping, budgets, legal track) |
| `docs/UDON_VS_MONO.md` | runtime ablation: Udon vs Mono vs IL2CPP (sources, feature matrices) |
| `docs/SCRIPT_ABLATION.md` | per-script verdicts for all 231 scene scripts: survives / SDK equivalent / Udon port / drop |
| `export-snapshot/` | full `tools/export_bundle.py` output as chunked `tar.xz` parts (survives workspace resets — unpack per its README) |
| `vrchat-world/` | UdonSharp gameplay scripts + Unity `SceneBuilder` editor tool + setup guide |

## Quick start

```sh
# 1. reassemble (see tools/README.md for checksums)
cat bins/ep1cv0.part00*.bin.txt > ep1cv0.bin
cat bins/op07q8.part00*.bin.txt > op07q8.bin
cat ep1cv0.bin op07q8.bin > public.data.unityweb

# 2. environment + extract
python3 -m venv .venv && .venv/bin/pip install -r tools/requirements.txt
.venv/bin/python tools/extract_unityweb.py public.data.unityweb work/extracted

# 3. export rooms/meshes/textures/lighting (~1 min, ~630 MB)
.venv/bin/python tools/export_bundle.py work/extracted/data.unity3d work/export \
    --meshes --textures --audio
```

Then follow **[vrchat-world/README.md](vrchat-world/README.md)** to import the
result into a VRChat SDK project and attach the gameplay scripts.

> ⚠ Rec Room's assets and branding belong to Against Gravity — see
> `docs/PLAN.md` §3 before uploading anything publicly.
