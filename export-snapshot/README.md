# export-snapshot — full scene export, tracked in git

The complete output of `tools/export_bundle.py` (scenes, terrains incl. grass,
animations, meshes, textures, audio, manifest) packed as a chunked `tar.xz`.
It exists because **workspace resets wipe everything gitignored** (`work/`,
`.venv/`) — this snapshot keeps the ~550 MB export on GitHub so nothing has to
be re-extracted or re-exported after a reset.

| file | size |
|---|---:|
| `export.tar.xz.00` + `export.tar.xz.01` | 62,914,560 + 53,333,000 = **116,247,560 B** |
| reassembled SHA-256 | `ee551e33a11a12ea1af569510668b1c79a53bf8f485a6b080a8c7da78d8d6524` (see `SHA256SUMS`) |
| contents | 865 OBJ meshes (+556 UV1 sidecars), 186 PNG textures, 3 fonts (`.ttf`/`.otf`), 7 WAV, 21 scenes (**incl. per-object uGUI `ui` arrays — 2,082 components**), 5 terrains (grass included), 63 clips + 16 controllers, `manifest.json` |

## Unpack

```sh
cat export-snapshot/export.tar.xz.0* > /tmp/export.tar.xz
sha256sum /tmp/export.tar.xz   # must equal the value in SHA256SUMS
xz -d /tmp/export.tar.xz && tar -xf /tmp/export.tar -C work/
# → work/export/  (then follow vrchat-world/README.md steps 3–4)
```

## Regenerate

```sh
# after reassembling/extracting the bundle (tools/README.md §1–2):
.venv/bin/pip install -r tools/requirements.txt
.venv/bin/python tools/export_bundle.py work/extracted/data.unity3d work/export \
    --meshes --textures --audio
tar -c -C work export | xz -6 > work/export.tar.xz
rm -f export-snapshot/export.tar.xz.0*
split -b 60m -d work/export.tar.xz export-snapshot/export.tar.xz.
sha256sum work/export.tar.xz | sed 's#work/##' > export-snapshot/SHA256SUMS
```

Refresh this README's date/size/SHA lines whenever the snapshot is rebuilt.
Snapshot date: **2026-12-22** (export includes terrain grass, `_TintColor`
channel curves, named face-script curves, `Font Texture` placeholder, **uGUI
component fields as per-object `ui` arrays** — 2,082 components parsed from
source-derived layouts — plus `fonts/*.ttf|otf` and the UI sprite textures).
