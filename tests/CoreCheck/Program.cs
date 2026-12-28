using System.Xml.Linq;
using X3DCorePinner.Core;

int fails = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }
static int JCount(PinJournal j) => j.Load(out var e) == JournalReadStatus.Ok ? e.Count : -1;

// 1. Config normalization
var cfg = new AppConfig { Games = new() { " COD ", "cod.exe", "\"C:\\Games\\cs2.exe\"" }, BackgroundApps = new() { "Chrome", "cod.exe", "discord.EXE", "" }, IntervalSeconds = 0 };
cfg.Normalize();
Check(cfg.Games.SequenceEqual(new[] { "cod.exe", "cs2.exe" }), "games normalized: " + string.Join(",", cfg.Games));
Check(cfg.BackgroundApps.SequenceEqual(new[] { "chrome.exe", "discord.exe" }), "apps normalized, game removed: " + string.Join(",", cfg.BackgroundApps));
Check(cfg.IntervalSeconds == 2, "interval clamped");
var def = AppConfig.CreateDefault(); def.Normalize();
Check(def.Games.Count > 10 && def.BackgroundApps.Count > 30, $"defaults: {def.Games.Count} games, {def.BackgroundApps.Count} apps");
Check(!def.BackgroundApps.Any(a => PinningEngine.IsProtected(a)), "no protected names in default apps");

var clone = def.Clone(); clone.Games.Add("zzz.exe");
Check(!def.Games.Contains("zzz.exe") && clone.BackgroundApps.Count == def.BackgroundApps.Count, "Clone is a deep copy");

// 2. Task XML is well-formed and escapes
var xml = StartupTask.BuildXml("PC\\User & Co", @"C:\Tools\X3D <Pinner>\X3DCorePinner.exe");
try { var x = XDocument.Parse(xml); Check(x.Root!.Name.LocalName == "Task", "task XML parses"); }
catch (Exception ex) { Check(false, "task XML parse: " + ex.Message); }
Check(xml.Contains("&amp;") && xml.Contains("&lt;Pinner&gt;"), "task XML escapes user/path");

// 3. PresentMon v2 CSV analysis
string csv = Path.GetTempFileName();
var lines = new List<string> { "Application,ProcessID,SwapChainAddress,PresentRuntime,PresentMode,FrameTime,CPUBusy,GPUBusy,DisplayLatency" };
for (int i = 0; i < 990; i++) lines.Add($"cod.exe,100,0xAAA,DXGI,Hardware: Independent Flip,4.0,3.5,3.0,3.1");
for (int i = 0; i < 10; i++) lines.Add($"cod.exe,100,0xAAA,DXGI,Composed: Flip,10.0,9.0,4.0,NA");
for (int i = 0; i < 50; i++) lines.Add($"cod.exe,100,0xBBB,DXGI,Composed: Flip,50.0,1,1,1");
File.WriteAllLines(csv, lines);
var s = PresentMonService.Analyze(csv);
Check(s.Frames == 1000, $"main swapchain kept: {s.Frames} frames");
Check(Math.Abs(s.AvgFps - 1000.0 / 4.06) < 0.2, $"avg fps {s.AvgFps}");
Check(Math.Abs(s.OnePercentLowFps - 100.0) < 0.01, $"1% low {s.OnePercentLowFps}");
Check(s.PresentModes[0].Mode == "Hardware: Independent Flip" && s.PresentModes[0].SharePct == 99.0, $"present modes {s.PresentModes[0]}");
Check(s.Bottleneck.StartsWith("CPU"), "bottleneck: " + s.Bottleneck);
Check(s.AvgLatencyMs == 3.1, $"latency ignores NA: {s.AvgLatencyMs}");

// 4. PresentMon v1 CSV column names
lines = new() { "Application,ProcessID,SwapChainAddress,PresentMode,MsBetweenPresents,MsCPUBusy,MsGPUBusy,MsUntilDisplayed" };
for (int i = 0; i < 100; i++) lines.Add("cod.exe,1,0x1,Hardware: Independent Flip,5.0,4.0,4.8,3.0");
File.WriteAllLines(csv, lines);
s = PresentMonService.Analyze(csv);
Check(s.AvgFps == 200 && s.Bottleneck.StartsWith("GPU"), $"v1 columns: {s.AvgFps} fps, {s.Bottleneck}");

// 5. CSV splitter
var f = PresentMonService.SplitCsv("a,\"b,c\",\"d\"\"e\",");
Check(f.Count == 4 && f[1] == "b,c" && f[2] == "d\"e" && f[3] == "", "csv quoted fields");

// 6. Command-line switches
Check(CommandLine.FindCommand(Array.Empty<string>()) == null, "no args -> UI start");
Check(CommandLine.FindCommand(new[] { "--tray" }) == null, "--tray -> UI start");
Check(CommandLine.FindCommand(new[] { "--tray", " --SHUTDOWN " }) == "--shutdown", "--shutdown detected (case/space-insensitive)");
Check(CommandLine.FindCommand(new[] { "--cleanup" }) == "--cleanup", "--cleanup detected");

// 7. Built-in never-touch list (Xbox / Gaming Services, CoD, security)
foreach (var n in new[] { "XboxPcAppCE.exe", "xboxpcappft.exe", "XboxPcTray", "xboxservice.exe", "gamingservices.exe", "gamingservicesnet",
                          "xgamehelper.exe", "cod25-cod.exe", "cod24-cod", "COD-cod.exe", "codbrokerservice.exe", "codcrashhandler.exe",
                          "bootstrapper.exe", "bootstrapperCrashHandler.exe", "lsaiso.exe", "secure system.exe", "sppsvc.exe",
                          "MpDefenderCoreService.exe", "DefenderAiPlatformHost.exe", "TrustedInstaller.exe", "TiWorker.exe", "atvi-randgrid_sc.exe" })
    Check(PinningEngine.IsProtected(n), $"protected: {n}");
foreach (var n in new[] { "chrome.exe", "discord", "msedgewebview2.exe", "steam.exe", "cod.exe", "codex.exe", "xbox.exe", "", null })
    Check(!PinningEngine.IsProtected(n), $"not protected: {n ?? "(null)"}");

// 8. Original-mask resolution: an inherited pinned mask is restored to all cores
const ulong all = 0xFFFFFFFF, freq = 0xFFFF0000, custom = 0x0000000F;
Check(PinningEngine.ResolveOriginalMask(all, freq, all) == all, "original all cores kept");
Check(PinningEngine.ResolveOriginalMask(freq, freq, all) == all, "inherited pinned mask -> all cores");
Check(PinningEngine.ResolveOriginalMask(custom, freq, all) == custom, "custom user mask kept");
Check(PinningEngine.ResolveOriginalMask(0, freq, all) == all, "unreadable mask -> all cores");

// 9. Game process tree: children and grandchildren of the game are excluded
var parents = new Dictionary<int, int>
{
    [100] = 50,   // cod.exe (launched by gamingservices)
    [101] = 100,  // cod25-cod.exe
    [102] = 101,  // codCrashHandler
    [103] = 102,  // grandchild
    [200] = 60,   // chrome.exe (unrelated)
    [201] = 200,  // chrome child
    [300] = 300,  // self-parented (guard)
    [301] = 4,    // child of System
};
var tree = ProcessTree.Descendants(parents, new[] { 100 });
Check(tree.SetEquals(new[] { 100, 101, 102, 103 }), "game tree: " + string.Join(",", tree.OrderBy(x => x)));
Check(ProcessTree.Descendants(parents, Array.Empty<int>()).Count == 0, "no game -> empty tree");
if (OperatingSystem.IsWindows())
{
    var live = ProcessTree.SnapshotParents();
    Check(live.ContainsKey(Environment.ProcessId), $"live Toolhelp snapshot has this process ({live.Count} processes)");
}
else Console.WriteLine("SKIP  live Toolhelp snapshot (not Windows)");

// ===================================================================== v1.2

// 10. Topology classification (pure, synthetic L3 layouts)
static List<(int, ushort, ulong)> L3(params (int mb, ulong mask)[] d) => d.Select(x => (x.mb, (ushort)0, x.mask)).ToList();
var t9950x3d = CpuTopology.FromL3("9950X3D", 32, L3((96, 0x0000FFFF), (32, 0xFFFF0000), (96, 0x0000FFFF)));
Check(t9950x3d.IsDualCcdX3D && !t9950x3d.IsSymmetricX3D && !t9950x3d.PinningNotNeeded, "9950X3D: dual-CCD X3D");
Check(t9950x3d.VCacheCcd?.Mask == 0x0000FFFF && t9950x3d.FrequencyCcd?.Mask == 0xFFFF0000, "9950X3D: V-Cache CCD0, frequency CCD1 (duplicate L3 record ignored)");
Check(t9950x3d.Ccds[0].Label == "V-Cache CCD" && t9950x3d.Ccds[1].Label == "Frequency CCD", $"9950X3D labels: {t9950x3d.Ccds[0].Label} / {t9950x3d.Ccds[1].Label}");
var tFreqFirst = CpuTopology.FromL3("7900X3D", 24, L3((32, 0x000FFF), (96, 0xFFF000)));
Check(tFreqFirst.IsDualCcdX3D && tFreqFirst.VCacheCcd?.Mask == 0xFFF000, "V-Cache on CCD1 detected by size, not position");
var t9800x3d = CpuTopology.FromL3("9800X3D", 16, L3((96, 0xFFFF)));
Check(t9800x3d.IsSingleCcdX3D && t9800x3d.PinningNotNeeded && !t9800x3d.IsDualCcdX3D && t9800x3d.Ccds[0].Label == "V-Cache CCD", "9800X3D: single-CCD X3D");
var tSym = CpuTopology.FromL3("Symmetric X3D", 32, L3((96, 0x0000FFFF), (96, 0xFFFF0000)));
Check(tSym.IsSymmetricX3D && tSym.PinningNotNeeded && !tSym.IsDualCcdX3D, "V-Cache on both CCDs: symmetric, pinning not needed");
Check(tSym.Summary.Contains("V-Cache on all 2 CCDs") && !tSym.Summary.Contains("not a dual-CCD"), "symmetric summary: " + tSym.Summary);
Check(tSym.Ccds.All(c => c.IsVCache && !c.IsFrequency), "symmetric: both CCDs labelled V-Cache");
var t9950x = CpuTopology.FromL3("9950X", 32, L3((32, 0x0000FFFF), (32, 0xFFFF0000)));
Check(!t9950x.IsDualCcdX3D && !t9950x.PinningNotNeeded && t9950x.Ccds[1].Label == "CCD 1", "9950X (no V-Cache): unsupported, neutral labels");
Check(t9950x.Summary.Contains("not a dual-CCD X3D"), "9950X summary");
var tIntel = CpuTopology.FromL3("Intel", 24, L3((36, 0xFFFFFF)));
Check(!tIntel.IsDualCcdX3D && !tIntel.PinningNotNeeded, "single 36 MB L3: not X3D");
// #32: a large L3 on a non-AMD CPU is not V-Cache (seen on CI: 260 MB Xeon labelled "single-CCD X3D").
var tXeon = CpuTopology.FromL3("INTEL(R) XEON(R) PLATINUM 8573C", 4, L3((260, 0xF)), "GenuineIntel");
Check(!tXeon.IsSingleCcdX3D && !tXeon.PinningNotNeeded && !tXeon.IsDualCcdX3D && !tXeon.Ccds[0].IsVCache && tXeon.Ccds[0].Label == "CCD 0",
      "#32: Intel CPU with 260 MB L3 is not single-CCD X3D, neutral label");
Check(!tXeon.Summary.Contains("X3D (") && !tXeon.Summary.Contains("V-Cache on") && tXeon.Summary.Contains("not an AMD"), "#32 Intel summary: " + tXeon.Summary);
var tIntelDual = CpuTopology.FromL3("Intel(R) Xeon(R) Gold", 32, L3((96, 0x0000FFFF), (32, 0xFFFF0000)), "GenuineIntel");
Check(!tIntelDual.IsDualCcdX3D && tIntelDual.VCacheCcd == null && tIntelDual.Ccds.All(c => !c.IsVCache && !c.IsFrequency),
      "#32: Intel with a 96/32 MB L3 split is never dual-CCD X3D (no pinning, no V-Cache/Frequency labels)");
var tXeonSym = CpuTopology.FromL3("Intel(R) Xeon(R)", 32, L3((128, 0x0000FFFF), (128, 0xFFFF0000)), "GenuineIntel");
Check(!tXeonSym.IsSymmetricX3D && !tXeonSym.PinningNotNeeded, "#32: Intel with two large L3 domains is not symmetric X3D");
Check(CpuTopology.FromL3("AMD Ryzen 9 9950X3D 16-Core Processor", 32, L3((96, 0x0000FFFF), (32, 0xFFFF0000)), "AuthenticAMD").IsDualCcdX3D,
      "#32: AuthenticAMD 9950X3D is still dual-CCD X3D");
Check(!CpuTopology.IsAmdOrUnknownCpu(null, "Intel(R) Core(TM) i9-14900K") && CpuTopology.IsAmdOrUnknownCpu(null, "AMD Ryzen 7 9800X3D")
      && CpuTopology.IsAmdOrUnknownCpu(null, "Unknown CPU") && CpuTopology.IsAmdOrUnknownCpu("authenticamd", "x")
      && !CpuTopology.IsAmdOrUnknownCpu("GenuineIntel", "AMD in name but Intel vendor"),
      "#32: vendor decides when known; name otherwise; unknown stays possibly-AMD (never switches pinning off on a real X3D)");
var tUnknownVendor = CpuTopology.FromL3("Intel(R) Xeon(R) Platinum", 4, L3((260, 0xF)));
Check(!tUnknownVendor.IsSingleCcdX3D, "#32: no vendor string but an Intel name: not X3D");
Check(!CpuTopology.FromL3("32+64", 32, L3((32, 0x0000FFFF), (64, 0xFFFF0000))).IsDualCcdX3D, "unequal small caches (32/64 MB): not dual-CCD X3D");
var t96x128 = CpuTopology.FromL3("96+128", 32, L3((96, 0x0000FFFF), (128, 0xFFFF0000)));
Check(!t96x128.IsDualCcdX3D && t96x128.IsSymmetricX3D, "unequal large caches (96/128 MB): V-Cache everywhere, no pinning");
Check(!CpuTopology.FromL3("overlap", 32, L3((96, 0x00FFFFFF), (32, 0xFFFF0000))).IsDualCcdX3D, "overlapping CCD masks: not dual-CCD X3D");
Check(CpuTopology.FromL3("limited count", 8, L3((96, 0x0000FFFF), (32, 0xFFFF0000))).AllCoresMask == 0xFFFFFFFF, "all-cores mask comes from the cache topology, not the processor count");

// 11. Engine with a fake process source (session, pinning, restore, PID reuse, journal)
const ulong ALL = 0xFFFFFFFF, VC = 0x0000FFFF, FQ = 0xFFFF0000;
var topo = CpuTopology.FromL3("9950X3D", 32, L3((96, VC), (32, FQ)));
string journalPath = Path.Combine(Path.GetTempPath(), $"x3d-corecheck-{Guid.NewGuid():N}", "pinned.json");
var journal = new PinJournal(journalPath);
var src = new FakeSource();
src.Add(30, 1, "Game", ALL);                 // the game
src.Add(31, 30, "chrome", ALL);              // started BY the game (e.g. embedded browser) -> never touched
src.Add(10, 1, "chrome", ALL);               // browser
src.Add(20, 1, "Discord", ALL, deny: true);  // cannot be opened -> skipped, logged once
src.Add(40, 1, "XboxPcAppCE", ALL);          // protected -> ignored even if listed
src.Add(50, 1, "spotify", 0x0000000F);       // user's custom affinity -> restored exactly
var engCfg = new AppConfig
{
    Games = new() { "game.exe" },
    BackgroundApps = new() { "chrome.exe", "discord.exe", "xboxpcappce.exe", "spotify.exe" },
    LowerPriority = true
};
engCfg.Normalize();
var eng = new PinningEngine(topo, engCfg, src, journal) { GameSettleDelay = TimeSpan.Zero };
var ct = CancellationToken.None;

src.Remove(30); eng.Tick(ct);
Check(eng.GetPinned().Count == 0 && !journal.Exists, "no game -> nothing pinned, no journal");
src.Add(30, 1, "Game", ALL);
int snapsBefore = src.SnapshotCalls;
eng.Tick(ct);
Check(src.SnapshotCalls - snapsBefore == 2, $"new session uses 2 snapshots (detect + after settle), not one per name: {src.SnapshotCalls - snapsBefore}");
Check(eng.CurrentGame == "game.exe", "session started for game.exe");
Check(src[10].Mask == FQ && src[10].Priority == System.Diagnostics.ProcessPriorityClass.BelowNormal, "chrome pinned to frequency CCD, priority lowered");
Check(src[50].Mask == FQ, "spotify pinned");
Check(src[31].Mask == ALL, "process started by the game is not touched");
Check(src[40].Mask == ALL && src[40].OpenCalls == 0, "protected XboxPcAppCE never opened");
Check(src[31].OpenCalls == 0 && src[30].OpenCalls == 0, "game and its child never opened");
Check(src[20].Mask == ALL && src[20].OpenCalls == 1, "denied Discord skipped");
Check(journal.Exists && JCount(journal) == 2, $"journal written with 2 entries ({JCount(journal)})");

