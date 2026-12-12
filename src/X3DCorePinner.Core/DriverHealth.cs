// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
namespace X3DCorePinner.Core;

public enum DriverHealthStatus
{
    /// <summary>Not enough data yet (warm-up, no session, or parking counters unavailable).</summary>
    Unknown,
    /// <summary>The frequency CCD is parked most of the time while the game runs - the V-Cache driver is steering the game.</summary>
    Healthy,
    /// <summary>The frequency CCD stays unparked while the game runs - the driver is probably not steering it.</summary>
    NotParking
}

/// <summary>
/// Decides whether AMD's 3D V-Cache Performance Optimizer is doing its half of the job
/// during a game session. When it detects a game it parks the frequency CCD so the game
/// runs on the V-Cache CCD; if the frequency CCD stays unparked, pinning background apps
/// helps far less (wrong power plan, game not detected, service stopped...).
///
/// Pure logic (no timers, no PDH) so it can be tested with synthetic samples.
/// </summary>
public sealed class ParkingHealthEvaluator
{
    private readonly Queue<(DateTime Time, double ParkedPct)> _window = new();
    private readonly Queue<(DateTime Time, double Margin)> _residency = new();
    private DateTime _sessionStart;
    private DateTime _lastSample;
    private bool _active;

    /// <summary>Samples taken in the first part of a session are ignored (game still loading).</summary>
    public TimeSpan WarmUp { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Length of the sliding window the verdict is based on.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Minimum samples in the window before a verdict is given.</summary>
    public int MinSamples { get; init; } = 10;

    /// <summary>A sample counts as "parked" when at least this % of frequency-CCD logical CPUs are parked.</summary>
    public double ParkedThresholdPct { get; init; } = 50;

    /// <summary>NotParking when at least this share of the window's samples is below the threshold.</summary>
    public double UnparkedShareForWarning { get; init; } = 0.8;

    // #25: pinned background apps keep the frequency CCD cores awake, so "0% parked" can be a
    // false warning even while the driver steers the game correctly. When residency samples are
    // supplied (V-Cache vs frequency CCD utilisation), a confirmed V-Cache residency overrides
    // the parking-based verdict.
    /// <summary>Minimum utilisation margin (V-Cache % minus frequency %) for a residency sample.</summary>
    public double ResidencyMarginPct { get; init; } = 10;

    /// <summary>Residency confirmed when at least this share of recent samples shows the margin.</summary>
    public double ResidencyShareForOk { get; init; } = 0.7;

    public DriverHealthStatus Status { get; private set; } = DriverHealthStatus.Unknown;

    /// <summary>True when recent utilisation samples show the workload sits on the V-Cache CCD (#25).</summary>
    public bool ResidencyConfirmed
    {
        get
        {
            // Enough fresh samples are required; missing evidence never counts as confirmation.
            if (_residency.Count < MinSamples) return false;
            return _residency.Count(r => r.Margin >= ResidencyMarginPct) / (double)_residency.Count >= ResidencyShareForOk;
        }
    }

    /// <summary>Human-readable explanation of the current verdict, for the UI (#25).</summary>
    public string? VerdictNote => Status switch
    {
        DriverHealthStatus.Healthy when _residency.Count > 0 && ResidencyConfirmed &&
            (_window.Count == 0 || _window.Average(s => s.ParkedPct) < ParkedThresholdPct) =>
            "Parking is not measurable while pinned apps keep the frequency CCD awake. CPU load is concentrated on the V-Cache CCD (an aggregate-load heuristic, not a per-game measurement), so no warning is shown.",
        DriverHealthStatus.NotParking =>
            "The game may not be steered to the V-Cache CCD. Check Diagnostics: power plan (Balanced), Game Mode, AMD 3D V-Cache driver service.",
        _ => null
    };

    /// <summary>Average % of frequency-CCD CPUs parked over the current window (null without data).</summary>
    public double? WindowParkedPct => _window.Count == 0 ? null : _window.Average(s => s.ParkedPct);

    public void StartSession(DateTime now)
    {
        _window.Clear();
        _residency.Clear();
        _sessionStart = now;
        _active = true;
        Status = DriverHealthStatus.Unknown;
    }

    public void EndSession()
    {
        _window.Clear();
        _residency.Clear();
        _active = false;
        Status = DriverHealthStatus.Unknown;
    }

    /// <summary>
    /// Feed one sample (null = parking counter unavailable). Returns the current status.
    /// <paramref name="vCacheUtilPct"/> / <paramref name="freqUtilPct"/> are optional utilisation
    /// readings used for the residency override (#25); pass nulls to keep the old behaviour.
    /// </summary>
    public DriverHealthStatus Add(DateTime time, double? frequencyCcdParkedPct,
        double? vCacheUtilPct = null, double? freqUtilPct = null)
    {
        if (!_active) return Status;

        if (vCacheUtilPct is double v && freqUtilPct is double f && time - _sessionStart >= WarmUp)
            _residency.Enqueue((time, v - f));
        // Expire on EVERY observation, so stale residency evidence cannot keep confirming.
        while (_residency.Count > 0 && time - _residency.Peek().Time > Window) _residency.Dequeue();

        if (frequencyCcdParkedPct is not double pct)
        {
            // No reading: once the last real reading is older than the window, the verdict expires.
            if (_window.Count > 0 && time - _lastSample > Window)
            {
                _window.Clear();
                Status = DriverHealthStatus.Unknown;
            }
            return Status;
        }
        if (time - _sessionStart < WarmUp) return Status;

        _lastSample = time;
        _window.Enqueue((time, pct));
        while (_window.Count > 0 && time - _window.Peek().Time > Window) _window.Dequeue();

        if (_window.Count < MinSamples) return Status;
        double unparkedShare = _window.Count(s => s.ParkedPct < ParkedThresholdPct) / (double)_window.Count;
        if (unparkedShare >= UnparkedShareForWarning)
        {
            // #25: unparked cores can be our own pinned apps keeping them busy. If the workload
            // is confirmed on the V-Cache CCD, the driver IS steering - do not warn.
            Status = ResidencyConfirmed ? DriverHealthStatus.Healthy : DriverHealthStatus.NotParking;
        }
        else
        {
            Status = DriverHealthStatus.Healthy;
        }
        return Status;
    }
}

/// <summary>
/// Samples frequency-CCD parking every couple of seconds while a game session is active
/// and raises <see cref="StatusChanged"/> when the verdict changes. Runs on a thread-pool
/// timer so it also works while the main window is closed (tray only).
/// </summary>
public sealed class DriverHealthWatcher : IDisposable
{
    private readonly CpuTopology _topo;
    private readonly ParkingHealthEvaluator _eval = new();
    private readonly object _gate = new();
    private CcdMonitor? _monitor;
    private Timer? _timer;
    private bool _warnedThisSession;

