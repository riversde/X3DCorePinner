// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License

namespace X3DCorePinner.Core;

/// <summary>
/// #8: process-start notifications. Implementations raise <see cref="ProcessStarted"/> with the
/// new process's PID and image name; the engine pins listed apps immediately instead of waiting
/// for the next polling tick. The polling tick stays as a backstop, so a missed event only
/// delays a pin by one interval - it never causes a wrong write.
/// </summary>
public interface IProcessStartSource : IDisposable
{
    event Action<int, string>? ProcessStarted;

    /// <summary>Begin listening. Must not throw; implementations log and stay silent on failure.</summary>
    void Start();

    /// <summary>Stop listening. Safe to call multiple times.</summary>
    void Stop();

    /// <summary>False when the watcher could not be started (the tick backstop still works).</summary>
    bool IsAvailable { get; }
}

/// <summary>
/// WMI <c>Win32_ProcessStartTrace</c> watcher. Events arrive on a thread-pool thread; the
/// engine serialises them behind its mutation lock, so no extra locking is needed here.
/// </summary>
public sealed class WmiProcessStartSource : IProcessStartSource
{
    private System.Management.ManagementEventWatcher? _watcher;
    private System.Management.ManagementScope? _scope;
    private volatile bool _disposed;

    public event Action<int, string>? ProcessStarted;

    public bool IsAvailable { get; private set; }

    /// <summary>Why the last Start() failed (null when it succeeded), for the log and the CI smoke test.</summary>
    public string? LastError { get; private set; }

    public void Start()
    {
        if (_disposed || IsAvailable) return;
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            // No Locale: WMI expects "MS_<LCID>" there and rejects other forms with "Invalid
            // parameter" (1.3.0 test build). ProcessName is the image file name, never localized.
            var scope = new System.Management.ManagementScope(@"\\.\root\cimv2");
            scope.Connect();
            // The standard form for this extrinsic event class (Microsoft samples use SELECT *).
            var query = new System.Management.WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
            _scope = scope;
            _watcher = new System.Management.ManagementEventWatcher(scope, query);
            _watcher.EventArrived += OnEventArrived;
            _watcher.Start();
            IsAvailable = true;
            LastError = null;
            Log.Ok("Event-driven pinning active (WMI process-start notifications).");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            string hr = ex is System.Runtime.InteropServices.COMException com ? $" 0x{com.HResult:X8}"
                      : ex is System.Management.ManagementException mex ? $" {mex.ErrorCode}" : "";
            LastError = $"{ex.GetType().Name}{hr}: {ex.Message.Trim()}";
            Log.Warn($"Event-driven pinning unavailable ({LastError}); the polling tick stays the backstop.");
            try { _watcher?.Dispose(); } catch { }
            _watcher = null;
            _scope = null;
        }
    }

    private void OnEventArrived(object? sender, System.Management.EventArrivedEventArgs e)
    {
        try
        {
            if (_disposed) return;
            var newName = e.NewEvent["ProcessName"] as string;
            if (string.IsNullOrEmpty(newName)) return;
            int pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
            if (pid <= 0) return;
            ProcessStarted?.Invoke(pid, newName);
        }
        catch (Exception ex)
        {
            // Never let an event handler tear the watcher down; the tick backstop covers gaps.
            Log.Warn($"Process-start event failed: {ex.Message}");
        }
    }

    public void Stop()
    {
        try
        {
            if (_watcher != null)
            {
                _watcher.EventArrived -= OnEventArrived;
                _watcher.Stop();
                _watcher.Dispose();
                _watcher = null;
            }
            _scope = null;
        }
        catch (Exception ex) { Log.Warn($"Process-start watcher stop failed: {ex.Message}"); }
        IsAvailable = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        GC.SuppressFinalize(this);
    }
}