snapsBefore = src.SnapshotCalls;
eng.Tick(ct);
Check(src.SnapshotCalls - snapsBefore == 1, "steady-state tick takes exactly one snapshot");
Check(src[20].OpenCalls == 1, "denied process not retried while alive");

src.Add(11, 10, "chrome", FQ);               // child of a pinned chrome inherits the pinned mask
eng.Tick(ct);
Check(src[11].Mask == FQ && eng.GetPinned().Any(p => p.Pid == 11 && p.OriginalMask == ALL), "inherited pinned mask recorded as all cores");

src.Remove(10); src.Add(10, 1, "chrome", 0xF0); // PID 10 reused by a NEW chrome (different start time, own mask)
var reused = src[10];
// Remove an app from the list mid-session: it must still be restored at session end.
var cfg2 = engCfg.Clone(); cfg2.BackgroundApps.Remove("spotify.exe"); eng.UpdateConfig(cfg2);
eng.Tick(ct);
Check(reused.Mask == FQ && eng.GetPinned().Any(p => p.Pid == 10 && p.OriginalMask == 0xF0),
      "same-name process reusing a pinned PID gets a fresh decision (pinned, its own original recorded)");
src.Remove(30);                              // game exits
eng.Tick(ct);
Check(eng.CurrentGame == null, "session ended when the game exited");
Check(src[11].Mask == ALL, "inherited child restored to all cores");
Check(src[50].Mask == 0x0000000F, "custom affinity restored exactly (app removed from list mid-session)");
Check(src[50].Priority == System.Diagnostics.ProcessPriorityClass.Normal, "priority restored");
Check(reused.Mask == 0xF0, "reused-PID process restored to its OWN original, not its predecessor's");
Check(!journal.Exists, "journal deleted after clean restore");

// Crash recovery: engine A pins, "crashes" (no restore); engine B recovers from the journal.
src.Add(30, 1, "Game", ALL);
var engA = new PinningEngine(topo, engCfg, src, journal) { GameSettleDelay = TimeSpan.Zero };
engA.Tick(ct);
Check(reused.Mask == FQ && journal.Exists && JCount(journal) == 3, $"engine A pinned 3 processes and wrote the journal ({JCount(journal)})");
src.Remove(30);
src[50].Mask = 0x000000FF;                   // user changed spotify manually after the crash -> leave it
var engB = new PinningEngine(topo, engCfg, src, journal);
int recovered = engB.RecoverFromJournal();
Check(reused.Mask == 0xF0 && src[11].Mask == ALL, "crash recovery restored original masks");
Check(src[50].Mask == 0x000000FF, "crash recovery leaves processes changed since then alone");
Check(recovered == 2 && !journal.Exists, $"recovery count {recovered}, journal consumed");

// Review v1.4 B1: CPU identity matrix. Every AMD case (including odd or missing registry data)
// must still pin and restore normally and never open the game's child; positively identified
// other makers are not X3D (the startup gate keeps the engine off, so nothing is opened).
{
    (bool Dual, ulong During, ulong After, int ChildOpens) RunIdentity(string name, string? vendor)
    {
        var t = CpuTopology.FromL3(name, 32, L3((96, 0x0000FFFF), (32, 0xFFFF0000)), vendor);
        var s = new FakeSource();
        s.Add(300, 1, "Game", 0xFFFFFFFF);
        s.Add(301, 300, "chrome", 0xFFFFFFFF);     // started by the game: excluded
        s.Add(310, 1, "chrome", 0xF);              // listed background app with a custom mask
        if (!t.IsDualCcdX3D) return (false, s[310].Mask, s[310].Mask, s[301].OpenCalls);
        var j = new PinJournal(Path.Combine(Path.GetTempPath(), $"x3d-corecheck-{Guid.NewGuid():N}", "pinned.json"));
        var c = new AppConfig { Games = new() { "game.exe" }, BackgroundApps = new() { "chrome.exe" } };
        c.Normalize();
        var e = new PinningEngine(t, c, s, j) { GameSettleDelay = TimeSpan.Zero };
        e.Tick(CancellationToken.None);
        ulong during = s[310].Mask;
        s.Remove(300);
        e.Tick(CancellationToken.None);
        return (true, during, s[310].Mask, s[301].OpenCalls);
    }
    var amdCases = new (string Name, string? Vendor)[]
    {
        ("AMD Ryzen 9 9950X3D 16-Core Processor", "AuthenticAMD"), ("AMD Ryzen 9 7950X3D 16-Core Processor", null),
        ("Ryzen 9 9950X3D", null), ("Unknown CPU", null), ("AMD Ryzen 9 9950X3D", "Unknown"), ("AMD Ryzen 9 9950X3D", "AMD"),
        ("Ryzen 9 9950X3D via VM", null), ("amd ryzen 9 9950x3d", "garbage"), ("Unknown CPU", "Unknown"), ("", ""),
        ("Virtual CPU via hypervisor", null),                          // "via" alone is not a vendor
        ("AMD Ryzen 9 9950X3D on an Intel-hosted hypervisor", null)     // AMD evidence wins over another brand word
    };
    foreach (var (n, v) in amdCases)
    {
        var r = RunIdentity(n, v);
        Check(r.Dual && r.During == 0xFFFF0000 && r.After == 0xF && r.ChildOpens == 0,
              $"B1: '{n}' / {(v == null ? "null" : "'" + v + "'")}: dual-CCD X3D, pinned {r.During:X} then restored {r.After:X}, game child opens {r.ChildOpens}");
    }
    var otherCases = new (string Name, string? Vendor)[]
    {
        ("Intel(R) Xeon(R) Platinum 8573C", "GenuineIntel"), ("Hygon C86 7285 32-core Processor", "HygonGenuine"),
        ("AMD Ryzen 9 9950X3D", "GenuineIntel"), ("Intel(R) Core(TM) i9-14900K", null), ("intel xeon", "Unknown")
    };
    foreach (var (n, v) in otherCases)
    {
        var r = RunIdentity(n, v);
        Check(!r.Dual && r.During == 0xF && r.After == 0xF && r.ChildOpens == 0,
              $"B1: '{n}' / {(v == null ? "null" : "'" + v + "'")}: not X3D, nothing changed");
    }
    // F2: matching must not depend on the current culture (Turkish dotless i).
    var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
    try
    {
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
        // "intel core" only matches through the Intel word ("xeon" would hide a culture bug).
        Check(!CpuTopology.IsAmdOrUnknownCpu(null, "intel core i9-14900k") && !CpuTopology.IsAmdOrUnknownCpu(null, "INTEL CORE I9")
              && !CpuTopology.IsAmdOrUnknownCpu("genuineintel", "x") && CpuTopology.IsAmdOrUnknownCpu(null, "amd ryzen 9 9950x3d"),
              "F2: CPU identity is culture-invariant (tr-TR)");
    }
    finally { System.Globalization.CultureInfo.CurrentCulture = prevCulture; }
}
Check(engB.RecoverFromJournal() == 0, "second recovery is a no-op");

// Journal: PID reuse guard + corrupt file
journal.Save(new[] { new PinJournalEntry(70, 999, "chrome", ALL, false) });
src.Add(70, 1, "chrome", FQ);                // same PID + name, but different start time
Check(new PinningEngine(topo, engCfg, src, journal).RecoverFromJournal() == 0 && src[70].Mask == FQ, "journal entry with a different start time is ignored");
Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
File.WriteAllText(journalPath, "{ not json");
Check(journal.Load(out _) == JournalReadStatus.Rejected && !journal.Exists, "corrupt journal is discarded");

// 11b. Fixes from the independent review
string tmpDir = Path.GetDirectoryName(journalPath)!;
AppConfig chromeCfg = new() { Games = new() { "game.exe" }, BackgroundApps = new() { "chrome.exe", "xboxpcappce.exe", "discord.exe" } };
chromeCfg.Normalize();

// B1: emergency restore and recovery never open the game, its children or protected processes
var srcB = new FakeSource();
srcB.Add(30, 1, "Game", ALL); srcB.Add(31, 30, "chrome", FQ); srcB.Add(32, 31, "chrome", FQ);
srcB.Add(10, 1, "chrome", FQ); srcB.Add(40, 1, "XboxPcAppCE", FQ); srcB.Add(11, 1, "chrome", 0xF0);
var jB = new PinJournal(Path.Combine(tmpDir, "b1.json"));
var engB1 = new PinningEngine(topo, chromeCfg, srcB, jB);
var swept = engB1.RestoreAllByName();
Check(srcB[30].AllOpens == 0 && srcB[31].AllOpens == 0 && srcB[32].AllOpens == 0 && srcB[40].AllOpens == 0 && swept.Swept == 1,
      "emergency restore never opens the game, its child/grandchild or protected processes");
Check(srcB[10].Mask == ALL && srcB[31].Mask == FQ && srcB[32].Mask == FQ, "emergency restore resets the listed app left on the frequency CCD; game tree untouched");
Check(srcB[11].Mask == 0xF0, "emergency restore leaves a custom (non-frequency-CCD) affinity alone");
jB.Save(new[] { new PinJournalEntry(31, srcB[31].Start, "chrome", ALL, false) });
new PinningEngine(topo, chromeCfg, srcB, jB).RecoverFromJournal();
Check(srcB[31].OpenCalls == 0 && srcB[31].Mask == FQ, "recovery never opens a process in the game's tree, even with a matching journal entry");

// B2: PID reused between the snapshot and OpenProcess -> the replacement is not touched
var srcR = new FakeSource();
srcR.Add(30, 1, "Game", ALL); srcR.Add(10, 1, "chrome", ALL);
srcR.ReplaceOnOpen = pid => pid == 10;
var engR = new PinningEngine(topo, chromeCfg, srcR, null) { GameSettleDelay = TimeSpan.Zero };
engR.Tick(ct);
Check(srcR[10].Mask == ALL && engR.GetPinned().Count == 0, "process created after the snapshot under a listed PID is never changed");

// M3: write-ahead - the journal lists a process before its affinity changes
var srcW = new FakeSource();
srcW.Add(30, 1, "Game", ALL); srcW.Add(10, 1, "chrome", ALL);
var jW = new PinJournal(Path.Combine(tmpDir, "w.json"));
bool coveredBeforeChange = false;
srcW.OnSetAffinity = (pid, mask) =>
{
    if (pid == 10 && mask == FQ && jW.Load(out var es) == JournalReadStatus.Ok)
        coveredBeforeChange = es.Any(e => e.Pid == 10 && e.OriginalMask == ALL);
};
new PinningEngine(topo, chromeCfg, srcW, jW) { GameSettleDelay = TimeSpan.Zero }.Tick(ct);
Check(coveredBeforeChange && srcW[10].Mask == FQ, "journal covers a process before its affinity is changed");

// M2: a failed restore keeps the process tracked and the journal on disk; a retry finishes the job
var srcF = new FakeSource();
srcF.Add(30, 1, "Game", ALL); srcF.Add(10, 1, "chrome", ALL);
var jF = new PinJournal(Path.Combine(tmpDir, "f.json"));
var engF = new PinningEngine(topo, chromeCfg, srcF, jF) { GameSettleDelay = TimeSpan.Zero };
engF.Tick(ct);
srcF[10].Deny = true; srcF.Remove(30);
engF.Tick(ct);
Check(srcF[10].Mask == FQ && jF.Exists && engF.GetPinned().Any(p => p.Pid == 10), "failed restore: still tracked, journal kept");
srcF[10].Deny = false;
engF.RestoreAll();
Check(srcF[10].Mask == ALL && !jF.Exists && engF.GetPinned().Count == 0, "retried restore succeeds, only then is the journal deleted");

// M6: a failed snapshot prunes nothing and does not end the session
var srcS = new FakeSource();
srcS.Add(30, 1, "Game", ALL); srcS.Add(10, 1, "chrome", ALL);
var jS = new PinJournal(Path.Combine(tmpDir, "s.json"));
var engS = new PinningEngine(topo, chromeCfg, srcS, jS) { GameSettleDelay = TimeSpan.Zero };
engS.Tick(ct);
srcS.FailSnapshot = true;
try { engS.Tick(ct); } catch { }
srcS.FailSnapshot = false;
Check(engS.CurrentGame != null && engS.GetPinned().Count == 1 && jS.Exists && srcS[10].Mask == FQ, "failed snapshot: nothing pruned, restored or ended");
srcS.FailSnapshot = true;
var jS2 = new PinJournal(Path.Combine(tmpDir, "s2.json"));
jS2.Save(new[] { new PinJournalEntry(10, srcS[10].Start, "chrome", ALL, false) });
new PinningEngine(topo, chromeCfg, srcS, jS2).RecoverFromJournal();
Check(jS2.Exists, "recovery with a failed snapshot keeps the journal");
srcS.FailSnapshot = false;

// M7: a denied PID reused by a new, accessible instance gets a fresh decision
var srcD = new FakeSource();
srcD.Add(30, 1, "Game", ALL); srcD.Add(20, 1, "Discord", ALL, deny: true);
var engD = new PinningEngine(topo, chromeCfg, srcD, null) { GameSettleDelay = TimeSpan.Zero };
engD.Tick(ct);
srcD.Remove(20); srcD.Add(20, 1, "Discord", ALL);
engD.Tick(ct);
Check(srcD[20].Mask == FQ, "denied PID reused by a new instance is pinned on the next tick");

// M1: recovery needs a confirmed dual-CCD X3D topology and valid masks
var srcU = new FakeSource();
srcU.Add(10, 1, "chrome", FQ);
var jU = new PinJournal(Path.Combine(tmpDir, "u.json"));
jU.Save(new[] { new PinJournalEntry(10, srcU[10].Start, "chrome", 0xF, false) });
Check(new PinningEngine(tIntel, chromeCfg, srcU, jU).RecoverFromJournal() == 0 && jU.Exists && srcU[10].Mask == FQ && srcU[10].OpenCalls == 0,
      "unsupported topology: journal kept, nothing opened");
jU.Save(new[] { new PinJournalEntry(10, srcU[10].Start, "chrome", 0x1_0000_0000UL, false) });
new PinningEngine(topo, chromeCfg, srcU, jU).RecoverFromJournal();
Check(srcU[10].Mask == FQ, "recorded mask outside this CPU is rejected, not broadened");

// ---- Round 2 of the independent review
static PinningEngine Eng(CpuTopology t, AppConfig c, FakeSource s, PinJournal? j) => new(t, c, s, j) { GameSettleDelay = TimeSpan.Zero };

// B1a: launcher seen, then exits; its child (a listed app) is still part of the game -> zero opens
var srcL = new FakeSource();
srcL.Add(30, 1, "Game", ALL); srcL.Add(31, 30, "Launcher", ALL);
var engL = Eng(topo, chromeCfg, srcL, null);
engL.Tick(ct);
srcL.Remove(31); srcL.Add(32, 31, "chrome", ALL);
engL.Tick(ct);
Check(srcL[32].AllOpens == 0 && srcL[32].Mask == ALL, "B1a: child of an exited game launcher is never opened");
// ... and the same when the launcher exits during the settle wait (between the two start-up snapshots)
var srcL2 = new FakeSource();
srcL2.Add(30, 1, "Game", ALL); srcL2.Add(31, 30, "Launcher", ALL);
srcL2.BeforeSnapshot = n => { if (n == 2) { srcL2.Remove(31); srcL2.Add(32, 31, "chrome", ALL); } };
Eng(topo, chromeCfg, srcL2, null).Tick(ct);
Check(srcL2[32].AllOpens == 0, "B1a: launcher exiting during the settle wait - its child is never opened");

// B1b: a pinned app that becomes a listed game is never opened by emergency restore; restored once the game is gone
var srcG = new FakeSource();
srcG.Add(30, 1, "Game", ALL); srcG.Add(10, 1, "chrome", 0xF);
var jG = new PinJournal(Path.Combine(tmpDir, "g.json"));
var engG = Eng(topo, chromeCfg, srcG, jG);
engG.Tick(ct);
var cfgG = chromeCfg.Clone(); cfgG.Games.Add("chrome.exe"); cfgG.Normalize(); engG.UpdateConfig(cfgG);
int before = srcG[10].AllOpens;
engG.RestoreAllByName();
Check(srcG[10].AllOpens == before && srcG[10].Mask == FQ && jG.Exists && engG.PendingRestoreCount == 1,
      "B1b: app reclassified as a game: zero opens on emergency restore, kept tracked + journaled");
engG.Tick(ct);
Check(srcG[10].AllOpens == before, "B1b: tick with a reclassified game: tracked validation does not open it");
engG.UpdateConfig(chromeCfg);
srcG.Remove(30);
engG.Tick(ct);
Check(srcG[10].Mask == 0xF && !jG.Exists, "B1b: restored to its own original once it is no longer a game (session ended)");

// B2: replacement with a creation time EQUAL to the snapshot time is rejected too
var srcE = new FakeSource();
srcE.Add(30, 1, "Game", ALL); srcE.Add(10, 1, "chrome", ALL);
srcE.ReplaceOnOpen = pid => pid == 10; srcE.ReplaceAtSameTime = true;
var engE = Eng(topo, chromeCfg, srcE, null);
engE.Tick(ct);
Check(srcE[10].Mask == ALL && engE.GetPinned().Count == 0, "B2: replacement created at exactly the snapshot time is not changed");

