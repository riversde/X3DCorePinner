// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace X3DCorePinner.Core;

public sealed record FrameStats(
    int Frames,
    double AvgFps,
    double OnePercentLowFps,
    double AvgFrameMs,
    double? AvgGpuBusyMs,
    double? AvgCpuBusyMs,
    double? AvgLatencyMs,
    IReadOnlyList<(string Mode, double SharePct)> PresentModes,
    string Bottleneck,
    string PresentVerdict,
    double PointOneLowFps = 0,
    IReadOnlyList<double>? FrameTimesMs = null,
    string BottleneckCode = "",
    int? GpuBusyPct = null,
    string VerdictCode = "")
{
    /// <summary>
    /// How the lows are computed (shown in the UI): 1% low = 1000 / 99th-percentile frame
    /// time, 0.1% low = 1000 / 99.9th-percentile frame time (PresentMon / CapFrameX
    /// "percentile" convention, not "average of the worst 1%").
    /// </summary>
    public const string LowsDefinition =
        "1% / 0.1% low = FPS at the 99th / 99.9th percentile frame time.";
}

/// <summary>
/// Frame analysis with Intel PresentMon (MIT, github.com/GameTechDev/PresentMon).
/// The console build is downloaded on first use - it is not bundled.
/// </summary>
public static class PresentMonService
{
    /// <summary>
    /// SECURITY: PresentMon runs elevated, so it is stored in an admin-only folder
    /// (%ProgramData%\X3DCorePinner\Tools\PresentMon) and pinned by SHA-256 at download.
    /// A user-writable location would let any program swap the exe and get admin rights.
    /// </summary>
    public static string ToolDir => Path.Combine(SecureFolder.ProtectedRoot, "Tools", "PresentMon");

    private static string PinFile => Path.Combine(ToolDir, "presentmon.pin");

