using System.Diagnostics;
using System.IO;
using System.Text;

namespace BarTab;

internal sealed record ProcessRunResult(bool Completed, bool TimedOut, int ExitCode, string StdOut, string StdErr);

internal static class ProcessHelper
{
    public static string? FindExecutable(string exeName, params string[] extraCandidates)
    {
        foreach (string candidate in extraCandidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return candidate;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string full = Path.Combine(dir, exeName);
                    if (File.Exists(full)) return full;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    public static async Task<ProcessRunResult> RunInteractiveAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyList<string>? stdinLines,
        Func<string, bool>? stopWhenOutput,
        Func<string, bool>? stopWhenError,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? extraEnv,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinLines is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);
        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            return new ProcessRunResult(false, false, -1, "", "Failed to start process");

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var doneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (stdinLines is not null)
        {
            try
            {
                foreach (string line in stdinLines)
                    await process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) { }
        }

        async Task ReadStreamAsync(StreamReader reader, StringBuilder target, Func<string, bool>? stopPredicate)
        {
            try
            {
                while (true)
                {
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    string snapshot;
                    lock (target)
                    {
                        target.AppendLine(line);
                        snapshot = target.ToString();
                    }
                    if (stopPredicate is not null && stopPredicate(snapshot))
                    {
                        doneTcs.TrySetResult(true);
                        break;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }

        var outTask = ReadStreamAsync(process.StandardOutput, stdout, stopWhenOutput);
        var errTask = ReadStreamAsync(process.StandardError, stderr, stopWhenError);
        var exitTask = process.WaitForExitAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var delayTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);

        var allDone = Task.WhenAll(outTask, errTask, exitTask);
        var winner = await Task.WhenAny(doneTcs.Task, allDone, delayTask).ConfigureAwait(false);

        bool timedOut = winner == delayTask && !ct.IsCancellationRequested;
        if (winner == doneTcs.Task)
        {
            if (stdinLines is not null)
            {
                try { process.StandardInput.Close(); } catch { }
            }
            try
            {
                using var grace = new CancellationTokenSource(1200);
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch { }
        }

        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        else if (winner == allDone)
        {
            // Already exited and streams drained.
        }
        else
        {
            // Give readers a tiny moment to flush remaining buffered lines.
            try { await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(250)).ConfigureAwait(false); } catch { }
        }

        string finalOut, finalErr;
        lock (stdout) finalOut = stdout.ToString();
        lock (stderr) finalErr = stderr.ToString();
        int exitCode = process.HasExited ? process.ExitCode : -1;
        return new ProcessRunResult(!timedOut && !ct.IsCancellationRequested, timedOut, exitCode, finalOut, finalErr);
    }

    public static ProviderFailureKind ClassifyCliError(string text, out string message)
    {
        string lower = text.ToLowerInvariant();
        if (lower.Contains("not logged in") || lower.Contains("please sign in") || lower.Contains("sign in") ||
            lower.Contains("authentication required") || lower.Contains("login required") || lower.Contains("unauthenticated"))
        {
            message = "Not signed in";
            return ProviderFailureKind.NotSignedIn;
        }
        if (lower.Contains("expired") || lower.Contains("unauthorized") || lower.Contains("401"))
        {
            message = "Session expired";
            return ProviderFailureKind.SessionExpired;
        }
        if (lower.Contains("network") || lower.Contains("dns") || lower.Contains("offline") ||
            lower.Contains("econnrefused") || lower.Contains("enotfound") || lower.Contains("could not connect"))
        {
            message = "Offline";
            return ProviderFailureKind.Offline;
        }
        message = "Unable to read usage";
        return ProviderFailureKind.Error;
    }
}
