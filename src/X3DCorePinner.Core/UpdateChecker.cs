// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>#17: result of an opt-in update check against the GitHub releases API.</summary>
public sealed record UpdateInfo(string LatestVersion, string ReleaseUrl, bool UpdateAvailable)
{
    public string Message => UpdateAvailable
        ? $"X3D Core Pinner {LatestVersion} is available (you have {AppInfo.Version}). Download: {ReleaseUrl}"
        : $"X3D Core Pinner {AppInfo.Version} is up to date.";
}

/// <summary>
/// #17: opt-in, notify-only update check. Off by default; when enabled the app makes ONE
/// HTTPS GET to the public GitHub releases API at startup (no data is sent, no telemetry -
/// documented in SECURITY.md and the README). Never downloads or installs anything.
/// </summary>
public static class UpdateChecker
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/riversde/X3DCorePinner/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("X3DCorePinner (update check)");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return c;
    }

    /// <summary>
    /// Checks for a newer release. Returns null when the check could not be completed
    /// (offline, API changed, ...); callers must treat null as "no news" and never as an error.
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Info($"Update check: GitHub API returned {(int)resp.StatusCode}; skipping.");
                return null;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl)) return null;
            string? tag = tagEl.GetString();
            if (string.IsNullOrWhiteSpace(tag)) return null;

            string latest = tag.Trim().TrimStart('v', 'V');
            string url = doc.RootElement.TryGetProperty("html_url", out var urlEl) && urlEl.GetString() is { } u
                ? u
                : "https://github.com/riversde/X3DCorePinner/releases/latest";
            return new UpdateInfo(latest, url, IsNewer(latest, AppInfo.Version));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Info($"Update check skipped ({ex.Message}).");
            return null;
        }
    }

    /// <summary>True when <paramref name="latest"/> is a higher version than <paramref name="current"/>.</summary>
    internal static bool IsNewer(string latest, string current)
    {
        if (!Version.TryParse(Clean(latest), out var l)) return false;
        if (!Version.TryParse(Clean(current), out var c)) return false;
        return l > c;
    }

    private static string Clean(string v)
    {
        v = v.Trim().TrimStart('v', 'V');
        int dash = v.IndexOf('-');           // "1.3.0-beta1" -> "1.3.0"
        if (dash > 0) v = v[..dash];
        return v;
    }
}