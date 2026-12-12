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

    public DriverHealthStatus Status { get; private set; } = DriverHealthStatus.Unknown;

    /// <summary>Average % of frequency-CCD CPUs parked over the current window (null without data).</summary>
    public double? WindowParkedPct => _window.Count == 0 ? null : _window.Average(s => s.ParkedPct);

    public void StartSession(DateTime now)
    {
        _window.Clear();
        _sessionStart = now;
        _active = true;
        Status = DriverHealthStatus.Unknown;
    }

    public void EndSession()
    {
        _window.Clear();
        _active = false;
        Status = DriverHealthStatus.Unknown;
    }

    /// <summary>Feed one sample (null = parking counter unavailable). Returns the current status.</summary>
    public DriverHealthStatus Add(DateTime time, double? frequencyCcdParkedPct)
    {
        if (!_active) return Status;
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
        Status = unparkedShare >= UnparkedShareForWarning ? DriverHealthStatus.NotParking : DriverHealthStatus.Healthy;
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
                if (sample != null) _eval.Add(sample.Time, parked);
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
                         "The game may not be steered to the V-Cache CCD. Check Diagnostics: power plan (Balanced), Game Mode, AMD 3D V-Cache driver service.");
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
