// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace X3DCorePinner.Core;

/// <summary>One L3 cache domain (= one CCD on Ryzen).</summary>
public sealed record CcdInfo(
    int Index,
    int L3SizeMB,
    ushort Group,
    ulong Mask,
    IReadOnlyList<int> LogicalCpus,
    bool IsVCache,
    bool IsFrequency = false)
{
    public string CpuRange => LogicalCpus.Count == 0 ? "n/a" : $"{LogicalCpus[0]}-{LogicalCpus[^1]}";
    /// <summary>"V-Cache CCD", "Frequency CCD" (the non-cache CCD of a dual-CCD X3D) or "CCD n" - shown on screen (#30).</summary>
    public string Label => IsVCache ? CoreText.T("Ccd_VCache", "V-Cache CCD")
                         : IsFrequency ? CoreText.T("Ccd_Frequency", "Frequency CCD")
                         : CoreText.T("Ccd_N", "CCD {0}", Index);
}

/// <summary>
/// Reads the real L3 cache topology from Windows (GetLogicalProcessorInformationEx).
/// A dual-CCD X3D part (7950X3D, 7900X3D, 9950X3D, 9900X3D) shows two L3 domains of
/// different sizes: the larger one is the 3D V-Cache CCD.
/// </summary>
public sealed class CpuTopology
{
    public string CpuName { get; init; } = "Unknown CPU";
    /// <summary>CPUID vendor string from the registry ("AuthenticAMD", "GenuineIntel"), or null if unknown.</summary>
    public string? CpuVendor { get; init; }
    /// <summary>
    /// False only when the CPU is known not to be AMD. 3D V-Cache exists only on AMD Ryzen parts,
    /// so the L3-size rules below (and every V-Cache / X3D label) apply only when this is true.
    /// </summary>
    public bool IsAmdOrUnknown { get; init; } = true;
    public int LogicalProcessors { get; init; }
    public IReadOnlyList<CcdInfo> Ccds { get; init; } = Array.Empty<CcdInfo>();
    public string? DetectionError { get; init; }

    /// <summary>
    /// Exactly two L3 domains in processor group 0: one with V-Cache (>= 96 MB) and one
    /// without, with non-empty, non-overlapping CPU masks (7950X3D, 7900X3D, 9950X3D, 9900X3D).
    /// Any other layout - including two unequal small or two unequal large caches - is not
    /// treated as dual-CCD X3D, so pinning stays off.
    /// </summary>
    public bool IsDualCcdX3D =>
        IsAmdOrUnknown
        && Ccds.Count == 2
        && Ccds.All(c => c.Group == 0 && c.Mask != 0)
        && (Ccds[0].Mask & Ccds[1].Mask) == 0
        && Ccds.Count(c => c.L3SizeMB >= VCacheMinL3MB) == 1;

    /// <summary>Single L3 domain of 96 MB or more (7800X3D, 9800X3D...).</summary>
    public bool IsSingleCcdX3D => IsAmdOrUnknown && Ccds.Count == 1 && Ccds[0].L3SizeMB >= VCacheMinL3MB;

    /// <summary>
    /// Two or more L3 domains that all carry 3D V-Cache (>= 96 MB on every CCD).
    /// Every core already has the extra cache, so pinning is not needed.
    /// </summary>
    public bool IsSymmetricX3D => IsAmdOrUnknown && Ccds.Count >= 2 && Ccds.All(c => c.L3SizeMB >= VCacheMinL3MB);

    /// <summary>Smallest per-CCD L3 that indicates 3D V-Cache (32 MB base + 64 MB stacked).</summary>
    public const int VCacheMinL3MB = 96;

    /// <summary>True when the CPU has V-Cache on every core (single-CCD or symmetric X3D).</summary>
    public bool PinningNotNeeded => IsSingleCcdX3D || IsSymmetricX3D;

    public CcdInfo? VCacheCcd => IsDualCcdX3D ? Ccds.First(c => c.IsVCache) : null;
    public CcdInfo? FrequencyCcd => IsDualCcdX3D ? Ccds.First(c => !c.IsVCache) : null;

    /// <summary>
    /// Every logical CPU in processor group 0. Taken from the real cache topology when it
    /// is known (Environment.ProcessorCount can reflect limits placed on this app, not the
    /// machine); falls back to the processor count otherwise.
    /// </summary>
    public ulong AllCoresMask
    {
        get
        {
            ulong fromTopology = Ccds.Where(c => c.Group == 0).Aggregate(0UL, (m, c) => m | c.Mask);
            if (fromTopology != 0) return fromTopology;
            return LogicalProcessors >= 64 ? ulong.MaxValue : (1UL << LogicalProcessors) - 1UL;
        }
    }

