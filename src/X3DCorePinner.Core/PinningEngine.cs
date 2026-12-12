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

    private enum RestoreOutcome { Restored, Gone, Failed }

    private readonly CpuTopology _topology;
    private readonly IProcessSource _source;
    private readonly PinJournal? _journal;
    private readonly object _gate = new();      // state + collections (short holds)
    private readonly object _mutation = new();  // whole pin / restore / recovery transactions
    private readonly object _life = new();      // Start / Stop
    // PID -> process this engine has changed and not yet restored (includes failed restores, retried later).
    private readonly Dictionary<int, PinnedProcess> _pinned = new();
    private readonly Dictionary<int, DeniedProcess> _denied = new();
    private readonly HashSet<string> _deniedNamesLogged = new(StringComparer.OrdinalIgnoreCase);
    // Every PID seen in the game's process tree this session - kept even if an intermediate
    // launcher exits, so its descendants stay excluded.
    private readonly HashSet<int> _sessionGameTree = new();
    private bool _journalDirty;
    private bool _journalWarned;
    // The journal on disk is ours to delete only after we wrote it or finished recovering it.
    private bool _journalOwned;
    // A previous run's journal could not be read/checked yet - retried before we overwrite it.
    private bool _recoveryPending;
    // True between Start and Stop. Read without locks by the loop (Stop holds _life while it waits for the loop).
    private volatile bool _running;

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

    public bool IsRunning => Volatile.Read(ref _loop) is { IsCompleted: false };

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
        lock (_life)
        {
            if (_loop is { IsCompleted: false })
            {
                if (_cts is { IsCancellationRequested: true })
                    Log.Warn("Protection is still shutting down from the last pause; try again in a moment.");
                return;
            }
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _running = true;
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
            if (_cts == null) return true;
            _running = false;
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
            EndSessionIfActive("protection paused");
        }
    }

    private ProcessSnapshot TakeSnapshot() => ProcessSnapshot.Take(_source);

    /// <summary>One engine step: detect the game, start/extend/end the session. Internal for self-tests.</summary>
    internal void Tick(CancellationToken token)
    {
        var snap = TakeSnapshot();
        string? game = FindRunningGame(snap);
        string? active;
        lock (_gate) active = _currentGame;

        if (game != null && active == null)
        {
            // New session: give the game a moment to spawn, then pin (a second snapshot, by design).
            Log.Ok($"{game} detected.");
            if (GameSettleDelay > TimeSpan.Zero) token.WaitHandle.WaitOne(GameSettleDelay);
            if (token.IsCancellationRequested) return;

            snap = TakeSnapshot();
            game = FindRunningGame(snap); // identity after the settle wait (a launcher may have handed over)
            if (game == null)
            {
                Log.Info("The game closed before protection started.");
                return;
            }

            lock (_gate)
            {
                _currentGame = game;
                _sessionStart = DateTime.Now;
                _sessionPinnedTotal = 0;
                _sessionGameTree.Clear();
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
        lock (_gate) _sessionGameTree.Clear();
        if (game != null)
        {
            var dur = DateTime.Now - start;
            Log.Ok($"{game} session ended ({reason}) after {dur.TotalMinutes:0} min. Restored {restored} process(es).");
            if (_topology.IsDualCcdX3D && _running)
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

    /// <summary>
    /// PIDs that must never be opened: every running listed game, everything it started, and
    /// (during a session) everything seen in the game's tree earlier this session.
    /// </summary>
    private HashSet<int> GameTree(ProcessSnapshot snap)
    {
        HashSet<string> games;
        lock (_gate) games = new HashSet<string>(_config.Games.Select(ProcessNames.StripExe), StringComparer.OrdinalIgnoreCase);
        var roots = games.SelectMany(snap.ByName).Select(e => e.Pid).ToList();
        var tree = roots.Count == 0 ? new HashSet<int>() : ProcessTree.Descendants(snap.ParentOf, roots);
        lock (_gate)
        {
            if (_currentGame != null) _sessionGameTree.UnionWith(tree);
            tree.UnionWith(_sessionGameTree);
        }
        return tree;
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
    private int PinPass(ProcessSnapshot snap)
    {
        lock (_mutation)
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
            ulong allCores = _topology.AllCoresMask;

            ValidateTracked(snap);
            HashSet<int> excluded = GameTree(snap);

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
                        if (excluded.Contains(e.Pid)) continue;
                        lock (_gate)
                        {
                            if (_pinned.ContainsKey(e.Pid) || _denied.ContainsKey(e.Pid)) continue;
                        }

                        IProcessHandle? h = null;
                        try
                        {
                            h = _source.Open(e.Pid);
                            if (h == null) continue;                              // exited since the snapshot
                            if (!snap.IsSameInstance(h)) { h.Dispose(); continue; } // PID reused after the snapshot
                            ulong original = ResolveOriginalMask(h.GetAffinity(), target, allCores);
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
                        lock (_gate) _pinned[e.Pid] = new PinnedProcess(e.Name, e.Pid, original, lowered, DateTime.Now, h.StartTime);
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
    /// Drop tracked records whose process exited or whose PID now belongs to a different
    /// process (same name, new creation time). Only called with a complete snapshot.
    /// </summary>
    private void ValidateTracked(ProcessSnapshot snap)
    {
        List<KeyValuePair<int, PinnedProcess>> pinned;
        List<KeyValuePair<int, DeniedProcess>> denied;
        lock (_gate)
        {
            pinned = _pinned.ToList();
            denied = _denied.ToList();
        }

        var dropPinned = new List<int>();
        foreach (var (pid, info) in pinned)
        {
            if (!IsSameLiveProcess(snap, pid, info.Name)) { dropPinned.Add(pid); continue; }
            if (info.StartTime != 0 && _source.GetStartTime(pid) is long now && now != info.StartTime) dropPinned.Add(pid);
        }
        var dropDenied = new List<int>();
        foreach (var (pid, info) in denied)
        {
            if (!IsSameLiveProcess(snap, pid, info.Name)) { dropDenied.Add(pid); continue; }
            if (info.StartTime != 0 && _source.GetStartTime(pid) is long now && now != info.StartTime) dropDenied.Add(pid);
        }

        if (dropPinned.Count == 0 && dropDenied.Count == 0) return;
        lock (_gate)
        {
            foreach (var pid in dropPinned) _pinned.Remove(pid);
            foreach (var pid in dropDenied) _denied.Remove(pid);
            if (dropPinned.Count > 0) _journalDirty = true;
        }
    }

    /// <summary>Write the journal = every tracked change (+ optional planned ones). Returns false if it failed (retried later).</summary>
    private bool SaveJournal(IEnumerable<PinJournalEntry>? planned = null)
    {
        if (_journal == null) return true;
        if (_recoveryPending)
        {
            RecoverFromJournal();
            if (_recoveryPending)
            {
                lock (_gate) _journalDirty = true;
                return false; // never overwrite a previous run's journal we have not processed
            }
        }
        List<PinJournalEntry> entries;
        lock (_gate)
            entries = _pinned.Values
                .Select(p => new PinJournalEntry(p.Pid, p.StartTime, p.Name, p.OriginalMask, p.PriorityLowered))
                .ToList();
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

    private RestoreOutcome RestoreOne(PinnedProcess info)
    {
        try
        {
            using var h = _source.Open(info.Pid);
            if (h == null) return RestoreOutcome.Gone;                                          // exited
            if (info.StartTime != 0 && h.StartTime != info.StartTime) return RestoreOutcome.Gone; // PID reused
            ulong all = _topology.AllCoresMask;
            ulong mask = info.OriginalMask != 0 && (info.OriginalMask & ~all) == 0 ? info.OriginalMask : all;
            h.SetAffinity(mask);
            if (info.PriorityLowered && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                h.SetPriority(ProcessPriorityClass.Normal);
            return RestoreOutcome.Restored;
        }
        catch
        {
            return RestoreOutcome.Failed; // kept and retried (affinity and priority are both re-applied)
        }
    }

    /// <summary>
    /// Restore every process this engine changed to its original affinity/priority. Processes
    /// that could not be restored right now stay tracked (and in the journal) and are retried
    /// on the next restore or the next start; the journal is deleted only when nothing is left.
    /// </summary>
    public int RestoreAll()
    {
        lock (_mutation)
        {
            List<PinnedProcess> snapshot;
            lock (_gate) snapshot = _pinned.Values.ToList();

            int restored = 0;
            foreach (var info in snapshot)
            {
                var outcome = RestoreOne(info);
                if (outcome == RestoreOutcome.Failed) continue;
                if (outcome == RestoreOutcome.Restored) restored++;
                lock (_gate) _pinned.Remove(info.Pid);
            }

            int left;
            lock (_gate)
            {
                _denied.Clear();
                _deniedNamesLogged.Clear();
                left = _pinned.Count;
            }
            if (left == 0)
            {
                bool owned;
                lock (_gate) owned = _journalOwned;
                if (_journal != null && owned && !_journal.Delete()) lock (_gate) _journalDirty = true;
            }
            else
            {
                SaveJournal();
                Log.Warn($"{left} process(es) could not be restored right now; they stay tracked and will be retried (also after a restart).");
            }
            return restored;
        }
    }

    /// <summary>
    /// Crash recovery: restore every process listed in the pin journal left by a previous run
    /// that did not exit cleanly. Call once at startup, before <see cref="Start"/>. A process is
    /// restored only if PID, creation time and name still match, it is not protected or part
    /// of a running game, its recorded mask is valid for this CPU, and it is still exactly on
    /// the frequency CCD (so later manual changes are respected). Entries that fail for a
    /// temporary reason are kept and retried.
    /// </summary>
    public int RecoverFromJournal()
    {
        if (_journal == null) return 0;
        lock (_mutation)
        {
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
            _recoveryPending = false;
            if (status != JournalReadStatus.Ok) return 0;
            if (entries.Count == 0)
            {
                _journal.Delete();
                return 0;
            }

            Log.Warn($"Found a pin journal from a previous run that did not exit cleanly ({entries.Count} process(es)). Restoring.");
            ProcessSnapshot snap;
            try { snap = TakeSnapshot(); }
            catch (Exception ex)
            {
                Log.Warn($"Recovery postponed: running processes could not be listed ({ex.Message}). The journal was kept.");
                _recoveryPending = true;
                return 0;
            }

            lock (_gate) _journalOwned = true;
            HashSet<int> excluded = GameTree(snap);
            ulong all = _topology.AllCoresMask;
            ulong target = TargetMask;
            int restored = 0, skipped = 0;
            var retry = new List<PinJournalEntry>();

            foreach (var e in entries)
            {
                if (IsProtected(e.Name) || excluded.Contains(e.Pid) || !IsSameLiveProcess(snap, e.Pid, e.Name)) { skipped++; continue; }
                if (e.OriginalMask == 0 || (e.OriginalMask & ~all) != 0)
                {
                    Log.Warn($"Recovery: {e.Name} (PID {e.Pid}) has an invalid recorded mask 0x{e.OriginalMask:X} - left as is.");
                    skipped++;
                    continue;
                }
                try
                {
                    using var h = _source.Open(e.Pid);
                    if (h == null || !snap.IsSameInstance(h) || h.StartTime != e.StartTime) { skipped++; continue; }
                    ulong current = h.GetAffinity();
                    if (current != target)
                    {
                        Log.Info($"Recovery: {e.Name} (PID {e.Pid}) is no longer limited to the frequency CCD (now 0x{current:X}) - left as is.");
                        skipped++;
                        continue;
                    }
                    h.SetAffinity(e.OriginalMask);
                    if (e.PriorityLowered && h.GetPriority() == ProcessPriorityClass.BelowNormal)
                        h.SetPriority(ProcessPriorityClass.Normal);
                    restored++;
                }
                catch (Exception ex)
                {
                    retry.Add(e);
                    Log.Warn($"Recovery: could not restore {e.Name} (PID {e.Pid}) yet: {ex.Message}");
                }
            }

            if (retry.Count == 0)
            {
                _journal.Delete();
            }
            else
            {
                // Keep them tracked: retried by the next restore and kept in every later journal write.
                lock (_gate)
                    foreach (var e in retry)
                        _pinned[e.Pid] = new PinnedProcess(e.Name, e.Pid, e.OriginalMask, e.PriorityLowered, DateTime.Now, e.StartTime);
                SaveJournal();
            }
            Log.Ok($"Recovery: restored {restored} process(es) from the previous run; {skipped} exited, changed by hand or excluded; {retry.Count} kept for retry.");
            return restored;
        }
    }

    /// <summary>
    /// Emergency restore: first restore everything this engine changed exactly, then set every
    /// other listed background app that is still limited to exactly the frequency CCD (left by
    /// a crash or an older version) back to all cores. Apps with any other affinity, protected
    /// processes and the game's process tree are not touched.
    /// </summary>
    public int RestoreAllByName()
    {
        lock (_mutation)
        {
            int exact = RestoreAll();
            ulong target = TargetMask;
            if (target == 0) return exact;

            ProcessSnapshot snap;
            try { snap = TakeSnapshot(); }
            catch (Exception ex)
            {
                Log.Warn($"Emergency restore: running processes could not be listed ({ex.Message}). Restored {exact} tracked process(es) only.");
                return exact;
            }

            HashSet<int> excluded = GameTree(snap);
            List<string> apps;
            lock (_gate) apps = _config.BackgroundApps.ToList();
            ulong all = _topology.AllCoresMask;
            int n = 0;
            foreach (var exe in apps)
            {
                if (IsProtected(exe)) continue;
                foreach (var e in snap.ByName(exe))
                {
                    if (excluded.Contains(e.Pid)) continue;
                    try
                    {
                        using var h = _source.Open(e.Pid);
                        if (h == null || !snap.IsSameInstance(h)) continue;
                        if (h.GetAffinity() != target) continue;
                        h.SetAffinity(all);
                        n++;
                    }
                    catch { }
                }
            }
            Log.Ok($"Emergency restore: {exact} tracked process(es) restored exactly, {n} other listed process(es) on the frequency CCD set back to all cores.");
            return exact + n;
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
