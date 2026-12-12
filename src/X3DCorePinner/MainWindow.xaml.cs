// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using X3DCorePinner.Core;
using X3DCorePinner.Services;

namespace X3DCorePinner
{
    public partial class MainWindow : Window
    {
        private readonly App _app = App.Instance;
        private readonly DispatcherTimer _timer;
        private readonly ObservableCollection<CcdRow> _ccdRows = new();
        private CcdMonitor? _monitor;
        private bool _loadingSettings;
        private bool _closeHintShown;
        private int _tickCount;
        private bool _faBusy;
        private IReadOnlyList<double>? _faFrameTimes;

        public MainWindow()
        {
            InitializeComponent();

            SourceInitialized += (_, _) => NativeWindow.UseDarkTitleBar(this);
            Closing += MainWindow_Closing;
            IsVisibleChanged += (_, _) => { if (IsVisible) _timer?.Start(); else _timer?.Stop(); };
            Closed += (_, _) =>
            {
                _timer?.Stop();
                _monitor?.Dispose();
                Log.Written -= OnLogWritten;
            };

            // CPU / CCD rows
            foreach (var c in _app.Topology.Ccds) _ccdRows.Add(new CcdRow(c, FindBrush(c.IsVCache ? "AccentBrush" : "FreqBrush")));
            CcdList.ItemsSource = _ccdRows;
            _monitor = new CcdMonitor(_app.Topology);
            if (_monitor.Error != null) Log.Warn($"Live CCD monitor unavailable: {_monitor.Error}");

            HeaderCpu.Text = _app.Topology.CpuName;
            CpuName.Text = _app.Topology.CpuName;
            CpuTopo.Text = _app.Topology.IsDualCcdX3D
                ? $"V-Cache CCD: CPUs {_app.Topology.VCacheCcd!.CpuRange} ({_app.Topology.VCacheCcd.L3SizeMB} MB L3)  |  " +
                  $"Frequency CCD: CPUs {_app.Topology.FrequencyCcd!.CpuRange} ({_app.Topology.FrequencyCcd.L3SizeMB} MB L3)"
                : _app.Topology.Summary;

            // Logs
            TxtLog.Text = string.Join(Environment.NewLine, Log.GetRecent().Select(e => e.ToString()));
            TxtLog.ScrollToEnd();
            Log.Written += OnLogWritten;

            // About
            AboutVersion.Text = $"Version {AppInfo.Version}  |  by {AppInfo.Author}  |  MIT License" +
                                (AppInfo.IsPortable ? "  |  portable mode" : "");
            RepoLink.NavigateUri = new Uri(AppInfo.RepoUrl);
            RepoLinkText.Text = AppInfo.RepoUrl.Replace("https://", "");

            LoadSettingsToUi();
            RefreshLists();
            RefreshProfiles();
            RefreshHistory();
            RefreshAll();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => OnTick();
            _timer.Start();
        }

        // =================================================================== helpers

        private Brush FindBrush(string key) => (Brush)FindResource(key);

        /// <summary>Absolute path - never resolve explorer.exe from the app folder or PATH.</summary>
        private static string ExplorerPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        private static void OpenFolder(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(ExplorerPath, $"\"{dir}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not open {dir}: {ex.Message}");
            }
        }

        /// <summary>True if a process with this exe name runs (one Toolhelp snapshot, no handles).</summary>
        private static bool IsRunning(ProcessSnapshot snap, string exe) => snap.HasAny(exe);

        private static ProcessSnapshot TakeSnapshot() => new ProcessSnapshot(WindowsProcessSource.Instance.Snapshot());

