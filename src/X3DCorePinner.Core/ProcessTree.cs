// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Runtime.InteropServices;

namespace X3DCorePinner.Core;

/// <summary>
/// Parent/child relationships of running processes (Toolhelp snapshot - no process
/// handles are opened, so protected/anti-cheat processes are not touched).
/// </summary>
public static class ProcessTree
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private const int ERROR_NO_MORE_FILES = 18;

    /// <summary>PID -> parent PID for every running process. Empty on failure.</summary>
    public static Dictionary<int, int> SnapshotParents()
    {
        var map = new Dictionary<int, int>();
        try
        {
            foreach (var e in SnapshotEntries()) map[e.Pid] = e.ParentPid;
        }
        catch (System.ComponentModel.Win32Exception) { }
        return map;
    }

    /// <summary>
    /// PID, parent PID and image name (without ".exe") of every running process, from a
    /// single Toolhelp snapshot. Throws <see cref="System.ComponentModel.Win32Exception"/> if
    /// the snapshot fails or ends early - a partial list must never be mistaken for
    /// "these processes exited" (callers would otherwise drop records or skip exclusions).
    /// </summary>
    public static List<ProcEntry> SnapshotEntries()
    {
        var list = new List<ProcEntry>(512);
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == InvalidHandle)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateToolhelp32Snapshot failed");
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref e))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Process32First failed");
            do
            {
                list.Add(new ProcEntry((int)e.th32ProcessID, (int)e.th32ParentProcessID, ProcessNames.StripExe(e.szExeFile)));
            } while (Process32NextW(snap, ref e));
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_NO_MORE_FILES)
                throw new System.ComponentModel.Win32Exception(err, "Process enumeration ended early");
        }
        finally
        {
            CloseHandle(snap);
        }
        if (list.Count == 0) throw new System.ComponentModel.Win32Exception(0, "Process snapshot was empty");
        return list;
    }

    /// <summary>
    /// Every PID started (directly or indirectly) by one of <paramref name="roots"/>,
    /// including the roots themselves. A reused parent PID can only add extra PIDs to
    /// the set, which means "do not touch" - the safe direction for this app.
    /// </summary>
    public static HashSet<int> Descendants(IReadOnlyDictionary<int, int> parentOf, IEnumerable<int> roots)
    {
        var result = new HashSet<int>(roots);
        if (result.Count == 0) return result;

        foreach (var pid in parentOf.Keys)
        {
            if (result.Contains(pid)) continue;
            // Walk up the chain; bounded to avoid loops from PID reuse.
            var chain = new List<int>();
            int cur = pid;
            for (int depth = 0; depth < 64; depth++)
            {
                if (!parentOf.TryGetValue(cur, out int parent) || parent == cur || parent <= 4) break;
                chain.Add(cur);
                if (result.Contains(parent))
                {
                    result.UnionWith(chain);
                    break;
                }
                cur = parent;
            }
        }
        return result;
    }
}
