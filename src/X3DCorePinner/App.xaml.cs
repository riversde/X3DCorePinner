// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using X3DCorePinner.Core;
using X3DCorePinner.Services;

namespace X3DCorePinner
{
    public partial class App : Application
    {
        private const string MutexName = CommandLine.MutexName;
        private const string ShowEventName = CommandLine.ShowEventName;
        private const string ExitEventName = CommandLine.ExitEventName;

        private Mutex? _mutex;
        // Cross-process ownership of process changes and the crash journal (#22). Held for the
        // app's lifetime; null if a headless command held it too long at startup.
        private OwnershipLock? _ownership;
        private EventWaitHandle? _showEvent;
        private EventWaitHandle? _exitEvent;
        private EventWaitHandle? _restoreEvent;
        private Thread? _showListener;
        private global::X3DCorePinner.MainWindow? _window;
        private bool _exiting;
        // #42: Windows is signing out / shutting down (set in OnSessionEnding, cleared if it is cancelled).
        private volatile bool _sessionEnding;
        private bool _resumeAfterCancelledSessionEnd;
        private HwndSource? _sessionSource;

        // CI smoke test (--smoke-test [--ui-language=en|es]): normal startup, open every tab, exit.
        // Exit code 0 = the UI loaded; 3 = a UI exception occurred (logged, no dialog that could hang CI).
        private bool _smoke;
        private string? _smokeLanguage;
        private volatile bool _smokeFailed;
        private int _smokeExitCode;
        private bool _healthNotified;

        public static App Instance => (App)Current;

        public AppConfig Config { get; set; } = AppConfig.CreateDefault();
        public CpuTopology Topology { get; private set; } = new CpuTopology();
        public PinningEngine Engine { get; private set; } = null!;
        public DriverHealthWatcher DriverHealth { get; private set; } = null!;

        /// <summary>#9: persisted game-session history (JSON lines with retention).</summary>
        public SessionLog SessionHistory { get; private set; } = null!;
        private volatile int _historyRetentionDays = 30;

        // #18: global hotkey (Ctrl+Alt+P) on a hidden message-only window, so it works in tray mode too.
        private HwndSource? _hotkeySource;
        private const int HotkeyId = 0xB001;
        private const uint MOD_CONTROL = 0x0002, MOD_ALT = 0x0001;
        private const int VK_P = 0x50;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        /// <summary>Set while an operation needs exclusive control of protection (Frame analysis A/B run).</summary>
        /// <summary>String key of the running exclusive operation (e.g. "Op_Ab_Run"); null when none.</summary>
        public string? ExclusiveOperation { get; set; }

        /// <summary>Result of crash recovery at this start, shown on the dashboard until dismissed (null = none).</summary>
        public string? RecoveryMessage { get; set; }
        public TrayService Tray { get; private set; } = null!;
        /// <summary>
        /// True while the app is closing for good (ExitApp / OnExit) or Windows is ending the session.
        /// Flows that would turn protection back on (A/B test) check this and leave it alone (#42).
        /// </summary>
        public bool IsExiting => _exiting || _sessionEnding;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // ---- headless installer / script commands (no UI, no single-instance lock)
            int? exitCode = CommandLine.TryRun(e.Args);
            if (exitCode.HasValue)
            {
                Shutdown(exitCode.Value);
                return;
            }

            // ---- single instance: a second launch just brings the first window up
            _mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                try
                {
                    using var ev = EventWaitHandle.OpenExisting(ShowEventName);
                    ev.Set();
                }
                catch { }
                _mutex.Dispose();
                _mutex = null;
                Shutdown();
                return;
            }
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
            _restoreEvent = new EventWaitHandle(false, EventResetMode.AutoReset, CommandLine.RestoreEventName);
            _showListener = new Thread(ShowListenerLoop) { IsBackground = true, Name = "ShowListener" };
            _showListener.Start();

