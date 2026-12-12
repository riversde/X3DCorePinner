// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>One pinned process as recorded on disk.</summary>
/// <param name="StartTime">Process creation time (FILETIME, UTC); with the PID it identifies the process instance.</param>
public sealed record PinJournalEntry(int Pid, long StartTime, string Name, ulong OriginalMask, bool PriorityLowered);

/// <summary>Result of reading the journal.</summary>
public enum JournalReadStatus
{
    /// <summary>No journal on disk - nothing to recover.</summary>
    None,
    /// <summary>Entries read and trusted.</summary>
    Ok,
    /// <summary>Content invalid, or the file is not protected the way this app writes it - discarded.</summary>
    Rejected,
    /// <summary>Temporary I/O problem - the journal was kept; try again later.</summary>
    Unavailable
}

/// <summary>
/// Crash safety: the processes the app has changed (and their original affinity) are
/// written to disk BEFORE they are changed, and the journal is deleted only when every
/// one of them has been restored. If the app crashes or is killed, the next start (or
/// <c>--restore-all</c>) reads it and puts the apps back.
///
/// SECURITY: the default journal lives in the admin-only %ProgramData%\X3DCorePinner
/// folder. The folder is secured (and junctions refused) before any read or write, every
/// journal file is written owner-Administrators with an explicit admin-only ACL, and a
/// journal that is not protected that way is rejected rather than trusted. Entries are
/// still validated against the live process before anything is changed.
/// </summary>
public sealed class PinJournal
{
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly bool _secure;
    private readonly object _io = new();

    /// <param name="path">Journal file path.</param>
    /// <param name="secure">Admin-only folder + file ownership/ACL checks (the app). False for self-tests in a temp folder.</param>
    public PinJournal(string path, bool secure = false)
    {
        FilePath = path;
        _secure = secure;
    }

    /// <summary>The journal used by the app: %ProgramData%\X3DCorePinner\pinned.json (admin-only).</summary>
    public static PinJournal CreateDefault() =>
        new(Path.Combine(SecureFolder.ProtectedRoot, "pinned.json"), secure: true);

    public string FilePath { get; }

    public bool Exists
    {
        get { lock (_io) return File.Exists(FilePath); }
    }

    private sealed class FileModel
    {
        public int Version { get; set; } = FormatVersion;
        public DateTime SavedUtc { get; set; }
        public List<PinJournalEntry> Entries { get; set; } = new();
    }

    /// <summary>
    /// Write the set of processes the app currently has changed (atomic replace). An empty set
    /// deletes the journal. Returns false if it could not be written (caller retries).
    /// </summary>
    public bool Save(IReadOnlyCollection<PinJournalEntry> entries)
    {
        if (entries.Count == 0) return Delete();
        lock (_io)
        {
            string? tmp = null;
            try
            {
                EnsureFolder();
                // Fresh, uniquely named temp file each time: never reuse a name someone could
                // have pre-created (or hard-linked) before the folder was locked down.
                tmp = Path.Combine(Path.GetDirectoryName(FilePath)!, $"pinned.{Guid.NewGuid():N}.tmp");
                var model = new FileModel { SavedUtc = DateTime.UtcNow, Entries = entries.ToList() };
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var w = new StreamWriter(fs))
                {
                    w.Write(JsonSerializer.Serialize(model, JsonOpts));
                    w.Flush();
                    fs.Flush(flushToDisk: true);
                }
                if (_secure) SecureFolder.ProtectFile(tmp);
                File.Move(tmp, FilePath, overwrite: true);
                tmp = null;
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not write the pin journal ({ex.Message}). Will retry; crash recovery may miss the latest changes until it succeeds.");
                return false;
            }
            finally
            {
                if (tmp != null) try { File.Delete(tmp); } catch { }
            }
        }
    }

    /// <summary>Read the journal. See <see cref="JournalReadStatus"/> for what each outcome means.</summary>
    public JournalReadStatus Load(out IReadOnlyList<PinJournalEntry> entries)
    {
        entries = Array.Empty<PinJournalEntry>();
        lock (_io)
        {
            string text;
            try
            {
                EnsureFolder();
                if (!File.Exists(FilePath)) return JournalReadStatus.None;
                if (_secure)
                {
                    switch (SecureFolder.CheckFile(FilePath))
                    {
                        case SecureFolder.FileTrust.Unknown:
                            Log.Warn("Pin journal could not be checked right now; it was kept and will be retried.");
                            return JournalReadStatus.Unavailable;
                        case SecureFolder.FileTrust.Untrusted:
                            Log.Warn("Pin journal ignored: the file is not owned and protected by Administrators, so it was not written by this app. It was deleted. Use Emergency restore if an app is still limited to the frequency CCD.");
                            DeleteLocked();
                            return JournalReadStatus.Rejected;
                    }
                }
                text = File.ReadAllText(FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Pin journal could not be read right now ({ex.Message}); it was kept and will be retried.");
                return JournalReadStatus.Unavailable;
            }

            try
            {
                var model = JsonSerializer.Deserialize<FileModel>(text, JsonOpts);
                if (model == null || model.Version != FormatVersion || model.Entries == null)
                    throw new InvalidDataException($"unsupported journal format (version {model?.Version})");
                entries = model.Entries
                    .Where(e => e != null && e.Pid > 0 && e.StartTime != 0 && !string.IsNullOrWhiteSpace(e.Name))
                    .ToList();
                return JournalReadStatus.Ok;
            }
            catch (Exception ex)
            {
                Log.Warn($"Pin journal is corrupt ({ex.Message}); it was deleted. Use Emergency restore if an app is still limited to the frequency CCD.");
                DeleteLocked();
                return JournalReadStatus.Rejected;
            }
        }
    }

    /// <summary>Delete the journal (and leftover temp files). Returns false if it could not be deleted.</summary>
    public bool Delete()
    {
        lock (_io) return DeleteLocked();
    }

    private bool DeleteLocked()
    {
        try
        {
            string dir = Path.GetDirectoryName(FilePath)!;
            if (!Directory.Exists(dir)) return true;
            EnsureFolder(); // re-lock and refuse a junction before deleting anything in it
            if (File.Exists(FilePath)) File.Delete(FilePath);
            // Only our own temp files: pinned.<32 hex>.tmp
            foreach (var t in Directory.GetFiles(dir, "pinned.*.tmp"))
            {
                string mid = Path.GetFileName(t)["pinned.".Length..^".tmp".Length];
                if (mid.Length == 32 && mid.All(Uri.IsHexDigit))
                    try { File.Delete(t); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not delete the pin journal: {ex.Message}");
            return false;
        }
    }

    private void EnsureFolder()
    {
        string dir = Path.GetDirectoryName(FilePath)!;
        // Re-lock every time: cheap, and repairs permissions loosened by anything else.
        if (_secure) SecureFolder.EnsureAdminOnly(dir);
        else Directory.CreateDirectory(dir);
    }
}
