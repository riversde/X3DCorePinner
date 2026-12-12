// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>One persisted game session (#9).</summary>
public sealed record SessionRecord(string Game, DateTime Started, int ProcessesPinned, double DurationMinutes, int ProcessesRestored)
{
    public string Duration => DurationMinutes >= 60
        ? $"{DurationMinutes / 60:0}h {DurationMinutes % 60:0}m"
        : $"{DurationMinutes:0}m";
}

/// <summary>
/// #9: session history as JSON lines in the data folder, with retention. Append-only, so a
/// corrupt line never loses the rest; unreadable lines are skipped and counted.
/// </summary>
public sealed class SessionLog
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly object _gate = new();

    public SessionLog(string filePath) => _path = filePath;

    public static SessionLog CreateDefault(int retentionDays = 30) =>
        new(Path.Combine(AppInfo.LocalDir, "history.jsonl"));

    public string FilePath => _path;

    public void Append(SessionInfo s, int retentionDays = 30)
    {
        if (string.IsNullOrWhiteSpace(s.Game)) return;
        var rec = new SessionRecord(s.Game, s.Started, s.ProcessesPinned,
            Math.Round(s.Duration.TotalMinutes, 1), s.ProcessesRestored);
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, JsonSerializer.Serialize(rec, Opts) + Environment.NewLine);
                Retain(retentionDays);
            }
            catch (Exception ex)
            {
                Log.Warn($"Session history append failed: {ex.Message}");
            }
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<SessionRecord> Load(int max = 200)
    {
        lock (_gate)
        {
            var list = new List<SessionRecord>();
            if (!File.Exists(_path)) return list;
            try
            {
                foreach (var line in File.ReadLines(_path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var r = JsonSerializer.Deserialize<SessionRecord>(line, Opts);
                        if (r != null && !string.IsNullOrWhiteSpace(r.Game)) list.Add(r);
                    }
                    catch { /* skip corrupt line */ }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Session history read failed: {ex.Message}");
            }
            list.Sort((a, b) => b.Started.CompareTo(a.Started));
            return list.Count > max ? list.GetRange(0, max) : list;
        }
    }

    /// <summary>Delete records older than the retention window. Best-effort.</summary>
    public void Retain(int retentionDays)
    {
        if (retentionDays <= 0) return;
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return;
                DateTime cutoff = DateTime.Now.AddDays(-retentionDays);
                var kept = new List<string>();
                foreach (var line in File.ReadLines(_path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var r = JsonSerializer.Deserialize<SessionRecord>(line, Opts);
                        if (r != null && r.Started < cutoff) continue;
                    }
                    catch { /* keep unreadable lines out of the way but do not delete data we cannot read */ }
                    kept.Add(line);
                }
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, string.Join(Environment.NewLine, kept) + (kept.Count > 0 ? Environment.NewLine : ""));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Warn($"Session history retention failed: {ex.Message}");
            }
        }
    }
}