            _smoke = e.Args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
            _smokeLanguage = e.Args.FirstOrDefault(a => a.StartsWith("--ui-language=", StringComparison.OrdinalIgnoreCase))
                                   ?.Substring("--ui-language=".Length).Trim().ToLowerInvariant();
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Log.Error($"Unhandled exception: {args.ExceptionObject}");

            // ---- core
            Log.Directory = AppInfo.LogDir;
            Log.Info($"{AppInfo.ProductName} {AppInfo.Version} starting{(AppInfo.IsPortable ? " (portable mode)" : "")}.");
            Config = AppConfig.Load();
            Log.Prune(Config.LogRetentionDays);
            ApplyUiLanguage();

            Topology = CpuTopology.Detect();
            if (Topology.DetectionError != null) Log.Error($"CPU topology detection failed: {Topology.DetectionError}");
            Log.Info(Topology.Summary);

            // #9: session history lives next to the logs; retention from the config.
            SessionHistory = new SessionLog(System.IO.Path.Combine(AppInfo.LocalDir, "history.jsonl"));
            _historyRetentionDays = Config.SessionRetentionDays;

            // The pin journal (admin-only %ProgramData%) lets a later start undo pins left by a crash.
            // #8: WMI process-start notifications pin listed apps the moment they start; the
            // polling tick stays the backstop. Null-safe: the watcher logs and stays silent on failure.
            Engine = new PinningEngine(Topology, Config.Clone(), journal: PinJournal.CreateDefault(),
                startSource: new WmiProcessStartSource());
            Engine.SessionStarted += s => Dispatcher.InvokeAsync(() => OnSessionStarted(s));
            Engine.SessionEnded += s =>
            {
                // #9: persist on the engine thread, not via the dispatcher: a session that ends while
                // the app shuts down must still be recorded (a queued UI callback can be discarded).
                try { SessionHistory.Append(s, _historyRetentionDays); }
                catch (Exception ex) { Log.Warn($"Session history append failed: {ex.Message}"); }
                Dispatcher.InvokeAsync(() => OnSessionEnded(s));
            };
            Engine.StateChanged += st => Dispatcher.InvokeAsync(() => OnEngineStateChanged(st));

            // V-Cache driver health: is the frequency CCD parked while the game runs?
            DriverHealth = new DriverHealthWatcher(Topology);
            DriverHealth.StatusChanged += st => Dispatcher.InvokeAsync(() => OnDriverHealthChanged(st));

            // ---- tray
            Tray = new TrayService();
            Tray.OpenRequested += ShowMainWindow;
            Tray.ToggleRequested += ToggleProtection;
            Tray.RestoreRequested += () => EmergencyRestore();
            Tray.AddForegroundGameRequested += AddForegroundGameAsGame;
            Tray.ExitRequested += ExitApp;

            // ---- ownership: wait for a running --restore-all / --cleanup to finish first
            _ownership = OwnershipLock.TryAcquire(TimeSpan.FromSeconds(60));
            if (_ownership == null)
                Log.Error("Another X3D Core Pinner command kept the process-change lock for over 60 s. Protection, recovery and Emergency restore stay off until it is released (they retry when used).");

