using ComTool.Protocol;

namespace ComTool.Runtime.Ipc;

/// <summary>
/// A bounded idle pool of single-flight <see cref="RuntimePipeClient"/>
/// connections.
///
/// RuntimePipeClient deliberately serializes one request/response stream because
/// a single named-pipe connection is ordered. This pool preserves that simple
/// correlation model while allowing independent in-flight operations to use
/// independent server connections. That is required for out-of-band control
/// operations (for example host-generation termination) to remain reachable
/// while another runtime request is blocked.
/// </summary>
public sealed class RuntimePipeClientPool : IAsyncDisposable
{
    public const int DefaultMaxIdleClients = 32;

    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly int _maxIdleClients;
    private readonly bool _selfHeal;
    // Lock only ownership bookkeeping, never connection I/O or disposal.
    private readonly object _idleGate = new();
    private readonly Stack<RuntimePipeClient> _idle = new();
    private long _generation;
    private bool _disposed;

    private RuntimePipeClientPool(
        string pipeName,
        TimeSpan connectTimeout,
        int maxIdleClients,
        bool selfHeal,
        RuntimePipeClient initialClient)
    {
        _pipeName = pipeName;
        _connectTimeout = connectTimeout;
        _maxIdleClients = maxIdleClients;
        _selfHeal = selfHeal;
        _idle.Push(initialClient);
    }

    public static async Task<RuntimePipeClientPool> ConnectAsync(
        string? pipeName = null,
        TimeSpan? connectTimeout = null,
        int maxIdleClients = DefaultMaxIdleClients,
        bool selfHeal = true,
        CancellationToken cancellationToken = default)
    {
        if (maxIdleClients is < 1 or > 1024)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxIdleClients),
                "Idle client limit must be between 1 and 1024.");
        }

        var resolvedPipe =
            RuntimeEndpoint.ResolvePipeName(pipeName);
        var resolvedTimeout =
            connectTimeout ?? TimeSpan.FromSeconds(5);

        if (resolvedTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(connectTimeout),
                "Connect timeout must be positive.");
        }

        var initialClient =
            await RuntimePipeClient
                .ConnectAsync(
                    resolvedPipe,
                    resolvedTimeout,
                    cancellationToken)
                .ConfigureAwait(false);

        return new RuntimePipeClientPool(
            resolvedPipe,
            resolvedTimeout,
            maxIdleClients,
            selfHeal,
            initialClient);
    }

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        RuntimePipeClient? client;
        long generation;
        lock (_idleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            _idle.TryPop(out client);
        }

        try
        {
            if (client is null)
            {
                client = await RuntimePipeClient
                    .ConnectAsync(
                        _pipeName,
                        _connectTimeout,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var result = await client
                .ExecuteAsync(
                    request,
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);

            if (TryReturn(client, generation))
            {
                client = null;
            }

            return result;
        }
        catch (RuntimeRequestInterruptedException) when (_selfHeal)
        {
            // The active request remains ambiguous and is never replayed.
            // Drop every idle handle from the same runtime generation so the
            // next independent request connects fresh instead of walking a
            // pool full of broken pipes one failure at a time.
            await InvalidateIdleAsync(generation).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (client is not null)
            {
                await client
                    .DisposeAsync()
                    .ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        RuntimePipeClient[] retired;
        lock (_idleGate)
        {
            if (_disposed) return;
            _disposed = true;
            retired = _idle.ToArray();
            _idle.Clear();
        }

        foreach (var client in retired)
            await client.DisposeAsync().ConfigureAwait(false);
    }

    private bool TryReturn(RuntimePipeClient client, long generation)
    {
        lock (_idleGate)
        {
            if (_disposed || generation != _generation ||
                _idle.Count >= _maxIdleClients)
                return false;

            _idle.Push(client);
            return true;
        }
    }

    private async Task InvalidateIdleAsync(long generation)
    {
        RuntimePipeClient[] retired;
        lock (_idleGate)
        {
            // A late failure from an already retired generation must not
            // invalidate fresh connections established after its replacement.
            if (_disposed || generation != _generation) return;
            _generation++;
            retired = _idle.ToArray();
            _idle.Clear();
        }

        foreach (var client in retired)
            await client.DisposeAsync().ConfigureAwait(false);
    }
}
