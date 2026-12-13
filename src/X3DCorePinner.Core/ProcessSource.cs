// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace X3DCorePinner.Core;

/// <summary>One running process from a system snapshot (no handle opened).</summary>
/// <param name="Name">Image name without ".exe" (e.g. "chrome", "Battle.net").</param>
/// <param name="CreateTime">
/// Creation time (FILETIME, UTC) returned WITH the enumeration, or 0 if the snapshot source
/// cannot provide it. With the PID it identifies exactly the process instance that was listed.
/// </param>
public sealed record ProcEntry(int Pid, int ParentPid, string Name, long CreateTime = 0);

/// <summary>Query-only facts about a running process.</summary>
public readonly record struct ProcessQuery(long StartTime, ulong Affinity);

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
    /// Creation time and current affinity using query-only access (never set rights), or null if
    /// the process exited or cannot be queried.
    /// </summary>
    ProcessQuery? Query(int pid);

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
    /// True if an opened handle is exactly the process listed under <paramref name="pid"/> in this
    /// snapshot. With an enumeration-bound creation time (Windows: NtQuerySystemInformation) the
    /// handle's creation time must be EQUAL to it - any replacement, earlier or later, is rejected.
    /// Without one (fallback source) a process created at or after the snapshot time is rejected.
    /// </summary>
    public bool IsSameInstance(int pid, IProcessHandle h)
    {
        if (h.StartTime == 0 || ByPid(pid) is not { } e) return false;
        return e.CreateTime != 0 ? h.StartTime == e.CreateTime : h.StartTime < TakenAt;
    }

    /// <summary>True if every entry carries an enumeration-bound creation time.</summary>
    public bool HasCreateTimes => _byPid.Count > 0 && _byPid.Values.All(e => e.CreateTime != 0 || e.Pid <= 4);

    /// <summary>PID -> parent PID (input for <see cref="ProcessTree.Descendants"/>).</summary>
    public IReadOnlyDictionary<int, int> ParentOf { get; }

    /// <summary>Processes whose image name matches (with or without ".exe", case-insensitive).</summary>
    public IReadOnlyList<ProcEntry> ByName(string name) =>
        _byName.TryGetValue(ProcessNames.StripExe(name), out var list) ? list : None;

    public ProcEntry? ByPid(int pid) => _byPid.TryGetValue(pid, out var e) ? e : null;

    public bool HasAny(string name) => _byName.ContainsKey(ProcessNames.StripExe(name));
}

/// <summary>
/// Windows implementation: NtQuerySystemInformation snapshot (PID, parent, name AND creation
/// time in one call; Toolhelp as fallback) + OpenProcess with the minimum rights
/// (PROCESS_QUERY_LIMITED_INFORMATION, plus PROCESS_SET_INFORMATION only to change a process).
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

    /// <summary>True if the last snapshot came from the Toolhelp fallback (no creation times).</summary>
    public bool UsedFallback { get; private set; }

    public IReadOnlyList<ProcEntry> Snapshot()
    {
        try
        {
            var list = NtProcessList.Snapshot();
            UsedFallback = false;
            return list;
        }
        catch (Exception ex) when (ex is Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            if (!UsedFallback) Log.Warn($"Process snapshot with creation times failed ({ex.Message}); using Toolhelp.");
            UsedFallback = true;
            return ProcessTree.SnapshotEntries();
        }
    }

    public ProcessQuery? Query(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        if (!GetProcessTimes(h, out long created, out _, out _, out _)) return null;
        if (!GetProcessAffinityMask(h, out UIntPtr mask, out _)) return null;
        return new ProcessQuery(created, mask.ToUInt64());
    }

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

/// <summary>
/// Process list via NtQuerySystemInformation(SystemProcessInformation): one consistent kernel
/// snapshot with PID, parent PID, image name and creation time per process (x64 layout).
/// </summary>
internal static class NtProcessList
{
    private const int SystemProcessInformation = 5;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;

    // SYSTEM_PROCESS_INFORMATION (x64) field offsets.
    private const int OffNext = 0;
    private const int OffCreateTime = 32;
    private const int OffImageNameLength = 56;  // UNICODE_STRING.Length (bytes)
    private const int OffImageNameBuffer = 64;  // UNICODE_STRING.Buffer
    private const int OffPid = 80;
    private const int OffParentPid = 88;

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    public static List<ProcEntry> Snapshot()
    {
        if (IntPtr.Size != 8) throw new Win32Exception(0, "NtQuerySystemInformation layout is x64-only");
        int size = 1 << 20;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                uint status = NtQuerySystemInformation(SystemProcessInformation, buf, size, out int needed);
                if (status == STATUS_INFO_LENGTH_MISMATCH)
                {
                    size = Math.Max(size * 2, needed + (64 << 10));
                    continue;
                }
                if (status != 0) throw new Win32Exception(unchecked((int)status), $"NtQuerySystemInformation failed (0x{status:X8})");
                return Parse(buf, size);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        throw new Win32Exception(0, "NtQuerySystemInformation: process list kept growing");
    }

    private static List<ProcEntry> Parse(IntPtr buf, int size)
    {
        var list = new List<ProcEntry>(512);
        int offset = 0;
        while (true)
        {
            if (offset < 0 || offset + OffParentPid + 8 > size) throw new Win32Exception(0, "NtQuerySystemInformation: malformed buffer");
            IntPtr p = buf + offset;
            int pid = (int)Marshal.ReadInt64(p, OffPid);
            int parent = (int)Marshal.ReadInt64(p, OffParentPid);
            long created = Marshal.ReadInt64(p, OffCreateTime);
            int nameBytes = (ushort)Marshal.ReadInt16(p, OffImageNameLength);
            IntPtr namePtr = Marshal.ReadIntPtr(p, OffImageNameBuffer);
            string name = pid == 0 ? "Idle"
                : nameBytes > 0 && namePtr != IntPtr.Zero ? Marshal.PtrToStringUni(namePtr, nameBytes / 2) : "";
            list.Add(new ProcEntry(pid, parent, ProcessNames.StripExe(name), created));
            int next = Marshal.ReadInt32(p, OffNext);
            if (next == 0) break;
            offset += next;
        }
        if (list.Count == 0) throw new Win32Exception(0, "NtQuerySystemInformation returned no processes");
        return list;
    }
}
