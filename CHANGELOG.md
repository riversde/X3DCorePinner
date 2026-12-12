# Changelog

## 1.2.0 - unreleased
Reliability, lower overhead and measurable results.

- **New: crash recovery.** Before an app's affinity is changed, it and its original affinity are written to a journal in the admin-only `%ProgramData%\X3DCorePinner\pinned.json`. If X3D Core Pinner crashes or is killed, the next start (or `--restore-all` when the app is not running) restores each app that is still the same process (PID + creation time + name), is not part of a running game and is still limited to exactly the frequency CCD; apps you changed by hand in the meantime are left alone. The result is shown as a notification and on the Dashboard. The journal is deleted only when every app has been restored; an app that cannot be restored right now stays tracked and is retried. Recovery is best effort: an app whose journal entry was never written (for example if the journal folder cannot be written) is not covered - use *Emergency restore*.
- **New: V-Cache driver check.** During a game session the app watches frequency-CCD core parking. If AMD's driver is not parking it (the game is probably not being steered to the V-Cache CCD), the dashboard shows a warning with a shortcut to Diagnostics, the log explains what to check, and one notification is shown per session.
- **New: Frame analysis A/B mode.** Captures with protection paused (A), then with protection on (B), and shows the change per metric (better / worse / same within 1%) plus the present mode of each capture; a change of present mode between A and B is flagged because it affects FPS on its own. Protection is put back the way it was, and a warning is shown if that fails.
- **New: 0.1% low FPS, frame-time graph and saved results.** Each capture is saved as JSON next to its CSV; *Recent captures* lists the last 10. The lows definition (99th / 99.9th percentile frame time) is shown with the results.
- **Faster engine.** One process snapshot per check instead of one per listed game/app (about 85 per check with the default lists); the first check of a new game session takes a second snapshot after the 3-second start-up wait. Tracked apps are re-checked with a query-only handle so a PID that now belongs to a different process is noticed. Processes are opened with only the rights needed (query-limited + set-information), and a process created after the snapshot (PID reuse) is never changed.
- **Safer emergency restore.** *Emergency restore* first restores every tracked app exactly, then sets listed apps that are still on exactly the frequency CCD back to all cores; the result says how many of each. Apps with any other affinity, the game and everything it started, and protected processes are never opened. While X3D Core Pinner runs, `--restore-all` asks the running app to do this instead of changing its apps from outside.
- **Apps you set yourself are respected.** An app that is already limited to exactly the frequency CCD when a game starts is left alone and not "restored" to all cores later - unless it was started after its parent app was pinned (it inherited the mask).
- **Hardening.** The game's whole process tree - including processes started by a launcher that has since exited, as long as the launcher was seen while running - is excluded on every path: pinning, restore, emergency restore and recovery. The game's known process tree is kept for as long as a listed game runs, so pausing/resuming, *Emergency restore* and A/B runs never forget it. An app you add to Games while it is pinned is not touched until that game session ends; saving the Games list waits for a pinning pass in progress, so nothing is changed under the old list afterwards. *Emergency restore* processes a pending crash journal before resetting anything to all cores. Priority is restored before affinity, so an interrupted restore can always be finished by recovery. A crash journal that cannot be read or checked right now is kept (never deleted) and pinning waits until it is processed. A failed or incomplete process snapshot is treated as an error instead of "these processes exited". Pin, restore and recovery never run at the same time. The `%ProgramData%\X3DCorePinner` folder is refused if it is a junction or link. Dual-CCD X3D detection now requires exactly one CCD with V-Cache (>= 96 MB L3) and one without, with separate CPU masks; the all-cores mask comes from the real cache layout. Uninstall cleanup no longer touches apps or data of an instance that did not exit in time. The Frame analysis A/B run takes exclusive control of protection (Pause is blocked until it finishes) and reports clearly if protection could not be put back.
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
