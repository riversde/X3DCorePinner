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
        private CancellationTokenSource? _faCts;   // #39: set while a capture or A/B test runs
        private IReadOnlyList<double>? _faFrameTimes;

        public MainWindow()
        {
            InitializeComponent();
            // Review v1.5 B1: validate pastes into the retention boxes before WPF keeps only the first line.
            DataObject.AddPastingHandler(TxtLogRetention, RetentionBox_Pasting);
            DataObject.AddPastingHandler(TxtHistoryRetention, RetentionBox_Pasting);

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
            _loadingSettings = true;   // populating the list must never count as a user choice
            try
            {
                CmbLanguage.ItemsSource = new[]
                {
                    new ValueChoice("auto", Ui.L("Lang_Auto")),
                    new ValueChoice("en", Ui.L("Lang_English")),
                    new ValueChoice("es", Ui.L("Lang_Spanish"))
                };
            }
            finally { _loadingSettings = false; }
            ColLowerPriority.ItemsSource = new[]
            {
                new ValueChoice("Default", Ui.L("Prio_Default")),
                new ValueChoice("On", Ui.L("Word_On")),
                new ValueChoice("Off", Ui.L("Word_Off"))
            };
            _monitor = new CcdMonitor(_app.Topology);
            if (_monitor.Error != null) Log.Warn($"Live CCD monitor unavailable: {_monitor.Error}");

            HeaderCpu.Text = _app.Topology.CpuName;
            CpuName.Text = _app.Topology.CpuName;
            CpuTopo.Text = _app.Topology.IsDualCcdX3D
                ? Ui.L("Topo_Dual_Line", _app.Topology.VCacheCcd!.CpuRange, _app.Topology.VCacheCcd.L3SizeMB,
                       _app.Topology.FrequencyCcd!.CpuRange, _app.Topology.FrequencyCcd.L3SizeMB)
                : _app.Topology.DisplaySummary;

            // Logs
            TxtLog.Text = string.Join(Environment.NewLine, Log.GetRecent().Select(e => e.ToString()));
            TxtLog.ScrollToEnd();
            Log.Written += OnLogWritten;

            // About
            AboutVersion.Text = Ui.L("About_Version_Line", AppInfo.Version, AppInfo.Author) +
                                (AppInfo.IsPortable ? Ui.L("About_Portable_Suffix") : "");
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

        private static void OpenFolder(string dir)
        {
            try
            {
                // Same absolute-path rule as links (Services/Browser): never a bare explorer.exe.
                string explorer = Browser.ExplorerPath;
                if (!Browser.ExplorerPathIsSafe(explorer))
                {
                    Log.Warn($"Not opening {dir}: the Windows folder could not be determined ({explorer}).");
                    return;
                }
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo(explorer, $"\"{dir}\"") { UseShellExecute = true });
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
                    StatusTitle.Text = Ui.L("Status_Protecting_Title", _app.Engine.CurrentGame ?? "");
                    StatusDetail.Text = Ui.L("Status_Protecting_Detail", freq, vc);
                    StatusPillText.Text = Ui.L("Status_Protecting");
                    StatusDot.Fill = FindBrush("OkBrush");
                    break;
                case EngineState.Watching:
                    StatusTitle.Text = Ui.L("Status_Watching_Title");
                    StatusDetail.Text = Ui.L("Status_Watching_Detail", _app.Config.Games.Count);
                    StatusPillText.Text = Ui.L("Status_Watching_Pill");
                    StatusDot.Fill = FindBrush("AccentBrush");
                    break;
                case EngineState.Paused:
                    StatusTitle.Text = Ui.L("Status_Paused_Title");
                    StatusDetail.Text = Ui.L("Status_Paused_Detail");
                    StatusPillText.Text = Ui.L("Status_Paused_Pill");
                    StatusDot.Fill = FindBrush("WarnBrush");
                    break;
                default:
                    StatusTitle.Text = topo.PinningNotNeeded ? Ui.L("Status_NotNeeded_Title") : Ui.L("Status_NotSupported_Title");
                    StatusDetail.Text = topo.DisplaySummary + Ui.L("Status_Unsupported_Detail_Suffix");
                    StatusPillText.Text = topo.PinningNotNeeded ? Ui.L("Status_NotNeeded_Pill") : Ui.L("Status_NotSupported_Pill");
                    StatusDot.Fill = FindBrush("SubTextBrush");
                    break;
            }

            bool supported = state != EngineState.Unsupported;
            BtnToggle.IsEnabled = supported;
            BtnRestore.IsEnabled = supported;
            BtnToggle.Content = state == EngineState.Paused ? Ui.L("Tray_Resume") : Ui.L("Pause_protection");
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
            string parked = health.FrequencyParkedPct is double p ? $"{p:0}%" : Ui.L("Driver_Rarely");
            DriverBannerText.Text = Ui.L("Driver_Banner", _app.Engine.CurrentGame ?? "", parked);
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
                CmbLanguage.SelectedValue = (_app.Config.UiLanguage ?? "auto").Trim().ToLowerInvariant() switch
                {
                    "en" => "en",
                    "es" => "es",
                    _ => "auto"
                };
                TxtInterval.Text = _app.Config.IntervalSeconds.ToString();
                TxtLogRetention.Text = _app.Config.LogRetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
                TxtHistoryRetention.Text = _app.Config.SessionRetentionDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

        /// <summary>
        /// UI language (auto / en / es). Saved transactionally and applied at the next normal start.
        /// There is deliberately no automatic restart: a fresh instance cannot take over a running
        /// game session safely, and relaunching an elevated exe needs a trusted-location gate
        /// (v1.4 review round 2, R2-B1..B3).
        /// </summary>
        private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings || CmbLanguage.SelectedValue is not string lang) return;
            string current = (_app.Config.UiLanguage ?? "auto").Trim().ToLowerInvariant();
            if (current is not ("en" or "es")) current = "auto";
            if (lang == current) return;

            // Save a copy first; publish it only when it is on disk (R2-F1).
            var updated = _app.Config.Clone();
            updated.UiLanguage = lang;
            if (!updated.TrySave())
            {
                Log.Warn($"UI language {lang} could not be saved; keeping {current}.");
                _loadingSettings = true;
                try { CmbLanguage.SelectedValue = current; }
                finally { _loadingSettings = false; }
                MessageBox.Show(this, Ui.L("Msg_Language_Save_Failed"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _app.PublishConfig(updated);
            Log.Info($"UI language set to {lang} (applies at the next start).");
            MessageBox.Show(this, Ui.L("Msg_Language_Next_Start"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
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

        /// <summary>
        /// #36: log / session-history retention. Saved on a copy and published only when it is on
        /// disk (same rule as the language). Invalid input keeps the saved value. Nothing is deleted
        /// here: old logs go at the next start, old sessions when the next session is recorded.
        /// </summary>
        private void RetentionBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            var box = (TextBox)sender;
            string? pasted = e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText, true)
                ? e.SourceDataObject.GetData(DataFormats.UnicodeText, true) as string
                : null;
            if (!AppConfig.IsAcceptableDaysPaste(box.Text, box.SelectionStart, box.SelectionLength, pasted))
            {
                e.CancelCommand();
                Log.Warn($"Retention paste ignored: not a single plain number ({(box == TxtLogRetention ? "logs" : "session history")}).");
            }
        }

        private void TxtRetention_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_loadingSettings) return;
            bool isLog = ReferenceEquals(sender, TxtLogRetention);
            var box = isLog ? TxtLogRetention : TxtHistoryRetention;
            int current = isLog ? _app.Config.LogRetentionDays : _app.Config.SessionRetentionDays;
            bool ok = isLog
                ? AppConfig.TryParseDays(box.Text, AppConfig.LogRetentionMin, AppConfig.LogRetentionMax, out int days)
                : AppConfig.TryParseDays(box.Text, AppConfig.SessionRetentionMin, AppConfig.SessionRetentionMax, out days);
            if (ok && days != current && !isLog && current == 0)
            {
                // Keep-all -> a finite period deletes older sessions at the next recorded session: confirm.
                var answer = MessageBox.Show(this, Ui.L("Msg_History_Limit_Confirm", days), AppInfo.ProductName,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
                if (answer != MessageBoxResult.OK) ok = false;
            }
            if (ok && days != current)
            {
                var updated = _app.Config.Clone();
                if (isLog) updated.LogRetentionDays = days; else updated.SessionRetentionDays = days;
                if (updated.TrySave())
                {
                    _app.PublishConfig(updated);
                    current = days;
                    Log.Info(isLog ? $"Log retention set to {days} days." : $"Session-history retention set to {days} days{(days == 0 ? " (keep all)" : "")}.");
                }
                else
                {
                    Log.Warn($"{(isLog ? "Log" : "Session-history")} retention {days} could not be saved; keeping {current}.");
                    MessageBox.Show(this, Ui.L("Msg_Settings_Save_Failed"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            box.Text = current.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
                Ui.L("Msg_Restore_Confirm"),
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r != MessageBoxResult.Yes) return;
            var (exact, swept) = _app.EmergencyRestore();
            int left = _app.Engine.PendingRestoreCount;
            MessageBox.Show(this,
                Ui.L("Msg_Restore_Result", exact) + "\n" + Ui.L("Msg_Restore_Swept", swept) +
                (left > 0 ? "\n" + Ui.L("Msg_Restore_Left", left) : ""),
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
            if (MessageBox.Show(this, Ui.L("Msg_Reset_Games"), AppInfo.ProductName,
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
                    Ui.L("Msg_Skipped") + "\n\n" + string.Join("\n", skipped),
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
            if (MessageBox.Show(this, Ui.L("Msg_Reset_Apps"), AppInfo.ProductName,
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
            BtnAudit.Content = Ui.L("Btn_Running");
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
                BtnAudit.Content = Ui.L("Run_audit");
            }
        }

        private async void BtnTopCpu_Click(object sender, RoutedEventArgs e)
        {
            BtnTopCpu.IsEnabled = false;
            BtnTopCpu.Content = Ui.L("Btn_Sampling");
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
                BtnTopCpu.Content = Ui.L("Sample_5_seconds");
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
                FaProgress.Text = Ui.L("Fa_None_Running");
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
                FaProgress.Text = Ui.L("Fa_Enter_Exe");
                return false;
            }
            if (!IsRunning(TakeSnapshot(), game))
            {
                FaProgress.Text = Ui.L("Fa_Not_Running", game);
                return false;
            }
            return true;
        }

        private void SetFaBusy(bool busy)
        {
            _faBusy = busy;
            // #39: while busy the Capture button is the Stop button (same position, one click).
            BtnFaCapture.IsEnabled = true;
            BtnFaCapture.SetResourceReference(ContentControl.ContentProperty, busy ? "Fa_Stop" : "Start_capture");
            BtnFaAb.IsEnabled = !busy && _app.Engine.State != EngineState.Unsupported;
        }

        /// <summary>#39: Stop button. Kills PresentMon at once; the running flow ends with "stopped".</summary>
        private void RequestFaStop()
        {
            var cts = _faCts;
            if (cts == null || cts.IsCancellationRequested) return;
            Log.Info("Frame analysis: stop requested by the user.");
            BtnFaCapture.IsEnabled = false;   // re-enabled by SetFaBusy(false) when the flow has ended
            FaProgress.Text = Ui.L("Fa_Stopping");
            try { cts.Cancel(); } catch (Exception ex) { Log.Warn($"Frame analysis stop: {ex.Message}"); }
        }

        /// <summary>Called when the app exits: stop a running capture so no PresentMon is left behind.</summary>
        public void CancelFrameAnalysis()
        {
            try { _faCts?.Cancel(); } catch { }
        }

        /// <summary>One PresentMon capture + analysis; the result is saved as JSON next to the CSV.</summary>
        private async Task<(FrameStats Stats, FrameResult Result, string Csv, string? Json)> CaptureOnceAsync(
            string game, int seconds, string label, bool? protectionOn, IProgress<string> progress, CancellationToken ct, Func<string?>? validate = null)
        {
            string pm = await PresentMonService.EnsureAsync(progress, ct);
            string csv = await PresentMonService.CaptureAsync(pm, game, seconds, progress, ct);
            progress.Report(Ui.L("Fa_Analyzing"));
            FrameStats stats;
            try
            {
                stats = await Task.Run(() => PresentMonService.Analyze(csv));
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Stop pressed and the analysis also failed (review S-05): it is a stop, not a failure.
                try { File.Delete(csv); } catch { }
                throw new OperationCanceledException(ct);
            }
            if (ct.IsCancellationRequested)
            {
                // Stopped while analysing (#39): no result, no files.
                try { File.Delete(csv); } catch { }
                throw new OperationCanceledException(ct);
            }
            // Check the conditions BEFORE publishing a labelled result.
            // validate returns a string key (#34: English in the log, UI language on screen).
            if (validate?.Invoke() is string invalidKey)
            {
                Log.Warn($"Frame analysis {game} [{label}] discarded: {Ui.En(invalidKey)} (CSV kept: {csv})");
                throw Ui.Err(invalidKey);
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
            if (_faBusy) { RequestFaStop(); return; }
            if (!TryGetCaptureInputs(out string game, out int seconds)) return;

            var cts = new CancellationTokenSource();
            _faCts = cts;
            var started = DateTime.UtcNow;
            SetFaBusy(true);
            // Progress lines that arrive after Stop must not overwrite "Stopping...".
            var progress = new Progress<string>(s => { if (!cts.IsCancellationRequested) FaProgress.Text = s; });
            try
            {
                bool? on = CurrentProtectionOn();
                string label = on switch { true => "Protection on", false => "Protection off", _ => "Capture" };
                var (stats, _, csv, json) = await CaptureOnceAsync(game, seconds, label, on, progress, cts.Token);
                ShowFrameStats(stats);
                FaProgress.Text = json != null
                    ? Ui.L("Fa_Done_Json", stats.Frames, csv)
                    : Ui.L("Fa_Done_NoJson", stats.Frames, csv);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                FaProgress.Text = Ui.L("Fa_Stopped");
                Log.Info($"Frame analysis stopped by the user after {(DateTime.UtcNow - started).TotalSeconds:0} s ({game}); no result saved.");
            }
            catch (Exception ex)
            {
                FaProgress.Text = Ui.L("Fa_Failed", UserMessageException.DisplayText(ex));
                Log.Error($"Frame analysis failed: {ex}");
            }
            finally
            {
                _faCts = null;
                cts.Dispose();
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
                FaProgress.Text = Ui.L("Ab_Unsupported");
                return;
            }
            if (!TryGetCaptureInputs(out string game, out int seconds)) return;
            if (!_app.Config.Games.Contains(game, StringComparer.OrdinalIgnoreCase))
            {
                FaProgress.Text = Ui.L("Fa_Not_Listed", game);
                return;
            }
            var answer = MessageBox.Show(this,
                Ui.L("Ab_Confirm", game, seconds, 2 * seconds + 15),
                AppInfo.ProductName, MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (answer != MessageBoxResult.OK) return;

            if (_app.ExclusiveOperation != null) return;
            // B needs protection to start: only the owner of process changes may do that, and
            // only after the crash journal was processed (A must start from a clean state).
            if (!_app.EnsureOwnership())
            {
                FaProgress.Text = Ui.L("Ab_No_Ownership");
                return;
            }
            bool wasRunning = _app.Engine.IsActive;
            int emergencyGen = _app.EmergencyGeneration;
            _app.ExclusiveOperation = "Op_Ab_Run";   // a string key; shown through Ui.L (F3)
            var cts = new CancellationTokenSource();
            _faCts = cts;
            var ct = cts.Token;
            var started = DateTime.UtcNow;
            SetFaBusy(true);
            FaAbResults.Visibility = Visibility.Collapsed;
            var stepA = new Progress<string>(s => { if (!ct.IsCancellationRequested) FaProgress.Text = Ui.L("Ab_Step_A", s); });
            var stepB = new Progress<string>(s => { if (!ct.IsCancellationRequested) FaProgress.Text = Ui.L("Ab_Step_B", s); });
            string phase = "A";
            try
            {
                // ---- A: protection off
                if (_app.Engine.IsActive || _app.Engine.IsRunning)
                {
                    FaProgress.Text = Ui.L("Ab_Pausing_A");
                    bool stopped = await Task.Run(() => _app.Engine.Stop());
                    if (!stopped) throw Ui.Err("Ab_Err_NoPause");
                    await Task.Delay(TimeSpan.FromSeconds(3), ct);
                }
                if (_app.Engine.PendingRestoreCount > 0 || _app.Engine.HasUnresolvedJournal)
                    throw Ui.Err("Ab_Err_Pending");
                string? CheckA() =>
                    _app.Engine.IsRunning || _app.Engine.IsActive ? "Ab_Chk_A_On"
                    : _app.EmergencyGeneration != emergencyGen ? "Ab_Chk_Emergency"
                    : null;
                var a = await CaptureOnceAsync(game, seconds, "A: protection off", false, stepA, ct, CheckA);

                // ---- B: protection on
                phase = "B";
                ct.ThrowIfCancellationRequested();
                FaProgress.Text = Ui.L("Ab_Starting_B");
                if (!_app.Engine.IsRunning) _app.Engine.Start();
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (_app.Engine.State != EngineState.Protecting && DateTime.UtcNow < deadline)
                    await Task.Delay(500, ct);
                if (_app.Engine.State != EngineState.Protecting)
                    throw Ui.Err("Ab_Err_NoStart", game);
                await Task.Delay(TimeSpan.FromSeconds(5), ct); // let pinned apps settle on the frequency CCD
                DateTime sessionB = _app.Engine.SessionStart;
                string? CheckB() =>
                    _app.Engine.State != EngineState.Protecting ? "Ab_Chk_B_Stopped"
                    : _app.Engine.SessionStart != sessionB || !string.Equals(_app.Engine.CurrentGame, game, StringComparison.OrdinalIgnoreCase)
                        ? "Ab_Chk_B_Changed"
                    : _app.EmergencyGeneration != emergencyGen ? "Ab_Chk_B_Emergency"
                    : null;
                var b = await CaptureOnceAsync(game, seconds, "B: protection on", true, stepB, ct, CheckB);
                ShowFrameStats(b.Stats);
                ShowComparison(a.Result, b.Result);
                FaProgress.Text = a.Json != null && b.Json != null
                    ? Ui.L("Ab_Done")
                    : Ui.L("Ab_Done_NoJson");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // #39: no comparison. A capture A that already finished stays in Recent captures as a normal capture.
                FaProgress.Text = Ui.L("Ab_Stopped");
                Log.Info($"A/B comparison stopped by the user in phase {phase} after {(DateTime.UtcNow - started).TotalSeconds:0} s ({game}); no comparison made.");
            }
            catch (Exception ex)
            {
                FaProgress.Text = Ui.L("Ab_Failed", UserMessageException.DisplayText(ex));
                Log.Error($"A/B comparison failed: {ex}");
            }
            finally
            {
                // Put protection back exactly as the user had it.
                // restoreProblem is English (log); restoreProblemUi is the same in the UI language (#30).
                string? restoreProblem = null, restoreProblemUi = null;
                // The app is exiting (it cancelled this run and is restoring everything itself):
                // never turn protection back on behind its back.
                if (!_app.IsExiting) try
                {
                    // IsActive = the user's intended state (a start queued behind a slow pause counts as on).
                    if (wasRunning && !_app.Engine.IsActive) _app.Engine.Start();
                    else if (!wasRunning && _app.Engine.IsActive)
                    {
                        if (!await Task.Run(() => _app.Engine.Stop()))
                        {
                            restoreProblem = "protection is still pausing (apps are being restored)";
                            restoreProblemUi = Ui.L("Ab_Problem_Still_Pausing");
                        }
                    }
                    if (_app.Engine.IsActive != wasRunning && restoreProblem == null)
                    {
                        restoreProblem = wasRunning ? "protection could not be turned back on" : "protection could not be paused again";
                        restoreProblemUi = Ui.L(wasRunning ? "Ab_Problem_Not_Resumed" : "Ab_Problem_Not_Paused");
                    }
                    else if (wasRunning && _app.Engine.State == EngineState.Paused)
                        FaProgress.Text += "  " + Ui.L("Ab_Resume_After_Pause");
                }
                catch (Exception ex) { restoreProblem = ex.Message; restoreProblemUi = UserMessageException.DisplayText(ex); }
                if (restoreProblem != null)
                {
                    Log.Error($"Could not put protection back the way it was after A/B: {restoreProblem}");
                    FaProgress.Text += "  " + Ui.L("Ab_Restore_Warning", restoreProblemUi ?? restoreProblem);
                }
                _app.ExclusiveOperation = null;
                _faCts = null;
                cts.Dispose();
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
                rows.FirstOrDefault(r => r.MetricKey == metric)?.DeltaText ?? Ui.L("Word_NA");
            FaAbSummary.Text = Ui.L("Ab_Summary", a.Game, Pct("Average FPS"), Pct("1% low"), Pct("0.1% low"),
                                   a.CapturedAt, b.CapturedAt, a.MainPresentMode, a.MainPresentModePct, b.MainPresentMode, b.MainPresentModePct) +
                               (FrameResults.PresentModeChange(a, b) is string warn ? "  " + warn : "");
            FaAbResults.Visibility = Visibility.Visible;
        }

        private void ShowFrameStats(FrameStats s)
        {
            FaResults.Visibility = Visibility.Visible;
            FaFps.Text = s.AvgFps.ToString("0.0");
            FaLow.Text = s.OnePercentLowFps.ToString("0.0");
            FaLow01.Text = s.PointOneLowFps > 0 ? s.PointOneLowFps.ToString("0.0") : Ui.L("Word_NA");
            FaLowsDef.Text = FrameText.LowsDefinition;
            FaFrame.Text = $"{s.AvgFrameMs:0.00} ms";
            FaCpu.Text = s.AvgCpuBusyMs.HasValue ? $"{s.AvgCpuBusyMs:0.00} ms" : Ui.L("Word_NA");
            FaGpu.Text = s.AvgGpuBusyMs.HasValue ? $"{s.AvgGpuBusyMs:0.00} ms" : Ui.L("Word_NA");
            FaLat.Text = s.AvgLatencyMs.HasValue ? $"{s.AvgLatencyMs:0.0} ms" : Ui.L("Word_NA");
            // #34: the English texts stay in the JSON/log; the screen renders the codes.
            FaBottleneck.Text = FrameText.BottleneckDisplay(s.BottleneckCode, s.GpuBusyPct, s.Bottleneck);
            FaVerdict.Text = FrameText.VerdictDisplay(s.VerdictCode, s.PresentModes.Count > 0 ? s.PresentModes[0].Mode : "", s.PresentVerdict);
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

            FaGraphCaption.Text = Ui.L("Graph_Caption", frames.Count, avg, max, yMax) +
                                  (max > yMax ? Ui.L("Graph_Clipped") : "");
        }

        /// <summary>
        /// Capture labels are stored in the result files in English (they are data, compared and
        /// matched later); translate only the known ones for display (#30).
        /// </summary>
        internal static string CaptureLabelText(string? label) => label switch
        {
            "Protection on" => Ui.L("Fa_Label_On"),
            "Protection off" => Ui.L("Fa_Label_Off"),
            "Capture" => Ui.L("Fa_Label_Capture"),
            "A: protection off" => Ui.L("Fa_Label_A_Off"),
            "B: protection on" => Ui.L("Fa_Label_B_On"),
            _ => label ?? ""
        };

        private void RefreshFaHistory()
        {
            var recent = FrameResults.LoadRecent(AppInfo.ReportsDir, 10);
            FaHistory.ItemsSource = recent.Select(r =>
                Ui.L("Fa_History_Row", r.CapturedAt, r.Game, CaptureLabelText(r.Label), r.AvgFps, r.OnePercentLowFps, r.PointOneLowFps)).ToList();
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
            // Fixed pages only, through explorer.exe so the browser opens un-elevated (Services/Browser).
            Browser.Open(e.Uri.AbsoluteUri);
            e.Handled = true;
        }

        /// <summary>Header pill and About link: opens the Buy Me a Coffee page. Nothing else happens.</summary>
        private void BtnDonate_Click(object sender, RoutedEventArgs e) => Browser.OpenDonatePage();

        private void DonateLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Browser.OpenDonatePage();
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
                    _app.Tray.Notify(Ui.L("Notif_Still_Running_Title"), Ui.L("Notif_Still_Running_Body"));
                }
            }
            else
            {
                Dispatcher.InvokeAsync(_app.ExitApp);
            }
        }

        /// <summary>CI smoke test: select every tab so its content and templates are built, then return to the Dashboard.</summary>
        internal async Task SmokeVisitAllTabsAsync()
        {
            for (int i = 0; i < Nav.Items.Count; i++)
            {
                Nav.SelectedIndex = i;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                UpdateLayout();
                Log.Info($"SMOKE: tab {i} ({(Nav.Items[i] as TabItem)?.Header}) loaded.");
            }
            Nav.SelectedIndex = 0;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

            // Language selector: three choices, showing the saved setting (auto in a fresh CI profile).
            string saved = (_app.Config.UiLanguage ?? "auto").Trim().ToLowerInvariant();
            string expected = saved is "en" or "es" ? saved : "auto";
            if (CmbLanguage.Items.Count != 3 || CmbLanguage.SelectedValue as string != expected)
                throw new InvalidOperationException($"language selector: {CmbLanguage.Items.Count} items, selected '{CmbLanguage.SelectedValue}', expected '{expected}'");
            Log.Info($"SMOKE: language selector shows '{expected}' ({string.Join(" / ", CmbLanguage.Items.Cast<ValueChoice>().Select(c => c.Text))}).");
        }

        // =================================================================== v1.3 features

        private IReadOnlyList<GameSuggestion> _suggestions = Array.Empty<GameSuggestion>();

        private void BtnScanLibraries_Click(object sender, RoutedEventArgs e)
        {
            ScanStatus.Text = Ui.L("Scan_Scanning");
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
                        ? Ui.L("Scan_None")
                        : Ui.L("Scan_Found", found.Count);
                });
            });
        }

        private void BtnAddSuggested_Click(object sender, RoutedEventArgs e)
        {
            var rows = GridSuggestions.SelectedItems.Cast<SuggestionRow>().ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show(this, Ui.L("Msg_Scan_Select_First"), AppInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var names = rows.Where(r => !string.IsNullOrWhiteSpace(r.Suggestion.BestExe))
                            .Select(r => r.Suggestion.BestExe).ToList();
            var skipped = rows.Count - names.Count;
            if (names.Count == 0)
            {
                MessageBox.Show(this, Ui.L("Msg_No_Exe_Detected"), AppInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            AddGames(names);
            _app.SaveConfig();
            RefreshLists();
            ScanStatus.Text = Ui.L("Scan_Added", names.Count) + (skipped > 0 ? $" (+{skipped})" : "");
        }

        private void BtnAddProfile_Click(object sender, RoutedEventArgs e)
        {
            if (LstGames.SelectedItem is not string game)
            {
                MessageBox.Show(this, Ui.L("Msg_Select_Game_First"), AppInfo.ProductName,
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
                    if (match != null) capture = Ui.L("History_Capture", CaptureLabelText(match.Label), match.CapturedAt, match.AvgFps);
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
                Title = Ui.L("Dlg_Export_Title"),
                FileName = "X3DCorePinner-settings.json",
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                File.Copy(AppConfig.FilePath, dlg.FileName, overwrite: true);
                Log.Ok($"Settings exported to {dlg.FileName}");
                MessageBox.Show(this, Ui.L("Msg_Exported"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log.Error($"Settings export failed: {ex.Message}");
                MessageBox.Show(this, Ui.L("Msg_Export_Failed", ex.Message), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnImportConfig_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = Ui.L("Dlg_Import_Title"),
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            if (_app.ExclusiveOperation != null)
            {
                MessageBox.Show(this, Ui.L("Notif_Exclusive_Running", Ui.L(_app.ExclusiveOperation)), AppInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                if (new FileInfo(dlg.FileName).Length > AppConfig.MaxImportBytes)
                {
                    MessageBox.Show(this, Ui.L("Msg_Import_Not_Settings"), AppInfo.ProductName,
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var imported = AppConfig.ParseImport(File.ReadAllText(dlg.FileName), out string reason, out string displayReason);
                if (imported == null)
                {
                    Log.Warn($"Settings import rejected: {reason}.");
                    MessageBox.Show(this, Ui.L("Msg_Import_Not_Settings") + "\n\n" + displayReason, AppInfo.ProductName,
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var confirm = MessageBox.Show(this,
                    Ui.L("Msg_Import_Confirm", dlg.FileName, imported.Games.Count, imported.BackgroundApps.Count)
                    + "\n\n" + Ui.L("Msg_Import_Settings_Preview",
                        imported.EngineEnabled ? Ui.L("Word_On") : Ui.L("Word_Off"),
                        imported.CheckForUpdates ? Ui.L("Word_On") : Ui.L("Word_Off"),
                        imported.GlobalHotkey ? Ui.L("Word_On") : Ui.L("Word_Off")),
                    AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes) return;

                // Persist first; publish to the app only when the file was really written.
                if (!imported.TrySave())
                {
                    MessageBox.Show(this, Ui.L("Msg_Import_Failed", Ui.L("Msg_Import_Write_Failed")),
                        AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
                bool wantEngine = imported.EngineEnabled;
                _app.PublishConfig(imported);       // already saved: hand it to the engine, history, UI
                _app.ApplyHotkey(imported.GlobalHotkey);
                // Protection on/off goes through the normal, ownership-checked toggle.
                if (wantEngine != _app.Engine.IsActive && _app.Engine.State != EngineState.Unsupported)
                {
                    _app.ToggleProtection();
                    if (_app.Engine.IsActive != wantEngine)
                        MessageBox.Show(this, Ui.L("Msg_Import_Engine_Not_Applied", wantEngine ? Ui.L("Word_On") : Ui.L("Word_Off")),
                            AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                LoadSettingsToUi();
                RefreshLists();
                RefreshProfiles();
                Log.Ok($"Settings imported from {dlg.FileName}");
            }
            catch (Exception ex)
            {
                Log.Error($"Settings import failed: {ex.Message}");
                MessageBox.Show(this, Ui.L("Msg_Import_Failed", ex.Message), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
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
            ExeText = g.ExeNames.Count == 0 ? Ui.L("Scan_None_Detected") : string.Join(", ", g.ExeNames);
        }
        public GameSuggestion Suggestion { get; }
        public string DisplayName { get; }
        public string Source { get; }
        public string ExeText { get; }
    }

    /// <summary>A stored value with its translated display text (combo boxes, #30).</summary>
    public sealed record ValueChoice(string Value, string Text);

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
            Label = Ui.L("Ccd_Row_Label", ccd.Label, ccd.CpuRange, ccd.L3SizeMB);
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
                ? Ui.L("Ccd_Load_Parked", util, parkedPct.Value)
                : Ui.L("Ccd_Load", util);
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
            PriorityLowered = p.PriorityLowered ? Ui.L("Word_Yes") : Ui.L("Word_No");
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
            // Metric/verdict names from the core are stable keys; show them in the UI language (#30).
            MetricKey = d.Metric;
            Metric = d.Metric switch
            {
                "Average FPS" => Ui.L("Ab_Metric_Avg_Fps"),
                "1% low" => Ui.L("Ab_Metric_1_Low"),
                "0.1% low" => Ui.L("Ab_Metric_01_Low"),
                "Frame time" => Ui.L("Ab_Metric_Frame_Time"),
                "CPU busy" => Ui.L("Ab_Metric_Cpu_Busy"),
                "GPU busy" => Ui.L("Ab_Metric_Gpu_Busy"),
                "Display latency" => Ui.L("Ab_Metric_Latency"),
                _ => d.Metric
            };
            string fmt = d.Unit == "fps" ? "0.0" : "0.00";
            string na = Ui.L("Word_NA");
            AText = d.A is double a ? $"{a.ToString(fmt)} {d.Unit}" : na;
            BText = d.B is double b ? $"{b.ToString(fmt)} {d.Unit}" : na;
            DeltaText = d.DeltaPct is double p ? $"{(p >= 0 ? "+" : "")}{p:0.0}%"
                      : d.Delta is double dd ? $"{(dd >= 0 ? "+" : "")}{dd.ToString(fmt)} {d.Unit}" : na;
            Verdict = d.Verdict switch
            {
                "better" => Ui.L("Ab_Verdict_Better"),
                "worse" => Ui.L("Ab_Verdict_Worse"),
                "same" => Ui.L("Ab_Verdict_Same"),
                _ => na
            };
            Brush = brush;
        }

        public string MetricKey { get; }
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
            StatusText = item.Status switch
            {
                AuditStatus.Ok => Ui.L("Audit_Status_Ok"),
                AuditStatus.Warn => Ui.L("Audit_Status_Warn"),
                AuditStatus.Fail => Ui.L("Audit_Status_Fail"),
                _ => Ui.L("Audit_Status_Info")
            };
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