// M2a: priority restore fails -> affinity left on target, record kept; a later start restores BOTH
var prioCfg = chromeCfg.Clone(); prioCfg.LowerPriority = true; prioCfg.Normalize();
var srcP = new FakeSource();
srcP.Add(30, 1, "Game", ALL); srcP.Add(10, 1, "chrome", 0xF);
var jP = new PinJournal(Path.Combine(tmpDir, "p.json"));
var engP = Eng(topo, prioCfg, srcP, jP);
engP.Tick(ct);
Check(srcP[10].Priority == System.Diagnostics.ProcessPriorityClass.BelowNormal, "M2a setup: priority lowered");
srcP[10].DenyPriority = true; srcP.Remove(30);
engP.Tick(ct);
Check(srcP[10].Mask == FQ && jP.Exists, "M2a: failed priority restore leaves the affinity marker and the journal");
srcP[10].DenyPriority = false;
Eng(topo, prioCfg, srcP, jP).RecoverFromJournal();
Check(srcP[10].Mask == 0xF && srcP[10].Priority == System.Diagnostics.ProcessPriorityClass.Normal && !jP.Exists,
      "M2a: after a restart both affinity and priority are restored");

// M2b: recovery denied, then the user sets a custom mask; the retry must leave it alone
var srcV = new FakeSource();
srcV.Add(10, 1, "chrome", FQ, deny: true);
var jV = new PinJournal(Path.Combine(tmpDir, "v.json"));
jV.Save(new[] { new PinJournalEntry(10, srcV[10].Start, "chrome", 0xF0, false) });
var engV = new PinningEngine(topo, chromeCfg, srcV, jV);
engV.RecoverFromJournal();
Check(jV.Exists && engV.PendingRestoreCount == 1, "M2b: denied recovery entry kept for retry");
srcV[10].Deny = false; srcV[10].Mask = 0xF;
engV.RestoreAll();
Check(srcV[10].Mask == 0xF && !jV.Exists, "M2b: retry re-checks the target mask - a manual change is respected");

// M3a: startup recovery postponed (snapshot failed); first game tick resolves it BEFORE planning
var srcQ = new FakeSource();
srcQ.Add(30, 1, "Game", ALL); srcQ.Add(10, 1, "chrome", FQ);
var jQ = new PinJournal(Path.Combine(tmpDir, "q.json"));
jQ.Save(new[] { new PinJournalEntry(10, srcQ[10].Start, "chrome", 0xF, false) });
var engQ = Eng(topo, chromeCfg, srcQ, jQ);
srcQ.FailSnapshot = true;
engQ.RecoverFromJournal();
srcQ.FailSnapshot = false;
Check(jQ.Exists && srcQ[10].Mask == FQ, "M3a: failed startup snapshot keeps the journal");
engQ.Tick(ct);
Check(srcQ[10].Mask == FQ && engQ.GetPinned().Any(p => p.Pid == 10 && p.OriginalMask == 0xF), "M3a: next tick recovers first, then pins with the real original");
srcQ.Remove(30); engQ.Tick(ct);
Check(srcQ[10].Mask == 0xF && !jQ.Exists, "M3a: final restore returns the user's original mask");

// M3b: an app already exactly on the frequency CCD without a pinned parent is a manual choice -> untouched
var srcM = new FakeSource();
srcM.Add(30, 1, "Game", ALL); srcM.Add(10, 1, "chrome", FQ);
var jM = new PinJournal(Path.Combine(tmpDir, "m.json"));
var engM = Eng(topo, chromeCfg, srcM, jM);
engM.Tick(ct);
Check(engM.GetPinned().Count == 0 && !jM.Exists, "M3b: pre-existing frequency-CCD mask is not tracked or journaled");
srcM.Remove(30); engM.Tick(ct);
Check(srcM[10].Mask == FQ, "M3b: and is left on the frequency CCD after the session");
// ... while a child that inherited the mask from a pinned parent is tracked and restored to all cores
var srcI = new FakeSource();
srcI.Add(30, 1, "Game", ALL); srcI.Add(10, 1, "chrome", ALL);
var engI = Eng(topo, chromeCfg, srcI, null);
engI.Tick(ct);
srcI.Add(11, 10, "chrome", FQ);
engI.Tick(ct);
srcI.Remove(30); engI.Tick(ct);
Check(srcI[11].Mask == ALL && srcI[10].Mask == ALL, "M3b: inherited child restored to all cores");

// M5a: a stop that times out still ends in Paused, and a start queued behind it happens afterwards
var srcT = new FakeSource();
srcT.Add(30, 1, "Game", ALL); srcT.Add(10, 1, "chrome", ALL);
var gateT = new ManualResetEventSlim(true);
srcT.OnSetAffinity = (pid, mask) => { if (mask == ALL) gateT.Wait(); };
var engT = new PinningEngine(topo, chromeCfg, srcT, null) { GameSettleDelay = TimeSpan.Zero, StopTimeout = TimeSpan.FromMilliseconds(100) };
bool WaitFor(Func<bool> cond, int ms = 5000) { var sw = System.Diagnostics.Stopwatch.StartNew(); while (!cond() && sw.ElapsedMilliseconds < ms) Thread.Sleep(20); return cond(); }
engT.Start();
Check(WaitFor(() => engT.State == EngineState.Protecting), "M5a setup: protecting");
gateT.Reset();
bool stoppedT = engT.Stop();
Check(!stoppedT && engT.IsRunning && !engT.IsActive, "M5a: timed-out stop reports false; loop still running; intent is off");
gateT.Set();
Check(WaitFor(() => !engT.IsRunning && engT.State == EngineState.Paused) && engT.CurrentGame == null && srcT[10].Mask == ALL,
      "M5a: when the slow restore finishes the engine ends Paused with apps restored");
gateT.Reset();
engT.Start();
Check(WaitFor(() => engT.State == EngineState.Protecting), "M5a setup 2: protecting again");
engT.Stop();
engT.Start();
Check(engT.IsActive, "M5a: start during a slow stop is queued (intent on)");
gateT.Set();
Check(WaitFor(() => engT.IsRunning && engT.State == EngineState.Protecting), "M5a: queued start runs after the stop finishes");
engT.Stop();

// #42: a Stop() that lands between the queued restart's decision and its Start() must win (protection stays off).
{
    var src42 = new FakeSource();
    src42.Add(30, 1, "Game", ALL); src42.Add(10, 1, "chrome", ALL);
    var gate42 = new ManualResetEventSlim(true);
    src42.OnSetAffinity = (pid, mask) => { if (mask == ALL) gate42.Wait(); };
    var eng42 = new PinningEngine(topo, chromeCfg, src42, null) { GameSettleDelay = TimeSpan.Zero, StopTimeout = TimeSpan.FromMilliseconds(100) };
    eng42.Start();
    Check(WaitFor(() => eng42.State == EngineState.Protecting), "#42 setup: protecting");
    gate42.Reset();
    eng42.Stop();                       // times out: the old loop is still restoring
    eng42.Start();                      // queued behind it
    var hookEntered = new ManualResetEventSlim(false);
    var stopperRunning = new ManualResetEventSlim(false);
    var stopDone = new ManualResetEventSlim(false);
    bool stopperStarted = false;
    eng42.AfterRestartDecisionForTests = () =>
    {
        eng42.AfterRestartDecisionForTests = null;
        hookEntered.Set();
        var stopper = new Thread(() => { stopperRunning.Set(); eng42.Stop(); stopDone.Set(); }) { IsBackground = true };
        stopper.Start();
        stopperStarted = stopperRunning.Wait(5000);   // the concurrent Stop() thread runs before Start() may
        // Old code (Start outside the lock): Stop() completes within this wait (nothing blocks it), then
        // Start() turns protection back on. Fixed code: Stop() blocks on the lifecycle lock, the wait times
        // out, and Stop() then stops the new loop. A generous wait keeps scheduler delays from masking the bug.
        stopDone.Wait(3000);
    };
    gate42.Set();                       // the old loop finishes -> queued restart fires
    Check(hookEntered.Wait(10000) && WaitFor(() => Volatile.Read(ref stopperStarted)) && stopDone.Wait(10000),
          "#42 setup: restart decision reached, concurrent Stop() ran and finished");
    Check(WaitFor(() => !eng42.IsRunning && eng42.State == EngineState.Paused) && !eng42.IsActive && src42[10].Mask == ALL,
          "#42: Stop() racing with a queued restart wins - engine ends Paused, apps restored");
    eng42.Stop();
}

// ---- Round 3 (final review)
var bgCfg = new AppConfig { Games = new() { "game.exe" }, BackgroundApps = new() { "chrome.exe", "discord.exe" } };
bgCfg.Normalize();
var bgCfgRev = new AppConfig { Games = new() { "game.exe" }, BackgroundApps = new() { "discord.exe", "chrome.exe" } };
bgCfgRev.Normalize();

// R3-1: a known game descendant stays excluded across pause/resume while the game runs
var src31 = new FakeSource();
src31.Add(30, 1, "Game", ALL); src31.Add(31, 30, "Launcher", ALL); src31.Add(32, 31, "chrome", 0xF);
var eng31 = Eng(topo, chromeCfg, src31, null);
eng31.Tick(ct);
src31.Remove(31);
eng31.Tick(ct);
eng31.RestoreAll();                             // what pause does on its way out
eng31.Tick(ct); eng31.Tick(ct);                 // what resume does
Check(src31[32].AllOpens == 0 && src31[32].Mask == 0xF, "R3-1: game descendant (launcher exited) never opened across pause/resume");
// ... and with the real loop: Stop() then Start()
var src31b = new FakeSource();
src31b.Add(30, 1, "Game", ALL); src31b.Add(31, 30, "Launcher", ALL); src31b.Add(32, 31, "chrome", 0xF);
var eng31b = new PinningEngine(topo, chromeCfg, src31b, null) { GameSettleDelay = TimeSpan.Zero };
eng31b.Start();
Check(WaitFor(() => eng31b.State == EngineState.Protecting), "R3-1 setup: protecting");
src31b.Remove(31);
Thread.Sleep(2500);
eng31b.Stop();
eng31b.Start();
Check(WaitFor(() => eng31b.State == EngineState.Protecting), "R3-1 setup: protecting again");
Thread.Sleep(500);
Check(src31b[32].AllOpens == 0 && src31b[32].Mask == 0xF, "R3-1: real Stop/Start - descendant still never opened");
eng31b.Stop();
// ... emergency restore while paused does not sweep it either
src31b[32].Mask = FQ;
eng31b.RestoreAllByName();
Check(src31b[32].AllOpens == 0 && src31b[32].Mask == FQ, "R3-1: emergency restore while paused never opens the descendant");
// ... and once the game exits the remembered tree is forgotten
src31b.Remove(30);
eng31b.RestoreAllByName();
Check(src31b[32].Mask == ALL, "R3-1: after the game exits, the former descendant is an ordinary listed app again");

// R3-2: a child already on the target mask before its parent's pin keeps its own mask, in both list orders
foreach (var (cfg32, label) in new[] { (bgCfg, "chrome first"), (bgCfgRev, "discord first") })
{
    var s32 = new FakeSource();
    s32.Add(30, 1, "Game", ALL); s32.Add(10, 1, "chrome", ALL); s32.Add(11, 10, "discord", FQ); s32.Add(12, 10, "chrome", FQ);
    var j32 = new PinJournal(Path.Combine(tmpDir, $"r32-{label.Replace(' ', '-')}.json"));
    var e32 = Eng(topo, cfg32, s32, j32);
    e32.Tick(ct);
    e32.Tick(ct); // second pass: the parent is now tracked, the child still predates its pin
    bool notJournaled = j32.Load(out var es32) == JournalReadStatus.Ok && !es32.Any(x => x.Pid == 11 || x.Pid == 12);
    s32.Remove(30); e32.Tick(ct);
    Check(notJournaled && s32[11].Mask == FQ && s32[12].Mask == FQ && s32[10].Mask == ALL,
          $"R3-2 ({label}): pre-existing child masks (other name and same name) untouched and not journaled");
}

// R3-3: a game added while a pin pass is running is never written after UpdateConfig returns
var s33 = new FakeSource();
s33.Add(30, 1, "Game", ALL); s33.Add(10, 1, "chrome", 0xF); s33.Add(11, 1, "discord", 0xF0);
var hold = new ManualResetEventSlim(false); var held = new ManualResetEventSlim(false);
bool discordWrittenAfter = false; bool accepted = false;
s33.OnSetAffinity = (pid, mask) =>
{
    if (pid == 10 && !held.IsSet) { held.Set(); hold.Wait(2000); }
    if (pid == 11 && Volatile.Read(ref accepted)) discordWrittenAfter = true;
};
var e33 = Eng(topo, bgCfg, s33, null);
var tickTask = Task.Run(() => e33.Tick(ct));
held.Wait(2000);
var cfg33 = bgCfg.Clone(); cfg33.Games.Add("discord.exe"); cfg33.Normalize();
var upd = Task.Run(() => { e33.UpdateConfig(cfg33); Volatile.Write(ref accepted, true); });
Thread.Sleep(200);
Check(!upd.IsCompleted, "R3-3: UpdateConfig waits for the pin pass in progress");
hold.Set();
Task.WaitAll(tickTask, upd);
e33.Tick(ct); e33.RestoreAllByName();
Check(!discordWrittenAfter, "R3-3: no write to the newly listed game after the configuration was accepted");

// F1: emergency sweep does not run before a pending crash journal is processed
var sF1 = new FakeSource();
sF1.Add(10, 1, "chrome", FQ);
var jF1 = new PinJournal(Path.Combine(tmpDir, "f1.json"));
jF1.Save(new[] { new PinJournalEntry(10, sF1[10].Start, "chrome", 0xF, false) });
var eF1 = new PinningEngine(topo, chromeCfg, sF1, jF1);
sF1.FailSnapshot = true; eF1.RecoverFromJournal(); 
Check(eF1.HasUnresolvedJournal, "F1: unresolved journal is visible");
eF1.RestoreAllByName();
Check(sF1[10].Mask == FQ && jF1.Exists, "F1: no sweep while the journal is unresolved");
sF1.FailSnapshot = false;
eF1.RestoreAllByName();
Check(sF1[10].Mask == 0xF && !jF1.Exists && !eF1.HasUnresolvedJournal, "F1: next emergency restore recovers the exact original first");

// F2: a PID with an unresolved recovery entry is not planned again (one original per identity)
var sF2 = new FakeSource();
sF2.Add(30, 1, "Game", ALL); sF2.Add(10, 1, "chrome", FQ, deny: true);
var jF2 = new PinJournal(Path.Combine(tmpDir, "f2.json"));
jF2.Save(new[] { new PinJournalEntry(10, sF2[10].Start, "chrome", 0xF0, false) });
var eF2 = Eng(topo, chromeCfg, sF2, jF2);
eF2.RecoverFromJournal();
sF2[10].Deny = false; sF2[10].Mask = 0xF;
eF2.Tick(ct);
Check(jF2.Load(out var esF2) == JournalReadStatus.Ok && esF2.Count(x => x.Pid == 10) == 1, "F2: one journal original per identity");

// ---- v1.3
// #21: identity is bound to the enumeration - an EARLIER replacement is rejected too
var s21 = new FakeSource();
s21.Add(30, 1, "Game", ALL); s21.Add(10, 1, "chrome", ALL);
s21.ReplaceOnOpen = pid => pid == 10; s21.ReplaceEarlier = true;
var e21 = Eng(topo, chromeCfg, s21, null);
e21.Tick(ct);
Check(s21[10].Mask == ALL && e21.GetPinned().Count == 0, "#21: replacement with an earlier creation time is rejected (enumeration-bound identity)");
var s21b = new FakeSource();
s21b.Add(30, 1, "Game", ALL); s21b.Add(10, 1, "chrome", ALL);
s21b.ReplaceOnOpen = pid => pid == 10; s21b.ReplaceAtSameTime = true; s21b.OmitCreateTime = true;
Eng(topo, chromeCfg, s21b, null).Tick(ct);
Check(s21b[10].Mask == ALL, "#21: fallback without creation times still rejects a replacement created at the snapshot time");

// #24: a pinned app that resets its own affinity is left alone (not fought, not re-pinned, not overwritten later)
var s24 = new FakeSource();
s24.Add(30, 1, "Game", ALL); s24.Add(10, 1, "chrome", ALL); s24.Add(11, 1, "discord", ALL);
var cfg24 = prioCfg.Clone(); cfg24.BackgroundApps.Add("discord.exe"); cfg24.Normalize();
var e24 = Eng(topo, cfg24, s24, null);
e24.Tick(ct);
Check(s24[10].Mask == FQ && s24[10].Priority == System.Diagnostics.ProcessPriorityClass.BelowNormal, "#24 setup: chrome pinned with lower priority");
s24[10].Mask = 0x0F0;  // chrome resets its own affinity
e24.Tick(ct);
Check(s24[10].Mask == 0x0F0 && e24.SelfManagedApps.Contains("chrome") && !e24.GetPinned().Any(x => x.Pid == 10),
      "#24: self-reset noticed, not re-pinned, listed as self-managed");
Check(s24[10].Priority == System.Diagnostics.ProcessPriorityClass.Normal, "#24: the priority we lowered is put back");
s24.Remove(30); e24.Tick(ct);
Check(s24[10].Mask == 0x0F0 && s24[11].Mask == ALL, "#24: at session end its own affinity is kept; other apps restored");

