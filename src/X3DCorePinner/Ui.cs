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