    /// <summary>Map logical CPU index -> CCD (null if unknown).</summary>
    public CcdInfo? CcdOf(int logicalCpu) =>
        Ccds.FirstOrDefault(c => c.LogicalCpus.Contains(logicalCpu));

    /// <summary>English description of the CPU layout, for the log.</summary>
    public string Summary => BuildSummary(display: false);

    /// <summary>The same description in the UI language, for the screen (#30).</summary>
    public string DisplaySummary => BuildSummary(display: true);

    private string BuildSummary(bool display)
    {
        string S(string key, string english, params object?[] args) =>
            display ? CoreText.T(key, english, args) : string.Format(System.Globalization.CultureInfo.InvariantCulture, english, args);
        if (IsDualCcdX3D)
            return S("Topo_Summary_Dual", "{0} - V-Cache CCD: CPUs {1} ({2} MB L3), Frequency CCD: CPUs {3} ({4} MB L3)",
                     CpuName, VCacheCcd!.CpuRange, VCacheCcd.L3SizeMB, FrequencyCcd!.CpuRange, FrequencyCcd.L3SizeMB);
        if (IsSingleCcdX3D)
            return S("Topo_Summary_Single", "{0} - single-CCD X3D ({1} MB L3): every core already has V-Cache, pinning not needed.",
                     CpuName, Ccds[0].L3SizeMB);
        if (IsSymmetricX3D)
            return S("Topo_Summary_Symmetric", "{0} - V-Cache on all {1} CCDs ({2} MB L3 each): every core already has V-Cache, pinning not needed.",
                     CpuName, Ccds.Count, Ccds[0].L3SizeMB);
        if (!IsAmdOrUnknown)
            return S("Topo_Summary_NotAmd", "{0} - not an AMD Ryzen X3D CPU (no 3D V-Cache), pinning disabled.", CpuName);
        return S("Topo_Summary_Unsupported", "{0} - {1} L3 domain(s): not a dual-CCD X3D CPU, pinning disabled.", CpuName, Ccds.Count);
    }

    // ---------------------------------------------------------------- detection

    public static CpuTopology Detect()
    {
        string name = ReadCpuName();
        string? vendor = ReadCpuVendor();
        int logical = Environment.ProcessorCount;
        try
        {
            var raw = ReadL3Domains().Select(r => (r.SizeMB, r.Group, r.Mask));
            return FromL3(name, logical, raw, vendor);
        }
        catch (Exception ex)
        {
            return new CpuTopology
            {
                CpuName = name,
                CpuVendor = vendor,
                IsAmdOrUnknown = IsAmdOrUnknownCpu(vendor, name),
                LogicalProcessors = logical,
                DetectionError = ex.Message
            };
        }
    }

    /// <summary>
    /// Build the topology from raw L3 cache records (size in MB, processor group, affinity
    /// mask). Pure function - used by <see cref="Detect"/> and by the self-tests.
    /// </summary>
    public static CpuTopology FromL3(string cpuName, int logicalProcessors, IEnumerable<(int SizeMB, ushort Group, ulong Mask)> l3,
                                     string? cpuVendor = null)
    {
        bool amd = IsAmdOrUnknownCpu(cpuVendor, cpuName);

        // Deduplicate identical masks and order by first logical CPU.
        var distinct = l3
            .GroupBy(r => (r.Group, r.Mask))
            .Select(g => g.First())
            .OrderBy(r => r.Group)
            .ThenBy(r => FirstBit(r.Mask))
            .ToList();

        // A domain has V-Cache when its L3 is at least VCacheMinL3MB. A domain without it is
        // a "frequency" CCD only when another domain on the same CPU does have V-Cache.
        // Only AMD parts have 3D V-Cache: a large L3 on another vendor (e.g. a 260 MB Xeon) is
        // just a large L3, so no domain is labelled V-Cache or Frequency there.
        bool anyVCache = amd && distinct.Any(d => d.SizeMB >= VCacheMinL3MB);

        var ccds = distinct.Select((d, i) =>
        {
            bool vcache = amd && d.SizeMB >= VCacheMinL3MB;
            return new CcdInfo(
                Index: i,
                L3SizeMB: d.SizeMB,
                Group: d.Group,
                Mask: d.Mask,
                LogicalCpus: BitsOf(d.Mask).Select(b => d.Group * 64 + b).ToList(),
                IsVCache: vcache,
                IsFrequency: anyVCache && !vcache);
        }).ToList();

        return new CpuTopology
        {
            CpuName = cpuName,
            CpuVendor = cpuVendor,
            IsAmdOrUnknown = amd,
            LogicalProcessors = logicalProcessors,
            Ccds = ccds
        };
    }