// #26: the remembered tree does not carry into the next game
var s26 = new FakeSource();
s26.Add(30, 1, "Game", ALL); s26.Add(31, 30, "Launcher", ALL); s26.Add(32, 31, "chrome", ALL);
var cfg26 = chromeCfg.Clone(); cfg26.Games.Add("other.exe"); cfg26.Normalize();
var e26 = Eng(topo, cfg26, s26, null);
e26.Tick(ct);
s26.Remove(31); s26.Remove(30);
e26.Tick(ct); e26.Tick(ct);           // no-game ticks, nothing tracked
s26.Add(40, 1, "Other", ALL);
e26.Tick(ct);
Check(s26[32].Mask == FQ, "#26: former game child is pinned for the next, unrelated game");

// #27: a stale unverified entry does not block a new process that reused its PID
var s27 = new FakeSource();
s27.Add(30, 1, "Game", ALL); s27.Add(10, 1, "chrome", FQ, deny: true);
var j27 = new PinJournal(Path.Combine(tmpDir, "j27.json"));
j27.Save(new[] { new PinJournalEntry(10, s27[10].Start, "chrome", 0xF0, false) });
var e27 = Eng(topo, chromeCfg, s27, j27);
e27.RecoverFromJournal();
s27.Remove(10); s27.Add(10, 1, "chrome", ALL);   // new instance, same PID
e27.Tick(ct);
Check(s27[10].Mask == FQ && e27.GetPinned().Any(x => x.Pid == 10 && x.OriginalMask == ALL), "#27: reused PID with a stale recovery entry is pinned with its own original");

// #28: emergency restore counts apps restored by a deferred recovery
var s28 = new FakeSource();
s28.Add(10, 1, "chrome", FQ);
var j28 = new PinJournal(Path.Combine(tmpDir, "j28.json"));
j28.Save(new[] { new PinJournalEntry(10, s28[10].Start, "chrome", 0xF, false) });
var e28 = new PinningEngine(topo, chromeCfg, s28, j28);
s28.FailSnapshot = true; e28.RecoverFromJournal(); s28.FailSnapshot = false;
var r28 = e28.RestoreAllByName();
Check(r28.Exact == 1 && s28[10].Mask == 0xF, $"#28: deferred recovery counted as exact restores ({r28.Exact})");

// #22: cross-process ownership lock (named mutex; unique name for the test)
string lockName = "X3DCoreCheck-" + Guid.NewGuid().ToString("N");
using (var held1 = OwnershipLock.TryAcquire(lockName, TimeSpan.Zero))
{
    OwnershipLock? other = null;
    var th = new Thread(() => { other = OwnershipLock.TryAcquire(lockName, TimeSpan.FromMilliseconds(200)); other?.Dispose(); });
    th.Start(); th.Join();
    Check(held1 != null && other == null, "#22: a second owner cannot acquire the lock while it is held");
}
OwnershipLock? after = null;
var th2 = new Thread(() => { after = OwnershipLock.TryAcquire(lockName, TimeSpan.FromMilliseconds(200)); after?.Dispose(); });
th2.Start(); th2.Join();
Check(after != null, "#22: the lock can be acquired after release");

try { Directory.Delete(tmpDir, true); } catch { }

// 12. Driver health (parking) evaluator
var t0 = new DateTime(2026, 12, 12, 20, 0, 0);
var ph = new ParkingHealthEvaluator();
Check(ph.Add(t0, 0) == DriverHealthStatus.Unknown, "no session -> unknown");
ph.StartSession(t0);
for (int i = 0; i < 9; i++) ph.Add(t0.AddSeconds(2 * i), 0);
Check(ph.Status == DriverHealthStatus.Unknown, "warm-up samples ignored");
for (int i = 0; i < 15; i++) ph.Add(t0.AddSeconds(20 + 2 * i), 90);
Check(ph.Status == DriverHealthStatus.Healthy, "frequency CCD parked -> healthy");
ph.StartSession(t0);
for (int i = 0; i < 15; i++) ph.Add(t0.AddSeconds(20 + 2 * i), i % 7 == 0 ? 80 : 5);
Check(ph.Status == DriverHealthStatus.NotParking, "frequency CCD mostly unparked -> warning");
for (int i = 0; i < 20; i++) ph.Add(t0.AddSeconds(60 + 2 * i), 95);
Check(ph.Status == DriverHealthStatus.Healthy, "recovers when parking resumes (sliding window)");
ph.StartSession(t0);
for (int i = 0; i < 20; i++) ph.Add(t0.AddSeconds(20 + 2 * i), null);
Check(ph.Status == DriverHealthStatus.Unknown, "no parking counter -> stays unknown");
ph.StartSession(t0);
for (int i = 0; i < 15; i++) ph.Add(t0.AddSeconds(20 + 2 * i), 5);
Check(ph.Status == DriverHealthStatus.NotParking, "warning before readings stop");
ph.Add(t0.AddSeconds(48 + 31), null);
Check(ph.Status == DriverHealthStatus.Unknown, "verdict expires when readings stop for longer than the window");

// 13. Frame analysis: 0.1% low, A/B comparison, graph downsampling, JSON round-trip
lines = new() { "Application,ProcessID,SwapChainAddress,PresentMode,FrameTime,CPUBusy,GPUBusy,DisplayLatency" };
for (int i = 0; i < 9980; i++) lines.Add("cod.exe,1,0x1,Hardware: Independent Flip,4.0,3.0,2.0,3.0");
for (int i = 0; i < 15; i++) lines.Add("cod.exe,1,0x1,Hardware: Independent Flip,8.0,3.0,2.0,3.0");
for (int i = 0; i < 5; i++) lines.Add("cod.exe,1,0x1,Hardware: Independent Flip,20.0,3.0,2.0,3.0");
File.WriteAllLines(csv, lines);
s = PresentMonService.Analyze(csv);
Check(s.OnePercentLowFps == 250 && s.PointOneLowFps == 125, $"1% low {s.OnePercentLowFps}, 0.1% low {s.PointOneLowFps}");
Check(s.FrameTimesMs != null && s.FrameTimesMs.Count == 10000, "frame times kept for the graph");
var down = FrameResults.DownsampleMax(s.FrameTimesMs!, 100);
Check(down.Count == 100 && down.Max() == 20.0, "downsampling keeps the worst spike");
Check(FrameResults.DownsampleMax(new[] { 1.0, 2.0 }, 100).Count == 2, "short series not padded");
var ra = FrameResult.From(s, "cod.exe", "A: protection off", false, csv, t0);
var rb = ra with { Label = "B: protection on", ProtectionOn = true, AvgFps = ra.AvgFps * 1.05, OnePercentLowFps = ra.OnePercentLowFps * 0.995, AvgCpuBusyMs = 2.5 };
var cmp = FrameResults.Compare(ra, rb);
Check(cmp.First(r => r.Metric == "Average FPS").Verdict == "better", "A/B: +5% avg FPS is better");
Check(cmp.First(r => r.Metric == "1% low").Verdict == "same", "A/B: -0.5% is within noise -> same");
Check(cmp.First(r => r.Metric == "CPU busy").Verdict == "better", "A/B: lower CPU busy is better");
Check(FrameResults.Row("x", "ms", null, 1, false).Verdict == "n/a", "A/B: missing metric -> n/a");
Check(FrameResults.Row("x", "fps", 100, 100.99, true).Verdict == "same", "A/B: +0.99% (displays as 1.0%) is still within noise");
Check(FrameResults.Row("x", "fps", 100, 101.01, true).Verdict == "better", "A/B: +1.01% is better");
Check(FrameResults.PresentModeChange(ra, rb) == null && FrameResults.PresentModeChange(ra, ra with { MainPresentMode = "Composed: Flip" }) != null,
      "A/B: a present-mode change is flagged");
string? jsonPath = FrameResults.Save(ra, csv);
var back = jsonPath == null ? null : FrameResults.Load(jsonPath);
Check(back != null && back.AvgFps == ra.AvgFps && back.MainPresentMode == "Hardware: Independent Flip" && back.ProtectionOn == false, "result JSON round-trip");
try { if (jsonPath != null) File.Delete(jsonPath); File.Delete(csv); } catch { }

