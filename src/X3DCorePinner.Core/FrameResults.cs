// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>A frame-analysis result as saved next to its CSV (Reports\PresentMon_*.json).</summary>
public sealed record FrameResult(
    string Game,
    string Label,
    DateTime CapturedAt,
    bool? ProtectionOn,
    string CsvFile,
    int Frames,
    double AvgFps,
    double OnePercentLowFps,
    double PointOneLowFps,
    double AvgFrameMs,
    double? AvgCpuBusyMs,
    double? AvgGpuBusyMs,
    double? AvgLatencyMs,
    string MainPresentMode,
    double MainPresentModePct,
    string Bottleneck,
    string PresentVerdict,
    string BottleneckCode = "",
    int? GpuBusyPct = null,
    string VerdictCode = "")
{
    public static FrameResult From(FrameStats s, string game, string label, bool? protectionOn, string csvFile, DateTime capturedAt) =>
        new(game, label, capturedAt, protectionOn, Path.GetFileName(csvFile), s.Frames,
            s.AvgFps, s.OnePercentLowFps, s.PointOneLowFps, s.AvgFrameMs,
            s.AvgCpuBusyMs, s.AvgGpuBusyMs, s.AvgLatencyMs,
            s.PresentModes.Count > 0 ? s.PresentModes[0].Mode : "",
            s.PresentModes.Count > 0 ? s.PresentModes[0].SharePct : 0,
            s.Bottleneck, s.PresentVerdict, s.BottleneckCode, s.GpuBusyPct, s.VerdictCode);
}

/// <summary>One row of an A/B comparison.</summary>
/// <param name="Verdict">"better", "worse" or "same" (B relative to A; within 1% = same).</param>
public sealed record FrameDelta(string Metric, string Unit, double? A, double? B, double? Delta, double? DeltaPct, bool HigherIsBetter, string Verdict);

/// <summary>Saving, loading and comparing frame-analysis results; graph helpers.</summary>
public static class FrameResults
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    /// <summary>Changes smaller than this (percent) are reported as "same" - run-to-run noise.</summary>
    public const double SameThresholdPct = 1.0;

    /// <summary>Write <paramref name="result"/> as JSON next to the CSV. Returns the JSON path (null on failure).</summary>
    public static string? Save(FrameResult result, string csvPath)
    {
        try
        {
            string json = Path.ChangeExtension(csvPath, ".json");
            File.WriteAllText(json, JsonSerializer.Serialize(result, JsonOpts));
            return json;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not save the frame-analysis result: {ex.Message}");
            return null;
        }
    }

    public static FrameResult? Load(string jsonPath)
    {
        try { return JsonSerializer.Deserialize<FrameResult>(File.ReadAllText(jsonPath), JsonOpts); }
        catch { return null; }
    }

    /// <summary>Most recent saved results in a folder, newest first.</summary>
    public static IReadOnlyList<FrameResult> LoadRecent(string folder, int max = 20)
    {
        try
        {
            if (!Directory.Exists(folder)) return Array.Empty<FrameResult>();
            return Directory.GetFiles(folder, "PresentMon_*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(max)
                .Select(Load)
                .Where(r => r != null)
                .Select(r => r!)
                .ToList();
        }
        catch { return Array.Empty<FrameResult>(); }
    }

    /// <summary>Compare B against A, metric by metric.</summary>
    public static IReadOnlyList<FrameDelta> Compare(FrameResult a, FrameResult b) => new[]
    {
        Row("Average FPS", "fps", a.AvgFps, b.AvgFps, higherIsBetter: true),
        Row("1% low", "fps", a.OnePercentLowFps, b.OnePercentLowFps, higherIsBetter: true),
        Row("0.1% low", "fps", a.PointOneLowFps, b.PointOneLowFps, higherIsBetter: true),
        Row("Frame time", "ms", a.AvgFrameMs, b.AvgFrameMs, higherIsBetter: false),
        Row("CPU busy", "ms", a.AvgCpuBusyMs, b.AvgCpuBusyMs, higherIsBetter: false),
        Row("GPU busy", "ms", a.AvgGpuBusyMs, b.AvgGpuBusyMs, higherIsBetter: false),
        Row("Display latency", "ms", a.AvgLatencyMs, b.AvgLatencyMs, higherIsBetter: false),
    };

    /// <summary>
    /// Present-mode note for an A/B pair: null when both used the same main mode, otherwise a
    /// warning - a change of presentation path (e.g. Independent Flip vs DWM composed) affects
    /// FPS and latency on its own and confounds the comparison.
    /// </summary>
    public static string? PresentModeChange(FrameResult a, FrameResult b) =>
        string.Equals(a.MainPresentMode, b.MainPresentMode, StringComparison.OrdinalIgnoreCase)
            ? null
            : CoreText.T("Ab_PresentMode_Changed",
                "Present mode changed between captures: A = {0}, B = {1}. That alone changes FPS and latency, so treat this comparison with care.",
                Describe(a), Describe(b));

    private static string Describe(FrameResult r) =>
        string.IsNullOrEmpty(r.MainPresentMode) ? CoreText.T("Word_Unknown", "unknown") : $"{r.MainPresentMode} ({r.MainPresentModePct}%)";

    public static FrameDelta Row(string metric, string unit, double? a, double? b, bool higherIsBetter)
    {
        if (a is not double va || b is not double vb)
            return new FrameDelta(metric, unit, a, b, null, null, higherIsBetter, "n/a");
        double rawDelta = vb - va;
        double? rawPct = va != 0 ? 100.0 * rawDelta / va : null;
        // Classify on the unrounded values; round only for display.
        string verdict;
        if (rawPct is double p && Math.Abs(p) < SameThresholdPct) verdict = "same";
        else if (rawDelta == 0) verdict = "same";
        else verdict = (rawDelta > 0) == higherIsBetter ? "better" : "worse";
        return new FrameDelta(metric, unit, va, vb, Math.Round(rawDelta, 2), rawPct is double rp ? Math.Round(rp, 1) : null, higherIsBetter, verdict);
    }

    /// <summary>
    /// Reduce a frame-time series to at most <paramref name="buckets"/> points for a graph,
    /// keeping the WORST (max) frame time of each bucket so stutter spikes stay visible.
    /// </summary>
    public static IReadOnlyList<double> DownsampleMax(IReadOnlyList<double> frameTimesMs, int buckets)
    {
        if (frameTimesMs.Count == 0 || buckets <= 0) return Array.Empty<double>();
        if (frameTimesMs.Count <= buckets) return frameTimesMs.ToList();
        var result = new double[buckets];
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)((long)b * frameTimesMs.Count / buckets);
            int end = (int)((long)(b + 1) * frameTimesMs.Count / buckets);
            double max = 0;
            for (int i = start; i < end; i++) if (frameTimesMs[i] > max) max = frameTimesMs[i];
            result[b] = max;
        }
        return result;
    }
}
