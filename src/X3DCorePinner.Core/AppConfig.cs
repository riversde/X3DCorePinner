// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;
using System.Text.Json.Serialization;

namespace X3DCorePinner.Core;

/// <summary>
/// #10: per-game overrides. Keyed by game exe name. Everything optional: an empty profile
/// changes nothing.
/// </summary>
public sealed class GameProfile
{
    /// <summary>Game executable this profile belongs to (normalized, lower-case, with .exe).</summary>
    public string Exe { get; set; } = "";

    /// <summary>Extra background apps pinned for this game only (added to the global list).</summary>
    public List<string> AddApps { get; set; } = new();

    /// <summary>Background apps NOT pinned for this game (removed from the global list).</summary>
    public List<string> RemoveApps { get; set; } = new();

    /// <summary>Override the global "lower priority" setting; null = follow the global setting.</summary>
    public bool? LowerPriority { get; set; }

    /// <summary>False = do not protect while this game runs (some titles run better on the
    /// frequency CCD). The game stays in the Games list; it simply never starts a session.</summary>
    public bool Protect { get; set; } = true;
}

/// <summary>User configuration persisted as JSON (config.json).</summary>
public sealed class AppConfig
{
    /// <summary>Game executables. While any of these runs, protection is active.</summary>
    public List<string> Games { get; set; } = new();

    /// <summary>Background app executables moved to the Frequency CCD during a game.</summary>
    public List<string> BackgroundApps { get; set; } = new();

    public int IntervalSeconds { get; set; } = 5;
    public bool EngineEnabled { get; set; } = true;
    public bool Notifications { get; set; } = true;
    public bool LowerPriority { get; set; } = false;
    public bool CloseToTray { get; set; } = true;
    public int LogRetentionDays { get; set; } = 14;

    /// <summary>#36: allowed ranges (also used by the Settings panel).</summary>
    public const int LogRetentionMin = 1, LogRetentionMax = 365;
    public const int SessionRetentionMin = 0, SessionRetentionMax = 365;

    /// <summary>
    /// #36: parse a "days" box. Only plain ASCII digits (no sign, spaces inside, separators or
    /// culture digits); the value is clamped to [min, max]. Returns false for anything else so
    /// the caller keeps the saved value - a typo must never become a short retention.
    /// </summary>
    /// <summary>
    /// #36 / review v1.5 B1: decide a paste into a "days" box BEFORE WPF filters it. A single-line
    /// TextBox keeps only the first line of a multi-line paste, so "1\r\n4" would silently become
    /// "1". A paste is accepted only when the pasted text has no line breaks or other control
    /// characters and the full prospective box text (current text with the selection replaced)
    /// is a plain number. Anything else is cancelled and the box keeps its value.
    /// </summary>
    public static bool IsAcceptableDaysPaste(string? current, int selectionStart, int selectionLength, string? pasted)
    {
        if (string.IsNullOrEmpty(pasted)) return false;
        // Allow-list (review v1.5 verify-1 B1): only ASCII digits and ASCII spaces. Anything else -
        // CR/LF, tab, NUL, U+0085, U+2028/U+2029 (WPF line breaks that char.IsControl misses and
        // string.Trim removes) - could make WPF insert less than was validated.
        foreach (char c in pasted) if (!(c == ' ' || (c >= '0' && c <= '9'))) return false;
        string cur = current ?? "";
        int start = Math.Clamp(selectionStart, 0, cur.Length);
        int len = Math.Clamp(selectionLength, 0, cur.Length - start);
        string prospective = cur.Substring(0, start) + pasted + cur.Substring(start + len);
        return TryParseDays(prospective, 0, int.MaxValue, out _);
    }

    public static bool TryParseDays(string? text, int min, int max, out int days)
    {
        days = 0;
        string t = (text ?? "").Trim();
        if (t.Length == 0 || t.Length > 6) return false;
        foreach (char c in t) if (c < '0' || c > '9') return false;
        days = Math.Clamp(int.Parse(t, System.Globalization.CultureInfo.InvariantCulture), min, max);
        return true;
    }

    /// <summary>#9: keep game-session history for this many days (0 = keep everything).</summary>
    public int SessionRetentionDays { get; set; } = 30;

    /// <summary>#10: per-game overrides, keyed by normalized game exe name.</summary>
    public List<GameProfile> Profiles { get; set; } = new();

    /// <summary>#17: opt-in update check at startup (notify only; one HTTPS call to the GitHub
    /// releases API, nothing is sent). Off by default - documented in SECURITY.md.</summary>
    public bool CheckForUpdates { get; set; } = false;

