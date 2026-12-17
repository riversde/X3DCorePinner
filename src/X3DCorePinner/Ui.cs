using System;
using System.Windows;

namespace X3DCorePinner;

/// <summary>
/// #16: localization helper. UI strings live in Resources/Strings.en.xaml (fallback) and
/// Resources/Strings.es.xaml; App.ApplyUiLanguage merges them once at startup, so every
/// lookup here resolves against the selected language. Missing keys fall back to English,
/// and a missing resource falls back to the key itself - the UI never shows blanks.
/// </summary>
internal static class Ui
{
    private static ResourceDictionary? _english;

    /// <summary>
    /// The English text of a key, whatever the UI language (#34: for the log). Reads the English
    /// layer App.ApplyUiLanguage merged first; falls back to the current language, then the key.
    /// </summary>
    public static string En(string key, params object[] args)
    {
        string template;
        try
        {
            _english ??= FindEnglish();
            template = _english?[key] as string ?? L(key);
        }
        catch { template = L(key); }
        if (args.Length == 0) return template;
        try { return string.Format(System.Globalization.CultureInfo.InvariantCulture, template, args); }
        catch (FormatException) { return template; }
    }

    private static ResourceDictionary? FindEnglish()
    {
        var merged = Application.Current?.Resources.MergedDictionaries;
        if (merged == null) return null;
        foreach (var d in merged)
            if (d.Source?.OriginalString.EndsWith("Strings.en.xaml", StringComparison.OrdinalIgnoreCase) == true) return d;
        return null;
    }

    /// <summary>An error whose Message is English (log) and whose display text is in the UI language (#34).</summary>
    public static X3DCorePinner.Core.UserMessageException Err(string key, params object[] args) =>
        X3DCorePinner.Core.UserMessageException.FromTexts(En(key, args), L(key, args));

    public static string L(string key) =>
        Application.Current?.TryFindResource(key) as string ?? key;

    /// <summary>L(key, arg0, ...) - string.Format over the localized template.</summary>
    public static string L(string key, params object[] args)
    {
        string template = L(key);
        try { return string.Format(template, args); }
        catch (FormatException) { return template; }
    }
}