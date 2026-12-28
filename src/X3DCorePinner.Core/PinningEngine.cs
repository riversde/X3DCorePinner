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
/// <param name="PinnedAtTime">Source clock (FILETIME, UTC) just before the pin was applied; a child created later inherited the mask.</param>
public sealed record PinnedProcess(string Name, int Pid, ulong OriginalMask, bool PriorityLowered, DateTime PinnedAt, long StartTime = 0, long PinnedAtTime = 0);

/// <summary>
/// Watches for configured games. While one runs, every configured background app is
/// restricted to the Frequency CCD so the V-Cache CCD is left to the game. The game,
/// everything it started, anti-cheat and core OS processes are never touched - on any
/// path (pinning, restore, emergency restore, crash recovery). Everything is restored to
/// its original affinity when the game exits, the engine is paused, or the app closes;
/// the pin journal (written before each change) lets the next start finish the job after
/// a crash.
///
/// Concurrency: every operation that changes processes or the journal (pin pass, restore,
/// emergency restore, recovery) runs under one lock, so they never interleave.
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

    /// <summary>A process that could not be opened/changed - not retried while the same instance lives.</summary>
    private sealed record DeniedProcess(string Name, long StartTime);

    private enum RestoreOutcome { Restored, Gone, Failed, Relinquished }

    /// <summary>#8: an event-driven pass may only act on the process that started, within the session it was admitted in.</summary>
    private sealed record EventScope(int Pid, long SessionGen);

    /// <summary>Outcome of checking one recovery entry against the live process.</summary>
    private enum RecoverOutcome { Restored, Drop, Retry }

    private readonly CpuTopology _topology;
    private readonly IProcessSource _source;
    private readonly PinJournal? _journal;
    private readonly IProcessStartSource? _startSource;
    private readonly object _gate = new();      // state + collections (short holds)
    private readonly object _mutation = new();  // whole pin / restore / recovery transactions
    private readonly object _life = new();      // Start / Stop
    // PID -> process this engine has changed and not yet restored (includes failed restores, retried later).
    private readonly Dictionary<int, PinnedProcess> _pinned = new();
    private readonly Dictionary<int, DeniedProcess> _denied = new();
    // Entries from a previous run's journal that could not be checked/restored yet. Every retry
    // re-applies ALL recovery checks (identity, exclusion, still exactly on the frequency CCD).
    private readonly Dictionary<int, PinJournalEntry> _unverified = new();
    private readonly HashSet<string> _deniedNamesLogged = new(StringComparer.OrdinalIgnoreCase);
    // Apps seen putting themselves back off the frequency CCD while pinned (#24). Informational.
    private readonly HashSet<string> _selfManaged = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selfManagedLogged = new(StringComparer.OrdinalIgnoreCase);
    // Every PID seen in the game's process tree this session - kept even if an intermediate
    // launcher exits, so its descendants stay excluded.
    private readonly HashSet<int> _sessionGameTree = new();
    private bool _journalDirty;
    private bool _journalWarned;
    // The journal on disk is ours to delete only after we wrote it or finished recovering it.
    private bool _journalOwned;
    // A previous run's journal could not be read/checked yet - retried before we overwrite it.
    private volatile bool _recoveryPending;
    // True between Start and Stop. Read without locks by the loop (Stop holds _life while it waits for the loop).
    private volatile bool _running;

    // #8: event-driven pinning throttle (the polling tick stays the backstop).
    private long _lastEventPassTicks;
    private const long EventPassMinIntervalMs = 750;

    /// <summary>
    /// Incremented at the start of every mutation section (pin pass, restore, recovery, emergency
    /// restore). A snapshot taken before another section ran is stale: it may not list a process
    /// that section just pinned, and pruning against it would drop that process's only restore
    /// record. PinPass compares the value read before its snapshot and retakes it if it moved.
    /// </summary>
    private long _mutationSeq;

    /// <summary>
    /// Changes whenever a session starts or ends and when protection stops. An event admitted
    /// in one session can never write in another (or after Stop): it must still match.
    /// Guarded by _gate.
    /// </summary>
    private long _sessionGen;
    // Start() was called while the previous loop was still shutting down: start again once it ends.
    private bool _restartWhenStopped;
    /// <summary>Test hook (#42): runs in the queued restart after the decision, right before Start().</summary>
    internal Action? AfterRestartDecisionForTests;
    private bool _recoveryPendingWarned;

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
    /// <param name="startSource">#8: process-start notifications for immediate pinning; null disables (the polling tick stays the backstop).</param>
    public PinningEngine(CpuTopology topology, AppConfig config, IProcessSource? source = null, PinJournal? journal = null, IProcessStartSource? startSource = null)
    {
        _topology = topology;
        _config = config;
        _source = source ?? WindowsProcessSource.Instance;
        _journal = journal;
        _startSource = startSource;
        // #8: subscribed for the engine's lifetime; the handler no-ops unless a session is
        // active, and Stop() pauses the source itself.
        if (_startSource != null) _startSource.ProcessStarted += OnProcessStarted;
        _state = topology.IsDualCcdX3D ? EngineState.Paused : EngineState.Unsupported;
    }

    /// <summary>Time given to a newly detected game to start its helpers before the first pin pass.</summary>
    public TimeSpan GameSettleDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long <see cref="Stop"/> waits for the watch loop to finish.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(15);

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

    /// <summary>True while the watch loop task exists and has not finished (it may be shutting down).</summary>
    public bool IsRunning => Volatile.Read(ref _loop) is { IsCompleted: false };

    /// <summary>
    /// What the user asked for: true after Start (including a start queued behind a shutdown that
    /// is still in progress), false after Stop - even while the old loop is still restoring.
    /// </summary>
    public bool IsActive
    {
        get { lock (_life) return _running || _restartWhenStopped; }
    }

    /// <summary>Processes changed by this or a previous run that are not restored yet.</summary>
    public int PendingRestoreCount
    {
        get { lock (_gate) return _pinned.Count + _unverified.Count; }
    }

    /// <summary>A previous run's crash journal exists but could not be processed yet.</summary>
    public bool HasUnresolvedJournal => _recoveryPending;

    public ulong TargetMask => _topology.FrequencyCcd?.Mask ?? 0;

    /// <summary>
    /// Background apps that changed their own CPU affinity back after being pinned (for example
    /// HWiNFO64 or apps with their own affinity setting). They are left alone for the rest of the
    /// session instead of being fought over every check.
    /// </summary>
    public IReadOnlyCollection<string> SelfManagedApps
    {
        get { lock (_gate) return _selfManaged.OrderBy(n => n).ToList(); }
    }

    public IReadOnlyList<PinnedProcess> GetPinned()
    {
        lock (_gate) return _pinned.Values.OrderBy(p => p.Name).ThenBy(p => p.Pid).ToList();
    }

    /// <summary>
    /// Publish a new configuration. Waits for any pin/restore/recovery in progress, so once this
    /// returns no process is changed under the old Games list (a newly listed game is excluded
    /// from every later write).
    /// </summary>
    public void UpdateConfig(AppConfig config)
    {
        lock (_mutation)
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
        lock (_life)
        {
            if (_loop is { IsCompleted: false })
            {
                if (_cts is { IsCancellationRequested: true } && !_restartWhenStopped)
                {
                    _restartWhenStopped = true;
                    Log.Info("Protection is still shutting down from the last pause; it turns back on as soon as that finishes.");
                    _loop.ContinueWith(_ =>
                    {
                        // #42: decide AND restart under _life (Monitor is re-entrant, Start() takes it again).
                        // A Stop() racing with this either runs first (clears the flag: no restart) or
                        // waits for the lock and then stops the new loop - it can never be overridden.
                        lock (_life)
                        {
                            if (!_restartWhenStopped) return;
                            _restartWhenStopped = false;
                            AfterRestartDecisionForTests?.Invoke();
                            Start();
                        }
                    }, TaskScheduler.Default);
                }
                return;
            }
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _running = true;
            _startSource?.Start();
            SetState(EngineState.Watching);
            Log.Ok($"Protection enabled. V-Cache CCD CPUs {_topology.VCacheCcd!.CpuRange}, background apps go to CPUs {_topology.FrequencyCcd!.CpuRange}.");
            _loop = Task.Run(() => LoopAsync(token));
        }
    }

    /// <summary>
    /// Stop watching and restore every pinned process. Blocks until the watch loop has
    /// finished (it restores on its way out). Returns false if it did not finish within
    /// <see cref="StopTimeout"/>; the engine then keeps ownership of the loop and refuses
    /// to start again until it has finished.
    /// </summary>
    public bool Stop()
    {
        lock (_life)
        {
            _restartWhenStopped = false;
            if (_cts == null) return true;
            lock (_gate) _sessionGen++;   // in-flight event passes are rejected from now on
            _running = false;
            _startSource?.Stop();         // close admission before waiting (also on the timeout path)
            _cts.Cancel();
            bool finished;
            try { finished = _loop?.Wait(StopTimeout) ?? true; }
            catch (AggregateException) { finished = true; }
            if (!finished)
            {
                Log.Error($"Protection did not stop within {StopTimeout.TotalSeconds:0} s. It will finish (and restore apps) in the background; it cannot be restarted until then.");
                return false;
            }
            _cts.Dispose();
            _cts = null;
            _loop = null;
        }
        // The event source was stopped above, before waiting; the subscription stays for the next Start().
        if (_topology.IsDualCcdX3D) SetState(EngineState.Paused);
        Log.Info("Protection paused.");
        return true;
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
                    // Includes a failed process snapshot: nothing is pruned, pinned or restored this tick.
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
            try { EndSessionIfActive("protection paused"); }
            catch (Exception ex) { Log.Error($"Restore on pause failed: {ex.Message}"); }
            // Published by the loop itself, so a Stop() that timed out still ends in Paused.
            if (!_running && _topology.IsDualCcdX3D) SetState(EngineState.Paused);
        }
    }

    private ProcessSnapshot TakeSnapshot() => ProcessSnapshot.Take(_source);

    /// <summary>One engine step: detect the game, start/extend/end the session. Internal for self-tests.</summary>
    internal void Tick(CancellationToken token)
    {
        long seq = Interlocked.Read(ref _mutationSeq);
        var snap = TakeSnapshot();
        string? game = FindRunningGame(snap);
        string? active;
        lock (_gate) active = _currentGame;

        if (active != null && !SameGame(game, active))
        {
            if (IsEligibleRunning(snap, active))
            {
                game = active; // overlapping games: the active session stays stable
            }
            else
            {
                // The active game is gone. Close its session (restoring its pins) BEFORE anything
                // is done under a successor's profile (#10 handoff).
                EndSessionIfActive(game == null ? "game exited" : $"game changed to {game}");
                active = null;
                if (game != null)
                {
                    seq = Interlocked.Read(ref _mutationSeq);
                    snap = TakeSnapshot();
                    game = FindRunningGame(snap);
                }
            }
        }

        if (game == null)
        {
            // Keep the exclusion tree current on every complete observation. A listed game whose
            // profile disables protection still runs and still owns its tree; the tree is only
            // forgotten once NO listed game runs (inside GameTree).
            GameTree(snap);
            return;
        }

        if (active == null)
        {
            // New session: give the game a moment to spawn, then pin (a second snapshot, by design).
            Log.Ok($"{game} detected.");
            GameTree(snap); // launchers seen now stay excluded even if they exit during the wait
            if (GameSettleDelay > TimeSpan.Zero) token.WaitHandle.WaitOne(GameSettleDelay);
            if (token.IsCancellationRequested) return;

            seq = Interlocked.Read(ref _mutationSeq);
            snap = TakeSnapshot();
            game = FindRunningGame(snap); // identity after the settle wait (a launcher may have handed over)
            if (game == null)
            {
                GameTree(snap);
                Log.Info("The game closed before protection started.");
                return;
            }

            lock (_gate)
            {
                _currentGame = game;
                _sessionGen++;
                _sessionStart = DateTime.Now;
                _sessionPinnedTotal = 0;
            }
            int pinned = PinPass(snap, seq, out bool invalidAtStart);
            if (invalidAtStart)
            {
                // The game was gone (or delisted) in the snapshot the pass used: no session.
                // Nothing was pinned, so there is nothing to restore and Protecting is not published.
                lock (_gate) { _currentGame = null; _sessionGen++; }
                Log.Info($"{game} is no longer running or listed; protection was not started.");
                return;
            }
            lock (_gate) _sessionPinnedTotal = pinned;
            SetState(EngineState.Protecting);
            SessionStarted?.Invoke(new SessionInfo(game, DateTime.Now, pinned, TimeSpan.Zero, 0));
        }
        else
        {
            int added = PinPass(snap, seq, out bool invalid);
            if (invalid)
            {
                // Newer process information shows the session's game is gone or no longer
                // eligible: close it now (restoring its pins); a successor starts on the next check.
                EndSessionIfActive("game no longer running or listed");
                return;
            }
            if (added > 0) lock (_gate) _sessionPinnedTotal += added;
        }
    }

    private static bool SameGame(string? a, string? b) =>
        a != null && b != null &&
        string.Equals(ProcessNames.StripExe(a), ProcessNames.StripExe(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>True while process-start notifications can pin apps immediately (#8).</summary>
    public bool EventPinningActive => _startSource?.IsAvailable == true;

    /// <summary>
    /// Test hook (#8): the self-tests drive <see cref="Tick"/> directly instead of the watch
    /// loop, so they mark the engine as running without starting the loop. Production code
    /// only ever sets this through <see cref="Start"/> / <see cref="Stop"/>.
    /// </summary>
    internal void SetRunningForTests(bool value) => _running = value;

    /// <summary>
    /// #8: a listed background app started. Pin THAT process immediately instead of waiting for
    /// the next tick. The pass runs under the same mutation lock as the tick, re-checks the
    /// session it was admitted in (rejected after Stop, game exit or handoff), requires a live
    /// eligible game in a fresh snapshot, and acts only on the notified PID. Throttled: at most one
    /// event pass per <see cref="EventPassMinIntervalMs"/>; a throttled or missed event is left to
    /// the polling tick (the backstop), so it is delayed by one interval, never written wrongly.
    /// </summary>
    private void OnProcessStarted(int pid, string name)
    {
        try
        {
            if (!_running) return;
            EngineState st;
            string? game;
            long gen;
            lock (_gate) { st = _state; game = _currentGame; gen = _sessionGen; }
            if (st != EngineState.Protecting || game == null) return; // only during an active session

            string stripped = ProcessNames.StripExe(name);
            if (IsProtected(stripped)) return;
            bool listed = EffectiveBackgroundApps(game).Any(a =>
                string.Equals(ProcessNames.StripExe(a), stripped, StringComparison.OrdinalIgnoreCase));
            if (!listed) return;

            // Atomic claim of the throttle window; losers are left to the tick.
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastEventPassTicks);
            if (last != 0 && now - last < EventPassMinIntervalMs) return;
            if (Interlocked.CompareExchange(ref _lastEventPassTicks, now, last) != last) return;

            long seq = Interlocked.Read(ref _mutationSeq);
            var snap = TakeSnapshot();
            int added = PinPass(snap, seq, new EventScope(pid, gen));
            if (added > 0) lock (_gate) _sessionPinnedTotal += added;
        }
        catch (Exception ex)
        {
            Log.Warn($"Event-driven pin failed: {ex.Message}");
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
            if (game != null) _sessionGen++;
            // The remembered game tree is NOT cleared here: a pause, emergency restore or A/B run
            // does not end the game. GameTree() forgets it once no listed game is running.
        }
        int restored = RestoreAll();
        if (game != null)
        {
            var dur = DateTime.Now - start;
            Log.Ok($"{game} session ended ({reason}) after {dur.TotalMinutes:0} min. Restored {restored} process(es).");
            // Always publish a truthful state: a closed session is never reported as Protecting.
            if (_topology.IsDualCcdX3D)
                SetState(_running ? EngineState.Watching : EngineState.Paused);
            SessionEnded?.Invoke(new SessionInfo(game, start, total, dur, restored));
        }
    }

    // ---------------------------------------------------------------- detection

    /// <summary>
    /// The first listed game that is running AND eligible to start protection. A profile with
    /// Protect=false keeps its game listed (and its process tree excluded, see GameTree) but
    /// never selects it for a session (#10).
    /// </summary>
    private string? FindRunningGame(ProcessSnapshot snap)
    {
        List<string> games;
        lock (_gate) games = _config.Games.ToList();
        return games.FirstOrDefault(g => IsEligibleRunning(snap, g));
    }

    /// <summary>
    /// A game may hold (or start) a session only while it is listed in the CURRENT configuration,
    /// running in the given snapshot, and its profile allows protection. All three are read from
    /// the same config instance, so removing, resetting or importing the list ends a session.
    /// </summary>
    private bool IsEligibleRunning(ProcessSnapshot snap, string game)
    {
        AppConfig cfg;
        lock (_gate) cfg = _config;
        string name = ProcessNames.StripExe(game);
        if (!cfg.Games.Any(g => string.Equals(ProcessNames.StripExe(g), name, StringComparison.OrdinalIgnoreCase))) return false;
        if (!snap.HasAny(game)) return false;
        return cfg.ProfileFor(game)?.Protect ?? true;
    }

    /// <summary>
    /// PIDs that must never be opened: every running listed game, everything it started, and
    /// everything seen in a game's tree since a listed game started running - across pause,
    /// resume, emergency restore and A/B runs. Forgotten only when no listed game is running.
    /// </summary>
    /// <remarks>
    /// The traversal is seeded with the running games AND every PID remembered from earlier in
    /// the session, so a process started by a launcher that has since exited is still found
    /// (its parent PID points at the remembered launcher). Limitation: a launcher that started
    /// and exited between two snapshots is never seen and cannot be reconstructed.
    /// </remarks>
    private HashSet<int> GameTree(ProcessSnapshot snap)
    {
        lock (_gate)
        {
            var games = new HashSet<string>(_config.Games.Select(ProcessNames.StripExe), StringComparer.OrdinalIgnoreCase);
            var running = games.SelectMany(snap.ByName).Select(e => e.Pid).ToList();
            if (running.Count == 0)
            {
                // No game runs: the remembered tree belongs to a game that has exited.
                _sessionGameTree.Clear();
                return new HashSet<int>();
            }
            var tree = ProcessTree.Descendants(snap.ParentOf, running.Concat(_sessionGameTree));
            _sessionGameTree.UnionWith(tree);
            return tree;
        }
    }

    /// <summary>
    /// #10: background apps and lower-priority setting in effect for <paramref name="game"/>:
    /// the global list plus the game's profile additions minus its removals; the profile's
    /// LowerPriority override (if any) wins over the global setting.
    /// </summary>
    internal List<string> EffectiveBackgroundApps(string? game)
    {
        AppConfig cfg;
        lock (_gate) cfg = _config;
        var apps = cfg.BackgroundApps.ToList();
        var prof = cfg.ProfileFor(game);
        if (prof != null)
        {
            foreach (var a in prof.AddApps)
                if (!apps.Contains(a, StringComparer.OrdinalIgnoreCase)) apps.Add(a);
            if (prof.RemoveApps.Count > 0)
                apps = apps.Where(a => !prof.RemoveApps.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
        }
        return apps;
    }

    internal bool EffectiveLowerPriority(string? game)
    {
        AppConfig cfg;
        lock (_gate) cfg = _config;
        return cfg.ProfileFor(game)?.LowerPriority ?? cfg.LowerPriority;
    }

    private bool IsListedGame(string name)
    {
        lock (_gate) return _config.Games.Any(g => string.Equals(ProcessNames.StripExe(g), name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSameLiveProcess(ProcessSnapshot snap, int pid, string name) =>
        snap.ByPid(pid) is { } e && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- pinning

    /// <summary>
    /// Pin every eligible listed process that is not pinned yet. Returns how many were newly pinned.
    /// Order: open + read originals (no change) -> write the journal including them -> change ->
    /// rewrite the journal with what actually changed. A crash at any point leaves a journal
    /// that covers every process that may have been changed.
    /// </summary>
    private int PinPass(ProcessSnapshot snap, long seqAtSnapshot, EventScope? ev = null) =>
        PinPass(snap, seqAtSnapshot, out _, ev);

    /// <param name="sessionInvalid">
    /// True when the active session no longer holds for the snapshot actually used (its game is
    /// not running, not listed, or not eligible). Nothing was pruned or pinned; the caller must
    /// reconcile the session (end it, restore) before anything runs under a successor's policy.
    /// </param>
    private int PinPass(ProcessSnapshot snap, long seqAtSnapshot, out bool sessionInvalid, EventScope? ev = null)
    {
        sessionInvalid = false;
        lock (_mutation)
        {
            // Another mutation section ran after this snapshot was taken: it may have pinned a
            // process this snapshot does not list, and ValidateTracked would treat it as exited.
            if (Interlocked.Read(ref _mutationSeq) != seqAtSnapshot) snap = TakeSnapshot();
            Interlocked.Increment(ref _mutationSeq);

            ulong target = TargetMask;
            if (target == 0) return 0;

            // Every pass (tick or event) re-validates its session against THIS snapshot.
            string? sessionGame;
            lock (_gate)
            {
                if (ev != null && (!_running || _sessionGen != ev.SessionGen)) return 0;
                sessionGame = _currentGame;
            }
            if (sessionGame == null) return 0;
            if (!IsEligibleRunning(snap, sessionGame))
            {
                sessionInvalid = ev == null; // events just decline; the tick reconciles
                return 0;
            }

            // A previous run's journal must be resolved BEFORE planning: recovery may change the
            // same processes, and a new journal must never overwrite one we have not processed.
            if (_recoveryPending)
            {
                RecoverFromJournal();
                if (_recoveryPending)
                {
                    if (!_recoveryPendingWarned)
                    {
                        _recoveryPendingWarned = true;
                        Log.Warn("Not pinning yet: the crash journal from the previous run could not be processed. Retrying every check.");
                    }
                    return 0;
                }
                _recoveryPendingWarned = false;
            }

            List<string> apps;
            HashSet<string> games;
            bool lowerPriority;
            lock (_gate)
            {
                apps = EffectiveBackgroundApps(_currentGame);
                games = new HashSet<string>(_config.Games.Select(ProcessNames.StripExe), StringComparer.OrdinalIgnoreCase);
                lowerPriority = EffectiveLowerPriority(_currentGame);
            }
            ulong allCores = _topology.AllCoresMask;

            HashSet<int> excluded = GameTree(snap);
            ValidateTracked(snap, excluded);

            // ---- 1. Open candidates and read their originals. Nothing is changed yet.
            var planned = new List<(ProcEntry Entry, IProcessHandle Handle, ulong Original, bool LowerPrio)>();
            try
            {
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
                        if (ev != null && e.Pid != ev.Pid) continue; // an event acts only on the process that started
                        if (excluded.Contains(e.Pid)) continue;
                        lock (_gate)
                        {
                            if (_pinned.ContainsKey(e.Pid) || _denied.ContainsKey(e.Pid) || _unverified.ContainsKey(e.Pid)) continue;
                        }

                        IProcessHandle? h = null;
                        try
                        {
                            h = _source.Open(e.Pid);
                            if (h == null) continue;                              // exited since the snapshot
                            if (!snap.IsSameInstance(e.Pid, h)) { h.Dispose(); continue; } // not the listed instance (PID reused)
                            ulong current = h.GetAffinity();
                            if (current == target && !IsInheritedPin(e, h.StartTime, snap))
                            {
                                // Already exactly on the frequency CCD, and not because a parent we
                                // pinned passed it on: someone set it on purpose. Leave it alone.
                                h.Dispose();
                                continue;
                            }
                            ulong original = ResolveOriginalMask(current, target, allCores);
                            bool lowerPrio = false;
                            if (lowerPriority)
                            {
                                try { lowerPrio = h.GetPriority() == ProcessPriorityClass.Normal; } catch { }
                            }
                            planned.Add((e, h, original, lowerPrio));
                            h = null; // owned by 'planned' now
                        }
                        catch (Exception ex)
                        {
                            h?.Dispose();
                            Deny(e, null, ex);
                        }
                    }
                }

                if (planned.Count == 0)
                {
                    if (_journalDirty) SaveJournal();
                    return 0;
                }

                // ---- 2. Write-ahead: the journal covers these processes before any of them changes.
                // Recovery only touches a process that is still exactly on the frequency CCD, so a
                // planned entry whose change never happened is skipped safely.
                if (!SaveJournal(planned.Select(p => new PinJournalEntry(p.Entry.Pid, p.Handle.StartTime, p.Entry.Name, p.Original, p.LowerPrio))))
                {
                    lock (_gate)
                    {
                        if (!_journalWarned)
                        {
                            _journalWarned = true;
                            Log.Warn("Pinning without a crash-recovery journal this time (it could not be written). If the app crashes, use Emergency restore.");
                        }
                    }
                }

                // ---- 3. Apply.
                int newlyPinned = 0;
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var (e, h, original, lowerPrio) in planned)
                {
                    try
                    {
                        long pinnedAt = _source.CurrentTime();
                        h.SetAffinity(target);
                        bool lowered = false;
                        if (lowerPrio)
                        {
                            try
                            {
                                h.SetPriority(ProcessPriorityClass.BelowNormal);
                                lowered = true;
                            }
                            catch { }
                        }
                        lock (_gate) _pinned[e.Pid] = new PinnedProcess(e.Name, e.Pid, original, lowered, DateTime.Now, h.StartTime, pinnedAt);
                        newlyPinned++;
                        counts[e.Name] = counts.TryGetValue(e.Name, out int c) ? c + 1 : 1;
                    }
                    catch (Exception ex)
                    {
                        Deny(e, h.StartTime, ex);
                    }
                }

                // ---- 4. Journal = what actually changed.
                SaveJournal();

                if (newlyPinned > 0)
                    Log.Ok("Pinned to Frequency CCD: " + string.Join(", ", counts.Select(kv => $"{kv.Key} x{kv.Value}")));
                return newlyPinned;
            }
            finally
            {
                foreach (var p in planned) p.Handle.Dispose();
            }
        }
    }

    /// <summary>
    /// True only with evidence the target mask was inherited: the parent is a live process this
    /// engine pinned, and the pin was applied before this process was created. A process that
    /// already existed on the target mask is someone's deliberate choice and is left alone.
    /// </summary>
    private bool IsInheritedPin(ProcEntry e, long childStart, ProcessSnapshot snap)
    {
        if (!snap.ParentOf.TryGetValue(e.Pid, out int parent)) return false;
        lock (_gate)
            return _pinned.TryGetValue(parent, out var p)
                   && IsSameLiveProcess(snap, parent, p.Name)
                   && p.PinnedAtTime != 0 && childStart > p.PinnedAtTime;
    }

    private void Deny(ProcEntry e, long? startTime, Exception ex)
    {
        long st = startTime ?? _source.GetStartTime(e.Pid) ?? 0;
        lock (_gate)
        {
            _denied[e.Pid] = new DeniedProcess(e.Name, st);
            if (_deniedNamesLogged.Add(e.Name))
                Log.Warn($"Skipped {e.Name} (PID {e.Pid}): {ex.Message}");
        }
    }

    /// <summary>
    /// Re-check every tracked record against a complete snapshot: drop records whose process
    /// exited or whose PID now belongs to a different process, retire stale recovery entries
    /// (#27), and notice pinned apps that put themselves back off the frequency CCD (#24).
    /// Excluded (game-tree) PIDs are never opened, not even to query.
    /// </summary>
    private void ValidateTracked(ProcessSnapshot snap, HashSet<int> excluded)
    {
        List<KeyValuePair<int, PinnedProcess>> pinned;
        List<KeyValuePair<int, DeniedProcess>> denied;
        List<KeyValuePair<int, PinJournalEntry>> unverified;
        lock (_gate)
        {
            pinned = _pinned.ToList();
            denied = _denied.ToList();
            unverified = _unverified.ToList();
        }
        ulong target = TargetMask;

        // Same instance? Prefer the creation time that came with the snapshot (no open at all).
        bool? SameInstance(int pid, long recorded)
        {
            if (recorded == 0) return true;
            if (snap.ByPid(pid) is { CreateTime: not 0 } entry) return entry.CreateTime == recorded;
            return _source.GetStartTime(pid) is long now ? now == recorded : null;
        }

        var dropPinned = new List<int>();
        var selfManaged = new List<PinnedProcess>();
        foreach (var (pid, info) in pinned)
        {
            if (!IsSameLiveProcess(snap, pid, info.Name)) { dropPinned.Add(pid); continue; }
            if (excluded.Contains(pid)) continue; // never opened, not even to query
            if (SameInstance(pid, info.StartTime) == false) { dropPinned.Add(pid); continue; }
            if (_source.Query(pid) is not { } q) continue; // cannot tell right now - keep
            if (info.StartTime != 0 && q.StartTime != info.StartTime) { dropPinned.Add(pid); continue; }
            if (target != 0 && q.Affinity != target) selfManaged.Add(info);
        }
        var dropDenied = new List<int>();
        foreach (var (pid, info) in denied)
        {
            if (!IsSameLiveProcess(snap, pid, info.Name)) { dropDenied.Add(pid); continue; }
            if (excluded.Contains(pid)) continue;
            if (SameInstance(pid, info.StartTime) == false) dropDenied.Add(pid);
        }
        var dropUnverified = new List<int>();
        foreach (var (pid, e) in unverified)
        {
            if (!IsSameLiveProcess(snap, pid, e.Name)) { dropUnverified.Add(pid); continue; }
            if (excluded.Contains(pid)) continue;
            if (SameInstance(pid, e.StartTime) == false) dropUnverified.Add(pid); // PID reused: the recorded instance is gone
        }

        foreach (var info in selfManaged)
        {
            // We no longer own its affinity. Put back a priority we lowered, then stop tracking it
            // and do not pin this instance again this session. If the priority cannot be put back
            // right now the record is KEPT (still journaled): the next check and the final
            // restore retry it, and the final restore never rewrites a mask the app changed.
            bool priorityDone = true;
            if (info.PriorityLowered)
            {
                try
                {
                    using var h = _source.Open(info.Pid);
                    if (h == null) priorityDone = false;
                    else if (h.StartTime == info.StartTime && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                        h.SetPriority(ProcessPriorityClass.Normal);
                }
                catch { priorityDone = false; }
            }
            lock (_gate)
            {
                _selfManaged.Add(info.Name);
                _denied[info.Pid] = new DeniedProcess(info.Name, info.StartTime);
                if (_selfManagedLogged.Add(info.Name))
                    Log.Info($"{info.Name} set its own CPU affinity back after being pinned. It manages its own affinity, so it is left alone (use its own setting to keep it off the V-Cache CCD).");
            }
            if (priorityDone) dropPinned.Add(info.Pid);
        }

        if (dropPinned.Count == 0 && dropDenied.Count == 0 && dropUnverified.Count == 0) return;
        lock (_gate)
        {
            foreach (var pid in dropPinned) _pinned.Remove(pid);
            foreach (var pid in dropDenied)
                if (!dropPinned.Contains(pid)) _denied.Remove(pid);
            foreach (var pid in dropUnverified) _unverified.Remove(pid);
            if (dropPinned.Count > 0 || dropUnverified.Count > 0) _journalDirty = true;
        }
    }

    /// <summary>Write the journal = every tracked change (+ optional planned ones). Returns false if it failed (retried later).</summary>
    private bool SaveJournal(IEnumerable<PinJournalEntry>? planned = null)
    {
        if (_journal == null) return true;
        if (_recoveryPending)
        {
            lock (_gate) _journalDirty = true;
            return false; // never overwrite a previous run's journal we have not processed
        }
        List<PinJournalEntry> entries;
        lock (_gate)
        {
            entries = _pinned.Values
                .Select(p => new PinJournalEntry(p.Pid, p.StartTime, p.Name, p.OriginalMask, p.PriorityLowered))
                .ToList();
            entries.AddRange(_unverified.Values);
        }
        if (planned != null) entries.AddRange(planned);
        bool ok = _journal.Save(entries);
        lock (_gate)
        {
            _journalDirty = !ok;
            if (ok) _journalOwned = true;
        }
        return ok;
    }

    // ---------------------------------------------------------------- restore

    /// <summary>Exact restore of a process this engine pinned. Priority first, so a failure leaves the affinity marker for recovery.</summary>
    private RestoreOutcome RestoreOne(PinnedProcess info)
    {
        try
        {
            using var h = _source.Open(info.Pid);
            if (h == null) return RestoreOutcome.Gone;                                          // exited
            if (info.StartTime != 0 && h.StartTime != info.StartTime) return RestoreOutcome.Gone; // PID reused
            ulong all = _topology.AllCoresMask;
            ulong mask = info.OriginalMask != 0 && (info.OriginalMask & ~all) == 0 ? info.OriginalMask : all;
            if (info.PriorityLowered && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                h.SetPriority(ProcessPriorityClass.Normal); // throws -> Failed -> kept and retried
            ulong target = TargetMask;
            if (target != 0 && h.GetAffinity() != target)
            {
                // Changed since we pinned it (by the app or the user): its latest mask wins (#24).
                lock (_gate)
                    if (_selfManagedLogged.Add(info.Name))
                        Log.Info($"{info.Name} changed its CPU affinity after being pinned; its own setting is kept.");
                return RestoreOutcome.Relinquished;
            }
            h.SetAffinity(mask);
            return RestoreOutcome.Restored;
        }
        catch
        {
            return RestoreOutcome.Failed; // kept and retried (both steps are idempotent)
        }
    }

    /// <summary>
    /// Check one journal entry from a previous run against the live process and restore it if
    /// every condition holds. Used for crash recovery and for every retry of it.
    /// </summary>
    private RecoverOutcome RecoverEntry(PinJournalEntry e, ProcessSnapshot snap, HashSet<int> excluded)
    {
        ulong all = _topology.AllCoresMask;
        ulong target = TargetMask;
        if (IsProtected(e.Name) || !IsSameLiveProcess(snap, e.Pid, e.Name)) return RecoverOutcome.Drop;
        if (excluded.Contains(e.Pid)) return RecoverOutcome.Retry; // never opened while it belongs to a running game
        if (e.OriginalMask == 0 || (e.OriginalMask & ~all) != 0)
        {
            Log.Warn($"Recovery: {e.Name} (PID {e.Pid}) has an invalid recorded mask 0x{e.OriginalMask:X} - left as is.");
            return RecoverOutcome.Drop;
        }
        try
        {
            using var h = _source.Open(e.Pid);
            if (h == null || !snap.IsSameInstance(e.Pid, h) || h.StartTime != e.StartTime) return RecoverOutcome.Drop;
            ulong current = h.GetAffinity();
            if (current != target)
            {
                if (e.PriorityLowered && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                    h.SetPriority(ProcessPriorityClass.Normal);
                Log.Info($"Recovery: {e.Name} (PID {e.Pid}) is no longer limited to the frequency CCD (now 0x{current:X}) - its affinity is left as is.");
                return RecoverOutcome.Drop;
            }
            if (e.PriorityLowered && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                h.SetPriority(ProcessPriorityClass.Normal);
            h.SetAffinity(e.OriginalMask);
            return RecoverOutcome.Restored;
        }
        catch (Exception ex)
        {
            Log.Warn($"Recovery: could not restore {e.Name} (PID {e.Pid}) yet: {ex.Message}");
            return RecoverOutcome.Retry;
        }
    }

    /// <summary>
    /// Restore every process this engine (or a previous run) changed. A process that belongs to
    /// a running game - including one added to the Games list after it was pinned - is never
    /// opened; it stays tracked and is restored once it is no longer part of a game. Processes
    /// that cannot be restored right now also stay tracked (and in the journal) and are retried.
    /// The journal is deleted only when nothing is left.
    /// </summary>
    public int RestoreAll()
    {
        lock (_mutation)
        {
            Interlocked.Increment(ref _mutationSeq);
            List<PinnedProcess> pinned;
            List<PinJournalEntry> unverified;
            lock (_gate)
            {
                pinned = _pinned.Values.ToList();
                unverified = _unverified.Values.ToList();
                _denied.Clear();
                _deniedNamesLogged.Clear();
            }

            int restored = 0, heldByGame = 0;
            if (pinned.Count + unverified.Count > 0)
            {
                ProcessSnapshot snap;
                try { snap = TakeSnapshot(); }
                catch (Exception ex)
                {
                    // Without a snapshot the game's tree is unknown: touch nothing, keep everything.
                    Log.Warn($"Restore postponed: running processes could not be listed ({ex.Message}). {pinned.Count + unverified.Count} process(es) stay tracked.");
                    SaveJournal();
                    return 0;
                }
                HashSet<int> excluded = GameTree(snap);

                foreach (var info in pinned)
                {
                    if (!IsSameLiveProcess(snap, info.Pid, info.Name)) { lock (_gate) _pinned.Remove(info.Pid); continue; }
                    // Running listed games are roots of 'excluded', so a process reclassified as a game is held here.
                    if (excluded.Contains(info.Pid)) { heldByGame++; continue; }
                    var outcome = RestoreOne(info);
                    if (outcome == RestoreOutcome.Failed) continue;
                    if (outcome == RestoreOutcome.Restored) restored++;
                    // Relinquished: priority put back, the app's own mask kept - nothing left to restore.
                    lock (_gate) _pinned.Remove(info.Pid);
                }
                foreach (var e in unverified)
                {
                    var outcome = RecoverEntry(e, snap, excluded);
                    if (outcome == RecoverOutcome.Retry) continue;
                    if (outcome == RecoverOutcome.Restored) restored++;
                    lock (_gate) _unverified.Remove(e.Pid);
                }
            }

            int left = PendingRestoreCount;
            if (left == 0)
            {
                bool owned;
                lock (_gate) owned = _journalOwned;
                if (_journal != null && owned && !_journal.Delete()) lock (_gate) _journalDirty = true;
            }
            else
            {
                SaveJournal();
                if (heldByGame > 0)
                    Log.Info($"{heldByGame} pinned process(es) now belong to a running game, so they were not touched; they are restored once that game exits.");
                if (left > heldByGame)
                    Log.Warn($"{left - heldByGame} process(es) could not be restored right now; they stay tracked and will be retried (also after a restart).");
            }
            return restored;
        }
    }

    /// <summary>
    /// Crash recovery: restore every process listed in the pin journal left by a previous run
    /// that did not exit cleanly. Call once at startup, before <see cref="Start"/>. A process is
    /// restored only if PID, creation time and name still match, it is not protected or part
    /// of a running game, its recorded mask is valid for this CPU, and it is still exactly on
    /// the frequency CCD (so later manual changes are respected). Entries that cannot be checked
    /// right now are kept and re-checked in full on every retry.
    /// </summary>
    public int RecoverFromJournal()
    {
        if (_journal == null) return 0;
        lock (_mutation)
        {
            Interlocked.Increment(ref _mutationSeq);
            if (!_topology.IsDualCcdX3D || TargetMask == 0)
            {
                if (_journal.Exists)
                    Log.Warn("A pin journal exists but this CPU could not be confirmed as a dual-CCD X3D, so it cannot be checked safely. It was kept; use Emergency restore if needed.");
                return 0;
            }

            var status = _journal.Load(out var entries);
            if (status == JournalReadStatus.Unavailable)
            {
                _recoveryPending = true;
                return 0;
            }
            if (status != JournalReadStatus.Ok)
            {
                _recoveryPending = false;
                return 0;
            }
            if (entries.Count == 0)
            {
                _recoveryPending = false;
                _journal.Delete();
                return 0;
            }

            if (!_recoveryPending)
                Log.Warn($"Found a pin journal from a previous run that did not exit cleanly ({entries.Count} process(es)). Restoring.");
            ProcessSnapshot snap;
            try { snap = TakeSnapshot(); }
            catch (Exception ex)
            {
                if (!_recoveryPending)
                    Log.Warn($"Recovery postponed: running processes could not be listed ({ex.Message}). The journal was kept.");
                _recoveryPending = true;
                return 0;
            }
            _recoveryPending = false;

            lock (_gate) _journalOwned = true;
            HashSet<int> excluded = GameTree(snap);
            int restored = 0, dropped = 0;
            var retry = new List<PinJournalEntry>();

            foreach (var e in entries)
            {
                switch (RecoverEntry(e, snap, excluded))
                {
                    case RecoverOutcome.Restored: restored++; break;
                    case RecoverOutcome.Drop: dropped++; break;
                    default: retry.Add(e); break;
                }
            }

            if (retry.Count == 0 && PendingRestoreCount == 0)
            {
                _journal.Delete();
            }
            else
            {
                lock (_gate)
                    foreach (var e in retry)
                        _unverified[e.Pid] = e;
                SaveJournal();
            }
            Log.Ok($"Recovery: restored {restored} process(es) from the previous run; {dropped} exited, changed by hand or invalid; {retry.Count} kept for retry.");
            return restored;
        }
    }

    /// <summary>
    /// Emergency restore: first restore everything this engine tracks exactly (see
    /// <see cref="RestoreAll"/>), then set every other listed background app that is still limited
    /// to exactly the frequency CCD (left by a crash or an older version) back to all cores. Apps
    /// with any other affinity, protected processes and the game's process tree are never opened.
    /// </summary>
    public (int Exact, int Swept) RestoreAllByName()
    {
        lock (_mutation)
        {
            Interlocked.Increment(ref _mutationSeq);
            int recovered = _recoveryPending ? RecoverFromJournal() : 0;
            int exact = recovered + RestoreAll();
            ulong target = TargetMask;
            if (target == 0) return (exact, 0);
            if (_recoveryPending)
            {
                // The sweep would reset apps to all cores before their exact originals are known.
                Log.Warn($"Emergency restore: the crash journal from the previous run could not be processed yet, so only {exact} tracked process(es) were restored. Try again in a moment.");
                return (exact, 0);
            }

            ProcessSnapshot snap;
            try { snap = TakeSnapshot(); }
            catch (Exception ex)
            {
                Log.Warn($"Emergency restore: running processes could not be listed ({ex.Message}). Restored {exact} tracked process(es) only.");
                return (exact, 0);
            }

            HashSet<int> excluded = GameTree(snap);
            HashSet<int> tracked;
            List<string> apps;
            lock (_gate)
            {
                apps = _config.BackgroundApps.ToList();
                tracked = _pinned.Keys.Concat(_unverified.Keys).ToHashSet();
            }
            ulong all = _topology.AllCoresMask;
            int n = 0;
            foreach (var exe in apps)
            {
                if (IsProtected(exe) || IsListedGame(ProcessNames.StripExe(exe))) continue;
                foreach (var e in snap.ByName(exe))
                {
                    if (excluded.Contains(e.Pid) || tracked.Contains(e.Pid)) continue;
                    try
                    {
                        using var h = _source.Open(e.Pid);
                        if (h == null || !snap.IsSameInstance(e.Pid, h)) continue;
                        if (h.GetAffinity() != target) continue;
                        h.SetAffinity(all);
                        n++;
                    }
                    catch { }
                }
            }
            Log.Ok($"Emergency restore: {exact} tracked process(es) restored exactly, {n} other listed process(es) on the frequency CCD set back to all cores.");
            return (exact, n);
        }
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
