// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Globalization;
using System.Text.RegularExpressions;

namespace X3DCorePinner.Core;

/// <summary>
/// #34: Frame-analysis result texts. Each result has a stable code; the English text (stored in
/// the capture JSON and written to the log) and the screen text (UI language, via
/// <see cref="CoreText"/>) are both rendered from it. Captures saved before v1.5 have no codes:
/// they are recovered from the stored English text, so old JSON keeps loading and displaying.
/// </summary>
public static class FrameText
{
    public const string BottleneckGpu = "gpu";
    public const string BottleneckCpu = "cpu";
    public const string BottleneckBalanced = "balanced";
    public const string BottleneckUnknown = "unknown";

    public const string VerdictFlip = "flip";
    public const string VerdictComposed = "composed";
    public const string VerdictOther = "other";
    public const string VerdictUnknown = "unknown";

    // English templates: the exact texts v1.4 stored, so old and new captures read the same.
    // The CoreText.T calls below repeat them as literals (CoreCheck harvests literal English and
    // checks Strings.en.xaml has the same text); a CoreCheck test keeps both copies equal.
    private const string EnGpu = "GPU-bound - GPU busy {0}% of each frame. GPU settings / resolution / upscaler set the FPS.";
    private const string EnCpu = "CPU / engine-bound - GPU busy only {0}% of each frame. CPU-side tuning sets the FPS.";
    private const string EnBalanced = "Balanced - GPU busy {0}% of each frame.";
    private const string EnBottleneckUnknown = "Unknown (no GPU busy data)";
    private const string EnFlip = "Good - frames go straight to the display (Independent Flip).";
    private const string EnComposed = "Composed by DWM - an overlay, HDR/MPO setting or window state is forcing desktop composition (adds latency, costs FPS).";
    private const string EnVerdictUnknown = "Unknown";
    private const string EnLows = "1% / 0.1% low = FPS at the 99th / 99.9th percentile frame time.";

    // ------------------------------------------------------------------ English (JSON + log)

    public static string BottleneckEnglish(string code, int? gpuPct) => code switch
    {
        BottleneckGpu when gpuPct is int p => string.Format(CultureInfo.InvariantCulture, EnGpu, p),
        BottleneckCpu when gpuPct is int p => string.Format(CultureInfo.InvariantCulture, EnCpu, p),
        BottleneckBalanced when gpuPct is int p => string.Format(CultureInfo.InvariantCulture, EnBalanced, p),
        _ => EnBottleneckUnknown
    };

    /// <summary>Code for the main present mode. Callers pass VerdictUnknown themselves when there was no mode column.</summary>
    public static string VerdictCodeFor(string? mainPresentMode) =>
        mainPresentMode == null ? VerdictUnknown
        : mainPresentMode.Length == 0 ? VerdictOther
        : mainPresentMode.Contains("Independent Flip", StringComparison.OrdinalIgnoreCase) ? VerdictFlip
        : mainPresentMode.Contains("Composed", StringComparison.OrdinalIgnoreCase) ? VerdictComposed
        : VerdictOther;

    /// <summary>English verdict; for "other" it is the present-mode name PresentMon reported.</summary>
    public static string VerdictEnglish(string code, string mainPresentMode) => code switch
    {
        VerdictFlip => EnFlip,
        VerdictComposed => EnComposed,
        VerdictOther => mainPresentMode,
        _ => EnVerdictUnknown
    };

    // ------------------------------------------------------------------ screen (UI language)

    public static string LowsDefinition => CoreText.T("Fa_Lows_Definition", "1% / 0.1% low = FPS at the 99th / 99.9th percentile frame time.");

    /// <summary>Screen text for a bottleneck. Without a code (pre-v1.5 capture) the code is recovered from the stored English.</summary>
    public static string BottleneckDisplay(string? code, int? gpuPct, string storedEnglish)
    {
        if (string.IsNullOrEmpty(code)) (code, gpuPct) = BottleneckFromEnglish(storedEnglish);
        return code switch
        {
            BottleneckGpu when gpuPct is int p => CoreText.T("Fa_Bottleneck_Gpu", "GPU-bound - GPU busy {0}% of each frame. GPU settings / resolution / upscaler set the FPS.", p),
            BottleneckCpu when gpuPct is int p => CoreText.T("Fa_Bottleneck_Cpu", "CPU / engine-bound - GPU busy only {0}% of each frame. CPU-side tuning sets the FPS.", p),
            BottleneckBalanced when gpuPct is int p => CoreText.T("Fa_Bottleneck_Balanced", "Balanced - GPU busy {0}% of each frame.", p),
            BottleneckUnknown => CoreText.T("Fa_Bottleneck_Unknown", "Unknown (no GPU busy data)"),
            _ => storedEnglish   // unrecognized old text: show it as stored rather than guess
        };
    }

    /// <summary>Screen text for a present-mode verdict (pre-v1.5 captures: recovered from the stored English).</summary>
    public static string VerdictDisplay(string? code, string mainPresentMode, string storedEnglish)
    {
        if (string.IsNullOrEmpty(code)) code = VerdictFromEnglish(storedEnglish);
        return code switch
        {
            VerdictFlip => CoreText.T("Fa_Verdict_Flip", "Good - frames go straight to the display (Independent Flip)."),
            VerdictComposed => CoreText.T("Fa_Verdict_Composed", "Composed by DWM - an overlay, HDR/MPO setting or window state is forcing desktop composition (adds latency, costs FPS)."),
            VerdictUnknown => CoreText.T("Fa_Verdict_Unknown", "Unknown"),
            VerdictOther => mainPresentMode,   // explicit code: PresentMon's own mode name, untranslated ("" when the cell was empty)
            _ => storedEnglish                 // old text not recognized: show exactly as stored
        };
    }

    // F1: only the exact v1.4 templates are recognized (signed numbers kept as stored); any other
    // text is shown unchanged rather than rewritten into a standard diagnosis.
    private static readonly (string Code, Regex Rx)[] LegacyBottlenecks =
    {
        (BottleneckGpu, Exact(EnGpu)), (BottleneckCpu, Exact(EnCpu)), (BottleneckBalanced, Exact(EnBalanced))
    };

    private static Regex Exact(string template) =>
        new(@"\A" + Regex.Escape(template).Replace(@"\{0}", @"(-?\d+)") + @"\z", RegexOptions.CultureInvariant);   // \z: no match before a final LF

    internal static (string Code, int? Pct) BottleneckFromEnglish(string? text)
    {
        string t = text ?? "";
        if (t == EnBottleneckUnknown) return (BottleneckUnknown, null);
        foreach (var (code, rx) in LegacyBottlenecks)
            if (rx.Match(t) is { Success: true } m && int.TryParse(m.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int p))
                return (code, p);
        return ("", null);
    }

    /// <summary>Old captures: exact templates only; "" means "not recognized, show as stored".</summary>
    internal static string VerdictFromEnglish(string? text) =>
        text == EnFlip ? VerdictFlip
        : text == EnComposed ? VerdictComposed
        : text == EnVerdictUnknown ? VerdictUnknown
        : "";
}