// 14. Live Windows process access (own process only)
if (OperatingSystem.IsWindows())
{
    using var self = WindowsProcessSource.Instance.Open(Environment.ProcessId);
    Check(self != null && self.StartTime > 0, "OpenProcess + GetProcessTimes on own process");
    ulong m = self!.GetAffinity();
    Check(m != 0, $"GetProcessAffinityMask: 0x{m:X}");
    try { self.SetAffinity(m); Check(true, "SetProcessAffinityMask (same mask)"); } catch (Exception ex) { Check(false, "SetProcessAffinityMask: " + ex.Message); }
    // Compare with .NET's own reading - CI runners may not run tests at Normal priority.
    var expectedPrio = System.Diagnostics.Process.GetCurrentProcess().PriorityClass;
    var gotPrio = self.GetPriority();
    Check(gotPrio == expectedPrio, $"GetPriorityClass: {gotPrio} (Process.PriorityClass says {expectedPrio})");
    var snapSelf = new ProcessSnapshot(WindowsProcessSource.Instance.Snapshot());
    Check(snapSelf.ByPid(Environment.ProcessId)?.Name.Equals("CoreCheck", StringComparison.OrdinalIgnoreCase) == true,
          $"snapshot name without .exe: {snapSelf.ByPid(Environment.ProcessId)?.Name}");
    Check(WindowsProcessSource.Instance.Open(int.MaxValue - 3) == null, "exited/unknown PID -> null");
    try { self.SetPriority(gotPrio); Check(self.GetPriority() == gotPrio, "SetPriorityClass (same class)"); } catch (Exception ex) { Check(false, "SetPriorityClass: " + ex.Message); }
    Check(WindowsProcessSource.Instance.GetStartTime(Environment.ProcessId) == self.StartTime, "GetStartTime (query-only) matches the opened handle");
    var taken = ProcessSnapshot.Take(WindowsProcessSource.Instance);
    Check(taken.IsSameInstance(Environment.ProcessId, self) && taken.Count > 10, $"snapshot identifies this process instance ({taken.Count} processes)");
    // #21: creation times come with the enumeration (NtQuerySystemInformation)
    var me = taken.ByPid(Environment.ProcessId);
    Check(!WindowsProcessSource.Instance.UsedFallback && taken.HasCreateTimes, "snapshot carries creation times (no Toolhelp fallback)");
    Check(me != null && me.CreateTime == self.StartTime && string.Equals(me.Name, "CoreCheck", StringComparison.OrdinalIgnoreCase),
          $"enumeration-bound identity: name {me?.Name}, creation time matches the handle");
    var toolhelpMe = ProcessTree.SnapshotEntries().FirstOrDefault(x => x.Pid == Environment.ProcessId);
    Check(toolhelpMe != null && toolhelpMe.ParentPid == me?.ParentPid, "NT snapshot parent PID matches Toolhelp");
    Check(WindowsProcessSource.Instance.Query(Environment.ProcessId) is { } q && q.StartTime == self.StartTime && q.Affinity == self.GetAffinity(),
          "query-only open reads creation time and affinity");

    bool elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    if (elevated)
    {
        string sdir = Path.Combine(Path.GetTempPath(), $"x3d-secure-{Guid.NewGuid():N}");
        var sj = new PinJournal(Path.Combine(sdir, "pinned.json"), secure: true);
        Check(sj.Save(new[] { new PinJournalEntry(1234, 1, "chrome", 0xF, false) }), "secure journal: written (admin-only folder, protected file)");
        Check(SecureFolder.IsTrustedFile(sj.FilePath), "secure journal: owned by Administrators, not writable by others");
        Check(sj.Load(out var se) == JournalReadStatus.Ok && se.Count == 1, "secure journal: trusted on load");
        Check(sj.Delete() && !sj.Exists, "secure journal: deleted");

        // #23: rejection paths with real NTFS security
        var fakeR = new FakeSource();
        fakeR.Add(1234, 1, "chrome", 0xFFFF0000);
        var topoR = topo;
        var cfgR = new AppConfig { Games = new() { "game.exe" }, BackgroundApps = new() { "chrome.exe" } };
        cfgR.Normalize();

        // (a) a non-admin write permission on the journal file -> rejected, deleted, zero process changes
        sj.Save(new[] { new PinJournalEntry(1234, fakeR[1234].Start, "chrome", 0xF, false) });
        var fsec = new FileInfo(sj.FilePath).GetAccessControl();
        fsec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
            System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(sj.FilePath).SetAccessControl(fsec);
        Check(SecureFolder.CheckFile(sj.FilePath) == SecureFolder.FileTrust.Untrusted, "untrusted journal: Users-writable file detected");
        new PinningEngine(topoR, cfgR, fakeR, sj).RecoverFromJournal();
        Check(!sj.Exists && fakeR[1234].AllOpens == 0 && fakeR[1234].Mask == 0xFFFF0000, "untrusted journal (ACL): rejected and deleted, no process opened");

        // (b) a journal owned by the user instead of Administrators -> rejected
        sj.Save(new[] { new PinJournalEntry(1234, fakeR[1234].Start, "chrome", 0xF, false) });
        var osec = new FileInfo(sj.FilePath).GetAccessControl();
        osec.SetOwner(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
        new FileInfo(sj.FilePath).SetAccessControl(osec);
        Check(SecureFolder.CheckFile(sj.FilePath) == SecureFolder.FileTrust.Untrusted, "untrusted journal: owner is not Administrators");
        new PinningEngine(topoR, cfgR, fakeR, sj).RecoverFromJournal();
        Check(!sj.Exists && fakeR[1234].AllOpens == 0, "untrusted journal (owner): rejected and deleted, no process opened");

        // (c) the data folder is a symbolic link -> refused for reading and writing
        string ltarget = Path.Combine(Path.GetTempPath(), $"x3d-target-{Guid.NewGuid():N}");
        string llink = Path.Combine(Path.GetTempPath(), $"x3d-link-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ltarget);
        try
        {
            Directory.CreateSymbolicLink(llink, ltarget);
            var lj = new PinJournal(Path.Combine(llink, "pinned.json"), secure: true);
            Check(!lj.Save(new[] { new PinJournalEntry(1, 1, "chrome", 0xF, false) }) && !File.Exists(Path.Combine(ltarget, "pinned.json")),
                  "linked data folder: journal not written through the link");
            File.WriteAllText(Path.Combine(ltarget, "pinned.json"), "{}");
            Check(lj.Load(out _) == JournalReadStatus.Unavailable && File.Exists(Path.Combine(ltarget, "pinned.json")),
                  "linked data folder: journal not read or deleted through the link");
        }
        catch (Exception ex) { Check(false, "symbolic-link test: " + ex.Message); }
        finally
        {
            try { Directory.Delete(llink); } catch { }
            try { Directory.Delete(ltarget, true); } catch { }
        }
        try { Directory.Delete(sdir, true); } catch { }
    }
    else Console.WriteLine("SKIP  secure journal (not elevated)");
}
else Console.WriteLine("SKIP  live Windows process access (not Windows)");

// ===================== v1.3 feature tests =====================

// #8: event-driven pinning - a listed app that starts mid-session is pinned immediately
var s8 = new FakeSource();
s8.Add(30, 1, "Game", ALL);
var cfg8 = chromeCfg.Clone();
var start8 = new FakeStartSource();
var e8 = new PinningEngine(topo, cfg8, s8, null, start8) { GameSettleDelay = TimeSpan.Zero };
e8.Tick(ct);
start8.Start();
e8.SetRunningForTests(true);   // tests drive Tick directly; the loop would set this in Start()
Check(e8.State == EngineState.Protecting, "#8 setup: session active");
s8.Add(50, 1, "chrome", ALL);            // browser tab process starts mid-match
start8.Raise(50, "chrome.exe");
Check(s8[50].Mask == FQ, "#8: process started mid-session is pinned immediately (no tick needed)");
s8.Add(51, 1, "notepad", ALL);           // not listed
start8.Raise(51, "notepad.exe");
Check(s8[51].Mask == ALL, "#8: unlisted process is not pinned by an event");
s8.Remove(30); e8.Tick(ct);              // session ends
Check(e8.State != EngineState.Protecting, "#8 setup: session ended");
s8.Add(52, 1, "chrome", ALL);
start8.Raise(52, "chrome.exe");
Check(s8[52].Mask == ALL, "#8: no session, no event pinning");

// #9: session history persistence + retention
string histPath = Path.Combine(tmpDir, "history.jsonl");
var log9 = new SessionLog(histPath);
log9.Append(new SessionInfo("cod.exe", DateTime.Now.AddHours(-5), 12, TimeSpan.FromMinutes(40), 12));
log9.Append(new SessionInfo("cs2.exe", DateTime.Now.AddMinutes(-10), 3, TimeSpan.FromMinutes(5), 3));
log9.Append(new SessionInfo("", DateTime.Now, 0, TimeSpan.Zero, 0));   // ignored
File.AppendAllText(histPath, "not json\n");                            // corrupt line skipped
var loaded9 = log9.Load();
Check(loaded9.Count == 2 && loaded9[0].Game == "cs2.exe" && loaded9[1].ProcessesPinned == 12,
      $"#9: sessions persisted, newest first, corrupt line skipped ({loaded9.Count})");
log9.Retain(60);   // both inside 60 days
Check(log9.Load().Count == 2, "#9: retention keeps recent sessions");
log9.Append(new SessionInfo("old.exe", DateTime.Now.AddDays(-100), 1, TimeSpan.FromMinutes(1), 1));
log9.Retain(30);
Check(log9.Load().All(r => r.Game != "old.exe") && log9.Load().Count == 2, "#9: retention drops old sessions");

// #10: per-game profiles
var cfg10 = chromeCfg.Clone();
cfg10.Games.Add("other.exe");
cfg10.Profiles.Add(new GameProfile { Exe = "other.exe", Protect = false });
var s10 = new FakeSource();
s10.Add(31, 1, "other", ALL);
s10.Add(10, 1, "chrome", ALL);
var e10 = Eng(topo, cfg10, s10, null);
e10.Tick(ct);
Check(e10.State != EngineState.Protecting && s10[10].Mask == ALL, "#10: Protect=false keeps the game listed but starts no session");
var cfg10b = chromeCfg.Clone();
cfg10b.Games.Add("other.exe");
cfg10b.Profiles.Add(new GameProfile { Exe = "other.exe", AddApps = new() { "discord.exe" }, RemoveApps = new() { "chrome.exe" } });
var s10b = new FakeSource();
s10b.Add(31, 1, "other", ALL); s10b.Add(10, 1, "chrome", ALL); s10b.Add(11, 1, "discord", ALL);
Eng(topo, cfg10b, s10b, null).Tick(ct);
Check(s10b[11].Mask == FQ && s10b[10].Mask == ALL, "#10: profile AddApps pinned, RemoveApps left alone for that game");
var cfg10c = chromeCfg.Clone();
cfg10c.LowerPriority = false;
cfg10c.Games.Add("other.exe");
cfg10c.Profiles.Add(new GameProfile { Exe = "other.exe", LowerPriority = true });
var s10c = new FakeSource();
s10c.Add(31, 1, "other", ALL); s10c.Add(10, 1, "chrome", ALL);
Eng(topo, cfg10c, s10c, null).Tick(ct);
Check(s10c[10].Priority == System.Diagnostics.ProcessPriorityClass.BelowNormal, "#10: profile LowerPriority override wins");
// migration from v1
var migrated = AppConfig.Migrate(new AppConfig { ConfigVersion = 1, Games = new() { "cod.exe" } });
Check(migrated.ConfigVersion == 2 && migrated.Profiles.Count == 0, "#10: ConfigVersion 1 migrates to 2 with empty profiles");

// #11: launcher library scanning
string steamDir = Path.Combine(tmpDir, "steam");
Directory.CreateDirectory(Path.Combine(steamDir, "steamapps", "common", "My Game"));
File.WriteAllText(Path.Combine(steamDir, "steamapps", "appmanifest_123.acf"),
    "\"AppState\"\n\t\"appid\" \"123\"\n\t\"name\" \"My Game\"\n\t\"installdir\" \"My Game\"\n}");
File.WriteAllText(Path.Combine(steamDir, "steamapps", "common", "My Game", "game.exe"), "x");
File.WriteAllText(Path.Combine(steamDir, "steamapps", "common", "My Game", "unins000.exe"), "x");
var vdfPaths = GameLibraryScanner.ParseVdfPaths("\"folders\"\n{\n\t\"0\"\t\t\"C:\\\\SteamLib\"\n}");
Check(vdfPaths.Any(p => p.Contains("SteamLib")), "#11: libraryfolders.vdf paths parsed");
var steamGames = GameLibraryScanner.ScanSteam(steamDir);
Check(steamGames.Any(g => g.DisplayName == "My Game" && g.ExeNames.Contains("game.exe") && !g.ExeNames.Contains("unins000.exe")),
      "#11: Steam manifest + exe detected, helper exes skipped");
string epicDir = Path.Combine(tmpDir, "epic");
Directory.CreateDirectory(epicDir);
File.WriteAllText(Path.Combine(epicDir, "abc.item"),
    "{\"DisplayName\": \"Fortnite\", \"LaunchExecutable\": \"FortniteClient-Win64-Shipping.exe\"}");
var epicGames = GameLibraryScanner.ScanEpic(epicDir);
Check(epicGames.Any(g => g.DisplayName == "Fortnite" && g.BestExe == "fortniteclient-win64-shipping.exe"),
      "#11: Epic manifest detected with exe name");

// #12: overlay verdict depends on the capture, not on overlays merely running
Check(SystemAudit.OverlayItem(Array.Empty<string>(), Fakes.MkCapture("Independent Flip")).Status == AuditStatus.Ok,
      "#12: no overlays running -> Ok");
Check(SystemAudit.OverlayItem(new[] { "Discord" }, Fakes.MkCapture("Independent Flip")).Status == AuditStatus.Info,
      "#12: overlays running, capture not composed -> Info");
Check(SystemAudit.OverlayItem(new[] { "Discord" }, Fakes.MkCapture("Composed by DWM")).Status == AuditStatus.Warn,
      "#12: overlays running AND capture composed -> Warn");
Check(SystemAudit.OverlayItem(new[] { "Discord" }, null).Status == AuditStatus.Info,
      "#12: overlays running, no capture -> Info (not a warning)");

// #17: update-check version comparison
Check(UpdateChecker.IsNewer("1.3.0", "1.2.0") && !UpdateChecker.IsNewer("1.2.0", "1.3.0")
      && !UpdateChecker.IsNewer("1.2.0", "1.2.0") && UpdateChecker.IsNewer("v1.3.0-beta1", "1.2.0")
      && !UpdateChecker.IsNewer("garbage", "1.2.0"),
      "#17: IsNewer compares versions, ignores prerelease suffix, rejects garbage");

// #25: residency override for the parking check
var ev25 = new ParkingHealthEvaluator { WarmUp = TimeSpan.Zero, MinSamples = 3 };
ev25.StartSession(DateTime.Now);
for (int i = 1; i <= 5; i++)
    ev25.Add(DateTime.Now.AddSeconds(i), 0.0, vCacheUtilPct: 40, freqUtilPct: 2);   // 0% parked, but workload on V-Cache
Check(ev25.Status == DriverHealthStatus.Healthy && ev25.ResidencyConfirmed,
      "#25: unparked cores with confirmed V-Cache residency -> Healthy (no false warning)");
Check(ev25.VerdictNote != null, "#25: verdict explains the residency override");
var ev25b = new ParkingHealthEvaluator { WarmUp = TimeSpan.Zero, MinSamples = 3 };
ev25b.StartSession(DateTime.Now);
for (int i = 1; i <= 5; i++)
    ev25b.Add(DateTime.Now.AddSeconds(i), 0.0);   // no residency data at all
Check(ev25b.Status == DriverHealthStatus.NotParking && !ev25b.ResidencyConfirmed,
      "#25: unparked cores without residency data still warn");
var ev25c = new ParkingHealthEvaluator { WarmUp = TimeSpan.Zero, MinSamples = 3 };
ev25c.StartSession(DateTime.Now);
for (int i = 1; i <= 5; i++)
    ev25c.Add(DateTime.Now.AddSeconds(i), 0.0, vCacheUtilPct: 5, freqUtilPct: 45);  // workload on frequency CCD
Check(ev25c.Status == DriverHealthStatus.NotParking, "#25: workload NOT on V-Cache -> still warns");


// ===================== v1.3 review round 1 (REVIEW-v1.3-chatgpt-findings.md) =====================

// R4-B1: an event snapshot taken BEFORE a tick pinned discord must not drop discord's restore record
var sR1 = new FakeSource();
sR1.Add(30, 1, "Game", ALL); sR1.Add(10, 1, "chrome", ALL);
var stR1 = new FakeStartSource();
var jR1 = new PinJournal(Path.Combine(tmpDir, "r4b1", "pinned.json"));
var eR1 = new PinningEngine(topo, bgCfg, sR1, jR1, stR1) { GameSettleDelay = TimeSpan.Zero };
eR1.Tick(ct); stR1.Start(); eR1.SetRunningForTests(true);
sR1.Add(12, 1, "chrome", ALL);                       // the app whose start raises the event
bool firedR1 = false;
sR1.AfterSnapshot = () =>
{
    if (firedR1) return; firedR1 = true;
    sR1.Add(11, 1, "discord", 0xF0);                 // discord starts after the event's snapshot was copied...
    eR1.Tick(ct);                                    // ...and a poll pins it before the event applies
};
stR1.Raise(12, "chrome.exe");
sR1.AfterSnapshot = null;
Check(sR1[11].Mask == FQ && eR1.GetPinned().Any(x => x.Pid == 11), "R4-B1: a poll's pin survives an older event snapshot (in memory)");
Check(jR1.Load(out var esR1) == JournalReadStatus.Ok && esR1.Any(x => x.Pid == 11), "R4-B1: ... and in the journal");
Check(sR1[12].Mask == FQ, "R4-B1: the event still pins the app that started");
sR1.Remove(30); eR1.Tick(ct);
Check(sR1[11].Mask == 0xF0, "R4-B1: ... and is restored to its original at game exit");

// R4-B2d: an event pass acts only on the process that started (others wait for the tick)
var sR2d = new FakeSource();
sR2d.Add(30, 1, "Game", ALL);
var stR2d = new FakeStartSource();
var eR2d = new PinningEngine(topo, bgCfg, sR2d, null, stR2d) { GameSettleDelay = TimeSpan.Zero };
eR2d.Tick(ct); stR2d.Start(); eR2d.SetRunningForTests(true);
sR2d.Add(11, 1, "discord", ALL); sR2d.Add(10, 1, "chrome", ALL);
stR2d.Raise(10, "chrome.exe");
Check(sR2d[10].Mask == FQ && sR2d[11].Mask == ALL, "R4-B2d: event pins only the notified PID");
eR2d.Tick(ct);
Check(sR2d[11].Mask == FQ, "R4-B2d: the tick (backstop) pins the rest");

// R4-B2a: the game exits before the notification is handled -> nothing is pinned
var sR2 = new FakeSource();
sR2.Add(30, 1, "Game", ALL);
var stR2 = new FakeStartSource();
var eR2 = new PinningEngine(topo, bgCfg, sR2, null, stR2) { GameSettleDelay = TimeSpan.Zero };
eR2.Tick(ct); stR2.Start(); eR2.SetRunningForTests(true);
sR2.Add(10, 1, "chrome", ALL); sR2.Add(11, 1, "discord", ALL);
sR2.Remove(30);                                      // game gone, no tick yet
stR2.Raise(10, "chrome.exe");
Check(sR2[10].Mask == ALL && sR2[11].Mask == ALL && eR2.PendingRestoreCount == 0, "R4-B2: no event pin once the game has exited");
// R4-B2b: a known game descendant whose launcher and root vanished is not pinned by an event
var sR2b = new FakeSource();
sR2b.Add(30, 1, "Game", ALL); sR2b.Add(31, 30, "Launcher", ALL); sR2b.Add(32, 31, "chrome", ALL);
var stR2b = new FakeStartSource();
var eR2b = new PinningEngine(topo, bgCfg, sR2b, null, stR2b) { GameSettleDelay = TimeSpan.Zero };
eR2b.Tick(ct); stR2b.Start(); eR2b.SetRunningForTests(true);
sR2b.Remove(30); sR2b.Remove(31);
int opensR2b = sR2b[32].AllOpens;
stR2b.Raise(32, "chrome.exe");
Check(sR2b[32].Mask == ALL && sR2b[32].AllOpens == opensR2b, "R4-B2: former game descendant not opened by an event after the game exited");
// R4-B2c: an in-flight event cannot pin after Stop() returned true (real loop)
var sR2c = new FakeSource();
sR2c.Add(30, 1, "Game", ALL);
var stR2c = new FakeStartSource();
var eR2c = new PinningEngine(topo, bgCfg, sR2c, null, stR2c) { GameSettleDelay = TimeSpan.Zero };
eR2c.Start();
Check(WaitFor(() => eR2c.State == EngineState.Protecting), "R4-B2c setup: protecting");
sR2c.Add(10, 1, "chrome", 0xF);
int tidR2c = Environment.CurrentManagedThreadId;
bool firedR2c = false, stoppedR2c = false;
sR2c.AfterSnapshot = () =>
{
    if (firedR2c || Environment.CurrentManagedThreadId != tidR2c) return;
    firedR2c = true;
    stoppedR2c = eR2c.Stop();                        // pause while the callback holds its snapshot
};
stR2c.Raise(10, "chrome.exe");
sR2c.AfterSnapshot = null;
Check(firedR2c && stoppedR2c && !eR2c.IsRunning, "R4-B2c setup: stop returned true while the callback was in flight");
Check(sR2c[10].Mask == 0xF && eR2c.PendingRestoreCount == 0, "R4-B2c: no pin after a successful Stop()");

// R4-B2e: an event in flight when protection starts stopping (session not yet closed) does not pin
var sR2e = new FakeSource();
sR2e.Add(30, 1, "Game", ALL);
var stR2e = new FakeStartSource();
var eR2e = new PinningEngine(topo, bgCfg, sR2e, null, stR2e) { GameSettleDelay = TimeSpan.Zero };
eR2e.Tick(ct); stR2e.Start(); eR2e.SetRunningForTests(true);
sR2e.Add(10, 1, "chrome", 0xF);
bool firedR2e = false;
sR2e.AfterSnapshot = () => { if (firedR2e) return; firedR2e = true; eR2e.SetRunningForTests(false); };
stR2e.Raise(10, "chrome.exe");
sR2e.AfterSnapshot = null;
Check(firedR2e && sR2e[10].Mask == 0xF, "R4-B2e: no event pin once Stop has begun (game still listed as current)");

// R4-B3: Protect=false game keeps its process tree excluded (no open, no sweep)
var cfgR3 = chromeCfg.Clone(); cfgR3.Games.Add("other.exe");
cfgR3.Profiles.Add(new GameProfile { Exe = "other.exe", Protect = false }); cfgR3.Normalize();
var sR3 = new FakeSource();
sR3.Add(30, 1, "Game", ALL); sR3.Add(40, 1, "other", ALL); sR3.Add(41, 40, "Launcher", ALL);
sR3.Add(42, 41, "chrome", FQ); sR3.Add(43, 41, "chrome", 0xF);
var eR3 = Eng(topo, cfgR3, sR3, null);
eR3.Tick(ct);                                        // session for game.exe; other.exe's tree seen
sR3.Remove(30); sR3.Remove(41);
eR3.Tick(ct);                                        // protected game exits, disabled-profile game still runs
eR3.RestoreAllByName();
Check(sR3[42].AllOpens == 0 && sR3[42].Mask == FQ && sR3[43].AllOpens == 0,
      "R4-B3: descendants of a running Protect=false game are never opened (emergency sweep)");
sR3.Remove(40); eR3.Tick(ct); eR3.RestoreAllByName();
Check(sR3[42].Mask == ALL, "R4-B3: once no listed game runs, the former descendant is eligible again");

// R4-B4: game handoff - the new game's profile applies before any further write
var cfgR4 = chromeCfg.Clone(); cfgR4.Games.Add("other.exe");
cfgR4.Profiles.Add(new GameProfile { Exe = "other.exe", RemoveApps = new() { "chrome.exe" } }); cfgR4.Normalize();
var sR4 = new FakeSource();
sR4.Add(30, 1, "Game", ALL);
var eR4 = Eng(topo, cfgR4, sR4, null);
eR4.Tick(ct);
sR4.Remove(30); sR4.Add(31, 1, "other", ALL); sR4.Add(10, 1, "chrome", 0xF);
eR4.Tick(ct);
Check(sR4[10].Mask == 0xF && (eR4.CurrentGame ?? "").Contains("other", StringComparison.OrdinalIgnoreCase),
      $"R4-B4: handoff to other.exe uses its profile (chrome untouched, current={eR4.CurrentGame})");
// overlap keeps the existing game stable
var sR4b = new FakeSource();
sR4b.Add(30, 1, "Game", ALL);
var eR4b = Eng(topo, cfgR4, sR4b, null);
eR4b.Tick(ct); sR4b.Add(31, 1, "other", ALL); eR4b.Tick(ct);
Check((eR4b.CurrentGame ?? "").Contains("game", StringComparison.OrdinalIgnoreCase), "R4-B4: overlapping games keep the active session");

// R4-B5a: a lowered priority is not lost when its reset fails once during self-managed handover
var sR5 = new FakeSource();
sR5.Add(30, 1, "Game", ALL); sR5.Add(10, 1, "chrome", ALL);
var eR5 = Eng(topo, prioCfg, sR5, null);
eR5.Tick(ct);
sR5[10].Mask = 0xF0; sR5[10].DenyPriority = true;
eR5.Tick(ct);
sR5[10].DenyPriority = false;
sR5.Remove(30); eR5.Tick(ct);
Check(sR5[10].Priority == System.Diagnostics.ProcessPriorityClass.Normal && sR5[10].Mask == 0xF0,
      "R4-B5: priority put back after a failed first attempt; self-set mask kept");
// R4-B5b: the user's latest mask is kept even without a tick between the change and the game exit
var sR5b = new FakeSource();
sR5b.Add(30, 1, "Game", ALL); sR5b.Add(10, 1, "chrome", 0xF);
var eR5b = Eng(topo, chromeCfg, sR5b, null);
eR5b.Tick(ct);
sR5b[10].Mask = 0xF0; sR5b.Remove(30);
eR5b.Tick(ct);
Check(sR5b[10].Mask == 0xF0, "R4-B5: final restore does not overwrite a mask changed after pinning");

// R4-B7: torn tail and invalid rows in the session history
string histR7 = Path.Combine(tmpDir, "history-torn.jsonl");
File.WriteAllText(histR7, "{bad");
var logR7 = new SessionLog(histR7);
logR7.Append(new SessionInfo("cod.exe", DateTime.Now.AddMinutes(-30), 2, TimeSpan.FromMinutes(20), 2));
Check(logR7.Load().Count == 1, "R4-B7: a torn tail does not swallow the next valid session");
logR7.Append(new SessionInfo("cs2.exe", DateTime.Now.AddMinutes(-5), 1, TimeSpan.FromMinutes(3), 1));
Check(logR7.Load().Count == 2, "R4-B7: ... nor the one after it");
File.AppendAllText(histR7, "{\"Game\":\"game.exe\"}\n{\"Game\":\"x.exe\",\"Started\":\"2026-01-01T00:00:00\",\"DurationMinutes\":-5}\n");
var rowsR7 = logR7.Load();
Check(rowsR7.Count == 2 && logR7.LastRejected == 3, $"R4-B7: rows without a valid date or duration are rejected and counted ({rowsR7.Count}, rejected {logR7.LastRejected})");
Check(GameLibraryScanner.IsHelperExe("BattlEye_Launcher.exe") && GameLibraryScanner.IsHelperExe("EasyAntiCheat_Setup.exe")
      && !GameLibraryScanner.IsHelperExe("Peacemaker.exe"), "F8: helper filter is case-insensitive and does not drop names merely containing 'eac'");
Check(SystemAudit.OverlayItem(new[] { "Discord" }, Fakes.MkCapture(null!)).Status == AuditStatus.Info,
      "F8: a capture without a present mode is treated as unknown (no exception)");
Check(AppConfig.ParseImport("{\"Games\":[\"cod.exe\"],\"ConfigVersion\":2}", out _)?.Games.Contains("cod.exe") == true,
      "F3: a valid export imports");
Check(AppConfig.ParseImport("{\"Games\":[\"cod.exe\"],\"ConfigVersion\":99}", out var why3) == null && why3.Contains("newer"),
      "F3: a newer config version is rejected");
Check(AppConfig.ParseImport("{\"Games\":[\"  \",\"\"],\"BackgroundApps\":[\"chrome.exe\"]}", out _) == null,
      "F3: games that normalize to nothing are rejected");
Check(AppConfig.ParseImport("{\"Games\":null,\"BackgroundApps\":[\"chrome.exe\"]}", out _) == null,
      "F3a: Games:null is rejected");
Check(AppConfig.ParseImport("{\"Games\":[\"cod.exe\"],\"BackgroundApps\":null}", out var whyBg) == null && whyBg.Contains("Background"),
      "F3a: BackgroundApps:null is rejected (never silently clears the list)");
Check(AppConfig.ParseImport("{\"Games\":[\"cod.exe\"],\"BackgroundApps\":[],\"Profiles\":null}", out _)?.Profiles.Count == 0,
      "F3a: Profiles:null imports as no profiles (v1.2 exports)");
Check(AppConfig.ParseImport("[1,2", out _) == null, "F3: broken JSON is rejected without throwing");
Check(new SessionRecord("g", DateTime.Now, 1, 90, 1).Duration == "1h 30m" && new SessionRecord("g", DateTime.Now, 1, 59.6, 1).Duration == "1h 0m",
      "F5: duration formatted from whole minutes (90 -> 1h 30m)");

// F4: one favourable sample followed by a long stretch without utilisation data does not confirm residency
var evF4 = new ParkingHealthEvaluator { WarmUp = TimeSpan.Zero, MinSamples = 3 };
var t0F4 = DateTime.Now;
evF4.StartSession(t0F4);
evF4.Add(t0F4.AddSeconds(1), 0.0, vCacheUtilPct: 60, freqUtilPct: 5);
for (int i = 2; i <= 110; i++) evF4.Add(t0F4.AddSeconds(i), 0.0);
Check(!evF4.ResidencyConfirmed && evF4.Status == DriverHealthStatus.NotParking,
      "F4: stale/insufficient residency evidence expires and never confirms steering");


// ===================== v1.3 verification round 1 (REVIEW-v1.3-chatgpt-verify-round1.md) =====================

// V1a: the active game is removed from Games while it keeps running -> session ends, its pins restored, nothing new written
var cfgV1 = bgCfg.Clone(); cfgV1.Games.Add("other.exe"); cfgV1.Normalize();
var sV1 = new FakeSource();
sV1.Add(30, 1, "Game", ALL); sV1.Add(12, 1, "discord", ALL);
var eV1 = Eng(topo, cfgV1, sV1, null);
eV1.Tick(ct);
Check(sV1[12].Mask == FQ, "V1a setup: discord pinned in the game.exe session");
var cfgV1b = cfgV1.Clone(); cfgV1b.Games.RemoveAll(g => g.StartsWith("game", StringComparison.OrdinalIgnoreCase)); cfgV1b.Normalize();
eV1.UpdateConfig(cfgV1b);
sV1.Add(10, 30, "chrome", 0xF); sV1.Add(11, 1, "discord", 0xF0);
eV1.Tick(ct);
Check(eV1.State != EngineState.Protecting && eV1.CurrentGame == null, $"V1a: removed active game ends the session (state {eV1.State}, current {eV1.CurrentGame})");
Check(sV1[10].Mask == 0xF && sV1[10].AllOpens == 0 && sV1[11].Mask == 0xF0 && sV1[12].Mask == ALL,
      "V1a: no new opens/writes after removal; the old session's pins are restored");
// V1b: removed active game + a listed successor whose profile excludes chrome
var cfgV1c = bgCfg.Clone(); cfgV1c.Games.Add("other.exe");
cfgV1c.Profiles.Add(new GameProfile { Exe = "other.exe", RemoveApps = new() { "chrome.exe" } }); cfgV1c.Normalize();
var sV1c = new FakeSource();
sV1c.Add(30, 1, "Game", ALL);
var eV1c = Eng(topo, cfgV1c, sV1c, null);
eV1c.Tick(ct);
var cfgV1d = cfgV1c.Clone(); cfgV1d.Games.RemoveAll(g => g.StartsWith("game", StringComparison.OrdinalIgnoreCase)); cfgV1d.Normalize();
eV1c.UpdateConfig(cfgV1d);
sV1c.Add(31, 1, "other", ALL); sV1c.Add(10, 1, "chrome", 0xF);
eV1c.Tick(ct); eV1c.Tick(ct);
Check(sV1c[10].Mask == 0xF && (eV1c.CurrentGame ?? "").Contains("other", StringComparison.OrdinalIgnoreCase),
      $"V1b: successor's profile applies after the active game was removed (current {eV1c.CurrentGame})");

// V2: a poll whose snapshot is retaken must re-validate the session before pinning
foreach (bool successor in new[] { false, true })
{
    var cfgV2 = bgCfg.Clone(); cfgV2.Games.Add("other.exe");
    cfgV2.Profiles.Add(new GameProfile { Exe = "other.exe", RemoveApps = new() { "chrome.exe" } }); cfgV2.Normalize();
    var sV2 = new FakeSource();
    sV2.Add(30, 1, "Game", ALL);
    var stV2 = new FakeStartSource();
    var eV2 = new PinningEngine(topo, cfgV2, sV2, null, stV2) { GameSettleDelay = TimeSpan.Zero };
    eV2.Tick(ct); stV2.Start(); eV2.SetRunningForTests(true);
    bool firedV2 = false; ulong chromeBeforeResume = 0;
    sV2.AfterSnapshot = () =>
    {
        if (firedV2) return; firedV2 = true;                      // the steady poll holds its copied snapshot
        sV2.Remove(30);
        if (successor) sV2.Add(31, 1, "other", ALL);
        sV2.Add(10, 1, "chrome", 0xF); sV2.Add(11, 1, "discord", 0xF0);
        stV2.Raise(11, "discord.exe");                           // declines (game gone) but forces a retake
        chromeBeforeResume = sV2[10].Mask;
    };
    eV2.Tick(ct);                                                // the held poll resumes
    sV2.AfterSnapshot = null;
    string tag = successor ? "successor other.exe" : "no game";
    Check(firedV2 && chromeBeforeResume == 0xF && sV2[10].Mask == 0xF && sV2[10].AllOpens == 0 && sV2[11].Mask == 0xF0,
          $"V2 ({tag}): refreshed poll does not pin under the old game's policy");
    Check(!string.Equals(eV2.CurrentGame, "game.exe", StringComparison.OrdinalIgnoreCase),
          $"V2 ({tag}): the old game is no longer reported (current {eV2.CurrentGame})");
    eV2.Tick(ct);
    Check(sV2[10].Mask == 0xF, $"V2 ({tag}): next poll still respects the successor policy / no game");
}

// V-gen: a stale event from game A must not write in game B's session, even after B's pins were restored
var sVg = new FakeSource();
sVg.Add(30, 1, "Game", ALL);
var cfgVg = bgCfg.Clone(); cfgVg.Games.Add("other.exe"); cfgVg.Normalize();
var stVg = new FakeStartSource();
var eVg = new PinningEngine(topo, cfgVg, sVg, null, stVg) { GameSettleDelay = TimeSpan.Zero };
eVg.Tick(ct); stVg.Start(); eVg.SetRunningForTests(true);
sVg.Add(10, 1, "chrome", 0xF);
bool firedVg = false;
sVg.AfterSnapshot = () =>
{
    if (firedVg) return; firedVg = true;          // A's chrome callback holds its snapshot
    sVg.Remove(30); sVg.Add(31, 1, "other", ALL);
    eVg.Tick(ct);                                 // handoff: A ends, B starts and pins chrome
    eVg.RestoreAllByName();                       // emergency restore in B: chrome back to 0xF
};
stVg.Raise(10, "chrome.exe");
sVg.AfterSnapshot = null;
Check(firedVg && (eVg.CurrentGame ?? "").Contains("other", StringComparison.OrdinalIgnoreCase) && sVg[10].Mask == 0xF,
      "V-gen: an event admitted in game A never writes in game B's session");


// Buy Me a Coffee: the elevated app opens only its own fixed pages, through the running desktop shell (Services/DesktopShell).
// Source checks below cover wiring only; the COM handoff (browser Elevated = No) and keyboard traversal are manual Windows tests.
{
    Check(X3DCorePinner.Core.ExternalLinks.IsAllowed(AppInfo.DonateUrl), "Links: donate page allowed");
    Check(X3DCorePinner.Core.ExternalLinks.IsAllowed(AppInfo.RepoUrl), "Links: repository page allowed");
    Check(AppInfo.DonateUrl == "https://buymeacoffee.com/riversde", "Links: donate address is the official page");
    string[] rejected =
    {
        "https://buymeacoffee.com/riversde/", "https://buymeacoffee.com/Riversde", "HTTPS://buymeacoffee.com/riversde",
        "http://buymeacoffee.com/riversde", "https://buymeacoffee.com:444/riversde", "https://user@buymeacoffee.com/riversde",
        "https://buymeacoffee.com/riversde?x=1", "https://buymeacoffee.com/riversde.evil.example", "https://buymeacoffee.com/other",
        "https://evil.example/https://buymeacoffee.com/riversde", " https://buymeacoffee.com/riversde", "https://github.com/riversde/X3DCorePinner/",
        "file:///C:/Windows/System32/cmd.exe", "javascript:alert(1)", "C:\\Windows\\System32\\cmd.exe", "", null!
    };
    var wronglyAllowed = rejected.Where(X3DCorePinner.Core.ExternalLinks.IsAllowed).ToList();
    Check(wronglyAllowed.Count == 0, "Links: look-alikes, other schemes/ports/case, paths and programs refused"
          + (wronglyAllowed.Count > 0 ? " (" + string.Join(", ", wronglyAllowed) + ")" : ""));

    string? root = AppContext.BaseDirectory;
    while (root != null && !File.Exists(Path.Combine(root, "X3DCorePinner.sln"))) root = Path.GetDirectoryName(root);
    if (root == null) Console.WriteLine("SKIP  Donate UI wiring check (source tree not found)");
    else
    {
        string ui = Path.Combine(root, "src", "X3DCorePinner");
        string mw = File.ReadAllText(Path.Combine(ui, "MainWindow.xaml"));
        string mwCs = File.ReadAllText(Path.Combine(ui, "MainWindow.xaml.cs"));
        string tray = File.ReadAllText(Path.Combine(ui, "Services", "TrayService.cs"));
        string browser = File.ReadAllText(Path.Combine(ui, "Services", "Browser.cs"));
        string proj = File.ReadAllText(Path.Combine(ui, "X3DCorePinner.csproj"));
        var cup = Path.Combine(ui, "Assets", "bmc-cup.png");
        byte[] png = File.Exists(cup) ? File.ReadAllBytes(cup) : Array.Empty<byte>();
        Check(png.Length > 24 && png[0] == 0x89 && png[1] == (byte)'P' && png[2] == (byte)'N' && png[3] == (byte)'G'
              && proj.Contains("<Resource Include=\"Assets\\bmc-cup.png\" />"), "Donate: cup image is a PNG compiled in as a WPF resource");
        // Header pill: on the main screen (header row, not a tab), wired to the donate handler.
        int header = mw.IndexOf("<!-- ======================================================== header -->", StringComparison.Ordinal);
        int body = mw.IndexOf("<!-- ======================================================== body -->", StringComparison.Ordinal);
        int pill = mw.IndexOf("x:Name=\"BtnDonate\"", StringComparison.Ordinal);
        Check(header >= 0 && pill > header && pill < body && mw.Contains("Click=\"BtnDonate_Click\"")
              && mw.Contains("Style=\"{StaticResource DonateButton}\""), "Donate: header pill on the main screen, wired to BtnDonate_Click");
        Check(mwCs.Contains("BtnDonate_Click(object sender, RoutedEventArgs e) => Browser.OpenDonatePage();")
              && mw.Contains("RequestNavigate=\"DonateLink_RequestNavigate\"")
              && System.Text.RegularExpressions.Regex.IsMatch(mwCs, @"DonateLink_RequestNavigate\([^)]*\)\s*\{\s*Browser\.OpenDonatePage\(\);"),
              "Donate: About link and header pill both call Browser.OpenDonatePage");
        Check(tray.Contains("Ui.L(\"Donate_Menu\")") && tray.Contains("Browser.OpenDonatePage()")
              && tray.IndexOf("menu.Items.Add(donate);", StringComparison.Ordinal) < tray.IndexOf("menu.Items.Add(exit);", StringComparison.Ordinal)
              && tray.Contains("menu.Items.Add(donate);"), "Donate: tray item just above Exit");
        // v1.5.1 live test: "explorer.exe <url>" from the elevated app gave an ELEVATED browser. Links now go only
        // through the running desktop shell (IShellDispatch2.ShellExecute); on failure the address is copied, never launched here.
        string shell = File.ReadAllText(Path.Combine(ui, "Services", "DesktopShell.cs"));
        int allow = browser.IndexOf("if (!ExternalLinks.IsAllowed(url))", StringComparison.Ordinal);
        int hand = browser.IndexOf("if (DesktopShell.ShellExecuteAsDesktopUser(url)) return true;", StringComparison.Ordinal);
        Check(allow >= 0 && hand > allow && !browser.Contains("Process.Start") && !browser.Contains("ProcessStartInfo")
              && browser.Contains("Clipboard.SetText(url)"),
              "Links: Browser.Open = allowlist, then desktop-shell handoff; no launch from the elevated app (clipboard fallback)");
        Check(shell.Contains("SWC_DESKTOP = 8") && shell.Contains("SID_STopLevelBrowser") && shell.Contains("\"ShellExecute\"")
              && shell.Contains("QueryActiveShellView") && shell.Contains("GetItemObject(SVGIO_BACKGROUND")
              && !shell.Contains("Process.Start"), "Links: DesktopShell opens through the desktop's IShellDispatch2 (Explorer's process)");
        // Keyboard (v1.5.1 live test step 8): nav = one Tab stop, visible focus ring on themed controls.
        string theme = File.ReadAllText(Path.Combine(ui, "Themes", "Dark.xaml"));
        Check(theme.Contains("IsItemsHost=\"True\"") && theme.Contains("KeyboardNavigation.TabNavigation=\"Once\"")
              && System.Text.RegularExpressions.Regex.Matches(theme, "Property=\"FocusVisualStyle\" Value=\"\\{StaticResource FocusRing\\}\"").Count >= 6,
              "Keyboard: nav is one Tab stop and themed controls show the focus ring");
        Check(mwCs.Contains("Browser.Open(e.Uri.AbsoluteUri);") && !mwCs.Contains("ProcessStartInfo(ExplorerPath, e.Uri"),
              "Links: About repository link goes through Browser.Open");
        // Review D-02: never a bare explorer.exe (empty Windows folder) for the folder buttons (links no longer use explorer.exe).
        Check(browser.Contains("Path.IsPathFullyQualified(path)")
              && mwCs.Contains("if (!Browser.ExplorerPathIsSafe(explorer))") && !mwCs.Contains("private static string ExplorerPath"),
              "Folders: Open logs / Open data folder need a fully qualified explorer.exe path");
        // Review S-05: an analysis error after Stop is a stop (CSV deleted), not a failure.
        Check(System.Text.RegularExpressions.Regex.IsMatch(mwCs,
              @"PresentMonService\.Analyze\(csv\)\);\s*\}\s*catch \(Exception\) when \(ct\.IsCancellationRequested\)\s*\{[^{]*\{ File\.Delete\(csv\); \} catch \{ \}\s*throw new OperationCanceledException\(ct\);"),
              "Frame analysis: analysis error after Stop is treated as a stop and deletes the CSV");
        // Review S-03: the last cancellation check and the move run inside the .part cleanup scope.
        string pms = File.ReadAllText(Path.Combine(root, "src", "X3DCorePinner.Core", "PresentMonService.cs"));
        Check(System.Text.RegularExpressions.Regex.IsMatch(pms,
              @"CopyToAsync\(fs, ct\)[^;]*;\s*\}\s*(//[^\n]*\n\s*)*ct\.ThrowIfCancellationRequested\(\);\s*File\.Move\(tmp, dest, overwrite: true\);\s*\}\s*catch\s*\{[^}]*File\.Delete\(tmp\)"),
              "PresentMon download: stop or failed move after the copy still deletes the .part file");
        Check(pms.Contains("if (result.Started)") && pms.Contains("StopSession(presentMonExe)"),
              "PresentMon capture: trace session is stopped only if PresentMon was actually started");
    }
}

// #41: every PresentMon command line uses OUR session name, so starting (--stop_existing_session) and the
// cleanup (--terminate_existing_session) can never touch another tool's default "PresentMon" session.
{
    var sets = PresentMonService.CaptureArgSets("game.exe", @"C:\r\x.csv", 30);
    string own = "--session_name " + PresentMonService.SessionName + " ";
    Check(sets.Length == 2 && sets.All(a => a.StartsWith(own, StringComparison.Ordinal))
          && (PresentMonService.StopSessionArgs + " ").StartsWith(own, StringComparison.Ordinal)
          && PresentMonService.StopSessionArgs.Contains("--terminate_existing_session")
          && sets[0].Contains("--stop_existing_session"),
          "#41: capture and cleanup command lines all name our own ETW session");
    Check(!string.Equals(PresentMonService.SessionName, "PresentMon", StringComparison.OrdinalIgnoreCase)
          && System.Text.RegularExpressions.Regex.IsMatch(PresentMonService.SessionName, "^[A-Za-z0-9_]+$"),
          "#41: session name differs from PresentMon's default (case-insensitive) and needs no quoting");
    string pmSrc = File.ReadAllText(Path.Combine(AppContext.BaseDirectory.Split(new[] { "tests" }, StringSplitOptions.None)[0], "src", "X3DCorePinner.Core", "PresentMonService.cs"));
    int pmRuns = System.Text.RegularExpressions.Regex.Matches(pmSrc, @"ProcessRunner\.Run\(presentMonExe,").Count;
    Check(pmRuns == 2 && pmSrc.Contains("ProcessRunner.Run(presentMonExe, args,") && pmSrc.Contains("ProcessRunner.Run(presentMonExe, StopSessionArgs,")
          && !pmSrc.Contains("\"--terminate_existing_session\""),
          "#41: PresentMon is only ever started with those command lines");
}

// #42: every exit path (ExitApp, OnExit, Windows sign-out / shutdown) sets the "exiting" intent BEFORE
// cancelling a capture / stopping the engine, and nothing turns protection back on once it is set.
// Sign-out is an exit: WPF calls Shutdown() itself when SessionEnding is not cancelled (review R-01).
{
    string appSrc = File.ReadAllText(Path.Combine(AppContext.BaseDirectory.Split(new[] { "tests" }, StringSplitOptions.None)[0], "src", "X3DCorePinner", "App.xaml.cs"));
    string Body(string sig) { int i = appSrc.IndexOf(sig, StringComparison.Ordinal); return i < 0 ? "" : appSrc.Substring(i, Math.Min(1500, appSrc.Length - i)); }
    static bool Before(string s, string a, string b) { int ia = s.IndexOf(a, StringComparison.Ordinal), ib = s.IndexOf(b, StringComparison.Ordinal); return ia >= 0 && ib > ia; }
    string onExit = Body("protected override void OnExit(");
    string onEnd = Body("protected override void OnSessionEnding(");
    string toggle = Body("public void ToggleProtection()");
    Check(Before(onExit, "_exiting = true;", "CancelFrameAnalysis()") && Before(onExit, "_exiting = true;", "Engine?.Stop()"),
          "#42: OnExit marks exiting before cancelling the capture and stopping the engine");
    Check(Before(onEnd, "_exiting = true;", "CancelFrameAnalysis()") && Before(onEnd, "CancelFrameAnalysis()", "Engine?.Stop()")
          && !onEnd.Contains("e.Cancel"),
          "#42: a Windows sign-out / shutdown is an exit: exiting set, capture cancelled, engine stopped; never vetoed");
    Check(Before(toggle, "if (_exiting) return;", "Engine.Start()"), "#42 R-03: no pause/resume toggle once the app is exiting");
    Check(appSrc.Contains("public bool IsExiting => _exiting;") && !appSrc.Contains("WM_ENDSESSION") && !appSrc.Contains("_sessionEnding"),
          "#42 R-01: no cancelled-sign-out watcher (unreachable: WPF has already shut down)");
}

// Review S-01: a run stopped before launch reports Started=false, so no session cleanup runs for it.
{
    using var pre = new CancellationTokenSource();
    pre.Cancel();
    var r = ProcessRunner.Run("/nonexistent/should-never-start", "", 1000, pre.Token);
    Check(r.Cancelled && !r.Started, "ProcessRunner: cancelled before start -> Cancelled, not Started");
    var missing = ProcessRunner.Run("/nonexistent/should-never-start", "", 1000, CancellationToken.None);
    Check(!missing.Started && !missing.Cancelled, "ProcessRunner: launch failure -> not Started");
}

// UI resources: string keys must never shadow theme keys (styles, brushes). A string merged into
// Application.Resources under a Style's key makes {StaticResource X} resolve to the string and the
// window fails to load ("Set property ... Style threw an exception", 1.3.0 test build).
{
    string? root = AppContext.BaseDirectory;
    while (root != null && !File.Exists(Path.Combine(root, "X3DCorePinner.sln"))) root = Path.GetDirectoryName(root);
    if (root == null) Console.WriteLine("SKIP  UI resource key check (source tree not found)");
    else
    {
        string ui = Path.Combine(root, "src", "X3DCorePinner");
        static HashSet<string> Keys(string file) =>
            System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), "x:Key=\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value).ToHashSet();
        var en = Keys(Path.Combine(ui, "Resources", "Strings.en.xaml"));
        var es = Keys(Path.Combine(ui, "Resources", "Strings.es.xaml"));
        var other = Directory.EnumerateFiles(ui, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.Combine("Resources", "Strings.")) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .SelectMany(Keys).ToHashSet();
        var clash = en.Union(es).Intersect(other).OrderBy(k => k).ToList();
        // Version: core assembly (shown in About and the log), app assembly and manifest must agree.
        string V(string rel, string pattern) =>
            System.Text.RegularExpressions.Regex.Match(File.ReadAllText(Path.Combine(root, rel)), pattern).Groups[1].Value;
        string vApp = V(Path.Combine("src", "X3DCorePinner", "X3DCorePinner.csproj"), "<Version>([^<]+)</Version>");
        string vCore = V(Path.Combine("src", "X3DCorePinner.Core", "X3DCorePinner.Core.csproj"), "<Version>([^<]+)</Version>");
        string vManifest = V(Path.Combine("src", "X3DCorePinner", "app.manifest"), "assemblyIdentity[^>]*version=\"([0-9.]+)\"");
        Check(vApp.Length > 0 && vApp == vCore && vManifest.StartsWith(vApp),
              $"Version: app {vApp}, core {vCore}, manifest {vManifest} agree");
        Check(clash.Count == 0, "UI: no string key shadows a theme/style key" + (clash.Count > 0 ? " (" + string.Join(", ", clash) + ")" : ""));
        Check(en.SetEquals(es), $"UI: English and Spanish string keys match ({en.Count}/{es.Count})");
        string mw = File.ReadAllText(Path.Combine(ui, "MainWindow.xaml"));
        var dyn = System.Text.RegularExpressions.Regex.Matches(mw, @"\{DynamicResource ([A-Za-z0-9_]+)\}").Select(m => m.Groups[1].Value).Distinct().ToList();
        var missing = dyn.Where(k => !en.Contains(k) && !other.Contains(k)).ToList();
        Check(missing.Count == 0, "UI: every DynamicResource in MainWindow resolves" + (missing.Count > 0 ? " (" + string.Join(", ", missing) + ")" : ""));

        // #30: every Ui.L("Key") used by the app exists in English.
        var uiKeys = Directory.EnumerateFiles(ui, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), @"Ui\.(?:L|En|Err)\(\s*""([A-Za-z0-9_]+)""|""((?:Ab_Chk|Op)_[A-Za-z0-9_]+)""").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))
            // #34: also Ui.En / Ui.Err keys and the A/B validation keys (returned as plain literals).
            .Distinct().ToList();
        var uiMissing = uiKeys.Where(k => !en.Contains(k)).ToList();
        Check(uiKeys.Count > 50 && uiMissing.Count == 0, $"#30: every Ui.L key exists in Strings.en.xaml ({uiKeys.Count} keys)" + (uiMissing.Count > 0 ? " missing: " + string.Join(", ", uiMissing) : ""));

        // #30: core text keys - CoreText.T / T / S / Reject("Key", "English", ...) in the core library.
        // Each key must exist in en with exactly the English written in the code, and in es.
        static Dictionary<string, string> Values(string file) =>
            System.Xml.Linq.XDocument.Load(file).Root!.Elements()
                .Where(e => e.Name.LocalName == "String")
                .ToDictionary(e => (string)e.Attribute(System.Xml.Linq.XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))!, e => e.Value);
        var enV = Values(Path.Combine(ui, "Resources", "Strings.en.xaml"));
        var esV = Values(Path.Combine(ui, "Resources", "Strings.es.xaml"));
        var coreRx = new System.Text.RegularExpressions.Regex(@"(?:\bT|\bS|\bReject|\bUserMessageException)\(\s*""([A-Za-z0-9_]+)""\s*,\s*(@?)""((?:[^""\\]|\\.|"""")*)""");
        var coreKeys = new Dictionary<string, string>();
        var coreProblems = new List<string>();
        foreach (var coreFile in Directory.EnumerateFiles(Path.Combine(root, "src", "X3DCorePinner.Core"), "*.cs"))
        {
            string code = string.Join("\n", File.ReadAllLines(coreFile).Where(l => !l.TrimStart().StartsWith("//")));
            foreach (System.Text.RegularExpressions.Match m in coreRx.Matches(code))
            {
                string key = m.Groups[1].Value, text = m.Groups[3].Value;
                text = m.Groups[2].Value == "@" ? text.Replace("\"\"", "\"") : text.Replace("\\\"", "\"").Replace("\\\\", "\\");
                if (coreKeys.TryGetValue(key, out var prev) && prev != text) coreProblems.Add($"{key}: two different English texts");
                coreKeys[key] = text;
            }
        }
        foreach (var (key, text) in coreKeys)
        {
            if (!enV.TryGetValue(key, out var e)) coreProblems.Add($"{key}: missing in en");
            else if (e != text) coreProblems.Add($"{key}: en differs from code ('{e}' vs '{text}')");
            if (!esV.ContainsKey(key)) coreProblems.Add($"{key}: missing in es");
        }
        Check(coreKeys.Count > 60 && coreProblems.Count == 0, $"#30: core text keys present in en (same English) and es ({coreKeys.Count} keys)" +
              (coreProblems.Count > 0 ? ": " + string.Join("; ", coreProblems.Take(5)) : ""));

        // #30: same placeholders ({0}, {1}, ...) in both languages, so string.Format never fails or drops a value.
        static string Ph(string v) => string.Join(",", System.Text.RegularExpressions.Regex.Matches(v, @"\{(\d+)").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
        var phBad = enV.Keys.Where(k => esV.TryGetValue(k, out var sv) && Ph(enV[k]) != Ph(sv)).ToList();
        Check(phBad.Count == 0, "#30: en/es placeholders match for every key" + (phBad.Count > 0 ? " (" + string.Join(", ", phBad) + ")" : ""));

        // Review v1.4 F4: every template is a valid composite format (braces, alignment, format
        // specifiers) for as many arguments as its highest placeholder index needs.
        var fmtBad = new List<string>();
        foreach (var (lang, vals) in new[] { ("en", enV), ("es", esV) })
            foreach (var (k, v) in vals)
            {
                try { System.Text.CompositeFormat.Parse(v); }      // every entry, with or without placeholders
                catch (FormatException) { fmtBad.Add($"{lang}:{k} (syntax)"); continue; }
                var holes = System.Text.RegularExpressions.Regex.Matches(v, @"\{(\d+)(?:,-?\d+)?(?::([^}]*))?\}");
                if (holes.Count == 0) continue;
                int max = holes.Select(m => int.Parse(m.Groups[1].Value)).Max();
                // Each argument gets the type its format specifier expects: date/time letters -> DateTime, else a number.
                var fmtArgs = new object[max + 1];
                for (int i = 0; i <= max; i++) fmtArgs[i] = 1.5;
                foreach (System.Text.RegularExpressions.Match m in holes)
                    if (System.Text.RegularExpressions.Regex.IsMatch(m.Groups[2].Value, "[yMdHhms]")) fmtArgs[int.Parse(m.Groups[1].Value)] = DateTime.Now;
                try { string.Format(System.Globalization.CultureInfo.InvariantCulture, v, fmtArgs); }
                catch (FormatException) { fmtBad.Add($"{lang}:{k}"); }
            }
        Check(fmtBad.Count == 0, "F4: every en/es template is a valid format string" + (fmtBad.Count > 0 ? " (" + string.Join(", ", fmtBad) + ")" : ""));

        // #30: with the Spanish strings installed, the screen text is Spanish and the log text stays English.
        try
        {
            CoreText.Lookup = k => esV.TryGetValue(k, out var v) ? v : null;
            var tEs = CpuTopology.FromL3("AMD Ryzen 9 9950X3D", 32, L3((96, 0x0000FFFF), (32, 0xFFFF0000)), "AuthenticAMD");
            Check(tEs.Summary.Contains("Frequency CCD") && tEs.DisplaySummary.Contains("CCD de frecuencia") && tEs.Ccds[1].Label == "CCD de frecuencia",
                  "#30: DisplaySummary/labels translated, Summary (log) stays English");
            AppConfig.ParseImport("{\"Games\":[\"cod.exe\"],\"ConfigVersion\":99}", out var rEn, out var rEs);
            Check(rEn.Contains("newer") && rEs.Contains("más nueva") && rEs.Contains("99"), $"#30: import reason English for the log, Spanish on screen ({rEs})");
            var ov = SystemAudit.OverlayItem(new[] { "Discord" }, null);
            Check(ov.Name == "Apps de superposición / captura" && ov.Detail.StartsWith("En ejecución: Discord"), "#30: audit rows use the UI language: " + ov.Detail);
            // #34: frame-analysis results - Spanish on screen, English in the JSON / log.
            var fl = new List<string> { "Application,ProcessID,SwapChainAddress,PresentMode,FrameTime,CPUBusy,GPUBusy" };
            for (int i = 0; i < 100; i++) fl.Add("cod.exe,1,0x1,Hardware: Independent Flip,5.0,4.0,4.8");
            string fcsv = Path.GetTempFileName();
            File.WriteAllLines(fcsv, fl);
            var fs = PresentMonService.Analyze(fcsv);
            var fr = FrameResult.From(fs, "cod.exe", "x", true, fcsv, DateTime.Now);
            string bEs = FrameText.BottleneckDisplay(fs.BottleneckCode, fs.GpuBusyPct, fs.Bottleneck);
            string vEs = FrameText.VerdictDisplay(fs.VerdictCode, fs.PresentModes[0].Mode, fs.PresentVerdict);
            Check(fs.Bottleneck.StartsWith("GPU-bound - GPU busy 96%") && fr.Bottleneck == fs.Bottleneck && fs.PresentVerdict.StartsWith("Good")
                  && bEs.StartsWith("Limitado por la GPU") && bEs.Contains("96%") && vEs.StartsWith("Bien") && FrameText.LowsDefinition.Contains("percentil"),
                  $"#34: frame results Spanish on screen ({bEs}), English in JSON/log ({fs.Bottleneck})");
            // A v1.4 capture (no codes in the JSON) still renders translated from its stored English.
            var old = FrameResults.Load(WriteTemp("{\"Game\":\"cod.exe\",\"Bottleneck\":\"CPU / engine-bound - GPU busy only 61% of each frame. CPU-side tuning sets the FPS.\",\"PresentVerdict\":\"Composed by DWM - an overlay, HDR/MPO setting or window state is forcing desktop composition (adds latency, costs FPS).\",\"MainPresentMode\":\"Composed: Flip\"}"));
            string obEs = old == null ? "" : FrameText.BottleneckDisplay(old.BottleneckCode, old.GpuBusyPct, old.Bottleneck);
            string ovEs = old == null ? "" : FrameText.VerdictDisplay(old.VerdictCode, old.MainPresentMode, old.PresentVerdict);
            Check(old != null && old.BottleneckCode == "" && obEs.StartsWith("Limitado por la CPU") && obEs.Contains("61%") && ovEs.StartsWith("Compuesto por DWM"),
                  $"#34: a v1.4 capture (no codes) loads and is shown translated ({obEs})");
            Check(FrameText.VerdictDisplay(FrameText.VerdictOther, "Hardware Composed: Independent Flip", "Hardware Composed: Independent Flip") == "Hardware Composed: Independent Flip"
                  && FrameText.BottleneckDisplay("", null, "something else") == "something else",
                  "#34: unknown present modes / old texts are shown as PresentMon / the file reported them");
            try { PresentMonService.Analyze(WriteTemp("")); Check(false, "#34: empty CSV throws"); }
            catch (UserMessageException ex) { Check(ex.Message == "The PresentMon CSV is empty." && ex.DisplayMessage == "El CSV de PresentMon está vacío.", $"#34: PresentMon errors English in Message (log), Spanish in DisplayMessage ({ex.DisplayMessage})"); }
            CoreText.Lookup = k => k == "Ccd_N" ? "CCD {0} {1}" : null;   // broken translation (extra placeholder)
            Check(CpuTopology.FromL3("x", 32, L3((32, 0xF))).Ccds[0].Label == "CCD 0", "#30: a broken translation falls back to English instead of throwing");
            CoreText.Lookup = k => k == "Ccd_VCache" ? "CCD {3}" : null;   // placeholder in a no-argument text
            Check(CpuTopology.FromL3("AMD x", 32, L3((96, 0xF))).Ccds[0].Label == "V-Cache CCD", "F4: a no-argument translation with a placeholder falls back to English");
        }
        finally { CoreText.Lookup = null; }
    }
}

