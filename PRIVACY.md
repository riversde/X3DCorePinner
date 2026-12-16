# Privacy

X3D Core Pinner has no accounts, no telemetry and no analytics. Everything it stores stays on your PC, and nothing about you or your PC is sent anywhere. This page lists exactly what it stores, for how long, and how to delete it.

## What is stored, where, and for how long

Standard install paths are shown. In portable mode (a `portable.flag` file next to the exe) the `%APPDATA%` and `%LOCALAPPDATA%` items are stored in the `Data` folder next to the exe instead.

| Data | Location | Contains | Kept for |
|---|---|---|---|
| Settings | `%APPDATA%\X3DCorePinner\config.json` | Your Games list, Background apps list, per-game profiles and app settings (process names, no paths) | Until you delete it or uninstall |
| Logs | `%LOCALAPPDATA%\X3DCorePinner\Logs\` | What the app did: process and game names, times, your CPU model, errors. When *Start with Windows* is set up, the line that records it includes your computer and Windows account name (for example `PC-NAME\User`). | **14 days** by default, then deleted at the next start. Change it under Dashboard > Settings > *Keep logs for* (1-365 days). |
| Session history | `%LOCALAPPDATA%\X3DCorePinner\history.jsonl` | One line per game session: game exe name, start time, duration, and how many apps were moved and restored | **30 days** by default; older sessions are removed when a new one is recorded. Change it under Dashboard > Settings > *Keep game-session history for* (0-365 days; 0 keeps everything). |
| Frame-analysis reports | `%LOCALAPPDATA%\X3DCorePinner\Reports\` | Only created when you run *Frame analysis*: the PresentMon capture (CSV) of that game's frame timings and a JSON summary with the game name and results | Until you delete them (*Open reports folder* in the app) or uninstall and choose to delete your data |
| Crash-recovery journal | `%ProgramData%\X3DCorePinner\pinned.json` (administrators only) | While a game is protected: the name, process ID and original CPU affinity of each moved app, so a crash can be undone | Deleted as soon as the apps are restored |
| PresentMon tool | `%ProgramData%\X3DCorePinner\Tools\PresentMon\` | Only if you use *Frame analysis*: Intel's PresentMon, downloaded from GitHub | Until uninstall |
| Settings export | A file **you** choose (About > *Export settings*) | A copy of `config.json` | Until you delete it |

## Network access

None by default. Only two features you turn on yourself connect to the internet, and neither sends data about you or your PC:

- *Frame analysis* downloads Intel PresentMon over HTTPS from GitHub (`api.github.com`, `github.com/GameTechDev`).
- *Check for updates at startup* (off by default) makes one HTTPS request to `https://api.github.com/repos/riversde/X3DCorePinner/releases/latest`.

These are standard requests to GitHub, so GitHub receives your IP address as with any web request; see GitHub's privacy statement. X3D Core Pinner has no server of its own.

## How to delete your data

- **Uninstall** (*Settings > Apps*, or `winget uninstall PRFRAG.X3DCorePinner`). This always deletes `%ProgramData%\X3DCorePinner`. An interactive uninstall then asks whether to delete your settings, logs, history and reports as well. A **silent** uninstall (for example `winget uninstall --silent`) skips that question and keeps them, so delete the folders below by hand.
- **By hand**, at any time (exit the app from the tray icon first): delete `%APPDATA%\X3DCorePinner` and `%LOCALAPPDATA%\X3DCorePinner`. In portable mode, delete the `Data` folder next to the exe.
- **Only some of it:** delete individual files in `Logs\` or `Reports\`, or `history.jsonl`. The app recreates what it needs.

## Questions

Open an issue at https://github.com/riversde/X3DCorePinner/issues. For security problems, see [SECURITY.md](SECURITY.md).