    /// <summary>Return the pinned exe if it is present and its SHA-256 still matches; otherwise null.</summary>
    public static string? FindExisting()
    {
        try
        {
            if (!File.Exists(PinFile)) return null;
            var parts = File.ReadAllText(PinFile).Trim().Split('|');
            if (parts.Length != 2) return null;
            string exe = Path.Combine(ToolDir, Path.GetFileName(parts[0]));
            if (!File.Exists(exe)) return null;
            if (!string.Equals(SecureFolder.Sha256Of(exe), parts[1], StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn("PresentMon hash mismatch - the file changed since download. Deleting it; it will be downloaded again.");
                try { File.Delete(exe); File.Delete(PinFile); } catch { }
                return null;
            }
            return exe;
        }
        catch (Exception ex)
        {
            Log.Warn($"PresentMon check failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Return the PresentMon console exe, downloading the latest release if needed.</summary>
    public static async Task<string> EnsureAsync(IProgress<string>? progress, CancellationToken ct)
    {
        // Re-lock the folder every time (fixes permissions if something loosened them).
        SecureFolder.EnsureAdminOnly(SecureFolder.ProtectedRoot);
        SecureFolder.EnsureAdminOnly(ToolDir);

        var existing = FindExisting();
        if (existing != null) return existing;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("X3DCorePinner", AppInfo.Version));

        // Progress text is for the screen only (never logged), so it is in the UI language (#34).
        progress?.Report(CoreText.T("Pm_Looking_Up", "Looking up the latest PresentMon release on GitHub..."));
        string json = await http.GetStringAsync("https://api.github.com/repos/GameTechDev/PresentMon/releases?per_page=15", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
            if (!rel.TryGetProperty("assets", out var assets)) continue;
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.GetProperty("name").GetString() ?? "";
                if (!Regex.IsMatch(name, @"^PresentMon-[\d\.]+-x64\.exe$", RegexOptions.IgnoreCase)) continue;
                string url = a.GetProperty("browser_download_url").GetString() ?? "";
                if (!url.StartsWith("https://github.com/GameTechDev/", StringComparison.OrdinalIgnoreCase)) continue;

                progress?.Report(CoreText.T("Pm_Downloading", "Downloading {0}...", name));
                string dest = Path.Combine(ToolDir, name);
                string tmp = dest + ".part";
                try
                {
                    await using (var src = await http.GetStreamAsync(url, ct).ConfigureAwait(false))
                    await using (var fs = File.Create(tmp))
                    {
                        await src.CopyToAsync(fs, ct).ConfigureAwait(false);
                    }
                    // Inside the cleanup scope (review S-03): a stop right after the copy, or a failed
                    // move, must not leave the .part file behind either.
                    ct.ThrowIfCancellationRequested();
                    File.Move(tmp, dest, overwrite: true);
                }
                catch
                {
                    // Stopped (#39) or failed: never leave a partial download behind.
                    try { File.Delete(tmp); } catch { }
                    throw;
                }
                string hash = SecureFolder.Sha256Of(dest);
                File.WriteAllText(PinFile, $"{name}|{hash}");
                Log.Ok($"PresentMon downloaded over HTTPS from github.com/GameTechDev: {dest} (SHA-256 {hash})");
                return dest;
            }
        }
        throw new UserMessageException("Pm_Err_No_Build", "No PresentMon console (x64) build found in recent GitHub releases.");
    }

    /// <summary>Capture <paramref name="processExe"/> for N seconds into a CSV. Returns the CSV path.</summary>
    /// <remarks>
    /// #39: cancelling <paramref name="ct"/> kills PresentMon right away, stops its ETW session
    /// (best effort), deletes the partial CSV and throws <see cref="OperationCanceledException"/>.
    /// </remarks>
    public static async Task<string> CaptureAsync(string presentMonExe, string processExe, int seconds, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(AppInfo.ReportsDir);
        string csv = Path.Combine(AppInfo.ReportsDir, $"PresentMon_{Path.GetFileNameWithoutExtension(processExe)}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

        foreach (var args in CaptureArgSets(processExe, csv, seconds))
        {
            progress?.Report(CoreText.T("Pm_Capturing", "Capturing {0} for {1} s - go back to the game and play...", processExe, seconds));
            ct.ThrowIfCancellationRequested();
            var result = await Task.Run(() => ProcessRunner.Run(presentMonExe, args, (seconds + 30) * 1000, ct)).ConfigureAwait(false);
            if (result.Cancelled || ct.IsCancellationRequested)
            {
                // Only a PresentMon we actually started can have left a trace session (review S-01);
                // the cleanup targets only our own session name (#41).
                if (result.Started)
                    await Task.Run(() => StopSession(presentMonExe)).ConfigureAwait(false);
                try { File.Delete(csv); } catch { }
                throw new OperationCanceledException(ct);
            }
            if (File.Exists(csv)) return csv;
            Log.Warn($"PresentMon attempt produced no CSV (exit {result.ExitCode}): {Trim(result.Output, 300)}");
        }
        throw new UserMessageException("Pm_Err_No_Data", "PresentMon produced no data. Is the game running and rendering? See the log for details.");
    }

    /// <summary>
    /// ETW session name for our captures (#41). PresentMon's default is "PresentMon", shared with any
    /// other PresentMon-based tool (CapFrameX, a manual PresentMon, ...); --stop_existing_session and
    /// --terminate_existing_session act on the session with the SAME name (case-insensitive), so with
    /// our own name they can never end another tool's capture. One fixed name (not one per capture):
    /// the app runs one capture at a time (single instance, exclusive Frame analysis), and a fixed
    /// name lets the next capture clear a session left behind by a killed run of ours instead of
    /// leaking it (Windows has a limited number of trace sessions).
    /// </summary>
    internal const string SessionName = "X3DCorePinner_FrameAnalysis";

    /// <summary>Command lines tried in order (the second for builds that reject an option of the first).</summary>
    internal static string[] CaptureArgSets(string processExe, string csv, int seconds) => new[]
    {
        $"--session_name {SessionName} --process_name \"{processExe}\" --output_file \"{csv}\" --timed {seconds} --terminate_after_timed --stop_existing_session --no_console_stats",
        $"--session_name {SessionName} --process_name \"{processExe}\" --output_file \"{csv}\" --timed {seconds} --terminate_after_timed"
    };

    internal static string StopSessionArgs => $"--session_name {SessionName} --terminate_existing_session";

    /// <summary>
    /// A killed PresentMon can leave our ETW trace session running. Ask PresentMon to stop it
    /// (the next capture would also stop it via --stop_existing_session). Best effort.
    /// </summary>
    private static void StopSession(string presentMonExe)
    {
        var r = ProcessRunner.Run(presentMonExe, StopSessionArgs, 10000);
        if (r.TimedOut || r.ExitCode != 0)
            Log.Warn($"PresentMon session cleanup after stop: exit {r.ExitCode}{(r.TimedOut ? " (timed out)" : "")} {Trim(r.Output, 200)}");
    }

    private static string Trim(string s, int max) => s.Length <= max ? s.Trim() : s[..max].Trim() + "...";

    // ---------------------------------------------------------------- analysis

    /// <summary>Parse a PresentMon CSV (v1 or v2 column names) into frame statistics.</summary>
    public static FrameStats Analyze(string csvPath)
    {
        using var reader = new StreamReader(csvPath);
        string? header = reader.ReadLine() ?? throw new UserMessageException("Pm_Err_Empty_Csv", "The PresentMon CSV is empty.");
        var cols = SplitCsv(header);
        int Col(params string[] names)
        {
            foreach (var n in names)
            {
                int i = cols.FindIndex(c => c.Equals(n, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) return i;
            }
            return -1;
        }

        int cFrame = Col("FrameTime", "MsBetweenPresents");
        int cGpu = Col("GPUBusy", "MsGPUBusy", "MsGPUActive");
        int cCpu = Col("CPUBusy", "MsCPUBusy");
        int cLat = Col("DisplayLatency", "MsUntilDisplayed");
        int cMode = Col("PresentMode");
        int cSwap = Col("SwapChainAddress");
        if (cFrame < 0) throw new UserMessageException("Pm_Err_No_Frame_Column", "The PresentMon CSV has no frame-time column.");

        var rows = new List<string[]>();
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            rows.Add(SplitCsv(line).ToArray());
        }

        // Keep the swap chain with the most frames (the game's main window).
        if (cSwap >= 0 && rows.Any(r => r.Length > cSwap))   // F3: no row with the column -> no filter (was: .First() threw)
        {
            string main = rows.Where(r => r.Length > cSwap)
                              .GroupBy(r => r[cSwap])
                              .OrderByDescending(g => g.Count())
                              .First().Key;
            rows = rows.Where(r => r.Length > cSwap && r[cSwap] == main).ToList();
        }

        static double? Num(string[] r, int i) =>
            i >= 0 && i < r.Length && double.TryParse(r[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;

        var ft = rows.Select(r => Num(r, cFrame)).Where(v => v is > 0).Select(v => v!.Value).ToList();
        if (ft.Count == 0) throw new UserMessageException("Pm_Err_No_Frames", "No frames were captured.");
        var gpu = rows.Select(r => Num(r, cGpu)).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        var cpu = rows.Select(r => Num(r, cCpu)).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        var lat = rows.Select(r => Num(r, cLat)).Where(v => v is > 0).Select(v => v!.Value).ToList();

        double avgFt = ft.Average();
        var sorted = ft.OrderBy(v => v).ToList();
        double p99 = Percentile(sorted, 0.99);
        double p999 = Percentile(sorted, 0.999);

        var modes = cMode >= 0
            ? rows.Where(r => r.Length > cMode)
                  .GroupBy(r => r[cMode])
                  .OrderByDescending(g => g.Count())
                  .Select(g => (g.Key, Math.Round(100.0 * g.Count() / rows.Count, 1)))
                  .ToList()
            : new List<(string, double)>();

        double? avgGpu = gpu.Count > 0 ? gpu.Average() : null;
        // Stable codes (#34): the English text is stored in the capture JSON and logged; the
        // screen renders the code in the UI language (FrameText).
        string bottleneckCode = FrameText.BottleneckUnknown;
        int? gpuPct = null;
        if (avgGpu.HasValue)
        {
            double ratio = avgGpu.Value / avgFt;
            gpuPct = (int)Math.Round(ratio * 100);
            bottleneckCode = ratio >= 0.90 ? FrameText.BottleneckGpu : ratio < 0.80 ? FrameText.BottleneckCpu : FrameText.BottleneckBalanced;
        }
        string bottleneck = FrameText.BottleneckEnglish(bottleneckCode, gpuPct);

        string mainMode = modes.Count == 0 ? "" : modes[0].Item1;
        // No mode column -> Unknown; a column with an empty cell stays "other" with "" (v1.4 stored "").
        string verdictCode = modes.Count == 0 ? FrameText.VerdictUnknown : FrameText.VerdictCodeFor(mainMode);
        string verdict = FrameText.VerdictEnglish(verdictCode, mainMode);

        return new FrameStats(
            ft.Count,
            Math.Round(1000.0 / avgFt, 1),
            Math.Round(1000.0 / p99, 1),
            Math.Round(avgFt, 2),
            avgGpu.HasValue ? Math.Round(avgGpu.Value, 2) : null,
            cpu.Count > 0 ? Math.Round(cpu.Average(), 2) : null,
            lat.Count > 0 ? Math.Round(lat.Average(), 2) : null,
            modes,
            bottleneck,
            verdict,
            Math.Round(1000.0 / p999, 1),
            ft,
            bottleneckCode,
            gpuPct,
            verdictCode);
    }

    /// <summary>Nearest-rank percentile on an ascending list (same rule v1.x used for the 1% low).</summary>
    public static double Percentile(IReadOnlyList<double> ascending, double p) =>
        ascending[Math.Min(ascending.Count - 1, (int)Math.Floor(p * ascending.Count))];

    /// <summary>Minimal RFC-4180 splitter (handles quoted fields with commas).</summary>
    public static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else quoted = false;
                }
                else sb.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        fields.Add(sb.ToString());
        return fields;
    }
}