        private static List<string> RunningExeNames()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id <= 4) continue;
                        if (PinningEngine.ProtectedNames.Contains(p.ProcessName)) continue;
                        names.Add(p.ProcessName.ToLowerInvariant() + ".exe");
                    }
                    catch { }
                }
            }
            return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // =================================================================== refresh

        /// <summary>Re-render status, buttons and session info from the engine state.</summary>
        public void RefreshAll()
        {
            var topo = _app.Topology;
            var state = _app.Engine.State;
            string freq = topo.FrequencyCcd?.CpuRange ?? "-";
            string vc = topo.VCacheCcd?.CpuRange ?? "-";

            switch (state)
            {
                case EngineState.Protecting:
                    StatusTitle.Text = $"Protecting {_app.Engine.CurrentGame}";
                    StatusDetail.Text = $"Background apps are running on CPUs {freq} (frequency CCD). The V-Cache CCD (CPUs {vc}) is left to the game.";
                    StatusPillText.Text = "Protecting";
                    StatusDot.Fill = FindBrush("OkBrush");
                    break;
                case EngineState.Watching:
                    StatusTitle.Text = "Watching for games";
                    StatusDetail.Text = $"{_app.Config.Games.Count} games in your list. Protection starts automatically when one launches and stops when it closes.";
                    StatusPillText.Text = "Watching";
                    StatusDot.Fill = FindBrush("AccentBrush");
                    break;
                case EngineState.Paused:
                    StatusTitle.Text = "Protection paused";
                    StatusDetail.Text = "Background apps are not being moved. Resume to protect your games again.";
                    StatusPillText.Text = "Paused";
                    StatusDot.Fill = FindBrush("WarnBrush");
                    break;
                default:
                    StatusTitle.Text = topo.PinningNotNeeded ? "Pinning is not needed on this CPU" : "This CPU is not a dual-CCD X3D";
                    StatusDetail.Text = topo.Summary + " Diagnostics and frame analysis still work.";
                    StatusPillText.Text = topo.PinningNotNeeded ? "Not needed" : "Not supported";
                    StatusDot.Fill = FindBrush("SubTextBrush");
                    break;
            }

            bool supported = state != EngineState.Unsupported;
            BtnToggle.IsEnabled = supported;
            BtnRestore.IsEnabled = supported;
            BtnToggle.Content = state == EngineState.Paused ? "Resume protection" : "Pause protection";
            BtnFaAb.IsEnabled = supported && !_faBusy;

            RefreshDriverBanner();
            RecoveryBanner.Visibility = _app.RecoveryMessage != null ? Visibility.Visible : Visibility.Collapsed;
            RecoveryBannerText.Text = _app.RecoveryMessage ?? "";
            RefreshSession();
            RefreshPinned();
        }

        private void BtnDismissRecovery_Click(object sender, RoutedEventArgs e)
        {
            _app.RecoveryMessage = null;
            RefreshAll();
        }

        /// <summary>Show the V-Cache driver warning only while protecting and the frequency CCD is not being parked.</summary>
        private void RefreshDriverBanner()
        {
            var health = _app.DriverHealth;
            bool show = _app.Engine.State == EngineState.Protecting && health.Status == DriverHealthStatus.NotParking;
            DriverBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) return;
            string parked = health.FrequencyParkedPct is double p ? $"{p:0}%" : "rarely";
            DriverBannerText.Text =
                $"While {_app.Engine.CurrentGame} runs, the frequency CCD is parked only {parked} of the time. AMD's driver normally parks it so the game " +
                "stays on the V-Cache CCD. Check Diagnostics: Balanced power plan, Game Mode on, AMD 3D V-Cache driver running. Background apps are still being pinned.";
        }

        private void BtnOpenDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            Nav.SelectedIndex = 3;
            if (AuditList.Items.Count == 0) BtnAudit_Click(sender, e);
        }

        private void RefreshSession()
        {
            var game = _app.Engine.CurrentGame;
            if (game != null)
            {
                var dur = DateTime.Now - _app.Engine.SessionStart;
                SessGame.Text = game;
                SessTime.Text = dur.TotalHours >= 1 ? $"{(int)dur.TotalHours}h {dur.Minutes:00}m" : $"{dur.Minutes}m {dur.Seconds:00}s";
            }
            else
            {
                SessGame.Text = "-";
                SessTime.Text = "-";
            }
        }

        private void RefreshPinned()
        {
            var rows = _app.Engine.GetPinned().Select(p => new PinnedRow(p)).ToList();
            SessPinned.Text = rows.Count.ToString();
            GridPinned.ItemsSource = rows;
        }

        private void RefreshLists()
        {
            LstGames.ItemsSource = _app.Config.Games.ToList();
            LstApps.ItemsSource = _app.Config.BackgroundApps.ToList();
        }

        private void RefreshRunning()
        {
            var running = RunningExeNames();
            LstRunningGames.ItemsSource = running.Where(n => !_app.Config.Games.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            LstRunningApps.ItemsSource = running.Where(n => !_app.Config.BackgroundApps.Contains(n, StringComparer.OrdinalIgnoreCase)
                                                        && !_app.Config.Games.Contains(n, StringComparer.OrdinalIgnoreCase)
                                                        && !PinningEngine.IsProtected(n)).ToList();
        }

        private void OnTick()
        {
            _tickCount++;
            var sample = _monitor?.Sample();
            if (sample != null)
            {
                foreach (var row in _ccdRows)
                {
                    var load = sample.Ccds.FirstOrDefault(l => l.Ccd.Index == row.Index);
                    if (load != null) row.Update(load.AvgUtilPct, load.ParkedPct);
                }
            }
            RefreshSession();
            if (_tickCount % 3 == 0)
            {
                RefreshPinned();
                RefreshDriverBanner();
            }
        }

        // =================================================================== settings

        private void LoadSettingsToUi()
        {
            _loadingSettings = true;
            try
            {
                ChkNotify.IsChecked = _app.Config.Notifications;
                ChkLowerPrio.IsChecked = _app.Config.LowerPriority;
                ChkCloseToTray.IsChecked = _app.Config.CloseToTray;
                ChkUpdates.IsChecked = _app.Config.CheckForUpdates;
                ChkHotkey.IsChecked = _app.Config.GlobalHotkey;
                TxtInterval.Text = _app.Config.IntervalSeconds.ToString();
                bool installed = false;
                try { installed = StartupTask.IsInstalled(); } catch { }
                ChkStartup.IsChecked = installed;
            }
            finally
            {
                _loadingSettings = false;
            }
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            _app.Config.Notifications = ChkNotify.IsChecked == true;
            _app.Config.LowerPriority = ChkLowerPrio.IsChecked == true;
            _app.Config.CloseToTray = ChkCloseToTray.IsChecked == true;
            _app.Config.CheckForUpdates = ChkUpdates.IsChecked == true;
            bool hotkey = ChkHotkey.IsChecked == true;
            if (hotkey != _app.Config.GlobalHotkey)
            {
                _app.Config.GlobalHotkey = hotkey;
                _app.ApplyHotkey(hotkey);
            }
            _app.SaveConfig();
        }

        private void ChkStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            bool want = ChkStartup.IsChecked == true;
            bool ok;
            string msg;
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                ok = want ? StartupTask.Install(out msg) : StartupTask.Uninstall(out msg);
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (!ok) MessageBox.Show(this, msg, AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            LoadSettingsToUi();
        }

        private void TxtInterval_LostFocus(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(TxtInterval.Text.Trim(), out int s))
            {
                _app.Config.IntervalSeconds = Math.Clamp(s, 2, 60);
                _app.SaveConfig();
            }
            TxtInterval.Text = _app.Config.IntervalSeconds.ToString();
        }

        // =================================================================== dashboard buttons

        private void BtnToggle_Click(object sender, RoutedEventArgs e)
        {
            Mouse.OverrideCursor = Cursors.Wait;
            try { _app.ToggleProtection(); }
            finally { Mouse.OverrideCursor = null; }
            RefreshAll();
        }

        private void BtnRestore_Click(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show(this,
                "Restore background apps now?\n\nApps X3D Core Pinner moved are put back exactly as they were. Other listed apps that are still limited to the frequency CCD (for example after a crash) go back to all cores. The game, everything it started and apps with any other affinity are not touched.\n\nIf a game is running, protection re-applies on the next check unless you pause it first.",
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            var (exact, swept) = _app.EmergencyRestore();
            int left = _app.Engine.PendingRestoreCount;
            MessageBox.Show(this,
                $"{exact} app(s) restored to their original cores.\n{swept} other listed app(s) set back to all cores." +
                (left > 0 ? $"\n{left} app(s) could not be restored yet (in use by the game or access denied); they are retried automatically." : ""),
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshAll();
        }

        // =================================================================== games

        private void AddGames(IEnumerable<string> names)
        {
            int added = 0;
            foreach (var raw in names)
            {
                string n = AppConfig.NormalizeExe(raw);
                if (n.Length <= 4) continue;
                if (_app.Config.Games.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
                _app.Config.Games.Add(n);
                _app.Config.BackgroundApps.RemoveAll(a => a.Equals(n, StringComparison.OrdinalIgnoreCase));
                added++;
            }
            if (added == 0) return;
            _app.SaveConfig();
            RefreshLists();
            RefreshRunning();
            RefreshAll();
        }

        private void BtnAddGame_Click(object sender, RoutedEventArgs e)
        {
            AddGames(new[] { TxtGame.Text });
            TxtGame.Clear();
        }

        private void TxtGame_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnAddGame_Click(sender, e);
        }

        private void BtnRemoveGame_Click(object sender, RoutedEventArgs e)
        {
            var sel = LstGames.SelectedItems.Cast<string>().ToList();
            if (sel.Count == 0) return;
            _app.Config.Games.RemoveAll(g => sel.Contains(g, StringComparer.OrdinalIgnoreCase));
            _app.SaveConfig();
            RefreshLists();
            RefreshAll();
        }

        private void BtnResetGames_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Replace your game list with the default list?", AppInfo.ProductName,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _app.Config.Games = AppConfig.DefaultGames.ToList();
            _app.SaveConfig();
            RefreshLists();
            RefreshAll();
        }

        private void BtnAddRunningGame_Click(object sender, RoutedEventArgs e) =>
            AddGames(LstRunningGames.SelectedItems.Cast<string>().ToList());

        // =================================================================== background apps

        private void AddApps(IEnumerable<string> names)
        {
            int added = 0;
            var skipped = new List<string>();
            foreach (var raw in names)
            {
                string n = AppConfig.NormalizeExe(raw);
                if (n.Length <= 4) continue;
                string bare = Path.GetFileNameWithoutExtension(n);
                if (PinningEngine.IsProtected(bare) || _app.Config.Games.Contains(n, StringComparer.OrdinalIgnoreCase))
                {
                    skipped.Add(n);
                    continue;
                }
                if (_app.Config.BackgroundApps.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
                _app.Config.BackgroundApps.Add(n);
                added++;
            }
            if (skipped.Count > 0)
                MessageBox.Show(this,
                    "Skipped (system, security, anti-cheat or one of your games):\n\n" + string.Join("\n", skipped),
                    AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            if (added == 0) return;
            _app.SaveConfig();
            RefreshLists();
            RefreshRunning();
        }

        private void BtnAddApp_Click(object sender, RoutedEventArgs e)
        {
            AddApps(new[] { TxtApp.Text });
            TxtApp.Clear();
        }

        private void TxtApp_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnAddApp_Click(sender, e);
        }

        private void BtnRemoveApp_Click(object sender, RoutedEventArgs e)
        {
            var sel = LstApps.SelectedItems.Cast<string>().ToList();
            if (sel.Count == 0) return;
            _app.Config.BackgroundApps.RemoveAll(a => sel.Contains(a, StringComparer.OrdinalIgnoreCase));
            _app.SaveConfig();
            RefreshLists();
            RefreshRunning();
        }

        private void BtnResetApps_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "Replace your background app list with the default list?", AppInfo.ProductName,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _app.Config.BackgroundApps = AppConfig.DefaultBackgroundApps.ToList();
            _app.SaveConfig();
            RefreshLists();
            RefreshRunning();
        }

        private void BtnAddRunningApp_Click(object sender, RoutedEventArgs e) =>
            AddApps(LstRunningApps.SelectedItems.Cast<string>().ToList());

        private void BtnRefreshRunning_Click(object sender, RoutedEventArgs e) => RefreshRunning();

        private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged bubbles up from inner ListBoxes/DataGrids - only react to the nav itself.
            if (!IsLoaded || !ReferenceEquals(e.OriginalSource, Nav)) return;
            if (Nav.SelectedIndex is 1 or 2 && LstRunningGames.Items.Count == 0) RefreshRunning();
            if (Nav.SelectedIndex == 1) RefreshProfiles();          // #10
            if (Nav.SelectedIndex == 4)
            {
                if (string.IsNullOrWhiteSpace(TxtFaGame.Text)) DetectGameForCapture();
                RefreshFaHistory();
            }
            if (Nav.SelectedIndex == 5) RefreshHistory();           // #9 (History tab)
        }

        // =================================================================== diagnostics

        private async void BtnAudit_Click(object sender, RoutedEventArgs e)
        {
            BtnAudit.IsEnabled = false;
            BtnAudit.Content = "Running...";
            try
            {
                var topo = _app.Topology;
                var lastCapture = FrameResults.LoadRecent(AppInfo.ReportsDir, 1).FirstOrDefault();
                var items = await Task.Run(() => SystemAudit.Run(topo, lastCapture));
                AuditList.ItemsSource = items.Select(i => new AuditRow(i, FindBrush(i.Status switch
                {
                    AuditStatus.Ok => "OkBrush",
                    AuditStatus.Warn => "WarnBrush",
                    AuditStatus.Fail => "FailBrush",
                    _ => "InfoBrush"
                }))).ToList();
                Log.Info($"System audit: {items.Count(i => i.Status == AuditStatus.Fail)} fail, {items.Count(i => i.Status == AuditStatus.Warn)} warn.");
            }
            catch (Exception ex)
            {
                Log.Error($"Audit failed: {ex.Message}");
            }
            finally
            {
                BtnAudit.IsEnabled = true;
                BtnAudit.Content = "Run audit";
            }
        }

        private async void BtnTopCpu_Click(object sender, RoutedEventArgs e)
        {
            BtnTopCpu.IsEnabled = false;
            BtnTopCpu.Content = "Sampling...";
            try
            {
                GridTopCpu.ItemsSource = await ProcessCpuSampler.SampleAsync(_app.Config, TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                Log.Error($"CPU sample failed: {ex.Message}");
            }
            finally
            {
                BtnTopCpu.IsEnabled = true;
                BtnTopCpu.Content = "Sample 5 seconds";
            }
        }

        // =================================================================== frame analysis

        private void DetectGameForCapture()
        {
            var snap = TakeSnapshot();
            var g = _app.Config.Games.FirstOrDefault(x => IsRunning(snap, x));
            if (g != null) TxtFaGame.Text = g;
        }

        private void BtnFaDetect_Click(object sender, RoutedEventArgs e)
        {
            DetectGameForCapture();
            if (string.IsNullOrWhiteSpace(TxtFaGame.Text))
                FaProgress.Text = "None of your listed games is running. Start the game, or type its exe name.";
        }

        /// <summary>Validate the game / seconds inputs. Returns false (with a message) if a capture cannot start.</summary>
        private bool TryGetCaptureInputs(out string game, out int seconds)
        {
            game = AppConfig.NormalizeExe(TxtFaGame.Text);
            if (!int.TryParse(TxtFaSeconds.Text.Trim(), out seconds)) seconds = 60;
            seconds = Math.Clamp(seconds, 10, 600);
            TxtFaSeconds.Text = seconds.ToString();
            if (game.Length <= 4)
            {
                FaProgress.Text = "Enter the game's exe name (for example cod.exe) or press Detect.";
                return false;
            }
            if (!IsRunning(TakeSnapshot(), game))
            {
                FaProgress.Text = $"{game} is not running. Start the game and get into a match first.";
                return false;
            }
            return true;
        }

        private void SetFaBusy(bool busy)
        {
            _faBusy = busy;
            BtnFaCapture.IsEnabled = !busy;
            BtnFaAb.IsEnabled = !busy && _app.Engine.State != EngineState.Unsupported;
        }

        /// <summary>One PresentMon capture + analysis; the result is saved as JSON next to the CSV.</summary>
        private async Task<(FrameStats Stats, FrameResult Result, string Csv, string? Json)> CaptureOnceAsync(
            string game, int seconds, string label, bool? protectionOn, IProgress<string> progress, Func<string?>? validate = null)
        {
            string pm = await PresentMonService.EnsureAsync(progress, CancellationToken.None);
            string csv = await PresentMonService.CaptureAsync(pm, game, seconds, progress, CancellationToken.None);
            progress.Report("Analyzing...");
            var stats = await Task.Run(() => PresentMonService.Analyze(csv));
            // Check the conditions BEFORE publishing a labelled result.
            if (validate?.Invoke() is string invalid)
            {
                Log.Warn($"Frame analysis {game} [{label}] discarded: {invalid} (CSV kept: {csv})");
                throw new InvalidOperationException(invalid);
            }
            var result = FrameResult.From(stats, game, label, protectionOn, csv, DateTime.Now);
            string? json = FrameResults.Save(result, csv);
            Log.Ok($"Frame analysis {game} [{label}]: avg {stats.AvgFps} FPS, 1% low {stats.OnePercentLowFps}, 0.1% low {stats.PointOneLowFps}, {stats.Bottleneck}");
            return (stats, result, csv, json);
        }

        private bool? CurrentProtectionOn() => _app.Engine.State switch
        {
            EngineState.Protecting => true,
            EngineState.Unsupported => null,
            _ => false
        };

        private async void BtnFaCapture_Click(object sender, RoutedEventArgs e)
        {
            if (_faBusy) return;
            if (!TryGetCaptureInputs(out string game, out int seconds)) return;

            SetFaBusy(true);
            var progress = new Progress<string>(s => FaProgress.Text = s);
            try
            {
                bool? on = CurrentProtectionOn();
                string label = on switch { true => "Protection on", false => "Protection off", _ => "Capture" };
                var (stats, _, csv, json) = await CaptureOnceAsync(game, seconds, label, on, progress);
                ShowFrameStats(stats);
                FaProgress.Text = json != null
                    ? $"Done. {stats.Frames:N0} frames analyzed. CSV and JSON saved to {csv}"
                    : $"Done. {stats.Frames:N0} frames analyzed. CSV saved to {csv}; the JSON result could not be saved (see log), so it will not appear in Recent captures.";
            }
            catch (Exception ex)
            {
                FaProgress.Text = "Frame analysis failed: " + ex.Message;
                Log.Error($"Frame analysis failed: {ex}");
            }
            finally
            {
                SetFaBusy(false);
                RefreshFaHistory();
            }
        }

        /// <summary>
        /// A/B run: capture with protection paused (A), then with protection on (B), and compare.
        /// The original protection state is always restored, also when a capture fails.
        /// </summary>
        private async void BtnFaAb_Click(object sender, RoutedEventArgs e)
        {
            if (_faBusy) return;
            if (_app.Engine.State == EngineState.Unsupported)
            {
                FaProgress.Text = "A/B comparison needs a dual-CCD X3D CPU (protection cannot run on this CPU).";
                return;
            }
            if (!TryGetCaptureInputs(out string game, out int seconds)) return;
            if (!_app.Config.Games.Contains(game, StringComparer.OrdinalIgnoreCase))
            {
                FaProgress.Text = $"{game} is not in your Games list, so protection would not start for it. Add it on the Games page first.";
                return;
            }
            var answer = MessageBox.Show(this,
                $"A/B comparison for {game}:\n\n" +
                $"  A: protection paused, {seconds} s capture\n" +
                $"  B: protection on, {seconds} s capture\n\n" +
                $"Total about {2 * seconds + 15} seconds. Go back to the game after pressing OK and play the same kind of scene for both captures " +
                "(same map and mode). Protection is put back the way it was at the end.",
                AppInfo.ProductName, MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (answer != MessageBoxResult.OK) return;

            if (_app.ExclusiveOperation != null) return;
            bool wasRunning = _app.Engine.IsActive;
            int emergencyGen = _app.EmergencyGeneration;
            _app.ExclusiveOperation = "A frame-analysis A/B run";
            SetFaBusy(true);
            FaAbResults.Visibility = Visibility.Collapsed;
            var progress = new Progress<string>(s => FaProgress.Text = s);
            var stepA = new Progress<string>(s => FaProgress.Text = "A (protection off): " + s);
            var stepB = new Progress<string>(s => FaProgress.Text = "B (protection on): " + s);
            try
            {
                // ---- A: protection off
                if (_app.Engine.IsActive || _app.Engine.IsRunning)
                {
                    FaProgress.Text = "A (protection off): pausing protection and restoring background apps...";
                    bool stopped = await Task.Run(() => _app.Engine.Stop());
                    if (!stopped) throw new InvalidOperationException("Protection did not pause in time, so capture A would not be a clean 'off' measurement.");
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                if (_app.Engine.PendingRestoreCount > 0 || _app.Engine.HasUnresolvedJournal)
                    throw new InvalidOperationException("Some apps could not be restored yet (or the crash journal is still being processed), so capture A would not be a clean 'off' measurement.");
                string? CheckA() =>
                    _app.Engine.IsRunning || _app.Engine.IsActive ? "Protection was turned on during capture A, so A is not a clean 'off' measurement."
                    : _app.EmergencyGeneration != emergencyGen ? "An emergency restore ran during the A/B run."
                    : null;
                var a = await CaptureOnceAsync(game, seconds, "A: protection off", false, stepA, CheckA);

                // ---- B: protection on
                FaProgress.Text = "B (protection on): starting protection...";
                if (!_app.Engine.IsRunning) _app.Engine.Start();
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (_app.Engine.State != EngineState.Protecting && DateTime.UtcNow < deadline)
                    await Task.Delay(500);
                if (_app.Engine.State != EngineState.Protecting)
                    throw new InvalidOperationException($"Protection did not start for {game}. Is the game still running?");
                await Task.Delay(TimeSpan.FromSeconds(5)); // let pinned apps settle on the frequency CCD
                DateTime sessionB = _app.Engine.SessionStart;
                string? CheckB() =>
                    _app.Engine.State != EngineState.Protecting ? "Protection stopped during capture B, so B is not a clean 'on' measurement."
                    : _app.Engine.SessionStart != sessionB || !string.Equals(_app.Engine.CurrentGame, game, StringComparison.OrdinalIgnoreCase)
                        ? "The game session changed during capture B."
                    : _app.EmergencyGeneration != emergencyGen ? "An emergency restore ran during the A/B run, so B is not a clean 'on' measurement."
                    : null;
                var b = await CaptureOnceAsync(game, seconds, "B: protection on", true, stepB, CheckB);
                ShowFrameStats(b.Stats);
                ShowComparison(a.Result, b.Result);
                FaProgress.Text = a.Json != null && b.Json != null
                    ? "A/B comparison done. Both captures are saved in the reports folder."
                    : "A/B comparison done. Note: at least one JSON result could not be saved (see log); the CSV files are in the reports folder.";
            }
            catch (Exception ex)
            {
                FaProgress.Text = "A/B comparison failed: " + ex.Message;
                Log.Error($"A/B comparison failed: {ex}");
            }
            finally
            {
                // Put protection back exactly as the user had it.
                string? restoreProblem = null;
                try
                {
                    // IsActive = the user's intended state (a start queued behind a slow pause counts as on).
                    if (wasRunning && !_app.Engine.IsActive) _app.Engine.Start();
                    else if (!wasRunning && _app.Engine.IsActive)
                    {
                        if (!await Task.Run(() => _app.Engine.Stop())) restoreProblem = "protection is still pausing (apps are being restored)";
                    }
                    if (_app.Engine.IsActive != wasRunning && restoreProblem == null)
                        restoreProblem = wasRunning ? "protection could not be turned back on" : "protection could not be paused again";
                    else if (wasRunning && _app.Engine.State == EngineState.Paused)
                        FaProgress.Text += "  Protection turns back on as soon as the earlier pause finishes.";
                }
                catch (Exception ex) { restoreProblem = ex.Message; }
                if (restoreProblem != null)
                {
                    Log.Error($"Could not put protection back the way it was after A/B: {restoreProblem}");
                    FaProgress.Text += $"  WARNING: could not put protection back the way it was ({restoreProblem}) - check the Dashboard.";
                }
                _app.ExclusiveOperation = null;
                SetFaBusy(false);
                RefreshAll();
                RefreshFaHistory();
            }
        }

        private void ShowComparison(FrameResult a, FrameResult b)
        {
            var rows = FrameResults.Compare(a, b).Select(r => new AbRow(r, FindBrush(r.Verdict switch
            {
                "better" => "OkBrush",
                "worse" => "FailBrush",
                _ => "SubTextBrush"
            }))).ToList();
            FaAbList.ItemsSource = rows;
            string Pct(string metric) =>
                rows.FirstOrDefault(r => r.Metric == metric)?.DeltaText ?? "n/a";
            FaAbSummary.Text = $"{a.Game}: with protection on, average FPS {Pct("Average FPS")}, 1% low {Pct("1% low")}, 0.1% low {Pct("0.1% low")} " +
                               $"(A {a.CapturedAt:HH:mm}, B {b.CapturedAt:HH:mm}). Present mode: A {a.MainPresentMode} ({a.MainPresentModePct}%), B {b.MainPresentMode} ({b.MainPresentModePct}%)." +
                               (FrameResults.PresentModeChange(a, b) is string warn ? "  " + warn : "");
            FaAbResults.Visibility = Visibility.Visible;
        }

        private void ShowFrameStats(FrameStats s)
        {
            FaResults.Visibility = Visibility.Visible;
            FaFps.Text = s.AvgFps.ToString("0.0");
            FaLow.Text = s.OnePercentLowFps.ToString("0.0");
            FaLow01.Text = s.PointOneLowFps > 0 ? s.PointOneLowFps.ToString("0.0") : "n/a";
            FaLowsDef.Text = FrameStats.LowsDefinition;
            FaFrame.Text = $"{s.AvgFrameMs:0.00} ms";
            FaCpu.Text = s.AvgCpuBusyMs.HasValue ? $"{s.AvgCpuBusyMs:0.00} ms" : "n/a";
            FaGpu.Text = s.AvgGpuBusyMs.HasValue ? $"{s.AvgGpuBusyMs:0.00} ms" : "n/a";
            FaLat.Text = s.AvgLatencyMs.HasValue ? $"{s.AvgLatencyMs:0.0} ms" : "n/a";
            FaBottleneck.Text = s.Bottleneck;
            FaVerdict.Text = s.PresentVerdict;
            FaModes.Text = string.Join("   |   ", s.PresentModes.Select(m => $"{m.Mode}: {m.SharePct}%"));
            _faFrameTimes = s.FrameTimesMs;
            // Draw after layout so the canvas has its real width.
            Dispatcher.InvokeAsync(DrawFrameGraph, DispatcherPriority.Loaded);
        }

        private void FaGraph_SizeChanged(object sender, SizeChangedEventArgs e) => DrawFrameGraph();

        /// <summary>Frame-time line graph: worst frame per pixel column, average line, y-axis capped so one hitch does not flatten the rest.</summary>
        private void DrawFrameGraph()
        {
            FaGraph.Children.Clear();
            var frames = _faFrameTimes;
            double w = FaGraph.ActualWidth, h = FaGraph.ActualHeight;
            if (frames == null || frames.Count < 2 || w < 20 || h < 20)
            {
                FaGraphCaption.Text = "";
                return;
            }

            var pts = FrameResults.DownsampleMax(frames, Math.Max(2, (int)w));
            double avg = frames.Average();
            var sorted = frames.OrderBy(v => v).ToList();
            double p999 = PresentMonService.Percentile(sorted, 0.999);
            double max = sorted[^1];
            double yMax = Math.Max(avg * 2, p999 * 1.25);   // spikes above this are drawn at the top edge
            double Y(double ms) => h - 4 - Math.Min(ms, yMax) / yMax * (h - 8);

            var line = new System.Windows.Shapes.Polyline { Stroke = FindBrush("AccentBrush"), StrokeThickness = 1.2 };
            for (int i = 0; i < pts.Count; i++)
                line.Points.Add(new Point(i * (w - 1) / Math.Max(1, pts.Count - 1), Y(pts[i])));
            FaGraph.Children.Add(line);

            var avgLine = new System.Windows.Shapes.Line
            {
                X1 = 0, X2 = w, Y1 = Y(avg), Y2 = Y(avg),
                Stroke = FindBrush("OkBrush"), StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 4 }
            };
            FaGraph.Children.Add(avgLine);

            FaGraphCaption.Text = $"{frames.Count:N0} frames  |  average {avg:0.00} ms (dashed)  |  worst {max:0.0} ms  |  scale 0-{yMax:0.0} ms" +
                                  (max > yMax ? "  |  taller spikes are clipped at the top" : "");
        }

        private void RefreshFaHistory()
        {
            var recent = FrameResults.LoadRecent(AppInfo.ReportsDir, 10);
            FaHistory.ItemsSource = recent.Select(r =>
                $"{r.CapturedAt:yyyy-MM-dd HH:mm}  {r.Game,-24} {r.Label,-20} {r.AvgFps,7:0.0} avg  {r.OnePercentLowFps,7:0.0} 1%  {r.PointOneLowFps,7:0.0} 0.1%").ToList();
            FaHistoryEmpty.Visibility = recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnOpenReports_Click(object sender, RoutedEventArgs e) => OpenFolder(AppInfo.ReportsDir);

        // =================================================================== logs / about

        private void OnLogWritten(LogEntry entry)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (TxtLog.LineCount > 3000)
                    TxtLog.Text = string.Join(Environment.NewLine, Log.GetRecent().TakeLast(1500).Select(x => x.ToString()));
                else
                    TxtLog.AppendText((TxtLog.Text.Length > 0 ? Environment.NewLine : "") + entry);
                TxtLog.ScrollToEnd();
            });
        }

        private void BtnOpenLogs_Click(object sender, RoutedEventArgs e) => OpenFolder(AppInfo.LogDir);

        private void BtnOpenData_Click(object sender, RoutedEventArgs e) => OpenFolder(AppInfo.ConfigDir);

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                // Through explorer.exe so the browser opens un-elevated in the user's session.
                Process.Start(new ProcessStartInfo(ExplorerPath, e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not open link: {ex.Message}");
            }
            e.Handled = true;
        }

        // =================================================================== closing

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_app.IsExiting) return;

            e.Cancel = true;
            if (_app.Config.CloseToTray)
            {
                Hide();
                if (!_closeHintShown && _app.Config.Notifications)
                {
                    _closeHintShown = true;
                    _app.Tray.Notify("Still running in the tray",
                        "X3D Core Pinner keeps protecting your games. Right-click the tray icon to exit.");
                }
            }
            else
            {
                Dispatcher.InvokeAsync(_app.ExitApp);
            }
        }

        // =================================================================== v1.3 features

        private IReadOnlyList<GameSuggestion> _suggestions = Array.Empty<GameSuggestion>();

        private void BtnScanLibraries_Click(object sender, RoutedEventArgs e)
        {
            ScanStatus.Text = "Scanning...";
            GridSuggestions.IsEnabled = false;
            Task.Run(() =>
            {
                var found = GameLibraryScanner.Scan();
                Dispatcher.InvokeAsync(() =>
                {
                    _suggestions = found;
                    GridSuggestions.ItemsSource = found.Select(g => new SuggestionRow(g)).ToList();
                    GridSuggestions.IsEnabled = true;
                    ScanStatus.Text = found.Count == 0
                        ? "No installed games found in Steam or Epic libraries."
                        : $"{found.Count} game(s) found. Select and add the ones you play.";
                });
            });
        }

        private void BtnAddSuggested_Click(object sender, RoutedEventArgs e)
        {
            var rows = GridSuggestions.SelectedItems.Cast<SuggestionRow>().ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, "Select the games you want to add first.", AppInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var names = rows.Where(r => !string.IsNullOrWhiteSpace(r.Suggestion.BestExe))
                            .Select(r => r.Suggestion.BestExe).ToList();
            var skipped = rows.Count - names.Count;
            if (names.Count == 0)
            {
                MessageBox.Show(this, "The selected games have no detected executable. Add them manually by exe name.",
                    AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            AddGames(names);
            _app.SaveConfig();
            RefreshLists();
            ScanStatus.Text = $"Added {names.Count} game(s)." + (skipped > 0 ? $" {skipped} had no detected exe." : "");
        }

        private void BtnAddProfile_Click(object sender, RoutedEventArgs e)
        {
            if (LstGames.SelectedItem is not string game)
            {
                MessageBox.Show(this, "Select a game in the Games list first.", AppInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var cfg = _app.Config;
            string exe = AppConfig.NormalizeExe(game);
            if (cfg.ProfileFor(exe) == null)
                cfg.Profiles.Add(new GameProfile { Exe = exe });
            cfg.Normalize();
            _app.SaveConfig();
            RefreshProfiles();
        }

        private void BtnRemoveProfile_Click(object sender, RoutedEventArgs e)
        {
            if (GridProfiles.SelectedItem is not ProfileRow row) return;
            _app.Config.Profiles.RemoveAll(pr => string.Equals(pr.Exe, row.Exe, StringComparison.OrdinalIgnoreCase));
            _app.SaveConfig();
            RefreshProfiles();
        }

        private void GridProfiles_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.EditAction != DataGridEditAction.Commit) return;
            if (e.Row.Item is not ProfileRow row) return;
            // Read the edited values from the row after the binding pushes them.
            Dispatcher.BeginInvoke(() =>
            {
                var cfg = _app.Config;
                var prof = cfg.ProfileFor(row.Exe) ?? new GameProfile { Exe = row.Exe };
                prof.Protect = row.Protect;
                prof.LowerPriority = row.LowerPriorityText switch
                {
                    "On" => true,
                    "Off" => false,
                    _ => null
                };
                prof.AddApps = SplitList(row.AddAppsText);
                prof.RemoveApps = SplitList(row.RemoveAppsText);
                if (cfg.ProfileFor(prof.Exe) == null) cfg.Profiles.Add(prof);
                cfg.Normalize();
                _app.SaveConfig();
                RefreshProfiles();
            }, DispatcherPriority.Background);
        }

        private static List<string> SplitList(string text) =>
            (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(AppConfig.NormalizeExe).Where(n => n.Length > 4).ToList();

        private void RefreshProfiles()
        {
            var rows = _app.Config.Profiles
                .Select(pr => new ProfileRow(pr))
                .OrderBy(r => r.Exe, StringComparer.OrdinalIgnoreCase)
                .ToList();
            GridProfiles.ItemsSource = rows;
        }

        private void BtnRefreshHistory_Click(object sender, RoutedEventArgs e) => RefreshHistory();

        private void RefreshHistory()
        {
            var sessions = _app.SessionHistory.Load(200);
            var captures = FrameResults.LoadRecent(AppInfo.ReportsDir, 100);
            var rows = sessions.Select(s =>
            {
                string capture = "";
                if (captures.Count > 0)
                {
                    // A capture taken during (or right around) the session belongs to it.
                    var match = captures.FirstOrDefault(c =>
                        string.Equals(ProcessNames.StripExe(c.Game), ProcessNames.StripExe(s.Game), StringComparison.OrdinalIgnoreCase) &&
                        c.CapturedAt >= s.Started.AddMinutes(-2) &&
                        c.CapturedAt <= s.Started.AddMinutes(Math.Max(s.DurationMinutes, 1) + 2));
                    if (match != null) capture = $"{match.Label} ({match.CapturedAt:HH:mm}, {match.AvgFps:0} fps)";
                }
                return new HistoryRow(s, capture);
            }).ToList();
            GridHistory.ItemsSource = rows;
            HistoryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnExportConfig_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export settings",
                FileName = "X3DCorePinner-settings.json",
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                File.Copy(AppConfig.FilePath, dlg.FileName, overwrite: true);
                Log.Ok($"Settings exported to {dlg.FileName}");
                MessageBox.Show(this, "Settings exported.", AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log.Error($"Settings export failed: {ex.Message}");
                MessageBox.Show(this, $"Export failed: {ex.Message}", AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnImportConfig_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import settings",
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var imported = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
                    File.ReadAllText(dlg.FileName),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (imported == null || (imported.Games.Count == 0 && imported.BackgroundApps.Count == 0))
                {
                    MessageBox.Show(this, "That file does not contain X3D Core Pinner settings.", AppInfo.ProductName,
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                AppConfig.Migrate(imported);
                imported.Normalize();
                var confirm = MessageBox.Show(this,
                    $"Replace your current settings with the ones from\n{dlg.FileName}?\n\n" +
                    $"{imported.Games.Count} game(s) and {imported.BackgroundApps.Count} background app(s) will be used.",
                    AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;
                _app.Config = imported;
                _app.SaveConfig();
                LoadSettingsToUi();
                RefreshLists();
                RefreshProfiles();
                Log.Ok($"Settings imported from {dlg.FileName}");
            }
            catch (Exception ex)
            {
                Log.Error($"Settings import failed: {ex.Message}");
                MessageBox.Show(this, $"Import failed: {ex.Message}", AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

    }

    // ======================================================================= v1.3 view rows

    public sealed class SuggestionRow
    {
        public SuggestionRow(GameSuggestion g)
        {
            Suggestion = g;
            DisplayName = g.DisplayName;
            Source = g.Source;
            ExeText = g.ExeNames.Count == 0 ? "(none detected)" : string.Join(", ", g.ExeNames);
        }
        public GameSuggestion Suggestion { get; }
        public string DisplayName { get; }
        public string Source { get; }
        public string ExeText { get; }
    }

    public sealed class ProfileRow
    {
        public ProfileRow(GameProfile pr)
        {
            Exe = pr.Exe;
            _protect = pr.Protect;
            _lowerPriorityText = pr.LowerPriority switch { true => "On", false => "Off", _ => "Default" };
            _addAppsText = string.Join(", ", pr.AddApps);
            _removeAppsText = string.Join(", ", pr.RemoveApps);
        }
        private bool _protect;
        private string _lowerPriorityText;
        private string _addAppsText;
        private string _removeAppsText;

        public string Exe { get; }
        public bool Protect { get => _protect; set => _protect = value; }
        public string LowerPriorityText { get => _lowerPriorityText; set => _lowerPriorityText = value; }
        public string AddAppsText { get => _addAppsText; set => _addAppsText = value; }
        public string RemoveAppsText { get => _removeAppsText; set => _removeAppsText = value; }
    }

    public sealed class HistoryRow
    {
        public HistoryRow(SessionRecord s, string capture)
        {
            Game = s.Game;
            StartedText = s.Started.ToString("yyyy-MM-dd HH:mm");
            Duration = s.Duration;
            ProcessesPinned = s.ProcessesPinned;
            ProcessesRestored = s.ProcessesRestored;
            CaptureText = capture;
        }
        public string Game { get; }
        public string StartedText { get; }
        public string Duration { get; }
        public int ProcessesPinned { get; }
        public int ProcessesRestored { get; }
        public string CaptureText { get; }
    }

    // ======================================================================= view rows

    /// <summary>Live load row for one CCD on the dashboard.</summary>
    public sealed class CcdRow : INotifyPropertyChanged
    {
        private double _util;
        private string _valueText = "-";

        public CcdRow(CcdInfo ccd, Brush brush)
        {
            Index = ccd.Index;
            Label = $"{ccd.Label}  (CPUs {ccd.CpuRange}, {ccd.L3SizeMB} MB L3)";
            Brush = brush;
        }

        public int Index { get; }
        public string Label { get; }
        public Brush Brush { get; }

        public double Util
        {
            get => _util;
            private set { _util = value; OnChanged(nameof(Util)); }
        }

        public string ValueText
        {
            get => _valueText;
            private set { _valueText = value; OnChanged(nameof(ValueText)); }
        }

        public void Update(double util, double? parkedPct)
        {
            Util = Math.Clamp(util, 0, 100);
            ValueText = parkedPct.HasValue
                ? $"{util:0}% load  |  {parkedPct:0}% parked"
                : $"{util:0}% load";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class PinnedRow
    {
        public PinnedRow(PinnedProcess p)
        {
            Name = p.Name;
            Pid = p.Pid;
            OriginalMaskHex = $"0x{p.OriginalMask:X}";
            PriorityLowered = p.PriorityLowered ? "Yes" : "No";
            PinnedAtText = p.PinnedAt.ToString("HH:mm:ss");
        }

        public string Name { get; }
        public int Pid { get; }
        public string OriginalMaskHex { get; }
        public string PriorityLowered { get; }
        public string PinnedAtText { get; }
    }

    /// <summary>One row of the A/B comparison table.</summary>
    public sealed class AbRow
    {
        public AbRow(FrameDelta d, Brush brush)
        {
            Metric = d.Metric;
            string fmt = d.Unit == "fps" ? "0.0" : "0.00";
            AText = d.A is double a ? $"{a.ToString(fmt)} {d.Unit}" : "n/a";
            BText = d.B is double b ? $"{b.ToString(fmt)} {d.Unit}" : "n/a";
            DeltaText = d.DeltaPct is double p ? $"{(p >= 0 ? "+" : "")}{p:0.0}%"
                      : d.Delta is double dd ? $"{(dd >= 0 ? "+" : "")}{dd.ToString(fmt)} {d.Unit}" : "n/a";
            Verdict = d.Verdict;
            Brush = brush;
        }

        public string Metric { get; }
        public string AText { get; }
        public string BText { get; }
        public string DeltaText { get; }
        public string Verdict { get; }
        public Brush Brush { get; }
    }

    public sealed class AuditRow
    {
        public AuditRow(AuditItem item, Brush brush)
        {
            Name = item.Name;
            Detail = item.Detail;
            Fix = item.Fix;
            Brush = brush;
            StatusText = item.Status.ToString().ToUpperInvariant();
            FixVisibility = string.IsNullOrWhiteSpace(item.Fix) ? Visibility.Collapsed : Visibility.Visible;
        }

        public string Name { get; }
        public string Detail { get; }
        public string Fix { get; }
        public Brush Brush { get; }
        public string StatusText { get; }
        public Visibility FixVisibility { get; }
    }
}
