using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace ComTool.Supervisor;

internal sealed class WorkerExitedBeforeHandshakeException(
    int exitCode,
    string? diagnostic)
    : Exception(BuildMessage(exitCode, diagnostic))
{
    public int ExitCode { get; } = exitCode;
    public string? Diagnostic { get; } = diagnostic;

    private static string BuildMessage(int exitCode, string? diagnostic)
    {
        var message =
            $"Worker process exited with code {exitCode} before completing the broker handshake.";
        return string.IsNullOrWhiteSpace(diagnostic)
            ? message
            : $"{message} Worker diagnostic: {diagnostic}";
    }
}

internal static class WorkerProcessStartup
{
    private const int MaxDiagnosticCharacters = 4096;

    public static async Task WaitForConnectionOrExitAsync(
        NamedPipeServerStream pipe,
        Process process,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(process);

        // Drain from the beginning, even after successful connection. Otherwise
        // a verbose worker can block on the redirected OS pipe indefinitely.
        var diagnostic = new DiagnosticDrain();
        var drainTask = process.StartInfo.RedirectStandardError
            ? diagnostic.RunAsync(process.StandardError)
            : Task.CompletedTask;

        using var race = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var connectionTask = pipe.WaitForConnectionAsync(race.Token);
        var exitTask = process.WaitForExitAsync(race.Token);
        try
        {
            var completed = await Task.WhenAny(connectionTask, exitTask).ConfigureAwait(false);
            if (ReferenceEquals(completed, exitTask))
                await exitTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                // Descendants may inherit stderr; never wait for their EOF.
                try
                {
                    await drainTask.WaitAsync(
                        TimeSpan.FromMilliseconds(500), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException) { }

                throw new WorkerExitedBeforeHandshakeException(
                    process.ExitCode, diagnostic.Snapshot());
            }

            await connectionTask.ConfigureAwait(false);
        }
        finally
        {
            // Unregister the losing connection/exit wait promptly. Its
            // cancellation must not outlive the process or mask the winner.
            race.Cancel();
            try { await connectionTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            try { await exitTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (InvalidOperationException) { }
        }
    }

    internal static void CloseDiagnostics(Process? process)
    {
        if (process is null || !process.StartInfo.RedirectStandardError)
            return;
        try { process.StandardError.Dispose(); }
        catch (IOException) { }
        catch (InvalidOperationException) { }
    }

    private sealed class DiagnosticDrain
    {
        private readonly StringBuilder _prefix = new(MaxDiagnosticCharacters);
        private bool _truncated;

        public async Task RunAsync(StreamReader reader)
        {
            var buffer = new char[1024];
            try
            {
                while (true)
                {
                    var count = await reader.ReadAsync(buffer.AsMemory())
                        .ConfigureAwait(false);
                    if (count == 0)
                        return;

                    lock (_prefix)
                    {
                        var retained = Math.Min(count,
                            MaxDiagnosticCharacters - _prefix.Length);
                        _prefix.Append(buffer, 0, retained);
                        _truncated |= retained != count;
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public string? Snapshot()
        {
            lock (_prefix)
            {
                var value = _prefix.ToString().Trim();
                return value.Length == 0 && !_truncated
                    ? null
                    : value + (_truncated ? " [truncated]" : "");
            }
        }
    }
}