// #34: the FrameText English constants and the literal copies in its CoreText.T calls agree
// (Lookup = null renders the literal; the English helpers use the constants).
CoreText.Lookup = null;
Check(FrameText.BottleneckDisplay(FrameText.BottleneckGpu, 97, "") == FrameText.BottleneckEnglish(FrameText.BottleneckGpu, 97)
      && FrameText.BottleneckDisplay(FrameText.BottleneckCpu, 50, "") == FrameText.BottleneckEnglish(FrameText.BottleneckCpu, 50)
      && FrameText.BottleneckDisplay(FrameText.BottleneckBalanced, 85, "") == FrameText.BottleneckEnglish(FrameText.BottleneckBalanced, 85)
      && FrameText.BottleneckDisplay(FrameText.BottleneckUnknown, null, "") == FrameText.BottleneckEnglish(FrameText.BottleneckUnknown, null)
      && FrameText.VerdictDisplay(FrameText.VerdictFlip, "", "") == FrameText.VerdictEnglish(FrameText.VerdictFlip, "")
      && FrameText.VerdictDisplay(FrameText.VerdictComposed, "", "") == FrameText.VerdictEnglish(FrameText.VerdictComposed, "")
      && FrameText.VerdictDisplay(FrameText.VerdictUnknown, "", "") == FrameText.VerdictEnglish(FrameText.VerdictUnknown, "")
      && FrameText.LowsDefinition == FrameStats.LowsDefinition,
      "#34: FrameText English constants match the CoreText literals");