    /// <summary>#18: global hotkey (Ctrl+Alt+P) pauses / resumes protection. On by default.</summary>
    public bool GlobalHotkey { get; set; } = true;

    /// <summary>#16: UI language. "auto" follows Windows; "en" / "es" force it.</summary>
    public string UiLanguage { get; set; } = "auto";

    public int ConfigVersion { get; set; } = 2;

    [JsonIgnore]
    public static string FilePath => Path.Combine(AppInfo.ConfigDir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppConfig CreateDefault() => new()
    {
        Games = DefaultGames.ToList(),
        BackgroundApps = DefaultBackgroundApps.ToList()
    };

    /// <summary>Load config; creates defaults on first run or if the file is corrupt.</summary>
    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), JsonOpts);
                if (cfg != null)
                {
                    Migrate(cfg);
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Config could not be read ({ex.Message}); using defaults. Old file kept as config.bad.json.");
            try { File.Copy(FilePath, Path.Combine(AppInfo.ConfigDir, "config.bad.json"), true); } catch { }
        }
        var def = CreateDefault();
        def.Save();
        return def;
    }

    /// <summary>
    /// #10: migration from ConfigVersion 1 (no profiles) to 2. Version 1 files simply gain an
    /// empty profile list; nothing is lost and no user data is inferred.
    /// </summary>
    public static AppConfig Migrate(AppConfig cfg)
    {
        if (cfg.ConfigVersion < 2)
        {
            cfg.Profiles ??= new List<GameProfile>();
            cfg.ConfigVersion = 2;
            Log.Ok("Configuration migrated to version 2 (per-game profiles supported).");
        }
        return cfg;
    }

    /// <summary>Deep copy, so the engine thread never shares lists the UI is editing.</summary>
    public AppConfig Clone() =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this, JsonOpts), JsonOpts) ?? CreateDefault();

    public void Save() => TrySave();

    /// <summary>Save via a temporary file + replace. Returns false (and logs) when it failed.</summary>
    public bool TrySave()
    {
        try
        {
            Normalize();
            Directory.CreateDirectory(AppInfo.ConfigDir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Config save failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Largest settings file accepted by Import (a real config is a few KB).</summary>
    public const long MaxImportBytes = 1024 * 1024;

    /// <summary>Highest ConfigVersion this build understands.</summary>
    public const int CurrentConfigVersion = 2;

    /// <summary>
    /// #18: parse and validate an exported settings file. Returns null with a reason when the
    /// file is not usable: not JSON, a newer (unknown) config version, or no games left after
    /// normalization. Never throws. <paramref name="reason"/> is English (for the log).
    /// </summary>
    public static AppConfig? ParseImport(string json, out string reason) => ParseImport(json, out reason, out _);

    /// <summary>As above; <paramref name="displayReason"/> is the same reason in the UI language (#30).</summary>
    public static AppConfig? ParseImport(string json, out string reason, out string displayReason)
    {
        reason = "";
        displayReason = "";
        string r = "", d = "";
        AppConfig? Reject(string key, string english, params object?[] args)
        {
            r = string.Format(System.Globalization.CultureInfo.InvariantCulture, english, args);
            d = CoreText.T(key, english, args);
            return null;
        }
        AppConfig? result = Parse();
        reason = r;
        displayReason = d;
        return result;

        AppConfig? Parse()
        {
            AppConfig? cfg;
            try { cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts); }
            catch (Exception ex) { return Reject("Import_Reject_NotJson", "not a valid settings file ({0})", ex.Message); }
            if (cfg == null) return Reject("Import_Reject_Empty", "the file is empty");
            if (cfg.ConfigVersion > CurrentConfigVersion)
                return Reject("Import_Reject_Newer", "it was written by a newer version (config version {0})", cfg.ConfigVersion);
            // Null-field policy: an explicit null for Games or BackgroundApps means a damaged export
            // (a real export always writes both lists) and is rejected rather than silently clearing
            // the user's lists. Profiles may be null or absent (exports from v1.2 have none): empty.
            if (cfg.Games == null) return Reject("Import_Reject_Games_Null", "the Games list is missing (null)");
            if (cfg.BackgroundApps == null) return Reject("Import_Reject_Bg_Null", "the Background apps list is missing (null)");
            try
            {
                cfg.Profiles ??= new List<GameProfile>();
                Migrate(cfg);
                cfg.Normalize();
            }
            catch (Exception ex) { return Reject("Import_Reject_Invalid", "its contents are invalid ({0})", ex.Message); }
            if (cfg.Games.Count == 0) return Reject("Import_Reject_No_Games", "it contains no games");
            return cfg;
        }
    }

    /// <summary>Trim, lower-case, add ".exe", de-duplicate, clamp numbers.</summary>
    public void Normalize()
    {
        Games = NormalizeList(Games);
        BackgroundApps = NormalizeList(BackgroundApps)
            .Where(a => !Games.Contains(a, StringComparer.OrdinalIgnoreCase))
            .ToList();
        IntervalSeconds = Math.Clamp(IntervalSeconds, 2, 60);
        LogRetentionDays = Math.Clamp(LogRetentionDays, LogRetentionMin, LogRetentionMax);
        SessionRetentionDays = Math.Clamp(SessionRetentionDays, SessionRetentionMin, SessionRetentionMax);

        // #10: normalize profiles - exe names normalized, de-duplicated, lists normalized.
        Profiles = (Profiles ?? new List<GameProfile>())
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Exe))
            .GroupBy(p => NormalizeExe(p.Exe))
            .Select(g =>
            {
                var p = g.First();
                p.Exe = g.Key;
                p.AddApps = NormalizeList(p.AddApps);
                p.RemoveApps = NormalizeList(p.RemoveApps);
                return p;
            })
            .OrderBy(p => p.Exe, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>#10: the profile for a game exe, or null. Exe may be a full path or bare name.</summary>
    public GameProfile? ProfileFor(string? gameExe)
    {
        if (string.IsNullOrWhiteSpace(gameExe)) return null;
        string key = NormalizeExe(gameExe);
        return Profiles.FirstOrDefault(p => string.Equals(p.Exe, key, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeExe(string name)
    {
        string n = (name ?? string.Empty).Trim().Trim('"');
        // Accept full paths ("C:\Games\cod.exe") - keep only the file name.
        n = n[(n.LastIndexOfAny(new[] { '\\', '/' }) + 1)..].Trim();
        if (n.Length == 0) return n;
        if (!n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n += ".exe";
        return n.ToLowerInvariant();
    }

    private static List<string> NormalizeList(IEnumerable<string>? items) =>
        (items ?? Enumerable.Empty<string>())
            .Select(NormalizeExe)
            .Where(s => s.Length > 4)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ------------------------------------------------------------------ defaults

    public static readonly string[] DefaultGames =
    {
        "cod.exe",                              // Call of Duty / Warzone
        "cs2.exe",                              // Counter-Strike 2
        "valorant-win64-shipping.exe",          // VALORANT
        "fortniteclient-win64-shipping.exe",    // Fortnite
        "r5apex.exe", "r5apex_dx12.exe",        // Apex Legends
        "rainbowsix.exe", "rainbowsix_vulkan.exe",
        "overwatch.exe",
        "marvel-win64-shipping.exe",            // Marvel Rivals
        "tslgame.exe",                          // PUBG
        "destiny2.exe",
        "bf6.exe", "bf2042.exe",                // Battlefield
        "eldenring.exe",
        "cyberpunk2077.exe",
        "witcher3.exe",
        "eft.exe", "escapefromtarkov.exe",
        "dota2.exe",
        "league of legends.exe",
        "rocketleague.exe",
        "factorio.exe",
        "msfs2024.exe", "flightsimulator.exe"
    };

    public static readonly string[] DefaultBackgroundApps =
    {
        // Browsers / web runtimes
        "chrome.exe", "msedge.exe", "msedgewebview2.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe",
        // Chat / social / media
        "discord.exe", "spotify.exe", "teams.exe", "ms-teams.exe", "slack.exe", "whatsapp.exe", "telegram.exe",
        // Launchers and helpers
        "steam.exe", "steamwebhelper.exe", "epicgameslauncher.exe", "epicwebhelper.exe", "battle.net.exe",
        "upc.exe", "ubisoftextension.exe", "eadesktop.exe", "galaxyclient.exe", "galaxyclient helper.exe",
        // Monitoring / RGB / peripherals
        "hwinfo64.exe", "msiafterburner.exe", "rtss.exe", "nzxt cam.exe", "icue.exe", "lghub.exe", "lghub_agent.exe",
        "signalrgb.exe", "openrgb.exe", "openrgb-headless.exe", "l-connect-service.exe", "armourycrate.service.exe",
        // Streaming / capture / audio
        "streamdeck.exe", "elgato.wavelink.exe", "wavelink.exe", "camerahub.exe", "obs64.exe", "voicemeeter8x64.exe",
        // Cloud sync / misc
        "onedrive.exe", "googledrivefs.exe", "dropbox.exe", "icloudhome.exe", "icloudservices.exe",
        "nexus.exe", "nexus-overlay.exe", "qtwebengineprocess.exe", "wallpaper32.exe", "wallpaper64.exe",
        "claude.exe", "chatgpt.exe"
    };
}
