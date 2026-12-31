<a href="https://scubalabs.pages.dev/"><picture><img src="docs/brand/github-header.png" alt="DLSS Version Toolkit: Keeps DLSS up to date. An orange glass arrow points up from a tray." width="1280"></picture></a>

# DLSS Version Toolkit

Check the installed NVIDIA DLSS versions on Windows before you update a DLL or change a render preset. [Read the version grid](#how-versions-are-reported) to see which files are present.

**After Update All, check the run report.** The toolkit skips missing or invalid profiles, and the driver can reject a preset. The report shows which steps ran and which were skipped.

<p align="center">
  <img src="docs/main-window.png" alt="An earlier version of the DLSS Version Toolkit dashboard" width="900" /><br>
  <em>Earlier version. The current dashboard has separate preset controls and a DLSSNR column.</em>
</p>

<p align="center">
  <a href="https://github.com/scubamount/dlss-version-toolkit/releases/latest"><img src="https://img.shields.io/github/v/release/scubamount/dlss-version-toolkit?style=flat-square&labelColor=12181B&color=3D474D&label=latest" alt="Latest Release"></a>
  <a href="https://github.com/scubamount/dlss-version-toolkit/releases"><img src="https://img.shields.io/github/downloads/scubamount/dlss-version-toolkit/total?style=flat-square&labelColor=12181B&color=3D474D" alt="Downloads"></a>
  <a href="https://github.com/scubamount/dlss-version-toolkit"><img src="https://img.shields.io/github/stars/scubamount/dlss-version-toolkit?style=flat-square&labelColor=12181B&color=3D474D" alt="Stars"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache--2.0-3D474D?style=flat-square&labelColor=12181B" alt="License"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11-3D474D?style=flat-square&labelColor=12181B" alt="Platform">
  <img src="https://img.shields.io/badge/.NET-10.0-3D474D?style=flat-square&labelColor=12181B" alt=".NET 10">
</p>

<p align="center">
  <a href="#tldr">TL;DR</a> ·
  <a href="#install">Install</a> ·
  <a href="#what-it-does">What It Does</a> ·
  <a href="#how-it-works">How It Works</a> ·
  <a href="#troubleshooting">Troubleshooting</a> ·
  <a href="#security">Security</a>
</p>

---

## TL;DR

**DLSS Version Toolkit** updates NVIDIA DLSS DLLs on Windows and lets you
apply render presets to driver profiles.

> **Close your game → pick your presets → click Update All → restart your game.** The toolkit
> checks NGX Release, the driver's OTA and staging folders, Streamline and AnWave. It compares
> Super Resolution, Frame Generation, Ray Reconstruction, DeepDVC and DLSSNR where present.
> Update All syncs the DLLs supplied by NVIDIA's SDKs to the shared NGX installation and mirrors
> them to AnWave. It does not search and replace DLLs in each game's folder. It also changes
> NVIDIA App override flags and tries to write your presets to the base profile and all game profiles.

It is one `.exe` file and has no installer.

---

## Install

### Run the .exe (recommended)

Download **`DLSSVersionToolkit.exe`** from the
[latest release](https://github.com/scubamount/dlss-version-toolkit/releases/latest) and run it.
It is a single file and has no installer. It requires the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
(Windows shows a "Download it now" dialog if it is missing. You can also install it with
`winget install Microsoft.DotNet.DesktopRuntime.10`).

The app updates itself: when a newer release ships, an **update-available** pill appears
in the header. Click it to download, swap, and restart in place. You can turn this off in Settings.

### Build from source

```powershell
# Requires the .NET 10 SDK specified in global.json
git clone https://github.com/scubamount/dlss-version-toolkit.git
cd dlss-version-toolkit
dotnet build src/DLSSVersionToolkit.sln --configuration Release
dotnet publish src/DLSSVersionToolkit/DLSSVersionToolkit.csproj --configuration Release --self-contained false --runtime win-x64
```

**Requirements:** Windows 10 (1903+) or 11 · NVIDIA GPU with DLSS support · NVIDIA App with
DLSS override enabled.

### Check without updating

Click **Rescan** and read **Installed versions**. The five NGX columns are DLSS
(Super Resolution), Frame Gen, DLSSD (Ray Reconstruction), DLSS NR and DeepDVC.
The toolkit checks NGX, AnWave and Streamline locations, not every game folder.
A dash means the file is missing. `Unknown` means the file is there but the toolkit
cannot read its version.
A version is not proof of who signed the file. **Update All** makes changes.

---

## What It Does

| Action | What happens |
|---|---|
| **Update All** | The one button, with a pre-flight dialog that confirms the run and can import local DLLs before anything starts. Then: whitelist → unlock "not supported" games → apply presets to driver profiles → download Streamline + DLSS SDK → sync to NGX Release → import/re-assert local overrides → set up or update AnWave. A run-report drawer names every step's outcome, including what was skipped and why |
| **Override Presets** | Separate **DLSS-SR**, **DLSS-RR** and **DLSS-FG** preset pickers (Default, A–M, or Latest) for the base profile and all game profiles |
| **Reset all overrides…** | Puts back what the toolkit changed: driver preset and frame-generation settings return to their pre-toolkit values on each profile (NVIDIA's default where nothing was set). The first Reset after upgrading from v0.76 or earlier cannot tell earlier toolkit writes from your own, so it returns every game profile to NVIDIA's default (the dialog says so); later Resets are exact. `nvngx_config.txt` and the DLSS indicator return to their recorded baseline. The current config is backed up first. DLL files in the NGX folder are not removed |
| **Frame Generation control** | DLSS-FG **mode** (Don't change / Off / Fixed / Auto / Dynamic) and **multiplier** (2x–6x). Your selections persist between launches |
| **Import Local DLLs** | Have a DLL that Update All does not find, for example from the folder of a game? Import loose `nvngx_*.dll` files directly. The toolkit records them in an override manifest so Update All preserves them instead of silently overwriting them, and re-applies them after every sync unless an official release supersedes them |
| **Unlock Unsupported Games** | For titles the NVIDIA App marks "not supported": makes the DLSS override options appear. Included in Update All |
| **Auto-scan on launch** | Opens straight to your installed versions, newest-build highlight, and live whitelist / AnWave status, without a click |
| **Index Game Profiles** | Caches which driver profiles belong to installed games, so applying presets skips the ~8,000-profile scan. Auto-refreshes when the driver changes |
| **App auto-update** | Checks this repo on launch and offers a one-click in-place update |
| **AnWave auto-setup** | Downloads + installs nvidiaDlssGlom, fetches the latest DLSS DLLs, activates the global override |
| **NGX Backups** | Every sync backs up the current NGX DLLs first; the Backups dialog restores any of them with its own safety backup |
| **Export** | Save a snapshot of your DLSS setup as CSV or JSON |
| **Advanced (manual)** | Import Local DLLs without a full run (Update All also offers it in its pre-flight dialog), SDK downloads into the cache without applying them, profile indexing, and under **More tools**: whitelist, unlock, export and NGX backups |
| **DLSS Indicator** | Top-right toggle for NVIDIA's on-screen DLSS overlay, to check in-game which DLL and preset loaded |
| **Your Games** | Lists the game profiles the driver knows for installed games |

### How versions are reported

Every version the app shows (the header, each INSTALLED VERSIONS cell, the completion dialog,
the run report) is read from that specific file's own PE version resource. Nothing is derived
from a folder name, a sidecar config, or the version an update *intended* to install. The
`nvngx_package_config.txt` the driver writes is treated as activation state only; it goes stale
the moment a DLL is swapped.

A version number and three status codes:

| Cell shows | Meaning |
|---|---|
| `310.7.128.0` | The file is present and this is its version |
| `Unknown` | The file **is** there but its version could not be read: corrupt, or held open by a running game |
| A dash | No such file in this tree. Nothing is wrong; that component just isn't installed here |
| `N/A` | Not applicable to this row (e.g. Streamline on an NGX row, which never contains `sl.common.dll`) |

**LATEST AVAILABLE** compares against NVIDIA's feeds, and labels which one it used:

- **GitHub**: NVIDIA's published SDK releases (`NVIDIA/DLSS`, `NVIDIA-RTX/Streamline`). This is
  what a developer builds against.
- **OTA**: NVIDIA's production update channel. The version the driver gets can be
  newer or older than the latest GitHub release.
- **OTA pre-release**: NVIDIA's staging channel, checked by default since v0.73.

All three feeds are consulted out of the box, because the question this tool answers is "what
versions exist?" and an answer that silently omits one is wrong. Staging builds are real, published
NVIDIA builds, but the driver does not hand them to a game on its own, so they are labelled
`OTA pre-release` wherever they appear. A staging version is only ever shown when it is strictly
newer than every other feed. If production catches up to the same number, production wins and the
pre-release label disappears. Turn it off with **Settings → Include pre-release (staging)
channel**.

If the OTA endpoint is unreachable, the GitHub answer stands and nothing breaks.

### Where downloads come from

Every DLL the toolkit installs today comes from GitHub (the Streamline and DLSS SDK releases), from
AnWave's own release, or from a folder you import yourself. NVIDIA's OTA channel is read only to
learn which versions exist; no OTA payload is downloaded yet.

**Settings → Allow downloads from NVIDIA's OTA channel** and **I accept responsibility for fetching
NVIDIA components** are saved, but nothing reads them yet. They are in place for an OTA download
path whose verification steps are written and tested (HTTPS only, the published digest must match,
the payload must be a PE image signed by NVIDIA, and it moves into place only after every check
passes), but no part of the app calls it. Until it ships, these two settings change nothing.

**Supported components:** DLSS, Frame Generation (dlssg), DLSSD (Ray Reconstruction), DeepDVC, DLSSNR, Streamline SDK (incl. global Streamline-plugin override of `sl.common`, `sl.interposer`, `sl.dlss_g`, and friends, by the same mechanism as the DLSS override).

> **DLSSNR (DLSS 5 neural rendering), and what this tool does with it:** it scans, displays, syncs,
> backs up, and **imports** `nvngx_dlssnr.dll` like any other NGX component. No download channel
> ships it yet (as of 2026-08 it comes out of game builds), so the workflow is: extract
> `nvngx_dlssnr.dll` from the game, drop it in your import folder, run **Import Local DLLs**. It
> lands in the NGX model tree, gets a manifest record, survives Update All (NR imports are never
> marked superseded). AnWave mirrors a loose NR DLL in NGX Release, not the renamed import.
> The toolkit does NOT write a driver NR-override config section. The driver's
> DLSS-NR override entries (present in 610.xx drivers, and NVIDIA's own profile entries name a
> "DLSS-NR Streamline Override") are not yet functional, so loading NR still depends on what the
> game build itself does or a per-game placement.

---

## How It Works

The toolkit reads versions from these sources. Update All writes to NGX Release and AnWave:

| Source | What it is | Managed by |
|---|---|---|
| **NGX Release** | The active DLSS override games actually load | NVIDIA App |
| **NGX Staging** | Driver-staged DLSS versions | NVIDIA drivers |
| **AnWave** | Global DLL injection override | Auto-installed by this tool ([SimonMacer/AnWave](https://github.com/SimonMacer/AnWave)) |
| **Streamline SDK** | NVIDIA's SDK with the latest DLLs | Auto-downloaded ([NVIDIA-RTX/Streamline](https://github.com/NVIDIA-RTX/Streamline)) |
| **DLSS SDK** | Super Resolution, Ray Reconstruction and Frame Generation DLLs from the stable tag | [NVIDIA/DLSS](https://github.com/NVIDIA/DLSS). New downloads must pass x64, Authenticode and version checks before caching. Older offline caches remain usable. |
| **Local imports** | DLLs you imported yourself, tracked in an override manifest with SHA-256 verification | This tool |

### The dashboard

- **Current NGX** → **Latest available** version strip, with an up-to-date / update-available pill.
- **Installed Versions** table: green highlights the newest build of each component across all sources; the 🔒 Override column marks locally-imported DLLs.
- **Sidebar status card**: live dots for scan, AnWave (installed + version), whitelist (applied / not), and the DLSS override (active version / off).
- **Feed health**: when GitHub or NVIDIA's OTA feed did not answer, a warning under LATEST AVAILABLE names it and the pill reads **NOT CHECKED** instead of claiming up to date.

### Update All, step by step

1. **Pre-flight**: a dialog confirms the run and optionally lets you pick a folder of local DLLs to import as part of it. After you confirm, the toolkit checks the network (only needed when no SDK is cached), ≥500 MB free disk and a writable NGX folder
2. **Whitelist**: removes the NVIDIA App override restrictions that otherwise revert your choice
3. **Unlock**: flips `IsOpsSupported` on games the NVIDIA App reports as "not supported" (backs up `ApplicationStorage.json` first)
4. **Preset sweep**: tries to write your SR / RR / FG presets, FG mode and multiplier to the base profile and all game profiles. It skips missing or invalid profiles. Each feature is handled on its own: a feature left at Default is not written at all, so overrides you set in the NVIDIA App for it stay as they are. The step runs whenever any one of the three has a preset. Profiles the driver refuses are counted and reported
5. **Streamline**: downloads the Streamline SDK (size-verified) and syncs it to NGX first: it is the comprehensive source, carrying Frame Generation, Ray Reconstruction and DeepDVC DLLs
6. **DLSS SDK**: downloads the latest official SDK from NVIDIA/DLSS (skipped if cached) and lays its newer Super Resolution DLL on top
7. **Sync**: copies to NGX Release with a verified backup + automatic rollback; if the version is unchanged but any canonical component DLL that the source actually provides is missing, it is recreated
8. **Local overrides**: imports from the pre-flight selection, then re-asserts previously-imported DLLs unless the channel has shipped something newer
9. **AnWave**: installs it if missing, then applies the updated DLLs

If the pre-flight checks fail, no settings or DLLs change. A later failure to get a usable DLSS SDK
or to sync it stops the remaining steps. NVIDIA App flags, driver profiles and the earlier Streamline
sync may already have changed. An NGX backup restores the release folder, not the driver profiles,
NVIDIA App files, imported models or AnWave. Check the run report for skipped and failed steps.

> After applying, **fully restart your game** (not just to the menu). The on-screen DLSS
> indicator overlay appears in the **bottom-left** corner of supported games.

---

## Security

Defense-in-depth for every file operation:

- **Path allowlisting**: NGX syncs and imports only write under `C:\ProgramData\NVIDIA\NGX` and `%APPDATA%\NVIDIA\NGX`; a user-configured path is honored only if it is itself inside the allowlist. AnWave's DLLs go to the toolkit's own `%APPDATA%\DLSSVersionToolkit\AnWave`
- **Scoped NVIDIA App edits**: before changing `ApplicationStorage.json`, unlock saves
  `ApplicationStorage.json.bak` and whitelist saves `ApplicationStorage.json.whitelist.bak`
  alongside it. To undo either edit, copy the corresponding backup over `ApplicationStorage.json`.
  Whitelist also changes `fingerprint.db` without backing it up. Reset does not undo these edits.
- **Pre-flight checks**: network, disk space, and write access verified before any download or sync
- **PE header verification**: checks the MZ and PE markers and x64 machine type before copy. This is not a publisher signature check.
- **Post-copy validation**: file sizes verified after copy to catch truncated binaries; a copy that fails verification is deleted and reported, never counted as applied
- **Local import integrity**: imported DLLs recorded with SHA-256 hashes; the manifest re-verifies the bytes on disk, so out-of-app edits are detected
- **Backup + rollback**: each NGX Release sync makes a backup before copying and attempts a restore if copying fails. Close any running games before restoring.
- **Long path support**: backup copies over 240 chars use the `\\?\` prefix
- **SharpCompress 0.50.11**: includes the fix for CVE-2026-44788 in `WriteToDirectory` (fixed in 0.48.0)

The in-app auto-updater is opt-out, never silent: it downloads a size-verified exe whose
published `.sha256` checksum must match, swaps it in place with rollback on failure, and prompts
before restarting. From v0.78 it also reads the new release's `DLSSVersionToolkit.runtimeconfig.json`
and refuses an update whose .NET runtime is not installed, naming the runtime to install, so a
future move to a newer .NET cannot leave you with an exe that will not start. When that file
cannot be read, the update is still shown but not installed; clicking Update retries the check.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| **App won't launch** | Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0), or run `winget install Microsoft.DotNet.DesktopRuntime.10` |
| **"Administrator access is required to restart NVIDIA services"** | Run as Administrator. This step edits NVIDIA App data and restarts its services, which needs elevation |
| **Access denied during an NGX sync or local import** | Close any running game. A running game holds its NGX DLLs open. Sync writes go to user-writable folders (`C:\ProgramData\NVIDIA\NGX\`), so elevation normally cannot help here |
| **INSTALLED VERSIONS is empty** | Install the NVIDIA App and enable DLSS override for at least one game (this creates the NGX folders), then rescan |
| **A cell shows "Unknown"** | The DLL is there but its version could not be read. Close any game that may hold it open and rescan. A dash means the file is absent, which is normal for a component your setup does not use |
| **Sidebar AnWave dot is amber** | Click **Update All** (it auto-installs), or **Setup AnWave** in the sidebar |
| **"Streamline SDK not found"** | Auto-downloaded when needed; or drop a manual SDK in Downloads / set its path in Settings |
| **NVIDIA App says a game is "not supported"** | Run **Update All** (or **Unlock Unsupported Games**) as Administrator, then reopen the NVIDIA App. If it still doesn't appear, NVIDIA gates that title server-side and no local change will fix it |
| **Overrides revert after an NVIDIA App update** | The App can rewrite its own config when its game library changes. Run **Update All** again |
| **Changes don't show in-game** | Fully restart the game; the DLL version and preset both need a clean game launch |
| **A scan shows fewer versions than expected** | Check the scan status line. It names the folders that the app may not read |

---

## Project Structure

```
dlss-version-toolkit/
├── src/
│   ├── DLSSVersionToolkit.Core/      # Core logic (no WPF): scanners, services, models
│   │   ├── Models/                   # DLSSVersionEntry, ScanResult, AppUpdateInfo, …
│   │   └── Services/                 # NgxScanner, DlssDownloadService, AnWaveAutoService,
│   │                                 # LocalDllImportService, OverrideManifestService,
│   │                                 # WhitelistService, PresetOverrideService, NgxPathResolver, …
│   ├── DLSSVersionToolkit/           # WPF app
│   │   ├── ViewModels/               # MainViewModel (CommunityToolkit.Mvvm)
│   │   ├── Views/                    # SettingsDialog, BackupsDialog, UpdateAllPreflightDialog, ThemedMessageBox
│   │   ├── MainWindow.xaml           # Sidebar-dashboard UI
│   │   └── App.xaml                  # Theme, styles, startup
│   └── DLSSVersionToolkit.sln
├── tests/DLSSVersionToolkit.Tests/   # xUnit tests (596), including gates that pin doc claims,
│                                     # bug-class regressions, and UI accessibility in CI
└── .github/workflows/                # ci.yml (build+test on push/PR) · release.yml (tag → exe; read-only build job, separate publish job)
```

The single-file `DLSSVersionToolkit.exe` (~4.4 MB, framework-dependent) is built and tested by CI on every
`v*` tag and attached to the GitHub release. It is **not** committed to the repo.

**Built with:** .NET 10 + WPF · CommunityToolkit.Mvvm · Hardcodet.NotifyIcon.Wpf ·
NvAPIWrapper.Net (DRS preset overrides) · SharpCompress.

---

## Star History

<a href="https://star-history.com/#scubamount/dlss-version-toolkit&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=scubamount/dlss-version-toolkit&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=scubamount/dlss-version-toolkit&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=scubamount/dlss-version-toolkit&type=Date" width="100%" />
  </picture>
</a>

---

## License

[Apache License 2.0](LICENSE). See the [NOTICE](NOTICE) file for attribution requirements.

Built and maintained by scubamount.

The code is open under the Apache License 2.0. The Scuba Labs name, signs, pictures, films and design are not part of that license.