// #34: round trip - every English result maps back to its own code (old captures).
Check(new[] { (FrameText.BottleneckGpu, (int?)93), (FrameText.BottleneckCpu, 40), (FrameText.BottleneckBalanced, 85), (FrameText.BottleneckUnknown, null) }
        .All(t => FrameText.BottleneckDisplay("", null, FrameText.BottleneckEnglish(t.Item1, t.Item2)) == FrameText.BottleneckDisplay(t.Item1, t.Item2, "")),
      "#34: stored English bottleneck texts map back to their codes");

// Review v1.5 B1: pastes are judged before WPF's single-line filter drops everything after a line break.
Check(!AppConfig.IsAcceptableDaysPaste("0", 0, 1, "1\r\n4") && !AppConfig.IsAcceptableDaysPaste("30", 0, 2, "0\r\n30")
      && !AppConfig.IsAcceptableDaysPaste("0", 0, 1, "1\n4") && !AppConfig.IsAcceptableDaysPaste("0", 0, 1, "7\r\n")
      && !AppConfig.IsAcceptableDaysPaste("0", 0, 1, "7\t") && !AppConfig.IsAcceptableDaysPaste("0", 0, 1, "")
      && !AppConfig.IsAcceptableDaysPaste("0", 0, 1, null) && !AppConfig.IsAcceptableDaysPaste("30", 0, 2, "1 4")
      && !AppConfig.IsAcceptableDaysPaste("30", 2, 0, "x"),
      "B1: multi-line / control-character / non-numeric pastes are cancelled (1\\r\\n4, 0\\r\\n30, LF, trailing newline, tab, empty)");
