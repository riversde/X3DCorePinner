// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Text.Json;

namespace X3DCorePinner.Core;

/// <summary>One pinned process as recorded on disk.</summary>
/// <param name="StartTime">Process creation time (FILETIME, UTC); with the PID it identifies the process instance.</param>
public sealed record PinJournalEntry(int Pid, long StartTime, string Name, ulong OriginalMask, bool PriorityLowered);

/// <summary>
/// Crash safety: the list of pinned processes and their original affinity is written to
/// disk while a game session is active, and deleted after a clean restore. If the app
/// crashes or is killed, the next start (or <c>--restore-all</c>) reads the journal and
/// puts every app back.
///
/// SECURITY: the default journal lives in the admin-only %ProgramData%\X3DCorePinner
/// folder, because the elevated app acts on its contents. Entries are still validated
/// on load (PID + start time must match, protected names are ignored, masks are clamped).
/// </summary>
public sealed class PinJournal
{
    private const int FormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly bool _secureFolder;
    private bool _folderReady;

    /// <param name="path">Journal file path.</param>
    /// <param name="secureFolder">Create/lock the parent folder as admin-only before the first write.</param>
    public PinJournal(string path, bool secureFolder = false)
    {
        FilePath = path;
        _secureFolder = secureFolder;
    }

    /// <summary>The journal used by the app: %ProgramData%\X3DCorePinner\pinned.json (admin-only).</summary>
    public static PinJournal CreateDefault() =>
        new(Path.Combine(SecureFolder.ProtectedRoot, "pinned.json"), secureFolder: true);

    public string FilePath { get; }

    public bool Exists => File.Exists(FilePath);

    private sealed class FileModel
    {
        public int Version { get; set; } = FormatVersion;
        public DateTime SavedUtc { get; set; }
        public List<PinJournalEntry> Entries { get; set; } = new();
    }

    /// <summary>Write the current pinned set (atomic). An empty set deletes the journal.</summary>
    public void Save(IReadOnlyCollection<PinJournalEntry> entries)
    {
        if (entries.Count == 0)
        {
            Delete();
            return;
        }
        try
        {
            EnsureFolder();
            string tmp = FilePath + ".tmp";
            var model = new FileModel { SavedUtc = DateTime.UtcNow, Entries = entries.ToList() };
            File.WriteAllText(tmp, JsonSerializer.Serialize(model, JsonOpts));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not write the pin journal ({ex.Message}). Crash recovery is unavailable for this session.");
        }
    }

    /// <summary>Entries from disk. Empty if there is no journal; a corrupt journal is logged, deleted and treated as empty.</summary>
    public IReadOnlyList<PinJournalEntry> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return Array.Empty<PinJournalEntry>();
            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath), JsonOpts);
            if (model == null || model.Version != FormatVersion || model.Entries == null)
                throw new InvalidDataException($"unsupported journal format (version {model?.Version})");
            return model.Entries
                .Where(e => e != null && e.Pid > 0 && e.StartTime != 0 && !string.IsNullOrWhiteSpace(e.Name))
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn($"Pin journal could not be read ({ex.Message}); it was deleted. Use Emergency restore if an app is still limited to the frequency CCD.");
            Delete();
            return Array.Empty<PinJournalEntry>();
        }
    }

    public void Delete()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            string tmp = FilePath + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not delete the pin journal: {ex.Message}");
        }
    }

    private void EnsureFolder()
    {
        if (_folderReady) return;
        string dir = Path.GetDirectoryName(FilePath)!;
        if (_secureFolder) SecureFolder.EnsureAdminOnly(dir);
        else Directory.CreateDirectory(dir);
        _folderReady = true;
    }
}