            // ---- crash recovery: restore apps a previous run left on the frequency CCD
            int recovered = 0;
            try { if (_ownership != null) recovered = Engine.RecoverFromJournal(); }
            catch (Exception ex) { Log.Error($"Crash recovery failed: {ex.Message}"); }
            if (recovered > 0)
            {
                RecoveryMessage = Ui.L("Recovery_Message", recovered, DateTime.Now);
                if (Config.Notifications)
                {
                    // Show it once the tray icon is registered and the message loop runs - a balloon
                    // requested during startup can be dropped by the shell.
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        Tray.Notify(Ui.L("Restored_after_an_unexpected_exit"),
                            Ui.L("Notif_Restored_Body", recovered));
                    };
                    timer.Start();
                }
            }

            // ---- autostart task follows the exe if the portable folder was moved
            try
            {
                if (StartupTask.NeedsRepair() && StartupTask.Install(out _))
                    Log.Info("Start-with-Windows task updated to the new app location.");
            }
            catch (Exception ex) { Log.Warn($"Startup task check failed: {ex.Message}"); }

            if (Config.EngineEnabled && _ownership != null) Engine.Start();
            OnEngineStateChanged(Engine.State);

            // #18: global hotkey to pause / resume protection.
            ApplyHotkey(Config.GlobalHotkey);

            // #42: learn when a sign-out / shutdown is cancelled (WM_ENDSESSION with FALSE).
            CreateSessionWatcher();

            // #17: opt-in update check - notify only, never downloads. Off by default.
            if (Config.CheckForUpdates) _ = CheckForUpdatesAsync();

            if (_smoke)
            {
                // Scheduled BEFORE the window is created, so a crash in the constructor still ends the run.
                Dispatcher.InvokeAsync(RunSmokeTestAsync, DispatcherPriority.ApplicationIdle);
                ShowMainWindow();
                return;
            }

            bool startInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            if (startInTray)
            {
                // Only announce protection that is really running (owner + loop started).
                if (Config.Notifications && _ownership != null && Engine.IsRunning)
                    Tray.Notify(Ui.L("Notif_Protection_Active"),
                        Ui.L("Notif_Protection_Active_Body", Config.Games.Count, Topology.FrequencyCcd?.CpuRange ?? "-"));
            }
            else
            {
                ShowMainWindow();
            }
        }

        /// <summary>
        /// #11: tray action "Add the current foreground app as a game". Confirms with the user
        /// before anything is added - no automatic list changes.
        /// </summary>
        private void AddForegroundGameAsGame()
        {
            if (!ForegroundApp.TryGetProcessName(out string proc))
            {
                Tray.Notify(AppInfo.ProductName, Ui.L("Msg_FG_No_Foreground"));
                return;
            }
            string exe = proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? proc : proc + ".exe";
            exe = exe.ToLowerInvariant();
            var answer = MessageBox.Show(
                Ui.L("Msg_FG_Add_Confirm", exe),
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            if (Config.Games.Contains(exe, StringComparer.OrdinalIgnoreCase))
            {
                Tray.Notify(AppInfo.ProductName, Ui.L("Msg_FG_Already", exe));
                return;
            }
            Config.Games.Add(exe);
            Config.BackgroundApps.RemoveAll(a => a.Equals(exe, StringComparison.OrdinalIgnoreCase));
            Config.Normalize();
            SaveConfig();
            Log.Ok($"Added {exe} as a game from the foreground app.");
            Tray.Notify(AppInfo.ProductName, Ui.L("Msg_FG_Added", exe));
            _window?.RefreshAll();
        }

        /// <summary>
        /// #16: pick the UI language. Config.UiLanguage: "auto" (default) follows the Windows
        /// display language (Spanish when it is es-*), "en" / "es" force it. English strings are
        /// the fallback layer, so a missing Spanish key still shows readable English.
        /// </summary>
        private void ApplyUiLanguage()
        {
            try
            {
                string lang = (_smoke && !string.IsNullOrEmpty(_smokeLanguage) ? _smokeLanguage : Config.UiLanguage ?? "auto").Trim().ToLowerInvariant();
                if (lang is not ("en" or "es"))
                {
                    var culture = System.Globalization.CultureInfo.CurrentUICulture;
                    lang = culture.TwoLetterISOLanguageName == "es" ? "es" : "en";
                }
                Log.Info($"UI language: {lang} (config: {Config.UiLanguage ?? "auto"}, Windows: {System.Globalization.CultureInfo.CurrentUICulture.Name}).");

                // English first, on its own: it is the fallback for every key.
                Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/X3DCorePinner;component/Resources/Strings.en.xaml", UriKind.Relative)
                });
                if (lang == "es")
                {
                    // Optional overlay: a later merged dictionary wins per key; a key missing here
                    // still resolves to English, and a failed load leaves the English layer in place.
                    try
                    {
                        Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("/X3DCorePinner;component/Resources/Strings.es.xaml", UriKind.Relative)
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"Spanish UI strings could not be loaded, using English: {ex.Message}");
                    }
                }

                // #30: the core library (audit rows, CPU description, import reasons) translates
                // through CoreText. Give it a frozen copy of the merged strings: a plain dictionary
                // is safe to read from any thread, unlike the WPF resource lookup.
                var strings = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var dict in Resources.MergedDictionaries)
                    foreach (var key in dict.Keys)
                        if (key is string k && dict[k] is string v) strings[k] = v;   // later dictionary wins
                CoreText.Lookup = k => strings.TryGetValue(k, out var v) ? v : null;
            }
            catch (Exception ex)
            {
                Log.Error($"UI strings could not be loaded: {ex.Message}");
            }
        }

        /// <summary>#17: one HTTPS GET to the GitHub releases API; tray notification when a newer release exists.</summary>
        private async Task CheckForUpdatesAsync()
        {
            try
            {
                var info = await UpdateChecker.CheckAsync();
                if (info == null) return;   // offline / API changed: silent by design
                if (info.UpdateAvailable)
                {
                    Log.Ok(info.Message);
                    if (Config.Notifications)
                        Tray.Notify(Ui.L("Notif_Update_Available"), Ui.L("Notif_Update_Body", info.LatestVersion, AppInfo.Version, info.ReleaseUrl));
                }
                else
                {
                    Log.Info("Update check: " + info.Message);
                }
            }
            catch (Exception ex)
            {
                Log.Info($"Update check skipped ({ex.Message}).");
            }
        }

        /// <summary>#18: register / unregister the Ctrl+Alt+P pause-resume hotkey. Safe to call repeatedly.</summary>
        public void ApplyHotkey(bool enable)
        {
            try
            {
                if (_hotkeySource != null)
                {
                    UnregisterHotKey(_hotkeySource.Handle, HotkeyId);
                    _hotkeySource.RemoveHook(WndProc);
                    _hotkeySource.Dispose();
                    _hotkeySource = null;
                }
                if (!enable) return;
                var parameters = new HwndSourceParameters("X3DCorePinnerHotkey")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = 0   // message-only: no visible window, receives WM_HOTKEY
                };
                _hotkeySource = new HwndSource(parameters);
                _hotkeySource.AddHook(WndProc);
                if (!RegisterHotKey(_hotkeySource.Handle, HotkeyId, MOD_CONTROL | MOD_ALT, VK_P))
                {
                    Log.Warn("Ctrl+Alt+P hotkey could not be registered (another app owns it). Pausing stays available from the tray and Dashboard.");
                    _hotkeySource.RemoveHook(WndProc);
                    _hotkeySource.Dispose();
                    _hotkeySource = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Hotkey setup failed: {ex.Message}");
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                Dispatcher.InvokeAsync(ToggleProtection);
            }
            return IntPtr.Zero;
        }

        /// <summary>Waits for "show window" (second launch) or "exit" (installer --shutdown) signals.</summary>
        private void ShowListenerLoop()
        {
            while (_showEvent != null && _exitEvent != null && _restoreEvent != null)
            {
                try
                {
                    int which = WaitHandle.WaitAny(new WaitHandle[] { _showEvent, _exitEvent, _restoreEvent });
                    if (_exiting) return;
                    if (which == 0)
                    {
                        Dispatcher.InvokeAsync(ShowMainWindow);
                    }
                    else if (which == 2)
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            Log.Info("Emergency restore requested from the command line.");
                            EmergencyRestore();
                        });
                    }
                    else
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            Log.Info("Exit requested by installer/command line.");
                            ExitApp();
                        });
                        return;
                    }
                }
                catch
                {
                    return; // handles closed during exit
                }
            }
        }

        public void ShowMainWindow()
        {
            if (_exiting) return;
            if (_window == null)
            {
                _window = new global::X3DCorePinner.MainWindow();
                _window.Closed += (_, _) => _window = null;
            }
            _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
            _window.Topmost = true;   // bring to front reliably
            _window.Topmost = false;
            _window.Focus();
        }

        /// <summary>Incremented by every emergency restore; an A/B run compares it to detect one.</summary>
        public int EmergencyGeneration { get; private set; }

        /// <summary>Emergency restore from the tray, the window or the command line.</summary>
        public (int Exact, int Swept) EmergencyRestore()
        {
            if (!EnsureOwnership()) return (0, 0);
            EmergencyGeneration++;
            var r = Engine.RestoreAllByName();
            _window?.RefreshAll();
            return r;
        }

        /// <summary>
        /// True if this instance owns process changes (retries once without waiting) and the crash
        /// journal was processed. Every path that starts protection or changes processes calls it.
        /// </summary>
        public bool EnsureOwnership()
        {
            if (_ownership != null) return true;
            _ownership = OwnershipLock.TryAcquire(TimeSpan.Zero);
            if (_ownership == null)
            {
                Tray.Notify(AppInfo.ProductName, Ui.L("Notif_Ownership_Busy"));
                return false;
            }
            try { Engine.RecoverFromJournal(); } catch (Exception ex) { Log.Error($"Crash recovery failed: {ex.Message}"); }
            return true;
        }

        public void ToggleProtection()
        {
            if (Engine.State == EngineState.Unsupported) return;
            if (!Engine.IsActive && !EnsureOwnership()) return;
            if (ExclusiveOperation != null)
            {
                Tray.Notify(AppInfo.ProductName, Ui.L("Notif_Exclusive_Running", Ui.L(ExclusiveOperation)));
                return;
            }
            if (Engine.IsActive)
            {
                if (!Engine.Stop())
                    Tray.Notify(AppInfo.ProductName, Ui.L("Notif_Pause_Slow"));
                Config.EngineEnabled = false;
            }
            else
            {
                Engine.Start();
                Config.EngineEnabled = true;
            }
            Config.Save();
            OnEngineStateChanged(Engine.State);
        }

        public void SaveConfig()
        {
            Config.Save();
            PublishConfig(Config);
        }

        /// <summary>
        /// Make an (already saved) configuration live: engine lists/profiles and the session-history
        /// retention used by the engine-thread append (F5a). Does not save.
        /// </summary>
        public void PublishConfig(AppConfig cfg)
        {
            Config = cfg;
            _historyRetentionDays = cfg.SessionRetentionDays;
            Engine.UpdateConfig(cfg.Clone());
        }

        private void OnSessionStarted(SessionInfo s)
        {
            _healthNotified = false;
            DriverHealth.Start();
            if (Config.Notifications)
                Tray.Notify(Ui.L("Notif_Game_Protected"),
                    Ui.L("Notif_Game_Protected_Body", s.Game, s.ProcessesPinned, Topology.FrequencyCcd?.CpuRange ?? "-"));
            _window?.RefreshAll();
        }

        private void OnSessionEnded(SessionInfo s)
        {
            DriverHealth.Stop();
            if (Config.Notifications)
                Tray.Notify(Ui.L("Notif_Session_Ended"),
                    Ui.L("Notif_Session_Ended_Body", s.Game, Math.Round(s.Duration.TotalMinutes), s.ProcessesRestored));
            _window?.RefreshAll();
        }

        private void OnDriverHealthChanged(DriverHealthStatus st)
        {
            // Ignore a verdict that arrives after the session ended or the status moved on.
            bool current = Engine.State == EngineState.Protecting && DriverHealth.Status == st;
            if (current && st == DriverHealthStatus.NotParking && !_healthNotified && Config.Notifications)
            {
                _healthNotified = true; // once per session - parking can flap while alt-tabbing
                Tray.Notify(Ui.L("Notif_Driver_Check"), Ui.L("Notif_Driver_Check_Body"));
            }
            _window?.RefreshAll();
        }

        private void OnEngineStateChanged(EngineState st)
        {
            string text = st switch
            {
                EngineState.Protecting => $"{AppInfo.ProductName} - protecting {Engine.CurrentGame}",
                EngineState.Watching => $"{AppInfo.ProductName} - watching for games",
                EngineState.Paused => $"{AppInfo.ProductName} - paused",
                _ => Topology.PinningNotNeeded
                    ? $"{AppInfo.ProductName} - pinning not needed on this CPU"
                    : $"{AppInfo.ProductName} - CPU not supported"
            };
            Tray.SetStatus(text, paused: st == EngineState.Paused, supported: st != EngineState.Unsupported);
            _window?.RefreshAll();
        }

        private async Task RunSmokeTestAsync()
        {
            try
            {
                await Task.Delay(1500);
                if (_window == null) throw new InvalidOperationException("the main window was not created");
                await _window.SmokeVisitAllTabsAsync();
                await Task.Delay(500);

                // The version shown in About / the log comes from the core assembly: it must match the app.
                string uiVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?";
                if (AppInfo.Version != uiVersion)
                    throw new InvalidOperationException($"version mismatch: core {AppInfo.Version}, app {uiVersion}");
                Log.Info($"SMOKE: version {AppInfo.Version} (core and app match).");

                // #8 on real Windows: the WMI process-start subscription must start (CI runners have no
                // dual-CCD X3D, so the engine never starts it there by itself).
                using (var probe = new WmiProcessStartSource())
                {
                    probe.Start();
                    if (!probe.IsAvailable) throw new InvalidOperationException("WMI process-start subscription could not be started: " + probe.LastError);
                    Log.Info("SMOKE: event-driven pinning source started.");

                    // ... and an event must actually arrive for a process we start ourselves.
                    var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    int target = 0;
                    probe.ProcessStarted += (pid, name) => { if (pid == Volatile.Read(ref target)) seen.TrySetResult(name); };
                    string cmd = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cmd, "/c ping -n 3 127.0.0.1 >nul")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    })!;
                    Volatile.Write(ref target, child.Id);
                    var done = await Task.WhenAny(seen.Task, Task.Delay(TimeSpan.FromSeconds(15)));
                    if (done != seen.Task) throw new InvalidOperationException($"no process-start event arrived for PID {child.Id} within 15 s");
                    Log.Info($"SMOKE: process-start event received for PID {child.Id} ({seen.Task.Result}).");
                }
            }
            catch (Exception ex)
            {
                _smokeFailed = true;
                Log.Error($"SMOKE: {ex}");
            }
            Log.Info(_smokeFailed ? "SMOKE FAIL" : "SMOKE OK");
            // ExitApp() calls Shutdown() (code 0); the smoke result is applied in OnExit instead,
            // because a second Shutdown(code) during shutdown is ignored.
            _smokeExitCode = _smokeFailed ? 3 : 0;
            ExitApp();
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error($"UI error: {e.Exception}");
            if (_smoke)
            {
                _smokeFailed = true;   // no dialog in CI: it would block the run
                e.Handled = true;
                return;
            }
            MessageBox.Show(Ui.L("Msg_Unexpected_Error", e.Exception.Message),
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        public void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            Log.Info("Exiting - restoring all pinned processes.");
            try { _window?.CancelFrameAnalysis(); } catch { }   // #39: no PresentMon left running
            try { Engine?.Stop(); } catch (Exception ex) { Log.Error($"Stop failed: {ex.Message}"); }
            try { DriverHealth?.Dispose(); } catch { }
            try { _window?.Close(); } catch { }
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_smoke) e.ApplicationExitCode = _smokeFailed ? 3 : _smokeExitCode;
            _exiting = true;   // #42: set on this path too (Shutdown() not coming from ExitApp), before cancelling
            try { _window?.CancelFrameAnalysis(); } catch { }
            try { Engine?.Stop(); } catch { }
            try { DriverHealth?.Dispose(); } catch { }
            try { Tray?.Dispose(); } catch { }
            var ev = _showEvent;
            var xv = _exitEvent;
            var rv = _restoreEvent;
            _showEvent = null;
            _exitEvent = null;
            _restoreEvent = null;
            try { ev?.Set(); } catch { }
            try { ev?.Dispose(); xv?.Dispose(); rv?.Dispose(); } catch { }
            try { ApplyHotkey(false); } catch { }
            try { _sessionSource?.RemoveHook(SessionWndProc); _sessionSource?.Dispose(); _sessionSource = null; } catch { }
            try { _ownership?.Dispose(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            _mutex?.Dispose();
            base.OnExit(e);
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            // Windows sign-out / shutdown: restore affinities before processes are killed.
            // #42: mark the shutdown FIRST, so a running A/B test that is cancelled here does not turn
            // protection back on afterwards; stop a running capture (no PresentMon left behind).
            // Config.EngineEnabled is not changed: protection starts as usual at the next sign-in.
            _sessionEnding = true;
            Log.Info($"Windows is ending the session ({e.ReasonSessionEnding}) - stopping any capture and restoring all pinned processes.");
            try { _window?.CancelFrameAnalysis(); } catch { }
            // The user's choice is Config.EngineEnabled (only their toggle/import change it; an A/B test
            // that has protection paused right now does not), so a cancelled sign-out restores THAT.
            _resumeAfterCancelledSessionEnd = Config?.EngineEnabled == true && _ownership != null;
            try { Engine?.Stop(); } catch { }
            base.OnSessionEnding(e);
        }

        // ------------------------------------------------------------------ #42: cancelled sign-out

        /// <summary>
        /// Hidden top-level window (not message-only: WM_QUERYENDSESSION / WM_ENDSESSION go to top-level
        /// windows) that tells us when Windows cancels a sign-out / shutdown, e.g. "Cancel" on the
        /// "these apps are preventing sign-out" screen. WPF raises SessionEnding but has no cancel event.
        /// </summary>
        private void CreateSessionWatcher()
        {
            try
            {
                var parameters = new HwndSourceParameters("X3DCorePinnerSession") { Width = 0, Height = 0, WindowStyle = 0 };
                _sessionSource = new HwndSource(parameters);
                _sessionSource.AddHook(SessionWndProc);
            }
            catch (Exception ex)
            {
                Log.Warn($"Session watcher could not be created: {ex.Message} (a cancelled sign-out then leaves protection paused).");
            }
        }

        private IntPtr SessionWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_ENDSESSION = 0x0016;
            // wParam FALSE = the session is NOT ending after all.
            if (msg == WM_ENDSESSION && wParam == IntPtr.Zero && _sessionEnding)
                Dispatcher.BeginInvoke(new Action(OnSessionEndCancelled));
            return IntPtr.Zero;
        }

        private void OnSessionEndCancelled()
        {
            if (!_sessionEnding || _exiting) return;
            _sessionEnding = false;
            bool resume = _resumeAfterCancelledSessionEnd;
            _resumeAfterCancelledSessionEnd = false;
            Log.Info("The sign-out / shutdown was cancelled - X3D Core Pinner keeps running.");
            if (resume && Engine.State != EngineState.Unsupported)
            {
                Engine.Start();
                Log.Info("Protection turned back on (it was on before the sign-out started).");
            }
            OnEngineStateChanged(Engine.State);
        }
    }
}
