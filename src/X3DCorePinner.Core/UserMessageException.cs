// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Globalization;

namespace X3DCorePinner.Core;

/// <summary>
/// #34: an error with two renderings. <see cref="Exception.Message"/> is always English (it
/// ends up in the log via <c>Log.Error($"... {ex}")</c>); <see cref="DisplayMessage"/> is the
/// same text in the UI language, for the screen. Use <see cref="DisplayText"/> wherever an
/// exception is shown to the user.
/// </summary>
public sealed class UserMessageException : InvalidOperationException
{
    public string DisplayMessage { get; }

    /// <summary>
    /// Core-library text: English written in the code, translated through
    /// <see cref="CoreText"/>. CoreCheck harvests these calls like <c>CoreText.T</c>.
    /// </summary>
    public UserMessageException(string key, string english, params object?[] args)
        : base(Format(english, args))
    {
        DisplayMessage = CoreText.T(key, english, args);
    }

    private UserMessageException(string englishMessage, string displayMessage, bool _)
        : base(englishMessage)
    {
        DisplayMessage = displayMessage;
    }

    /// <summary>UI-layer text already rendered in both languages (English for the log, UI language for the screen).</summary>
    public static UserMessageException FromTexts(string englishMessage, string displayMessage) =>
        new(englishMessage, string.IsNullOrEmpty(displayMessage) ? englishMessage : displayMessage, true);

    /// <summary>Text to show for any exception: the UI-language text for ours, the message otherwise.</summary>
    public static string DisplayText(Exception ex) =>
        ex is UserMessageException u ? u.DisplayMessage : ex.Message;

    private static string Format(string english, object?[] args)
    {
        if (args.Length == 0) return english;
        try { return string.Format(CultureInfo.InvariantCulture, english, args); }
        catch (FormatException) { return english; }
    }
}
