using System.IO.Pipes;
using ComTool.Protocol;
using ComTool.Transport.Pipe;

namespace ComTool.Runtime.Ipc;

public sealed class RuntimePipeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly LengthPrefixedFramedStream _framed;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;
    private int _faulted;

    private RuntimePipeClient(
        NamedPipeClientStream pipe,
        LengthPrefixedFramedStream framed)
    {
        _pipe = pipe;
        _framed = framed;
    }

    public static async Task<RuntimePipeClient> ConnectAsync(
        string? pipeName = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            RuntimeEndpoint.ResolvePipeName(pipeName),
            PipeDirection.InOut,
            PipeOptions.Asynchronous);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            connectCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));

            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            return new RuntimePipeClient(
                pipe,
                new LengthPrefixedFramedStream(pipe, leaveOpen: true));
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfUnavailable();

        ProtocolJson.ValidateRequest(request);
        var payload = ProtocolJson.SerializeUtf8(request);
        if (payload.Length > _framed.MaxFrameBytes)
            throw new InvalidDataException("Runtime request exceeds the maximum frame size.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var dispatchBegan = false;
        try
        {
            // A previous holder may have faulted the ordered connection while
            // this request was queued. Recheck before writing any bytes.
            ThrowIfUnavailable();
            using var operationCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } operationTimeout)
                operationCts.CancelAfter(operationTimeout);

            operationCts.Token.ThrowIfCancellationRequested();
            dispatchBegan = true;
            await _framed
                .WriteAsync(
                    payload,
                    operationCts.Token)
                .ConfigureAwait(false);

            using var responseFrame = await _framed
                .ReadAsync(operationCts.Token)
                .ConfigureAwait(false);

            var result = ProtocolJson.DeserializeResult(responseFrame.Span);

            if (result.ProtocolVersion != ProtocolVersion.Current ||
                !string.Equals(result.Id, request.Id, StringComparison.Ordinal) ||
                !string.Equals(
                    result.Operation,
                    request.Operation,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "Runtime response correlation/version check failed.");
            }

            return result;
        }
        catch (Exception ex) when (dispatchBegan)
        {
            // An interrupted ordered stream can still contain an old response
            // or partial frame. It cannot safely carry another request.
            Volatile.Write(ref _faulted, 1);
            throw new RuntimeRequestInterruptedException(
                request,
                ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Close the pipe to interrupt any active operation. Do not dispose the
        // managed-only semaphore while a queued/active caller may release it.
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _framed.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _faulted) != 0)
            throw new InvalidOperationException("Runtime pipe is faulted after an interrupted request; connect a new client before submitting another request.");
    }
}
