// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
namespace X3DCorePinner.Core;

/// <summary>
/// Cross-process ownership of "changing other processes' affinity and the crash journal".
/// Exactly one process may hold it: the running app for its whole lifetime, or a headless
/// command (<c>--restore-all</c>, <c>--cleanup</c>) for the duration of its offline work.
/// A second app instance starting while a command holds it waits for it instead of becoming
/// a second owner; a command that cannot get it refuses instead of racing the owner.
/// </summary>
public sealed class OwnershipLock : IDisposable
{
    public const string MutexName = @"Global\PRFRAG.X3DCorePinner.Mutation";

    private Mutex? _mutex;

    private OwnershipLock(Mutex mutex) => _mutex = mutex;

    /// <summary>
    /// Acquire ownership, waiting up to <paramref name="timeout"/>. Returns null if another
    /// process still holds it. A lock abandoned by a crashed owner is taken over (the crash
    /// journal it left behind is what recovery is for).
    /// </summary>
    public static OwnershipLock? TryAcquire(TimeSpan timeout) => TryAcquire(MutexName, timeout);

    /// <summary>Same, with a custom name (self-tests use a unique one).</summary>
    public static OwnershipLock? TryAcquire(string name, TimeSpan timeout)
    {
        var m = new Mutex(false, name);
        try
        {
            bool got;
            try { got = m.WaitOne(timeout); }
            catch (AbandonedMutexException)
            {
                Log.Warn("The previous owner of the process-change lock exited without releasing it; taking over.");
                got = true;
            }
            if (got) return new OwnershipLock(m);
            m.Dispose();
            return null;
        }
        catch
        {
            m.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Release from the thread that acquired it (a Mutex is thread-affine). Safe to call more
    /// than once.
    /// </summary>
    public void Dispose()
    {
        var m = Interlocked.Exchange(ref _mutex, null);
        if (m == null) return;
        try { m.ReleaseMutex(); } catch (ApplicationException) { }
        m.Dispose();
    }
}
