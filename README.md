# 🎤 SoulJem Pro v5.6 — Karaoke, MIDI & Piano Bar Workstation

Console di regia professionale in **C# (.NET 8) e Avalonia UI** ottimizzata per doppio monitor (Regia + TV Sala).

## ⬇️ Download

* 🐧 **[Scarica SoulJem Pro v5.6.1 Linux (.deb)](https://github.com/camperlingo/SoulJemPro/releases/download/v5.6.1/souljem-pro_5.6.1_amd64.deb)** — ([Note Release v5.6.1](https://github.com/camperlingo/SoulJemPro/releases/tag/v5.6.1))
* 🧩 **[Scarica Plugin YouTube Hot-Swap (SoulJem.YtdlpPlugin.dll v5.6.1)](https://github.com/camperlingo/SoulJemPro/releases/download/ytdlp-plugin-v5.6.1/SoulJem.YtdlpPlugin.dll)** — ([Release Plugin + Sorgenti](https://github.com/camperlingo/SoulJemPro/releases/tag/ytdlp-plugin-v5.6.1))
* 🪟 **[Download versione Windows](https://github.com/camperlingo/SoulJemPro/releases/download/v5.1/SoulJem_Pro_v5.1_Setup.exe)** *(v5.6 Windows in arrivo)*

> **Aggiornamento rapido del solo plugin:** menu **PLUGIN → 🧩 UpGrade Plugin yt-dlp** → seleziona `SoulJem.YtdlpPlugin.dll` (ricarica a caldo senza riavvio).

## ✨ Novità v5.6
* **YouTube Self-Healing:** gestione automatica `yt-dlp` + **Deno/Node** con SHA-256, boot offline-safe e rollback.
* **Plugin Micro-DLL Hot-Swappable:** contratto `SoulJem.Ytdlp.Contracts` API v1 (`AssemblyLoadContext` collectible).
* **FFmpeg 6.1.2 Portabile Cross-Distro:** `RUNPATH=$ORIGIN` con solo 10 dipendenze universali (.deb da 54 MB).
* **MPVLite Nativo, SYLT HD, Sblocco M-Live, Pitch Live, Studio Downloader HQ** (`MP3/M4A/FLAC/WAV`).

## 📦 Installazione Linux
```bash
sudo apt update && sudo apt install ./souljem-pro_5.6_amd64.deb
```
