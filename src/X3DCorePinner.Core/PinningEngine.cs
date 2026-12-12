// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Diagnostics;

namespace X3DCorePinner.Core;

public enum EngineState
{
    /// <summary>User paused protection.</summary>
    Paused,
    /// <summary>Running, no configured game detected.</summary>
    Watching,
    /// <summary>A game is running and background apps are pinned.</summary>
    Protecting,
    /// <summary>CPU is not a dual-CCD X3D part; engine will not pin.</summary>
    Unsupported
}

public sealed record SessionInfo(string Game, DateTime Started, int ProcessesPinned, TimeSpan Duration, int ProcessesRestored);

/// <param name="StartTime">Process creation time (FILETIME, UTC); guards against PID reuse on restore.</param>
public sealed record PinnedProcess(string Name, int Pid, ulong OriginalMask, bool PriorityLowered, DateTime PinnedAt, long StartTime = 0);

/// <summary>
/// Watches for configured games. While one runs, every configured background app is
/// restricted to the Frequency CCD so the V-Cache CCD is left to the game. The game
/// process itself, anti-cheat and core OS processes are never touched. Everything is
/// restored to its original affinity when the game exits, the engine is paused, or
/// the app closes - and, through the pin journal, after a crash.
/// </summary>
public sealed class PinningEngine : IDisposable
{
    /// <summary>Never modified, even if a user adds them to the list.</summary>
    public static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "svchost", "dwm", "audiodg", "fontdrvhost", "sihost", "ctfmon", "memory compression",
        "memcompression", "msmpeng", "nissrv", "securityhealthservice", "explorer", "taskmgr",
        // Anti-cheat - never touch
        "easyanticheat", "easyanticheat_eos", "beservice", "beservice_x64", "battleye",
        "vgc", "vgtray", "faceit", "faceitservice", "faceitclient", "eaanticheat.gameservice",
        "atvi-randgrid_sc", "randgrid", "mhyprot", "xigncode", "nprotect", "gameguard",
        // Windows security / licensing / servicing
        "lsaiso", "secure system", "sppsvc", "mpdefendercoreservice", "smartscreen",
        "trustedinstaller", "tiworker", "securityhealthsystray",
        // Xbox app and Gaming Services - they launch games and the Xbox app itself;
        // pinning them makes the Xbox app (XboxPcAppCE.exe) start pinned and crash.
        "xboxservice", "xgamehelper", "gameinputredistservice", "gameinputsvc",
        "gamebarpresencewriter", "gamebar", "gamebarftserver",
        // Call of Duty helpers (launched by the game / watched by Ricochet)
        "codbrokerservice", "codcrashhandler",
        // Ourselves
        "x3dcorepinner"
    };

    /// <summary>Name prefixes that are never modified (whole families of processes).</summary>
    public static readonly string[] ProtectedPrefixes =
    {
        "xboxpcapp",        // XboxPcApp, XboxPcAppCE, XboxPcAppFT, XboxPcAppAdminServer
        "xboxpctray",
        "gamingservices",   // gamingservices, gamingservicesnet
        "defender",         // DefenderAiPlatformHost, DefenderSessionHelper
        "bootstrapper",     // CoD bootstrapper, bootstrapperCrashHandler
    };

    private static readonly System.Text.RegularExpressions.Regex CodGameExe =
        new(@"^cod\d*-cod$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True if a process name (with or without ".exe") must never be pinned: Windows core,
    /// security, anti-cheat, the Xbox / Gaming Services stack, game helpers and the actual
    /// Call of Duty game binaries (cod24-cod.exe, cod25-cod.exe, ...).
    /// </summary>
    public static bool IsProtected(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string n = ProcessNames.StripExe(processName);
        if (ProtectedNames.Contains(n)) return true;
        foreach (var prefix in ProtectedPrefixes)
            if (n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return CodGameExe.IsMatch(n);
    }

    /// <summary>
    /// The affinity to restore later. A process started by an already-pinned parent
    /// inherits the pinned mask; saving that as "original" would leave it stuck on the
    /// frequency CCD after the game exits, so it is recorded as all cores instead.
    /// </summary>
    public static ulong ResolveOriginalMask(ulong current, ulong target, ulong allCores) =>
        current == 0 || current == target ? allCores : current;

    private readonly CpuTopology _topology;
    private readonly IProcessSource _source;
    private readonly PinJournal? _journal;
    private readonly object _gate = new();
    private readonly object _journalGate = new();
    // PID -> pinned process. PID reuse is handled by name check while live and by start time on restore.
    private readonly Dictionary<int, PinnedProcess> _pinned = new();
    // PID -> name of processes that could not be pinned (access denied etc.) - not retried while alive.
    private readonly Dictionary<int, string> _denied = new();
    private readonly HashSet<string> _deniedNamesLogged = new(StringComparer.OrdinalIgnoreCase);

    private AppConfig _config;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private EngineState _state;
    private string? _currentGame;
    private DateTime _sessionStart;
    private int _sessionPinnedTotal;

    public event Action<EngineState>? StateChanged;
    public event Action<SessionInfo>? SessionStarted;
    public event Action<SessionInfo>? SessionEnded;

    /// <param name="source">Process access; defaults to the real Windows implementation.</param>
    /// <param name="journal">Crash-recovery journal; null disables it (the app passes <see cref="PinJournal.CreateDefault"/>).</param>
    public PinningEngine(CpuTopology topology, AppConfig config, IProcessSource? source = null, PinJournal? journal = null)
    {
        _topology = topology;
        _config = config;
        _source = source ?? WindowsProcessSource.Instance;
        _journal = journal;
        _state = topology.IsDualCcdX3D ? EngineState.Paused : EngineState.Unsupported;
    }

    /// <summary>Time given to a newly detected game to start its helpers before the first pin pass.</summary>
    public TimeSpan GameSettleDelay { get; init; } = TimeSpan.FromSeconds(3);

    public EngineState State
    {
        get { lock (_gate) return _state; }
    }

    public string? CurrentGame
    {
        get { lock (_gate) return _currentGame; }
    }

    public DateTime SessionStart
    {
        get { lock (_gate) return _sessionStart; }
    }

    public bool IsRunning => _loop is { IsCompleted: false };

    public ulong TargetMask => _topology.FrequencyCcd?.Mask ?? 0;

    public IReadOnlyList<PinnedProcess> GetPinned()
    {
        lock (_gate) return _pinned.Values.OrderBy(p => p.Name).ThenBy(p => p.Pid).ToList();
    }

    public void UpdateConfig(AppConfig config)
    {
        lock (_gate) _config = config;
    }

    // ---------------------------------------------------------------- lifecycle

    public void Start()
    {
        if (!_topology.IsDualCcdX3D)
        {
            SetState(EngineState.Unsupported);
            Log.Warn("Engine not started: " + _topology.Summary);
            return;
        }
        if (IsRunning) return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        SetState(EngineState.Watching);
        Log.Ok($"Protection enabled. V-Cache CCD CPUs {_topology.VCacheCcd!.CpuRange}, background apps go to CPUs {_topology.FrequencyCcd!.CpuRange}.");
        _loop = Task.Run(() => LoopAsync(token));
    }

    /// <summary>Stop watching and restore every pinned process. Blocks until done.</summary>
    public void Stop()
    {
        if (_cts == null) return;
        try
        {
            _cts.Cancel();
            _loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException) { }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
        if (_topology.IsDualCcdX3D) SetState(EngineState.Paused);
        Log.Info("Protection paused.");
    }

    public void Dispose() => Stop();

    private async Task LoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    Tick(token);
                }
                catch (Exception ex)
                {
                    Log.Error($"Engine tick failed: {ex.Message}");
                }

                int interval;
                lock (_gate) interval = _config.IntervalSeconds;
                await Task.Delay(TimeSpan.FromSeconds(interval), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            EndSessionIfActive("protection paused");
        }
    }

    private ProcessSnapshot TakeSnapshot() => new(_source.Snapshot());

    /// <summary>One engine step: detect the game, start/extend/end the session. Internal for self-tests.</summary>
    internal void Tick(CancellationToken token)
    {
        var snap = TakeSnapshot();
        string? game = FindRunningGame(snap);
        string? active;
        lock (_gate) active = _currentGame;

        if (game != null && active == null)
        {
            // New session: give the game a moment to spawn, then pin.
            Log.Ok($"{game} detected.");
            if (GameSettleDelay > TimeSpan.Zero) token.WaitHandle.WaitOne(GameSettleDelay);
            if (token.IsCancellationRequested) return;

            snap = TakeSnapshot();
            if (FindRunningGame(snap) == null)
            {
                Log.Info($"{game} closed before protection started.");
                return;
            }

            lock (_gate)
            {
                _currentGame = game;
                _sessionStart = DateTime.Now;
                _sessionPinnedTotal = 0;
            }
            int pinned = PinPass(snap);
            lock (_gate) _sessionPinnedTotal = pinned;
            SetState(EngineState.Protecting);
            SessionStarted?.Invoke(new SessionInfo(game, DateTime.Now, pinned, TimeSpan.Zero, 0));
        }
        else if (game != null)
        {
            int added = PinPass(snap);
            if (added > 0) lock (_gate) _sessionPinnedTotal += added;
        }
        else if (active != null)
        {
            EndSessionIfActive("game exited");
        }
    }

    private void EndSessionIfActive(string reason)
    {
        string? game;
        DateTime start;
        int total;
        lock (_gate)
        {
            game = _currentGame;
            start = _sessionStart;
            total = _sessionPinnedTotal;
            _currentGame = null;
        }
        int restored = RestoreAll();
        if (game != null)
        {
            var dur = DateTime.Now - start;
            Log.Ok($"{game} session ended ({reason}) after {dur.TotalMinutes:0} min. Restored {restored} process(es).");
            if (_topology.IsDualCcdX3D && _cts is { IsCancellationRequested: false })
                SetState(EngineState.Watching);
            SessionEnded?.Invoke(new SessionInfo(game, start, total, dur, restored));
        }
    }

    // ---------------------------------------------------------------- detection

    private string? FindRunningGame(ProcessSnapshot snap)
    {
        List<string> games;
        lock (_gate) games = _config.Games.ToList();
        return games.FirstOrDefault(snap.HasAny);
    }

    // ---------------------------------------------------------------- pinning

    /// <summary>Pin every not-yet-pinned target process. Returns how many were newly pinned.</summary>
    private int PinPass(ProcessSnapshot snap)
    {
        ulong target = TargetMask;
        if (target == 0) return 0;

        List<string> apps;
        HashSet<string> games;
        bool lowerPriority;
        lock (_gate)
        {
            apps = _config.BackgroundApps.ToList();
            games = new HashSet<string>(_config.Games.Select(ProcessNames.StripExe), StringComparer.OrdinalIgnoreCase);
            lowerPriority = _config.LowerPriority;
        }

        int newlyPinned = 0;
        bool changed = false;
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        ulong allCores = _topology.AllCoresMask;

        // Everything the game started (helpers, crash handlers, the real game binary
        // behind a launcher) is left alone. Same snapshot - no handles opened.
        HashSet<int> gameTree = GameProcessTree(games, snap);

        foreach (var exe in apps)
        {
            string name = ProcessNames.StripExe(exe);
            if (games.Contains(name)) continue;
            if (IsProtected(name))
            {
                lock (_gate)
                {
                    if (_deniedNamesLogged.Add(name))
                        Log.Warn($"Ignored {exe}: it is on the built-in never-touch list (Windows, security, anti-cheat, Xbox / Gaming Services or game process). Remove it from Background apps.");
                }
                continue;
            }

            foreach (var e in snap.ByName(name))
            {
                if (gameTree.Contains(e.Pid)) continue;
                lock (_gate)
                {
                    if (_pinned.ContainsKey(e.Pid) || _denied.ContainsKey(e.Pid)) continue;
                }

                try
                {
                    using var h = _source.Open(e.Pid);
                    if (h == null) continue; // exited since the snapshot

                    ulong original = ResolveOriginalMask(h.GetAffinity(), target, allCores);
                    h.SetAffinity(target);

                    bool lowered = false;
                    if (lowerPriority)
                    {
                        try
                        {
                            if (h.GetPriority() == ProcessPriorityClass.Normal)
                            {
                                h.SetPriority(ProcessPriorityClass.BelowNormal);
                                lowered = true;
                            }
                        }
                        catch { }
                    }

                    lock (_gate) _pinned[e.Pid] = new PinnedProcess(e.Name, e.Pid, original, lowered, DateTime.Now, h.StartTime);
                    newlyPinned++;
                    changed = true;
                    counts[e.Name] = counts.TryGetValue(e.Name, out int c) ? c + 1 : 1;
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        _denied[e.Pid] = e.Name;
                        if (_deniedNamesLogged.Add(e.Name))
                            Log.Warn($"Skipped {e.Name} (PID {e.Pid}): {ex.Message}");
                    }
                }
            }
        }

        // Forget processes that have exited (or whose PID now belongs to another program).
        // An app removed from the list mid-session stays tracked and is restored at session end.
        lock (_gate)
        {
            foreach (var (pid, info) in _pinned.ToList())
            {
                if (!IsSameLiveProcess(snap, pid, info.Name))
                {
                    _pinned.Remove(pid);
                    changed = true;
                }
            }
            foreach (var (pid, name) in _denied.ToList())
                if (!IsSameLiveProcess(snap, pid, name)) _denied.Remove(pid);
        }

        if (changed) SaveJournal();

        if (newlyPinned > 0)
            Log.Ok("Pinned to Frequency CCD: " + string.Join(", ", counts.Select(kv => $"{kv.Key} x{kv.Value}")));

        return newlyPinned;
    }

    private static bool IsSameLiveProcess(ProcessSnapshot snap, int pid, string name) =>
        snap.ByPid(pid) is { } e && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>PIDs of every running game process and everything those games started.</summary>
    private static HashSet<int> GameProcessTree(HashSet<string> gameNames, ProcessSnapshot snap)
    {
        var roots = gameNames.SelectMany(snap.ByName).Select(e => e.Pid).ToList();
        if (roots.Count == 0) return new HashSet<int>();
        return ProcessTree.Descendants(snap.ParentOf, roots);
    }

    private void SaveJournal()
    {
        if (_journal == null) return;
        List<PinJournalEntry> entries;
        lock (_gate)
            entries = _pinned.Values
                .Select(p => new PinJournalEntry(p.Pid, p.StartTime, p.Name, p.OriginalMask, p.PriorityLowered))
                .ToList();
        lock (_journalGate) _journal.Save(entries);
    }

    /// <summary>Restore every process this engine pinned to its original affinity/priority.</summary>
    public int RestoreAll()
    {
        List<PinnedProcess> snapshot;
        lock (_gate)
        {
            snapshot = _pinned.Values.ToList();
            _pinned.Clear();
            _denied.Clear();
            _deniedNamesLogged.Clear();
        }

        int restored = 0;
        ulong all = _topology.AllCoresMask;
        foreach (var info in snapshot)
        {
            try
            {
                using var h = _source.Open(info.Pid);
                if (h == null) continue;                                       // exited
                if (info.StartTime != 0 && h.StartTime != info.StartTime) continue; // PID reused by another process
                ulong mask = info.OriginalMask != 0 ? info.OriginalMask : all;
                h.SetAffinity(mask);
                if (info.PriorityLowered)
                {
                    try
                    {
                        if (h.GetPriority() == ProcessPriorityClass.BelowNormal)
                            h.SetPriority(ProcessPriorityClass.Normal);
                    }
                    catch { }
                }
                restored++;
            }
            catch
            {
                // Process exited or cannot be opened any more - nothing to restore.
            }
        }
        if (_journal != null) lock (_journalGate) _journal.Delete();
        return restored;
    }

    /// <summary>
    /// Crash recovery: restore every process listed in the pin journal left by a previous
    /// run that did not exit cleanly. Call once at startup, before <see cref="Start"/>.
    /// A process is restored only if PID, start time and name still match and it is still
    /// limited to the frequency CCD (so later manual changes are respected).
    /// </summary>
    public int RecoverFromJournal()
    {
        if (_journal == null || !_journal.Exists) return 0;
        IReadOnlyList<PinJournalEntry> entries;
        lock (_journalGate) entries = _journal.Load();
        if (entries.Count == 0) return 0;

        Log.Warn($"Found a pin journal from a previous run that did not exit cleanly ({entries.Count} process(es)). Restoring.");
        var snap = TakeSnapshot();
        ulong all = _topology.AllCoresMask;
        ulong target = TargetMask;
        int restored = 0, skipped = 0;

        foreach (var e in entries)
        {
            if (IsProtected(e.Name) || !IsSameLiveProcess(snap, e.Pid, e.Name)) { skipped++; continue; }
            try
            {
                using var h = _source.Open(e.Pid);
                if (h == null || h.StartTime != e.StartTime) { skipped++; continue; }
                ulong current = h.GetAffinity();
                if (target != 0 && current != target)
                {
                    Log.Info($"Recovery: {e.Name} (PID {e.Pid}) is no longer limited to the frequency CCD - left as is.");
                    skipped++;
                    continue;
                }
                ulong mask = e.OriginalMask & all;
                h.SetAffinity(mask != 0 ? mask : all);
                if (e.PriorityLowered)
                {
                    try
                    {
                        if (h.GetPriority() == ProcessPriorityClass.BelowNormal)
                            h.SetPriority(ProcessPriorityClass.Normal);
                    }
                    catch { }
                }
                restored++;
            }
            catch (Exception ex)
            {
                skipped++;
                Log.Warn($"Recovery: could not restore {e.Name} (PID {e.Pid}): {ex.Message}");
            }
        }

        lock (_journalGate) _journal.Delete();
        Log.Ok($"Recovery: restored {restored} process(es) from the previous run; {skipped} exited or changed since.");
        return restored;
    }

    /// <summary>
    /// Emergency restore: set every configured background app back to all cores, even if
    /// this engine did not pin it (e.g. after a crash or an older version).
    /// </summary>
    public int RestoreAllByName()
    {
        RestoreAll();
        List<string> apps;
        lock (_gate) apps = _config.BackgroundApps.ToList();
        ulong all = _topology.AllCoresMask;
        var snap = TakeSnapshot();
        int n = 0;
        foreach (var exe in apps)
        {
            if (IsProtected(exe)) continue;
            foreach (var e in snap.ByName(exe))
            {
                try
                {
                    using var h = _source.Open(e.Pid);
                    if (h == null) continue;
                    h.SetAffinity(all);
                    n++;
                }
                catch { }
            }
        }
        Log.Ok($"Emergency restore: {n} process(es) set back to all cores.");
        return n;
    }

    private void SetState(EngineState s)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state != s;
            _state = s;
        }
        if (changed) StateChanged?.Invoke(s);
    }
}
