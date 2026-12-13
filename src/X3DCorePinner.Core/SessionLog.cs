// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text;
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>One persisted game session (#9).</summary>
public sealed record SessionRecord(string Game, DateTime Started, int ProcessesPinned, double DurationMinutes, int ProcessesRestored)
{
    /// <summary>Formatted from whole minutes, so 90 min is "1h 30m" (never a rounded-up hour).</summary>
    public string Duration
    {
        get
        {
            long m = double.IsFinite(DurationMinutes) && DurationMinutes > 0 ? (long)Math.Round(DurationMinutes) : 0;
            return m >= 60 ? $"{m / 60}h {m % 60}m" : $"{m}m";
        }
    }
}

/// <summary>
/// #9: session history as JSON lines in the data folder, with retention. New records are
/// appended; a damaged line never swallows the next record (an unterminated tail is closed
/// before appending) and rows that fail validation are skipped and counted.
/// </summary>
public sealed class SessionLog
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Records outside these bounds are rejected as invalid.</summary>
    private static readonly DateTime MinStarted = new(2020, 1, 1);
    private const double MaxDurationMinutes = 60 * 24 * 7; // one week

    private readonly string _path;
    private readonly object _gate = new();

    public SessionLog(string filePath) => _path = filePath;

    public static SessionLog CreateDefault() =>
        new(Path.Combine(AppInfo.LocalDir, "history.jsonl"));

    public string FilePath => _path;

    /// <summary>Lines skipped by the last <see cref="Load"/> (unreadable JSON or invalid values).</summary>
    public int LastRejected { get; private set; }

    public void Append(SessionInfo s, int retentionDays = 30)
    {
        if (string.IsNullOrWhiteSpace(s.Game)) return;
        var rec = new SessionRecord(s.Game, s.Started, s.ProcessesPinned,
            Math.Round(s.Duration.TotalMinutes, 1), s.ProcessesRestored);
        if (!IsValid(rec)) { Log.Warn($"Session history: not saving an invalid record for {s.Game}."); return; }
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                // A crash mid-write can leave an unterminated last line. Close it first so the new
                // record starts on its own line instead of being glued to the damaged one.
                string prefix = EndsWithNewline() ? "" : Environment.NewLine;
                File.AppendAllText(_path, prefix + JsonSerializer.Serialize(rec, Opts) + Environment.NewLine);
                Retain(retentionDays);
            }
            catch (Exception ex)
            {
                Log.Warn($"Session history append failed: {ex.Message}");
            }
        }
    }

    private bool EndsWithNewline()
    {
        var fi = new FileInfo(_path);
        if (!fi.Exists || fi.Length == 0) return true;
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(-1, SeekOrigin.End);
        return fs.ReadByte() == '\n';
    }

    private static bool IsValid(SessionRecord? r) =>
        r != null
        && !string.IsNullOrWhiteSpace(r.Game)
        && r.Started >= MinStarted && r.Started <= DateTime.Now.AddDays(1)
        && double.IsFinite(r.DurationMinutes) && r.DurationMinutes >= 0 && r.DurationMinutes <= MaxDurationMinutes
        && r.ProcessesPinned >= 0 && r.ProcessesRestored >= 0;

    private static SessionRecord? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<SessionRecord>(line, Opts); }
        catch { return null; }
    }

    /// <summary>Newest first. Invalid rows are skipped and counted in <see cref="LastRejected"/>.</summary>
    public IReadOnlyList<SessionRecord> Load(int max = 200)
    {
        lock (_gate)
        {
            var list = new List<SessionRecord>();
            int rejected = 0;
            if (File.Exists(_path))
            {
                try
                {
                    foreach (var line in File.ReadLines(_path, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var r = Parse(line);
                        if (IsValid(r)) list.Add(r!);
                        else rejected++;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"Session history read failed: {ex.Message}");
                }
            }
            if (rejected > 0 && rejected != LastRejected)
                Log.Warn($"Session history: {rejected} unreadable or invalid line(s) skipped in {_path}.");
            LastRejected = rejected;
            list.Sort((a, b) => b.Started.CompareTo(a.Started));
            return list.Count > max ? list.GetRange(0, max) : list;
        }
    }

    /// <summary>
    /// Delete records older than the retention window. Best-effort. The file is rewritten (via a
    /// temporary file + replace, never truncated in place) only when a record is actually removed.
    /// Lines that cannot be read are kept: data we cannot read is never deleted.
    /// </summary>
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
                int removed = 0;
                foreach (var line in File.ReadLines(_path, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var r = Parse(line);
                    if (IsValid(r) && r!.Started < cutoff) { removed++; continue; }
                    kept.Add(line);
                }
                if (removed == 0) return;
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
