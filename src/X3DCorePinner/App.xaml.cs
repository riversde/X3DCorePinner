// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Linq;
using System.Threading;
using System.Windows;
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
        private bool _healthNotified;

        public static App Instance => (App)Current;

        public AppConfig Config { get; private set; } = AppConfig.CreateDefault();
        public CpuTopology Topology { get; private set; } = new CpuTopology();
        public PinningEngine Engine { get; private set; } = null!;
        public DriverHealthWatcher DriverHealth { get; private set; } = null!;

        /// <summary>Set while an operation needs exclusive control of protection (Frame analysis A/B run).</summary>
        public string? ExclusiveOperation { get; set; }

        /// <summary>Result of crash recovery at this start, shown on the dashboard until dismissed (null = none).</summary>
        public string? RecoveryMessage { get; set; }
        public TrayService Tray { get; private set; } = null!;
        public bool IsExiting => _exiting;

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

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Log.Error($"Unhandled exception: {args.ExceptionObject}");

            // ---- core
            Log.Directory = AppInfo.LogDir;
            Log.Info($"{AppInfo.ProductName} {AppInfo.Version} starting{(AppInfo.IsPortable ? " (portable mode)" : "")}.");
            Config = AppConfig.Load();
            Log.Prune(Config.LogRetentionDays);

            Topology = CpuTopology.Detect();
            if (Topology.DetectionError != null) Log.Error($"CPU topology detection failed: {Topology.DetectionError}");
            Log.Info(Topology.Summary);

            // The pin journal (admin-only %ProgramData%) lets a later start undo pins left by a crash.
            Engine = new PinningEngine(Topology, Config.Clone(), journal: PinJournal.CreateDefault());
            Engine.SessionStarted += s => Dispatcher.InvokeAsync(() => OnSessionStarted(s));
            Engine.SessionEnded += s => Dispatcher.InvokeAsync(() => OnSessionEnded(s));
            Engine.StateChanged += st => Dispatcher.InvokeAsync(() => OnEngineStateChanged(st));

            // V-Cache driver health: is the frequency CCD parked while the game runs?
            DriverHealth = new DriverHealthWatcher(Topology);
            DriverHealth.StatusChanged += st => Dispatcher.InvokeAsync(() => OnDriverHealthChanged(st));

            // ---- tray
            Tray = new TrayService();
            Tray.OpenRequested += ShowMainWindow;
            Tray.ToggleRequested += ToggleProtection;
            Tray.RestoreRequested += () => EmergencyRestore();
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
                RecoveryMessage = $"The previous run did not exit cleanly. {recovered} background app(s) it had moved to the frequency CCD were set back to their original cores at {DateTime.Now:HH:mm}. Details are in the log.";
                if (Config.Notifications)
                {
                    // Show it once the tray icon is registered and the message loop runs - a balloon
                    // requested during startup can be dropped by the shell.
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        Tray.Notify("Restored after an unexpected exit",
                            $"{recovered} background app(s) left on the frequency CCD by the previous run were set back to their original cores.");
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

            bool startInTray = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            if (startInTray)
            {
                if (Config.Notifications && Engine.State != EngineState.Unsupported)
                    Tray.Notify("Protection active", $"Watching {Config.Games.Count} games. Background apps move to CPUs {Topology.FrequencyCcd?.CpuRange} while you play.");
            }
            else
            {
                ShowMainWindow();
            }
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

        /// <summary>True if this instance owns process changes; retries once without waiting.</summary>
        private bool EnsureOwnership()
        {
            if (_ownership != null) return true;
            _ownership = OwnershipLock.TryAcquire(TimeSpan.Zero);
            if (_ownership == null)
            {
                Tray.Notify(AppInfo.ProductName, "Another X3D Core Pinner command is changing apps right now. Try again in a moment.");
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
                Tray.Notify(AppInfo.ProductName, $"{ExclusiveOperation} is running and controls protection right now. Wait for it to finish.");
                return;
            }
            if (Engine.IsActive)
            {
                if (!Engine.Stop())
                    Tray.Notify(AppInfo.ProductName, "Pausing is taking longer than expected (apps are still being restored). Protection stays off and the Dashboard updates when it finishes.");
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
            Engine.UpdateConfig(Config.Clone());
        }

        private void OnSessionStarted(SessionInfo s)
        {
            _healthNotified = false;
            DriverHealth.Start();
            if (Config.Notifications)
                Tray.Notify("Game cores protected",
                    $"{s.Game} detected. {s.ProcessesPinned} background processes moved to CPUs {Topology.FrequencyCcd?.CpuRange}.");
            _window?.RefreshAll();
        }

        private void OnSessionEnded(SessionInfo s)
        {
            DriverHealth.Stop();
            if (Config.Notifications)
                Tray.Notify("Game session ended",
                    $"{s.Game} closed after {Math.Round(s.Duration.TotalMinutes)} min. {s.ProcessesRestored} processes restored to all cores.");
            _window?.RefreshAll();
        }

        private void OnDriverHealthChanged(DriverHealthStatus st)
        {
            // Ignore a verdict that arrives after the session ended or the status moved on.
            bool current = Engine.State == EngineState.Protecting && DriverHealth.Status == st;
            if (current && st == DriverHealthStatus.NotParking && !_healthNotified && Config.Notifications)
            {
                _healthNotified = true; // once per session - parking can flap while alt-tabbing
                Tray.Notify("V-Cache driver check",
                    "The frequency CCD is not being parked while you play, so the game may not be on the V-Cache CCD. Open X3D Core Pinner for details.");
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

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log.Error($"UI error: {e.Exception}");
            MessageBox.Show($"An unexpected error occurred:\n\n{e.Exception.Message}\n\nDetails were written to the log.",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        public void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            Log.Info("Exiting - restoring all pinned processes.");
            try { Engine?.Stop(); } catch (Exception ex) { Log.Error($"Stop failed: {ex.Message}"); }
            try { DriverHealth?.Dispose(); } catch { }
            try { _window?.Close(); } catch { }
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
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
            try { _ownership?.Dispose(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            _mutex?.Dispose();
            base.OnExit(e);
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            // Windows sign-out / shutdown: restore affinities before processes are killed.
            try { Engine?.Stop(); } catch { }
            base.OnSessionEnding(e);
        }
    }
}
