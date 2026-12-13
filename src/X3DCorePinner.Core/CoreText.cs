// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Globalization;

namespace X3DCorePinner.Core;

/// <summary>
/// #30: translation hook for user-visible text produced by the core library (audit rows, CPU
/// description, import rejection reasons, A/B notes). The core has no access to the WPF
/// resource dictionaries, so the UI installs <see cref="Lookup"/> at startup; without it (tests,
/// command-line runs) the English text written next to each key is used.
///
/// Rules:
/// - Every call is <c>CoreText.T("Key", "English {0}", args)</c> with literal key and English
///   text: CoreCheck harvests these calls and requires the key in Strings.en.xaml (with exactly
///   this English text) and in Strings.es.xaml.
/// - Only for text shown on screen. The log stays English, so never pass T() output to Log.
/// </summary>
public static class CoreText
{
    /// <summary>Returns the translated template for a key, or null to use the English default.</summary>
    public static Func<string, string?>? Lookup { get; set; }

    public static string T(string key, string english, params object?[] args)
    {
        string template = english;
        try
        {
            if (Lookup?.Invoke(key) is { Length: > 0 } translated) template = translated;
        }
        catch { /* a broken lookup must never hide the text */ }
        if (args.Length == 0)
        {
            // A text without arguments must not show a raw "{3}": a translation with a placeholder
            // the English does not have is broken - use the English (review v1.4 F4).
            bool Ph(string s) => System.Text.RegularExpressions.Regex.IsMatch(s, @"\{\d");
            return Ph(template) && !Ph(english) ? english : template;
        }
        try { return string.Format(CultureInfo.CurrentCulture, template, args); }
        catch (FormatException)
        {
            try { return string.Format(CultureInfo.CurrentCulture, english, args); }
            catch (FormatException) { return english; }
        }
    }
}
