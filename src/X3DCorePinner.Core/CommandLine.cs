// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Diagnostics;

namespace X3DCorePinner.Core;

/// <summary>
/// Headless command-line switches used by the installer / uninstaller and scripts.
/// They run without UI and without taking the single-instance lock.
///
///   --shutdown         ask a running instance to exit cleanly (it restores all pinned apps) and wait
///   --enable-startup   register the "Start with Windows" logon task
///   --disable-startup  remove the logon task
///   --restore-all      if an instance runs: ask IT to do an emergency restore (it owns its pins);
///                      otherwise exact crash recovery, then listed apps still on the frequency CCD back to all cores
///   --cleanup          uninstall: --shutdown, --disable-startup, --restore-all, delete %ProgramData% data
///
/// Exit codes: 0 = success, 1 = running instance did not exit in time, 2 = startup task failed, 3 = error.
/// </summary>
public static class CommandLine
{
    public const string MutexName = @"Global\PRFRAG.X3DCorePinner.SingleInstance";
    public const string ShowEventName = @"Global\PRFRAG.X3DCorePinner.Show";
    public const string ExitEventName = @"Global\PRFRAG.X3DCorePinner.Exit";
    public const string RestoreEventName = @"Global\PRFRAG.X3DCorePinner.Restore";

    public static readonly string[] Commands =
        { "--shutdown", "--enable-startup", "--disable-startup", "--restore-all", "--cleanup" };

    /// <summary>
    /// UI restart handoff: <c>--wait-for-pid=&lt;pid&gt;</c> makes a new instance wait until the old one
    /// (that started it, e.g. after a language change) has exited and released the single-instance
    /// lock. Returns the PID, or null when absent or not a positive number.
    /// </summary>
    public static int? WaitForPid(IEnumerable<string> args)
    {
        const string prefix = "--wait-for-pid=";
        string? a = args.Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        return a != null && int.TryParse(a.Substring(prefix.Length), System.Globalization.NumberStyles.None,
                                         System.Globalization.CultureInfo.InvariantCulture, out int pid) && pid > 0 ? pid : null;
    }

    /// <summary>The headless command in <paramref name="args"/>, or null for a normal (UI) start.</summary>
    public static string? FindCommand(IEnumerable<string> args) =>
        args.Select(a => a.Trim().ToLowerInvariant()).FirstOrDefault(a => Commands.Contains(a));

    /// <summary>Run a headless command. Returns null if the args contain none (start the UI normally).</summary>
    public static int? TryRun(string[] args)
    {
        string? cmd = FindCommand(args);
        if (cmd == null) return null;

        Log.Directory = AppInfo.LogDir;
        Log.Info($"Command line: {cmd}");
        try
        {
            switch (cmd)
            {
                case "--shutdown":
                    return ShutdownRunningInstance(TimeSpan.FromSeconds(20)) ? 0 : 1;

                case "--enable-startup":
                    return StartupTask.Install(out _) ? 0 : 2;

                case "--disable-startup":
                    return StartupTask.Uninstall(out _) ? 0 : 2;

                case "--restore-all":
                    return RestoreAll() ? 0 : 1;

                case "--cleanup":
                    bool stopped = ShutdownRunningInstance(TimeSpan.FromSeconds(20));
                    StartupTask.Uninstall(out _);
                    if (!stopped)
                    {
                        // The running instance still owns its pinned apps and crash journal; do not
                        // pull them out from under it. It restores everything when it exits.
                        Log.Warn("Uninstall cleanup: the running instance did not exit in time. Its apps and %ProgramData% data were left alone.");
                        return 1;
                    }
                    // Hold ownership across restore AND deletion so a starting instance cannot
                    // create a new journal in between.
                    using (var owner = OwnershipLock.TryAcquire(OwnerWait))
                    {
                        if (owner == null)
                        {
                            Log.Warn("Uninstall cleanup: another X3D Core Pinner process is changing apps right now. Apps and %ProgramData% data were left alone.");
                            return 1;
                        }
                        if (!RestoreAllOffline())
                        {
                            // Unresolved restores are still in the journal: keep it so a reinstall (or a
                            // manual --restore-all) can finish them, and say so.
                            Log.Warn($"Uninstall cleanup incomplete: some apps could not be restored yet, so {SecureFolder.ProtectedRoot} (crash journal) was kept. Run --restore-all later or reboot.");
                            return 1;
                        }
                        try
                        {
                            if (Directory.Exists(SecureFolder.ProtectedRoot))
                                Directory.Delete(SecureFolder.ProtectedRoot, recursive: true);
                        }
                        catch (Exception ex) { Log.Warn($"Could not delete {SecureFolder.ProtectedRoot}: {ex.Message}"); }
                    }
                    Log.Ok("Uninstall cleanup finished.");
                    return 0;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"{cmd} failed: {ex.Message}");
            return 3;
        }
        return 3;
    }

    /// <summary>
    /// --restore-all: exact recovery from the crash journal (only when no instance is running -
    /// a running instance owns its journal), then the emergency sweep: listed apps still on
    /// exactly the frequency CCD go back to all cores. Apps with any other affinity are left alone.
    /// </summary>
    /// <returns>True if nothing is left to restore (or the running instance was asked to do it).</returns>
    private static bool RestoreAll()
    {
        if (IsRunning())
        {
            // The running instance owns its pinned apps and journal: never change them from a
            // second engine. Ask it to run its own emergency restore instead.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(RestoreEventName);
                ev.Set();
                Log.Ok("--restore-all: asked the running X3D Core Pinner to do an emergency restore.");
                return true;
            }
            catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
            {
                Log.Warn("--restore-all: X3D Core Pinner is running but could not be asked to restore (older version?). Use Emergency restore in the app, or exit it first.");
                return false;
            }
        }

        using var owner = OwnershipLock.TryAcquire(OwnerWait);
        if (owner == null)
        {
            Log.Warn("--restore-all: another X3D Core Pinner process is changing apps right now (starting up or running a command). Try again in a moment.");
            return false;
        }
        return RestoreAllOffline();
    }

    /// <summary>How long a headless command waits for the process-change lock.</summary>
    private static readonly TimeSpan OwnerWait = TimeSpan.FromSeconds(30);

    /// <summary>Exact recovery + emergency sweep. The caller must hold the <see cref="OwnershipLock"/>.</summary>
    private static bool RestoreAllOffline()
    {
        var topo = CpuTopology.Detect();
        var journal = PinJournal.CreateDefault();
        using var engine = new PinningEngine(topo, AppConfig.Load(), journal: journal);
        engine.RecoverFromJournal();
        if (topo.IsDualCcdX3D) engine.RestoreAllByName();
        return engine.PendingRestoreCount == 0 && !engine.HasUnresolvedJournal && !journal.Exists;
    }

    /// <summary>
    /// Signal the running instance to exit (it restores every pinned app on the way out)
    /// and wait until it has released its single-instance mutex.
    /// Returns true if no instance is running any more.
    /// </summary>
    public static bool ShutdownRunningInstance(TimeSpan timeout)
    {
        if (!IsRunning()) return true;
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ExitEventName);
            ev.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Older build without the exit event - nothing to signal.
        }

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsRunning())
            {
                Log.Ok("Running instance exited.");
                return true;
            }
            Thread.Sleep(250);
        }
        Log.Warn("Running instance did not exit in time.");
        return false;
    }

    public static bool IsRunning()
    {
        try
        {
            using var m = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, owned by another security context
        }
    }
}