Check(AppConfig.IsAcceptableDaysPaste("0", 0, 1, "14") && AppConfig.IsAcceptableDaysPaste("3", 1, 0, "0") && AppConfig.IsAcceptableDaysPaste("", 0, 0, " 30 ")
      && !AppConfig.IsAcceptableDaysPaste("3", 0, 0, "-") && AppConfig.IsAcceptableDaysPaste("14", 99, 99, "0")
      // the pasted text alone is a valid number, but the resulting box text is not:
      && !AppConfig.IsAcceptableDaysPaste("1", 1, 0, " 4") && !AppConfig.IsAcceptableDaysPaste("abc", 3, 0, "5") && !AppConfig.IsAcceptableDaysPaste("-", 1, 0, "7"),
      "B1: a single plain number pastes normally; the whole prospective text is judged (3 + 0 -> 30, '-' + 3 rejected)");

// Review v1.5 verify-1 B1: Unicode line separators (WPF line breaks) in a partial-selection paste.
Check(!AppConfig.IsAcceptableDaysPaste("14", 0, 1, " \u20283") && !AppConfig.IsAcceptableDaysPaste("31", 0, 1, " \u20293")
      && !AppConfig.IsAcceptableDaysPaste("14", 0, 2, "7\u2028") && !AppConfig.IsAcceptableDaysPaste("14", 0, 2, "7\u2029")
      && !AppConfig.IsAcceptableDaysPaste("14", 0, 2, "7\u0085") && !AppConfig.IsAcceptableDaysPaste("14", 0, 2, "\u00A07")
      && !AppConfig.IsAcceptableDaysPaste("14", 0, 2, "\u0661\u0664") && AppConfig.IsAcceptableDaysPaste("14", 0, 2, " 21 "),
      "B1 verify-1: U+2028/U+2029/NEL/NBSP/non-ASCII digits rejected even in a partial-selection paste; ASCII digits and spaces accepted");
Check(FrameText.BottleneckFromEnglish("Balanced - GPU busy 85% of each frame.\n") == ("", null),
      "F1 verify-1: legacy match is strict to end of string (no match before a final LF)");

// Review v1.5 F1/F2/F3: exact legacy templates, empty mode cell parity, swap-chain column without rows.
CoreText.Lookup = null;
Check(FrameText.BottleneckDisplay("", null, "GPU-bound - GPU busy -10% of each frame. GPU settings / resolution / upscaler set the FPS.")
          == "GPU-bound - GPU busy -10% of each frame. GPU settings / resolution / upscaler set the FPS."
      && FrameText.BottleneckFromEnglish("GPU-bound - GPU busy -10% of each frame. GPU settings / resolution / upscaler set the FPS.") == (FrameText.BottleneckGpu, -10)
      && FrameText.BottleneckFromEnglish("Balanced custom note 77% GPU") == ("", null)
      && FrameText.VerdictDisplay("", "Mode A", "Keep this verdict") == "Keep this verdict",
      "F1: old texts are recognized only by exact template (sign kept); anything else is shown as stored");
{
    string mc = Path.GetTempFileName();
    var ml = new List<string> { "Application,SwapChainAddress,PresentMode,FrameTime" };
    for (int i = 0; i < 20; i++) ml.Add("g.exe,0x1,,5.0");
    File.WriteAllLines(mc, ml);
    var me = PresentMonService.Analyze(mc);
    Check(me.PresentVerdict == "" && me.VerdictCode == FrameText.VerdictOther, $"F2: an empty present-mode cell stores \"\" as v1.4 did ('{me.PresentVerdict}')");
    // Frame-time-only rows (no swap-chain value) are usable: analysed without the swap-chain filter.
    File.WriteAllLines(mc, new[] { "FrameTime,SwapChainAddress", "5" });
    Check(PresentMonService.Analyze(mc).AvgFps == 200, "F3 verify-1: rows with a frame time but no swap-chain value are analysed without the filter (200 FPS)");
    File.WriteAllLines(mc, new[] { "Application,FrameTime,SwapChainAddress", "5" });
    try { PresentMonService.Analyze(mc); Check(false, "F3: rows without the swap-chain column"); }
    catch (UserMessageException ex) { Check(ex.Message == "No frames were captured.", "F3: rows without the swap-chain column give the bilingual 'no frames' error (" + ex.Message + ")"); }
    catch (Exception ex) { Check(false, "F3: rows without the swap-chain column threw " + ex.GetType().Name + ": " + ex.Message); }
}

// #36: retention input - ASCII digits only, clamped; anything else keeps the saved value.
{
    bool P(string? t, int min, int max, out int d) => AppConfig.TryParseDays(t, min, max, out d);
    Check(P("30", 0, 365, out int d1) && d1 == 30 && P(" 7 ", 1, 365, out int d2) && d2 == 7
          && P("0", 1, 365, out int d3) && d3 == 1 && P("0", 0, 365, out int d4) && d4 == 0 && P("9999", 1, 365, out int d5) && d5 == 365,
          "#36: retention days parse and clamp (0 -> 1 for logs, 0 = keep all for history, 9999 -> 365)");
    Check(new[] { "", " ", "-5", "+5", "3.5", "3,5", "1 4", "abc", "١٤", "99999999999", null }.All(t => !P(t, 0, 365, out _)),
          "#36: invalid retention input is rejected (sign, separators, non-ASCII digits, overflow, empty)");
    var rc = new AppConfig { LogRetentionDays = 0, SessionRetentionDays = 500 };
    rc.Normalize();
    Check(rc.LogRetentionDays == AppConfig.LogRetentionMin && rc.SessionRetentionDays == AppConfig.SessionRetentionMax, "#36: Normalize uses the same retention ranges");
}

// ===================== v1.5.1: #39 Frame analysis Stop (cancellable ProcessRunner / capture) =====================
{
    // A long-running child: ping on Windows (as PresentMon would run, hidden), sleep elsewhere.
    string longExe = OperatingSystem.IsWindows() ? ProcessRunner.System32("ping.exe") : "/bin/sleep";
    string longArgs = OperatingSystem.IsWindows() ? "-n 30 127.0.0.1" : "30";
    string shortExe = OperatingSystem.IsWindows() ? ProcessRunner.System32("cmd.exe") : "/bin/echo";
    string shortArgs = OperatingSystem.IsWindows() ? "/c echo stop39" : "stop39";

    using (var pre = new CancellationTokenSource())
    {
        pre.Cancel();
        var r = ProcessRunner.Run(longExe, longArgs, 60000, pre.Token);
        Check(r.Cancelled && !r.TimedOut && r.Output.Contains("before start"), $"#39 pre-cancelled token: tool never started (cancelled={r.Cancelled}, timedOut={r.TimedOut})");
    }

    using (var cts = new CancellationTokenSource())
    {
        cts.CancelAfter(500);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = ProcessRunner.Run(longExe, longArgs, 60000, cts.Token);
        sw.Stop();
        Check(r.Cancelled && !r.TimedOut && sw.Elapsed < TimeSpan.FromSeconds(10),
            $"#39 Stop kills a running tool at once: cancelled={r.Cancelled}, timedOut={r.TimedOut}, {sw.Elapsed.TotalSeconds:0.0} s (tool would run 30 s, timeout 60 s)");
    }

    using (var cts = new CancellationTokenSource())
    {
        var r = ProcessRunner.Run(shortExe, shortArgs, 15000, cts.Token);
        Check(!r.Cancelled && !r.TimedOut && r.ExitCode == 0 && r.Output.Contains("stop39"), $"#39 token not cancelled: normal run unchanged (exit {r.ExitCode}, cancelled={r.Cancelled})");
    }

    using (var cts = new CancellationTokenSource())
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = ProcessRunner.Run(longExe, longArgs, 500, cts.Token);
        sw.Stop();
        Check(r.TimedOut && !r.Cancelled && sw.Elapsed < TimeSpan.FromSeconds(10), $"#39 timeout still works with a token: timedOut={r.TimedOut}, cancelled={r.Cancelled}");
    }

    var legacy = ProcessRunner.Run(shortExe, shortArgs);
    Check(legacy.ExitCode == 0 && !legacy.Cancelled, "#39 old Run overload (no token) unchanged");

    using (var pre = new CancellationTokenSource())
    {
        pre.Cancel();
        bool threw = false;
        try { await PresentMonService.CaptureAsync(longExe, "game39.exe", 10, null, pre.Token); }
        catch (OperationCanceledException) { threw = true; }
        catch (Exception ex) { Console.WriteLine("  unexpected: " + ex.GetType().Name); }
        Check(threw, "#39 CaptureAsync with a stopped token throws OperationCanceledException before starting PresentMon");
    }
}

Console.WriteLine(fails == 0 ? "ALL PASSED" : $"{fails} FAILED");
return fails;

// ---------------------------------------------------------------- fakes

static string WriteTemp(string content)
{
    string p = Path.GetTempFileName();
    File.WriteAllText(p, content);
    return p;
}

sealed class Fakes
{
    public static FrameResult MkCapture(string mode) => new("cod.exe", "t", DateTime.Now, true, "c.csv", 100, 60, 40, 30, 16,
        null, null, null, mode, 100, "CPU", "v");
}

sealed class FakeStartSource : IProcessStartSource
{
    public event Action<int, string>? ProcessStarted;
    public bool IsAvailable { get; private set; }
    public void Start() => IsAvailable = true;
    public void Stop() => IsAvailable = false;
    public void Dispose() { }
    public void Raise(int pid, string name) => ProcessStarted?.Invoke(pid, name);
}

sealed class FakeProc
{
    public int Pid, Parent; public string Name = ""; public long Start; public ulong Mask;
    public System.Diagnostics.ProcessPriorityClass Priority = System.Diagnostics.ProcessPriorityClass.Normal;
    public bool Deny, DenyPriority; public int OpenCalls, QueryOpens;
    public int AllOpens => OpenCalls + QueryOpens;
}

sealed class FakeSource : IProcessSource
{
    private readonly Dictionary<int, FakeProc> _p = new();
    private long _clock = 1000;
    public int SnapshotCalls;
    public bool FailSnapshot;
    /// <summary>Called with the 1-based snapshot number before each snapshot is taken.</summary>
    public Action<int>? BeforeSnapshot;
    /// <summary>Called after the snapshot list was copied, before it is returned (stale-snapshot races).</summary>
    public Action? AfterSnapshot;
    /// <summary>With ReplaceOnOpen: the replacement's creation time equals the snapshot time (boundary case).</summary>
    public bool ReplaceAtSameTime;
    /// <summary>With ReplaceOnOpen: the replacement's creation time is EARLIER than the listed one.</summary>
    public bool ReplaceEarlier;
    /// <summary>Simulate a snapshot source without creation times (Toolhelp fallback).</summary>
    public bool OmitCreateTime;
    private long _snapTime;
    /// <summary>Simulates PID reuse between the snapshot and OpenProcess for the given PIDs.</summary>
    public Func<int, bool>? ReplaceOnOpen;
    public Action<int, ulong>? OnSetAffinity;
    public FakeProc this[int pid] => _p[pid];
    public void Add(int pid, int parent, string name, ulong mask, bool deny = false) =>
        _p[pid] = new FakeProc { Pid = pid, Parent = parent, Name = name, Mask = mask, Deny = deny, Start = ++_clock };
    public void Remove(int pid) => _p.Remove(pid);
    public long CurrentTime() { _snapTime = ++_clock; return _snapTime; }
    public ProcessQuery? Query(int pid)
    {
        if (!_p.TryGetValue(pid, out var x)) return null;
        x.QueryOpens++;
        return new ProcessQuery(x.Start, x.Mask);
    }
    public long? GetStartTime(int pid)
    {
        if (!_p.TryGetValue(pid, out var x)) return null;
        x.QueryOpens++;
        return x.Start;
    }
    public IReadOnlyList<ProcEntry> Snapshot()
    {
        SnapshotCalls++;
        BeforeSnapshot?.Invoke(SnapshotCalls);
        if (FailSnapshot) throw new System.ComponentModel.Win32Exception(5, "snapshot failed (test)");
        var list = _p.Values.Select(x => new ProcEntry(x.Pid, x.Parent, x.Name, OmitCreateTime ? 0 : x.Start)).ToList();
        AfterSnapshot?.Invoke();
        return list;
    }
    public IProcessHandle? Open(int pid)
    {
        if (!_p.TryGetValue(pid, out var x)) return null;
        if (ReplaceOnOpen?.Invoke(pid) == true)
            _p[pid] = x = new FakeProc { Pid = pid, Parent = x.Parent, Name = x.Name, Mask = x.Mask,
                Start = ReplaceEarlier ? x.Start - 1 : ReplaceAtSameTime ? _snapTime : ++_clock };
        x.OpenCalls++;
        if (x.Deny) throw new UnauthorizedAccessException("Access is denied.");
        return new H(x, this);
    }
    private sealed class H : IProcessHandle
    {
        private readonly FakeProc _x;
        private readonly FakeSource _src;
        public H(FakeProc x, FakeSource src) { _x = x; _src = src; }
        public long StartTime => _x.Start;
        public ulong GetAffinity() => _x.Mask;
        public void SetAffinity(ulong mask) { _src.OnSetAffinity?.Invoke(_x.Pid, mask); _x.Mask = mask; }
        public System.Diagnostics.ProcessPriorityClass GetPriority() => _x.Priority;
        public void SetPriority(System.Diagnostics.ProcessPriorityClass v)
        {
            if (_x.DenyPriority) throw new UnauthorizedAccessException("Access is denied (priority).");
            _x.Priority = v;
        }
        public void Dispose() { }
    }
}