    /// <summary>CPUID vendor strings of CPU makers other than AMD (the registry VendorIdentifier).</summary>
    private static readonly string[] NonAmdVendors =
    {
        "GenuineIntel", "HygonGenuine", "CentaurHauls", "Shanghai", "VIA VIA VIA", "CyrixInstead",
        "TransmetaCPU", "GenuineTMx86", "NexGenDriven", "RiseRiseRise", "SiS SiS SiS", "UMC UMC UMC",
        "Geode by NSC", "Vortex86 SoC", "Qualcomm Technologies Inc", "ARM Limited", "Apple"
    };

    // Name patterns match an upper-cased (ToUpperInvariant) name, case-sensitively: no regex casing
    // rules are involved, so the result cannot depend on the culture the app starts under
    // (a Turkish culture lower-cases "I" to a dotless i - review v1.4 F2).

    /// <summary>Whole words in a CPU name that identify another maker (no ambiguous words like "via").</summary>
    private static readonly System.Text.RegularExpressions.Regex NonAmdName = new(
        @"\b(INTEL|XEON|PENTIUM|CELERON|QUALCOMM|SNAPDRAGON|HYGON|ZHAOXIN|AMPERE|APPLE)\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex AmdName = new(
        @"\b(AMD|RYZEN|THREADRIPPER|EPYC)\b|X3D\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// False only when the CPU is positively identified as another maker. In order:
    /// 1. vendor "AuthenticAMD" -> AMD; a recognized non-AMD vendor string -> not AMD;
    /// 2. any other vendor value (missing, "Unknown", "AMD", garbage) is not trusted: the name decides,
    ///    positive AMD/Ryzen evidence first, then a whole-word non-AMD brand;
    /// 3. nothing recognizable -> possibly AMD, so a failed or odd registry read never turns
    ///    pinning off on a real X3D (review v1.4 B1). All matching is culture-invariant (F2).
    /// </summary>
    public static bool IsAmdOrUnknownCpu(string? vendor, string? name)
    {
        string v = (vendor ?? "").Trim();
        if (v.Equals("AuthenticAMD", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var other in NonAmdVendors)
            if (v.Equals(other, StringComparison.OrdinalIgnoreCase)) return false;
        string n = (name ?? "").ToUpperInvariant();
        if (AmdName.IsMatch(n)) return true;
        if (NonAmdName.IsMatch(n)) return false;
        return true;
    }

    private static string? ReadCpuVendor()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? v = (key?.GetValue("VendorIdentifier") as string)?.Trim();
            return string.IsNullOrEmpty(v) ? null : v;
        }
        catch { return null; }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "Unknown CPU";
        }
        catch { return "Unknown CPU"; }
    }

    private static int FirstBit(ulong mask)
    {
        for (int i = 0; i < 64; i++) if ((mask & (1UL << i)) != 0) return i;
        return 64;
    }

    private static IEnumerable<int> BitsOf(ulong mask)
    {
        for (int i = 0; i < 64; i++) if ((mask & (1UL << i)) != 0) yield return i;
    }

    private readonly record struct L3Raw(int SizeMB, ushort Group, ulong Mask);

    private const int RelationCache = 2;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);

    /// <summary>
    /// Walk SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX records (x64 layout):
    ///   0 Relationship(int) 4 Size(uint) 8 CACHE_RELATIONSHIP:
    ///   8 Level(byte) 9 Associativity 10 LineSize(ushort) 12 CacheSize(uint)
    ///   16 Type(int) 20 Reserved[18] 38 GroupCount(ushort) 40 GROUP_AFFINITY{Mask(8) Group(2)}
    /// </summary>
    private static List<L3Raw> ReadL3Domains()
    {
        var list = new List<L3Raw>();
        uint len = 0;
        GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref len);
        if (len == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetLogicalProcessorInformationEx(RelationCache, buf, ref len))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            long off = 0;
            while (off < len)
            {
                IntPtr p = IntPtr.Add(buf, (int)off);
                int rel = Marshal.ReadInt32(p, 0);
                int size = Marshal.ReadInt32(p, 4);
                if (rel == RelationCache && Marshal.ReadByte(p, 8) == 3)
                {
                    uint cacheBytes = (uint)Marshal.ReadInt32(p, 12);
                    ulong mask = (ulong)Marshal.ReadInt64(p, 40);
                    ushort group = (ushort)Marshal.ReadInt16(p, 48);
                    list.Add(new L3Raw((int)Math.Round(cacheBytes / 1048576.0), group, mask));
                }
                if (size <= 0) break;
                off += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return list;
    }
}
