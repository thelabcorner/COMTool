using System.Diagnostics;
using System.IO.Pipes;
using ComTool.Supervisor;

namespace ComTool.Supervisor.Tests;

public sealed class WorkerProcessStartupTests
{
    [Fact]
    public async Task LargeStderrCannotDeadlockStartupAndIsBounded()
    {
        var commandProcessor = "powershell.exe";
        await using var pipe = new NamedPipeServerStream(
            $"comtool-v2-startup-test-{Guid.NewGuid():N}", PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = commandProcessor,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                "[Console]::Error.Write(\u0027START-DIAGNOSTIC\u0027 + (\u0027x\u0027 * 262144)); exit 9" }
        })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var error = await Assert.ThrowsAsync<WorkerExitedBeforeHandshakeException>(
                () => WorkerProcessStartup.WaitForConnectionOrExitAsync(pipe, process, timeout.Token));
            Assert.Equal(9, error.ExitCode);
            Assert.StartsWith("START-DIAGNOSTIC", error.Diagnostic);
            Assert.EndsWith("[truncated]", error.Diagnostic);
            Assert.InRange(error.Diagnostic!.Length, 1, 4110);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
    [Fact]
    public async Task ConnectedWorkerCanWriteLargeStderrWithoutBlocking()
    {
        var name = $"comtool-v2-startup-test-{Guid.NewGuid():N}";
        await using var pipe = new NamedPipeServerStream(
            name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                $"$p = [IO.Pipes.NamedPipeClientStream]::new('.', '{name}', [IO.Pipes.PipeDirection]::InOut); " +
                "$p.Connect(5000); [Console]::Error.Write('x' * 262144); $p.ReadByte() | Out-Null; $p.Dispose(); exit 0" }
        })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await WorkerProcessStartup.WaitForConnectionOrExitAsync(pipe, process, timeout.Token);
            await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            WorkerProcessStartup.CloseDiagnostics(process);
        }
    }

    [Fact]    public async Task ChildExitFailsBeforeConnectTimeoutAndCarriesDiagnostic()
    {
        var commandProcessor =
            Environment.GetEnvironmentVariable("ComSpec");
        Assert.False(string.IsNullOrWhiteSpace(commandProcessor));

        var pipeName =
            $"comtool-v2-startup-test-{Environment.ProcessId}-{Guid.NewGuid():N}";
        await using var pipe = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = commandProcessor!,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList =
                {
                    "/d",
                    "/s",
                    "/c",
                    "echo synthetic-worker-startup-error 1>&2 & exit /b 7"
                }
            });
        Assert.NotNull(process);

        var clock = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromSeconds(10));
        var ex = await Assert.ThrowsAsync<
            WorkerExitedBeforeHandshakeException>(
            () => WorkerProcessStartup.WaitForConnectionOrExitAsync(
                pipe,
                process!,
                timeout.Token));

        Assert.Equal(7, ex.ExitCode);
        Assert.Contains(
            "synthetic-worker-startup-error",
            ex.Diagnostic);
        Assert.True(
            clock.Elapsed < TimeSpan.FromSeconds(3),
            $"Worker exit was not detected promptly: {clock.Elapsed}.");
    }
}