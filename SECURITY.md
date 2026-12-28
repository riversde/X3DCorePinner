# Security

X3D Core Pinner runs with administrator rights (Windows requires them to change the CPU affinity of other programs). This page explains what it does with them and how it is protected.

## What it does and does not do

- Changes only the CPU affinity (and optionally the priority) of the background apps **you list**, only while a listed game runs, and restores the original values afterwards.
- Never opens or modifies game processes. Windows core processes, security software and anti-cheat services are on a built-in skip list that the user cannot override.
- **No telemetry, no accounts, no analytics.** Nothing about you or your PC is sent anywhere.
- **One exception, opt-in (1.3.0+):** if you enable *Check for updates at startup*, the app makes a single HTTPS GET to `https://api.github.com/repos/riversde/X3DCorePinner/releases/latest` to compare versions. It sends no data about you or your PC (a standard GitHub API request), notifies you if a newer version exists, and never downloads or installs anything. It is off by default and can be turned off at any time in the Dashboard settings.
- Network access happens only for two opt-in features: the **Frame analysis** download of Intel PresentMon over HTTPS from `api.github.com` / `github.com/GameTechDev`, and (1.3.0+, off by default) the **update check** described above. Nothing else connects anywhere. The *Buy me a coffee* button (header, tray menu, About) and the repository link only hand one fixed address (`https://buymeacoffee.com/riversde`, `https://github.com/riversde/X3DCorePinner`) to your running desktop (Explorer's own process, through the Windows shell's `ShellExecute` automation), so your default browser normally starts with your desktop's normal (non-administrator) rights - not if your desktop itself runs elevated, e.g. with UAC turned off. The app never starts the browser itself: if the desktop can't take the address, the app tries to copy it to the clipboard and shows it in a message so you can open it yourself. The app sends nothing, and it refuses to open any other address.
- Settings, logs and reports stay on your PC (`Data` folder in portable mode, otherwise `%APPDATA%` / `%LOCALAPPDATA%\X3DCorePinner`). Logs contain process names, timings and your Windows account name (when Start with Windows is set up) - nothing else. What is stored, how long it is kept and how to delete it: [PRIVACY.md](PRIVACY.md).

## Hardening

| Risk for an elevated app | Mitigation |
|---|---|
| Elevated logon task launching an exe that a non-admin program can replace | *Start with Windows* is refused unless the exe and its folder are writable only by Administrators/SYSTEM/TrustedInstaller. Install to `C:\Program Files\X3DCorePinner`. |
| Task XML swapped between write and registration | XML written to the admin-only `%ProgramData%\X3DCorePinner`, deleted after use. |
| Downloaded helper (PresentMon) replaced before it runs elevated | Stored in admin-only `%ProgramData%\X3DCorePinner\Tools\PresentMon` (inheritance removed, Users read/execute only) and SHA-256 pinned at download; a mismatch deletes the file instead of running it. Download URL must be under `github.com/GameTechDev/`. |
| Native DLLs extracted to a user-writable temp folder | Single-file publish without self-extraction; native libraries ship next to the exe. |
| Tool hijacking through PATH or the app folder | `sc.exe`, `powercfg.exe`, `schtasks.exe` and `explorer.exe` are started by absolute path. |
| Running from a user-writable folder in general | The system audit flags it (*App location*). |
| Crash-recovery journal edited or planted to make the app change other processes | `pinned.json` lives in `%ProgramData%\X3DCorePinner`, which is locked to Administrators/SYSTEM (and refused if it is a junction or link) before any read or write. Each journal is written to a fresh temp file, given owner Administrators and an explicit admin-only ACL, then moved into place; a journal verified as not owned and protected that way is rejected and deleted, not trusted; one that cannot be checked right now is kept untouched and retried. Entries must still match the live process (PID, creation time and name); protected processes and the game's process tree are never opened; a mask that does not fit this CPU is rejected; and a process is only restored if it is still on exactly the frequency CCD. |

Config files (game and app lists) are plain JSON with no executable paths, so tampering with them can at most change which listed processes are pinned - and never protected processes.

## Known limitations

- Releases are not code-signed yet, so SmartScreen warns on first run. Signing through SignPath Foundation is in progress ([CODE_SIGNING.md](CODE_SIGNING.md)). Until then, verify the SHA-256 published with each release, or build from source (`build.cmd`).
- A second program could pre-create the app's single-instance mutex and stop it from starting (denial of service only).

## Reporting a vulnerability

Please open a private security advisory on the GitHub repository (Security > Report a vulnerability) instead of a public issue.
