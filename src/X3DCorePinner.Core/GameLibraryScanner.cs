// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>#11: one installed game found in a launcher library, with exe-name suggestions.</summary>
public sealed record GameSuggestion(string DisplayName, string Source, IReadOnlyList<string> ExeNames)
{
    /// <summary>The most likely executable to pin (first detected, or empty).</summary>
    public string BestExe => ExeNames.Count > 0 ? ExeNames[0] : "";
}

/// <summary>
/// #11: finds games installed through Steam and Epic so the user can add them to the Games
/// list without knowing exe names. Read-only scan of the launchers' own metadata; nothing is
/// launched or changed. Results are suggestions - the user confirms every addition.
/// </summary>
public static class GameLibraryScanner
{
    /// <summary>
    /// Scans Steam and Epic libraries. Never throws; a missing/broken library simply
    /// contributes nothing. <paramref name="steamPath"/> / <paramref name="epicManifestsDir"/>
    /// exist for self-tests; null = the real locations.
    /// </summary>
    public static IReadOnlyList<GameSuggestion> Scan(string? steamPath = null, string? epicManifestsDir = null)
    {
        var results = new List<GameSuggestion>();
        try { results.AddRange(ScanSteam(steamPath)); }
        catch (Exception ex) { Log.Warn($"Steam library scan failed: {ex.Message}"); }
        try { results.AddRange(ScanEpic(epicManifestsDir)); }
        catch (Exception ex) { Log.Warn($"Epic library scan failed: {ex.Message}"); }
        return results
            .GroupBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ------------------------------------------------------------------ Steam

    internal static IReadOnlyList<GameSuggestion> ScanSteam(string? steamPath)
    {
        string? root = steamPath ?? DefaultSteamPath();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return Array.Empty<GameSuggestion>();

        var libraries = new List<string> { root };
        // Extra libraries from libraryfolders.vdf ("path" entries or numbered keys).
        string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            foreach (string path in ParseVdfPaths(File.ReadAllText(vdf)))
            {
                string normalized = path.Replace('\\', Path.DirectorySeparatorChar);
                if (Directory.Exists(Path.Combine(normalized, "steamapps")) &&
                    !libraries.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    libraries.Add(normalized);
            }
        }

        var results = new List<GameSuggestion>();
        foreach (string lib in libraries)
        {
            string appsDir = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(appsDir)) continue;
            foreach (string manifest in Directory.EnumerateFiles(appsDir, "appmanifest_*.acf"))
            {
                // One unreadable manifest or game folder must not discard the rest of the scan.
                try
                {
                    var (name, installDir) = ParseAcf(File.ReadAllText(manifest));
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var exes = new List<string>();
                    if (!string.IsNullOrWhiteSpace(installDir))
                    {
                        string gameDir = Path.Combine(appsDir, "common", installDir);
                        if (Directory.Exists(gameDir))
                        {
                            // Top-level exes only; helpers are filtered BEFORE the limit. Exe names
                            // are stored lower-case with .exe, matching the Games list format.
                            exes.AddRange(Directory.EnumerateFiles(gameDir, "*.exe")
                                .Select(f => Path.GetFileName(f))
                                .Where(fn => !IsHelperExe(fn))
                                .OrderBy(fn => fn, StringComparer.OrdinalIgnoreCase)
                                .Take(8)
                                .Select(fn => fn.ToLowerInvariant()));
                        }
                    }
                    results.Add(new GameSuggestion(name, "Steam", exes));
                }
                catch (Exception ex)
                {
                    Log.Info($"Steam scan: skipped {Path.GetFileName(manifest)} ({ex.Message}).");
                }
            }
        }
        return results;
    }

    internal static bool IsHelperExe(string fileName)
    {
        string n = fileName.ToLowerInvariant();
        return n.Contains("unins") || n.Contains("vcredist") || n.Contains("directx")
            || n.Contains("crashreport") || n.Contains("crashhandler")
            || n.Contains("easyanticheat") || n.StartsWith("eac") || n.Contains("battleye")
            || n.StartsWith("dxsetup") || n.StartsWith("setup");
    }

    private static string? DefaultSteamPath()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return k?.GetValue("SteamPath") as string;
        }
        catch { return null; }
    }

    /// <summary>
    /// Tolerant parser for libraryfolders.vdf: every quoted string that looks like a Windows
    /// path (contains a drive letter and a separator) is a library path.
    /// </summary>
    internal static IEnumerable<string> ParseVdfPaths(string vdfText)
    {
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(vdfText, "\"([^\"]+)\""))
        {
            string val = m.Groups[1].Value;
            if (val.Length > 3 && val[1] == ':' && (val.Contains('\\') || val.Contains('/')))
                yield return val.Replace("\\\\", "\\");
        }
    }

    /// <summary>Parses an appmanifest_*.acf: returns (name, installdir).</summary>
    internal static (string Name, string InstallDir) ParseAcf(string acfText)
    {
        string name = "", installDir = "";
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(acfText, "\"(name|installdir)\"\\s*\"([^\"]*)\""))
        {
            if (m.Groups[1].Value == "name") name = m.Groups[2].Value;
            else installDir = m.Groups[2].Value;
        }
        return (name, installDir);
    }

    // ------------------------------------------------------------------ Epic

    internal static IReadOnlyList<GameSuggestion> ScanEpic(string? manifestsDir)
    {
        string dir = manifestsDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Epic\EpicGamesLauncher\Data\Manifests");
        if (!Directory.Exists(dir)) return Array.Empty<GameSuggestion>();

        var results = new List<GameSuggestion>();
        foreach (string file in Directory.EnumerateFiles(dir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                string? display = root.TryGetProperty("DisplayName", out var d) ? d.GetString() : null;
                if (string.IsNullOrWhiteSpace(display)) continue;

                var exes = new List<string>();
                if (root.TryGetProperty("LaunchExecutable", out var le) && le.ValueKind == JsonValueKind.String)
                {
                    string? exe = le.GetString();
                    if (!string.IsNullOrWhiteSpace(exe))
                    {
                        // Often a bare exe name or a bundle URI; keep only real exe names.
                        exe = exe.Replace('\\', '/');
                        exe = exe.Substring(exe.LastIndexOf('/') + 1);
                        if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            exes.Add(exe.ToLowerInvariant());
                    }
                }
                results.Add(new GameSuggestion(display, "Epic", exes));
            }
            catch { /* skip unreadable manifest */ }
        }
        return results;
    }
}

/// <summary>
/// #11: the process owning the foreground window, for "Add the current foreground app as a
/// game". Windows-only; returns false elsewhere or on failure.
/// </summary>
public static class ForegroundApp
{
    public static bool TryGetProcessName(out string processName)
    {
        processName = "";
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return false;
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            processName = p.ProcessName;
            return !string.IsNullOrWhiteSpace(processName);
        }
        catch { return false; }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}