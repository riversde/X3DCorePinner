// X3D Core Pinner - Copyright (c) 2026 PR FRAG - MIT License
using System.Diagnostics;
using System.Text;

namespace X3DCorePinner.Core;

/// <summary>Runs a console tool hidden and captures its output.</summary>
public static class ProcessRunner
{
    /// <summary>
    /// Result of a run. <paramref name="Cancelled"/> is true when the caller's token stopped the
    /// tool (it was killed, or never started because the token was already cancelled).
    /// <paramref name="Started"/> is false when no process was launched at all, so callers can
    /// skip cleanup that only makes sense after a real run (review S-01).
    /// </summary>
    public sealed record Result(int ExitCode, string Output, bool TimedOut, bool Cancelled = false, bool Started = true);

    public static Result Run(string fileName, string arguments, int timeoutMs = 15000) =>
        Run(fileName, arguments, timeoutMs, CancellationToken.None);

    /// <summary>
    /// Run a tool and wait up to <paramref name="timeoutMs"/>. Cancelling <paramref name="ct"/>
    /// kills the tool and its child processes at once (#39: Stop button for Frame analysis),
    /// instead of waiting out the timeout.
    /// </summary>
    public static Result Run(string fileName, string arguments, int timeoutMs, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Result(-1, "Cancelled before start.", false, true, Started: false);

        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        bool started = false;
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return new Result(-1, "Process could not be started.", false, Started: false);
            started = true;
            var sb = new StringBuilder();
            p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // The callback runs on the thread that calls Cancel() (or right here if the token was
            // cancelled between the check above and this line), so the kill is immediate.
            using (ct.Register(() => Kill(p)))
            {
                if (!p.WaitForExit(timeoutMs))
                {
                    Kill(p);
                    p.WaitForExit(5000);
                    return new Result(-1, Text(sb), true, ct.IsCancellationRequested);
                }
            }
            p.WaitForExit();   // flush the redirected output
            if (ct.IsCancellationRequested) return new Result(-1, Text(sb), false, true);
            return new Result(p.ExitCode, Text(sb), false);
        }
        catch (Exception ex)
        {
            return new Result(-1, ex.Message, false, ct.IsCancellationRequested, started);
        }
    }

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) { Log.Warn($"Could not end a stopped tool process: {ex.Message}"); }   // review S-04
    }

    private static string Text(StringBuilder sb) { lock (sb) return sb.ToString(); }

    /// <summary>Absolute path of a tool in System32 (avoids PATH hijacking).</summary>
    public static string System32(string exe) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
}