    public DriverHealthWatcher(CpuTopology topo) => _topo = topo;

    public event Action<DriverHealthStatus>? StatusChanged;

    public DriverHealthStatus Status
    {
        get { lock (_gate) return _eval.Status; }
    }

    public double? FrequencyParkedPct
    {
        get { lock (_gate) return _eval.WindowParkedPct; }
    }

    /// <summary>Begin watching a new game session.</summary>
    public void Start()
    {
        if (!_topo.IsDualCcdX3D) return;
        lock (_gate)
        {
            StopLocked();
            _monitor = new CcdMonitor(_topo);
            if (!_monitor.ParkingSupported)
            {
                Log.Info("Driver health check unavailable: the Parking Status performance counter is not present.");
                _monitor.Dispose();
                _monitor = null;
                return;
            }
            _eval.StartSession(DateTime.Now);
            _warnedThisSession = false;
            _timer = new Timer(_ => OnTimer(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    public void Stop()
    {
        bool changed;
        lock (_gate)
        {
            changed = _eval.Status != DriverHealthStatus.Unknown;
            StopLocked();
        }
        if (changed) StatusChanged?.Invoke(DriverHealthStatus.Unknown);
    }

    private void StopLocked()
    {
        _timer?.Dispose();
        _timer = null;
        _monitor?.Dispose();
        _monitor = null;
        _eval.EndSession();
    }

    private void OnTimer()
    {
        DriverHealthStatus before, after;
        double? parked = null;
        lock (_gate)
        {
            if (_monitor == null) return;
            before = _eval.Status;
            try
            {
                var sample = _monitor.Sample();
                parked = sample?.Ccds.FirstOrDefault(c => c.Ccd.IsFrequency)?.ParkedPct;
                // #25: same sample carries per-CCD utilisation for the residency override.
                double? vUtil = sample?.Ccds.FirstOrDefault(c => c.Ccd.IsVCache)?.AvgUtilPct;
                double? fUtil = sample?.Ccds.FirstOrDefault(c => c.Ccd.IsFrequency)?.AvgUtilPct;
                if (sample != null) _eval.Add(sample.Time, parked, vUtil, fUtil);
            }
            catch (Exception ex)
            {
                Log.Warn($"Driver health sample failed: {ex.Message}");
            }
            after = _eval.Status;
            if (after == DriverHealthStatus.NotParking && !_warnedThisSession)
            {
                _warnedThisSession = true;
                Log.Warn($"V-Cache driver check: the frequency CCD is not being parked while the game runs (avg {_eval.WindowParkedPct:0}% parked). " +
                         (_eval.VerdictNote ?? "The game may not be steered to the V-Cache CCD."));
            }
        }
        if (after != before)
        {
            try { StatusChanged?.Invoke(after); } catch { }
        }
    }

    public void Dispose()
    {
        lock (_gate) StopLocked();
    }
}
