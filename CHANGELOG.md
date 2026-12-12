# Changelog

## 1.2.0 - unreleased
Reliability, lower overhead and measurable results.

- **New: crash recovery.** While a game runs, the pinned apps and their original affinity are written to a journal in the admin-only `%ProgramData%\X3DCorePinner\pinned.json`. If the app crashes or is killed, the next start (or `--restore-all`) restores every app that is still the same process (PID + creation time + name) and still limited to the frequency CCD, then shows a notification. The journal is deleted after every clean restore.
- **New: V-Cache driver check.** During a game session the app watches frequency-CCD core parking. If AMD's driver is not parking it (the game is probably not being steered to the V-Cache CCD), the dashboard shows a warning with a shortcut to Diagnostics, the log explains what to check, and one notification is shown per session.
- **New: Frame analysis A/B mode.** Captures with protection paused (A), then with protection on (B), and shows the change per metric (better / worse / same within 1%). Protection is always put back the way it was.
- **New: 0.1% low FPS, frame-time graph and saved results.** Each capture is saved as JSON next to its CSV; *Recent captures* lists the last 10. The lows definition (99th / 99.9th percentile frame time) is shown with the results.
- **Faster engine.** One process snapshot per check instead of one per listed game/app (about 85 per check with the default lists). Processes are opened with only the rights needed (query-limited + set-information).
- **Fixed:** an app removed from Background apps during a game session was forgotten without being restored; it now stays tracked and is restored when the session ends.
- **Fixed:** CPUs with V-Cache on every CCD were reported as "not a dual-CCD X3D CPU"; they are now recognised and told that pinning is not needed. Non-X3D CPUs show neutral "CCD n" labels instead of "Frequency CCD".
- If a game closes during the 3-second start-up wait, no session is started.
- Self-tests now cover the pinning engine (session start, game process tree, protected names, denied processes, inherited masks, PID reuse, crash journal), topology classification, the driver check and the A/B math. The engine uses a small process-access interface so this runs without touching real processes.
- Removed the stale `build.yml` copy from the repository root (the workflow lives in `.github/workflows/build.yml`).

## 1.1.1 - 2026-12-01
Bug fixes.

- **Fixed: Xbox app crash** ("XboxPcAppCE.exe - System Error ... overrun of a stack-based buffer") when opening a game from the Xbox app. The Xbox app and Gaming Services processes (`XboxPcApp*`, `XboxPcTray`, `XboxService`, `gamingservices*`, `xgamehelper`, `GameInputRedistService`) are now on the built-in never-touch list.
- **Fixed: apps stuck on the frequency CCD after the game closed.** A process started by an already-pinned app inherits the pinned affinity; that inherited value was saved as its "original" and restored as-is. It is now restored to all cores.
- Processes started by the running game (its crash handler, the real game binary behind a launcher, etc.) are never touched.
- The never-touch list now also covers Call of Duty helpers and game binaries (`cod*-cod.exe`, `codBrokerService`, `codCrashHandler`, `bootstrapper*`) and Windows security / servicing processes (`LsaIso`, `Secure System`, `sppsvc`, `MpDefenderCoreService`, `Defender*`, `smartscreen`, `TrustedInstaller`, `TiWorker`). If one of these is in your Background apps list it is ignored, with a warning in the log (once per game session).
- The running-process picker for Background apps no longer offers protected processes.

## 1.1.0 - 2026-11-15
- **Windows installer** (`X3DCorePinner-vX.Y.Z-setup.exe`, Inno Setup): installs to `C:\Program Files\X3DCorePinner`, Start menu entry, optional desktop shortcut, optional *Start with Windows*, clean upgrades and a full uninstaller. The portable ZIP is still published.
- Uninstall exits the app cleanly (all pinned apps restored), removes the logon task and `%ProgramData%\X3DCorePinner`, and optionally your settings and logs.
- New headless switches for scripts and installers: `--shutdown`, `--enable-startup`, `--disable-startup`, `--restore-all`, `--cleanup`.
- Includes the 1.0.1 security hardening below.

## 1.0.1 - 2026-11-15
Security hardening (no feature changes).

- Start with Windows now refuses to register when the app folder can be modified without admin rights (prevents a silent admin-rights bypass through the elevated logon task). Install to `C:\Program Files\X3DCorePinner`.
- The Task Scheduler XML is written to an admin-only folder (`%ProgramData%\X3DCorePinner`) instead of `%TEMP%`.
- PresentMon is stored in the admin-only `%ProgramData%\X3DCorePinner\Tools\PresentMon` and pinned by SHA-256 at download; a changed file is deleted and downloaded again instead of being executed.
- Native WPF libraries ship next to the exe instead of being extracted to `%TEMP%\.net` at run time.
- `explorer.exe` is started by absolute path.
- New *App location* check in the system audit.

## 1.0.0 - 2026-11-15
First public release.

- Detects the real L3 topology (V-Cache CCD vs frequency CCD) on dual-CCD Ryzen X3D CPUs (7950X3D, 7900X3D, 9950X3D, 9900X3D).
- Pins your chosen background apps to the frequency CCD only while a listed game runs; restores each app's original affinity when the game closes, when you pause, on exit and on Windows sign-out.
- Never touches the game, Windows core processes, security software or anti-cheat services.
- Tray icon with Windows notifications (protection active, game detected, session ended).
- Start with Windows through a Task Scheduler logon task (elevated, no UAC prompt).
- Editable game and background-app lists with defaults and a running-process picker.
- Live per-CCD load and core-parking view.
- System audit: V-Cache driver, power plan, Game Mode, background capture, MPO, windowed-game optimizations, overlays.
- Top CPU users sampler.
- Frame analysis with Intel PresentMon (downloaded on demand): FPS, 1% lows, CPU/GPU busy per frame, display latency, present mode, bottleneck verdict.
- Portable mode (portable.flag): settings, logs and reports live next to the exe.
