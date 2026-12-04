<p align="center">
  <img src="docs/assets/banner.png" alt="Lumi — your music, lit up" width="100%">
</p>

<h1 align="center">Lumi</h1>

<p align="center">
  <b>A glassy, aurora-lit music player for Windows that learns what you love — and never stops the music.</b><br>
  <sub>Independent, unofficial project · not affiliated with YouTube or Google</sub>
</p>

<p align="center">
  <a href="https://github.com/mcernu/lumi/releases/latest"><b>⬇ Download Lumi for Windows</b></a>
  &nbsp;·&nbsp;
  <a href="https://ko-fi.com/s/04673c20e6"><b>✨ Lumi Supporter — 4 € lifetime</b></a>
</p>

---

## Features

- 🔎 **Instant search** — type and see songs with cover previews as you go.
- 🏠 **"Per te" home** — fresh carousels built from what *you* listen to, not from an algorithm that sells you things.
- 🪄 **Magic wand** — one click finds songs similar to the one you love.
- ♾️ **Endless radio** — start one song and Lumi keeps going with related tracks, forever.
- 📋 **Playlist import** — paste a public or unlisted YouTube playlist link and Lumi recreates it in your library.
- 🔊 **Volume boost** — extra headroom with a built-in limiter, so loud stays clean.
- 💎 **Glass & aurora UI** — violet → pink → orange light, springy animations, smooth scrolling.
- 📚 **Your library** — songs, albums, artists, playlists and favourites, plus your local music files.
- 🪶 **Light by design** — single `.exe`, fast start, the player only loads when you press play.

## Screenshots

| Home "Per te" | Search |
|---|---|
| ![Home](docs/screenshots/home.png) | ![Search](docs/screenshots/search.png) |

| Now playing | Similar songs |
|---|---|
| ![Now playing](docs/screenshots/nowplaying.png) | ![Similar](docs/screenshots/similar.png) |

## Download

Grab **`Lumi.exe`** from the [latest release](https://github.com/mcernu/lumi/releases/latest) and run it. No installer, no account.
Each release includes a `Lumi.exe.sha256` file so you can verify the download:

```powershell
Get-FileHash .\Lumi.exe -Algorithm SHA256
```

## Free vs ✨ Supporter

**Lumi Free is complete, forever.** Supporter is for people who want their music to *flow* — and want to keep Lumi growing.

| | **Lumi Free** | **✨ Lumi Supporter** |
|---|:---:|:---:|
| Instant search with cover previews | ✅ | ✅ |
| "Per te" home that learns your taste | ✅ | ✅ |
| 🪄 Magic wand · ♾️ endless radio | ✅ | ✅ |
| Playlist import from a pasted link | ✅ | ✅ |
| Glass & aurora UI, volume boost | ✅ | ✅ |
| Join a friend's Soundroom | ✅ | ✅ |
| 🎚 **DJ mode** — songs melt into each other with a smooth crossfade, picture and sound | — | ✅ |
| 🎨 **Living colours** — the aurora and the title bar take the colours of the cover that's playing | — | ✅ |
| 🎧 **Create Soundrooms** — share one code, everyone hears the same song at the same second | — | ✅ |
| 💜 New Supporter features as they ship (lifetime) | — | ✅ |
| **Price** | **Free** | **4 € once. Lifetime.** |

👉 **[Get Lumi Supporter on Ko-fi](https://ko-fi.com/s/04673c20e6)** — the Supporter build is delivered right after purchase.
The source code of every feature stays public in this repository (GPL-3.0).

## Requirements

- Windows 10 or 11, 64-bit
- Microsoft Edge **WebView2 Runtime** (preinstalled on Windows 11 and most Windows 10 PCs — [get it here](https://developer.microsoft.com/microsoft-edge/webview2/) if needed)
- An internet connection for search and playback

## Windows SmartScreen / Smart App Control

Lumi releases are **not code-signed yet**. Because of that:

- **SmartScreen** may show "Windows protected your PC" → click *More info* → *Run anyway* (only if you downloaded it from this repository's Releases and the SHA-256 matches).
- **Smart App Control** (Windows 11) may block unsigned apps entirely. Lumi does not ask you to turn off this protection.

Signed builds (Azure Trusted Signing) are planned so Lumi runs everywhere without warnings.

## Privacy

- Your library, playlists and listening history **stay on your PC** (`%LOCALAPPDATA%\Lumi`).
- **No telemetry, no analytics, no account.**
- Lumi talks only to YouTube to search and play music. See [PRIVACY.md](PRIVACY.md).

## Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
.\scripts\build-free.ps1        # → artifacts\free\Lumi.exe
.\scripts\build-supporter.ps1   # → artifacts\supporter\Lumi-Supporter.exe
```

## Disclaimer

Lumi is an independent, unofficial project. It is **not affiliated with, endorsed by or sponsored by YouTube or Google**.
Music is played through YouTube's official embedded player; Lumi never downloads or saves audio or video.
All trademarks belong to their respective owners.

## License

[GPL-3.0](LICENSE) © Smerk

---

## 🇮🇹 Italiano

**Lumi** è un player musicale per Windows in vetro e luce aurora: impara cosa ti piace e non ferma mai la musica.

**Cosa fa**
- 🔎 Ricerca istantanea con anteprime e copertine
- 🏠 Home **"Per te"** costruita da quello che ascolti
- 🪄 **Bacchetta magica**: brani simili con un clic
- ♾️ **Radio infinita**: parti da una canzone, Lumi continua da solo
- 📋 **Importa playlist** incollando il link di una playlist YouTube pubblica o non in elenco
- 🔊 Volume potenziato con limitatore, 💎 grafica glass con animazioni a rimbalzo
- 📚 Brani, album, artisti, playlist, preferiti e file musicali del PC

**Scarica** `Lumi.exe` dalle [Release](https://github.com/mcernu/lumi/releases/latest): niente installazione, niente account.

**Free o ✨ Supporter?**

| | **Free** | **✨ Supporter — 4 € per sempre** |
|---|:---:|:---:|
| Ricerca con anteprime, home "Per te", bacchetta magica, radio infinita, import playlist, grafica glass, volume potenziato, entrare nelle Soundroom | ✅ | ✅ |
| 🎚 **Modalità DJ**: le canzoni si sciolgono una nell'altra, audio e immagine | — | ✅ |
| 🎨 **Colori vivi**: l'aurora prende i colori della copertina che suona | — | ✅ |
| 🎧 **Crea Soundroom**: un codice, tutti sulla stessa canzone nello stesso secondo | — | ✅ |
| 💜 Le novità Supporter arrivano prima a te | — | ✅ |

👉 **[Lumi Supporter su Ko-fi](https://ko-fi.com/s/04673c20e6)**: 4 € una volta sola, ricevi subito la versione Supporter.

**Avvisi di Windows**: le versioni non sono ancora firmate digitalmente, quindi SmartScreen può mostrare un avviso e Smart App Control può bloccarle. Le versioni firmate sono in programma.

**Privacy**: libreria e cronologia restano sul tuo PC. Niente telemetria, niente account.

**Nota**: Lumi è un progetto indipendente e non ufficiale, non affiliato a YouTube o Google. La musica passa dal player ufficiale incorporato di YouTube; Lumi non scarica né salva audio o video.

Licenza [GPL-3.0](LICENSE).
