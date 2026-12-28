# Privacy

X3D Core Pinner has no accounts, no telemetry and no analytics, and no server of its own. Your settings, game and app names, session history, logs and frame captures stay on your PC and are never uploaded. The only network access comes from two optional features that talk to GitHub, described under *Network access*. This page lists what the app stores, for how long, and how to delete it.

## What is stored, where, and for how long

The retention settings in Dashboard > Settings were added in version 1.5.0. In earlier versions the same limits apply (logs 14 days, history 30 days) and can be changed only by editing `LogRetentionDays` and `SessionRetentionDays` in `config.json` while the app is closed.

Standard install paths are shown. In portable mode (a `portable.flag` file next to the exe) the `%APPDATA%` and `%LOCALAPPDATA%` items are stored in the `Data` folder next to the exe instead; the `%ProgramData%` items (journal and PresentMon) stay where they are.

| Data | Location | Contains | Kept for |
|---|---|---|---|
| Settings | `%APPDATA%\X3DCorePinner\config.json` | Your Games list, Background apps list, per-game profiles and app settings (process names, no paths). If the file cannot be read, the old copy is kept next to it as `config.bad.json`. A save in progress briefly uses `config.json.tmp`. | Until you delete it. An uninstall deletes it only if you answer *Yes* to its question (see below). |
| Logs | `%LOCALAPPDATA%\X3DCorePinner\Logs\` | What the app did: process and game names, times, your CPU model, errors. When *Start with Windows* is set up, the line that records it includes your computer and Windows account name (for example `PC-NAME\User`). | **14 days** by default. Older log files (by last-modified date) are deleted when the app starts normally. Change it under Dashboard > Settings > *Keep logs for* (1-365 days). |
| Session history | `%LOCALAPPDATA%\X3DCorePinner\history.jsonl` | One line per game session: game exe name, start time, duration, and how many apps were moved and restored | **30 days** by default, counted from each session's start time. Older sessions are removed when the next session is recorded, so a session that started before the limit can be removed right after it is saved. Lines the app cannot read are never deleted automatically. Change it under Dashboard > Settings > *Keep game-session history for* (0-365 days; 0 keeps everything; changing it from 0 to a limit in Settings asks for confirmation). Importing a settings file, or a settings file that cannot be read, can also change the limits (to the imported values or the defaults) without that question. |
| Frame-analysis reports | `%LOCALAPPDATA%\X3DCorePinner\Reports\` | Only created when you run *Frame analysis*: the PresentMon capture (CSV) of that game's frame timings and a JSON summary with the game name and results. A capture that was discarded (for example an A/B run that was interrupted) keeps its CSV without a summary. The retention settings above do not apply here. | Until you delete them (*Open reports folder* in the app) or uninstall and answer *Yes* to its question |
| Crash-recovery journal | `%ProgramData%\X3DCorePinner\pinned.json` (administrators only) | While a game is protected: for each moved app its name, process ID, start time, original CPU affinity and whether its priority was lowered, plus the time the journal was saved, so a crash can be undone | Deleted once every app is restored. If an app could not be restored yet, the journal is kept until it can be (it can survive an exit). |
| PresentMon tool | `%ProgramData%\X3DCorePinner\Tools\PresentMon\` | Only if you use *Frame analysis*: Intel's PresentMon, downloaded from GitHub, with a small file recording its SHA-256 (an interrupted download can leave a `.part` file) | Until uninstall |
| Settings export | A file **you** choose (About > *Export settings*) | A copy of `config.json` | Until you delete it |

## Network access

None by default. Only two features you use or turn on yourself connect to the internet. Neither uploads your settings, names, history, logs or captures:

- *Frame analysis* downloads Intel PresentMon over HTTPS from GitHub (`api.github.com`, `github.com/GameTechDev`).
- *Check for updates at startup* (off by default) makes one HTTPS request to `https://api.github.com/repos/riversde/X3DCorePinner/releases/latest`.

The *Buy me a coffee* button (header, tray menu, About) and the repository link on the About tab make no request from the app: they hand the address to your desktop, which opens `https://buymeacoffee.com/riversde` or the GitHub repository page in your own browser, under that site's privacy policy.

The two GitHub features above are standard HTTPS requests to GitHub. As with any web request, GitHub receives your IP address and normal request details, including a user-agent that names the app (`X3DCorePinner/<version>` for the PresentMon download, `X3DCorePinner (update check)` for the update check); see GitHub's privacy statement.

## How to delete your data

- **Uninstall** (*Settings > Apps*, or `winget uninstall PRFRAG.X3DCorePinner`). It first asks the app to put back every app it moved (this can fail for an app that cannot be accessed), then deletes `%ProgramData%\X3DCorePinner` (crash journal and PresentMon). An interactive uninstall then asks whether to delete your settings, logs, history and reports as well. A **silent** uninstall (for example `winget uninstall --silent`) skips that question and keeps them, so delete the folders below by hand.
- **By hand**, at any time (exit the app from the tray icon first): delete `%APPDATA%\X3DCorePinner` and `%LOCALAPPDATA%\X3DCorePinner`. In portable mode, delete the `Data` folder next to the exe.
- **Only some of it:** delete individual files in `Logs\` or `Reports\`, or `history.jsonl`. The app recreates what it needs.

## Questions

Open an issue at https://github.com/riversde/X3DCorePinner/issues. For security problems, see [SECURITY.md](SECURITY.md).
