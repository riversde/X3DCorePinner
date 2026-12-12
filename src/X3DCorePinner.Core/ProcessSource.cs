// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X3DCorePinner.Core;

/// <summary>One running process from a Toolhelp snapshot (no handle opened).</summary>
/// <param name="Name">Image name without ".exe" (e.g. "chrome", "Battle.net").</param>
public sealed record ProcEntry(int Pid, int ParentPid, string Name);

/// <summary>An opened process: just enough to read/change affinity and priority.</summary>
public interface IProcessHandle : IDisposable
{
    /// <summary>Creation time (FILETIME, UTC). Together with the PID it identifies one process instance.</summary>
    long StartTime { get; }
    ulong GetAffinity();
    void SetAffinity(ulong mask);
    ProcessPriorityClass GetPriority();
    void SetPriority(ProcessPriorityClass value);
}

/// <summary>
/// Where the engine gets processes from. The Windows implementation is the default;
/// tests use a fake so pin/restore logic can be checked without touching real processes.
/// </summary>
public interface IProcessSource
{
    /// <summary>
    /// Every running process. One call = one system snapshot. Must throw (never return a
    /// partial list) if enumeration fails.
    /// </summary>
    IReadOnlyList<ProcEntry> Snapshot();

    /// <summary>Current time on the same scale as <see cref="IProcessHandle.StartTime"/> (FILETIME, UTC).</summary>
    long CurrentTime();

    /// <summary>
    /// Creation time of a running process using query-only access, or null if it exited or
    /// cannot be queried. Used to detect a PID that now belongs to a different process.
    /// </summary>
    long? GetStartTime(int pid);

    /// <summary>
    /// Open a process for query + set-information. Returns null if the process no longer
    /// exists; throws (e.g. Win32Exception "Access is denied") if it cannot be opened.
    /// </summary>
    IProcessHandle? Open(int pid);
}

/// <summary>Process-name helpers shared by the engine, config and snapshot.</summary>
public static class ProcessNames
{
    /// <summary>"Chrome.exe" -> "Chrome", "battle.net.exe" -> "battle.net", "System" -> "System".</summary>
    public static string StripExe(string? name)
    {
        string n = (name ?? string.Empty).Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }
}

/// <summary>
/// One snapshot of the process table, indexed by name and PID. Built once per engine
/// tick so game detection, the game process tree and the pin pass share it
/// (v1.1.x took a full system snapshot per configured name - ~85 per tick).
/// </summary>
public sealed class ProcessSnapshot
{
    private static readonly IReadOnlyList<ProcEntry> None = Array.Empty<ProcEntry>();
    private readonly Dictionary<string, List<ProcEntry>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ProcEntry> _byPid = new();

    /// <param name="takenAt">
    /// Time just BEFORE the snapshot was taken (<see cref="IProcessSource.CurrentTime"/>). A process
    /// opened later whose creation time is after this cannot be the one in the snapshot - its PID
    /// was reused - so it must not be touched.
    /// </param>
    public ProcessSnapshot(IEnumerable<ProcEntry> entries, long takenAt = long.MaxValue)
    {
        TakenAt = takenAt;
        foreach (var e in entries)
        {
            _byPid[e.Pid] = e;
            if (!_byName.TryGetValue(e.Name, out var list)) _byName[e.Name] = list = new List<ProcEntry>();
            list.Add(e);
        }
        ParentOf = _byPid.Values.ToDictionary(e => e.Pid, e => e.ParentPid);
    }

    public int Count => _byPid.Count;

    /// <summary>Time just before the snapshot was taken (FILETIME, UTC).</summary>
    public long TakenAt { get; }

    /// <summary>Take a snapshot from a source, recording the time first.</summary>
    public static ProcessSnapshot Take(IProcessSource source)
    {
        long before = source.CurrentTime();
        return new ProcessSnapshot(source.Snapshot(), before);
    }

    /// <summary>
    /// True if an opened handle can be the process listed under that PID in this snapshot:
    /// a process created after the snapshot was taken is a PID-reuse replacement.
    /// </summary>
    /// <remarks>
    /// Equality is rejected too (conservative). This is a plausibility bound, not an identity
    /// binding: Toolhelp does not return creation times with the enumeration.
    /// </remarks>
    public bool IsSameInstance(IProcessHandle h) => h.StartTime != 0 && h.StartTime < TakenAt;

    /// <summary>PID -> parent PID (input for <see cref="ProcessTree.Descendants"/>).</summary>
    public IReadOnlyDictionary<int, int> ParentOf { get; }

    /// <summary>Processes whose image name matches (with or without ".exe", case-insensitive).</summary>
    public IReadOnlyList<ProcEntry> ByName(string name) =>
        _byName.TryGetValue(ProcessNames.StripExe(name), out var list) ? list : None;

    public ProcEntry? ByPid(int pid) => _byPid.TryGetValue(pid, out var e) ? e : null;

    public bool HasAny(string name) => _byName.ContainsKey(ProcessNames.StripExe(name));
}

/// <summary>
/// Windows implementation: Toolhelp snapshot + OpenProcess with the minimum rights
/// (PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION).
/// </summary>
public sealed class WindowsProcessSource : IProcessSource
{
    public static readonly WindowsProcessSource Instance = new();

    private const uint PROCESS_SET_INFORMATION = 0x0200;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ERROR_INVALID_PARAMETER = 87;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(SafeProcessHandle process, out UIntPtr processMask, out UIntPtr systemMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(SafeProcessHandle process, UIntPtr mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(SafeProcessHandle process, uint priorityClass);

    // FILETIME is two DWORDs (8 bytes, little-endian) - read directly as a long.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    public IReadOnlyList<ProcEntry> Snapshot() => ProcessTree.SnapshotEntries();

    public long CurrentTime() => DateTime.UtcNow.ToFileTimeUtc();

    public long? GetStartTime(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        return GetProcessTimes(h, out long created, out _, out _, out _) ? created : null;
    }

    public IProcessHandle? Open(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION, false, pid);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            h.Dispose();
            if (err == ERROR_INVALID_PARAMETER) return null; // process exited
            throw new Win32Exception(err);
        }
        try
        {
            if (!GetProcessTimes(h, out long created, out _, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new Handle(h, created);
        }
        catch
        {
            h.Dispose();
            throw;
        }
    }

    private sealed class Handle : IProcessHandle
    {
        private readonly SafeProcessHandle _h;

        public Handle(SafeProcessHandle h, long startTime)
        {
            _h = h;
            StartTime = startTime;
        }

        public long StartTime { get; }

        public ulong GetAffinity()
        {
            if (!GetProcessAffinityMask(_h, out UIntPtr mask, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return mask.ToUInt64();
        }

        public void SetAffinity(ulong mask)
        {
            if (!SetProcessAffinityMask(_h, new UIntPtr(mask)))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public ProcessPriorityClass GetPriority()
        {
            uint p = GetPriorityClass(_h);
            if (p == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            return (ProcessPriorityClass)p; // enum values are the Win32 priority-class constants
        }

        public void SetPriority(ProcessPriorityClass value)
        {
            if (!SetPriorityClass(_h, (uint)value))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public void Dispose() => _h.Dispose();
    }
}
