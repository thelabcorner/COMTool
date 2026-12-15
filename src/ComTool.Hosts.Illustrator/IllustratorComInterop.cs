using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using ComTool.Hosts.Abstractions;
using ComTool.Protocol;

namespace ComTool.Hosts.Illustrator;

internal static class IllustratorComInterop
{
    public const string ProgId = "Illustrator.Application";

    private const int RpcECallRejected = unchecked((int)0x80010001);
    private const int RpcEServerCallRetryLater = unchecked((int)0x8001010A);
    private const int RpcSCallFailed = unchecked((int)0x800706BE);
    private const int RpcSServerUnavailable = unchecked((int)0x800706BA);

    private static readonly AsyncLocal<RetryAllowance?> RequestRetryBudget = new();

    /// <summary>
    /// One shared allowance for time spent in rejected/failed retryable attempts
    /// and backoff across the serialized operation. Successful calls do not
    /// consume it; the independent worker watchdog bounds execution itself.
    /// </summary>
    internal static IDisposable PushRetryBudget(int? retryBudgetMs)
    {
        var milliseconds = retryBudgetMs ?? OperationPolicy.DefaultRetryBudgetMs;
        if (!OperationPolicy.IsValidRetryBudget(milliseconds))
            throw new ArgumentOutOfRangeException(nameof(retryBudgetMs));

        var previous = RequestRetryBudget.Value;
        RequestRetryBudget.Value = new RetryAllowance(TimeSpan.FromMilliseconds(milliseconds));
        return new RetryBudgetScope(previous);
    }

    private sealed class RetryAllowance(TimeSpan budget)
    {
        public TimeSpan Remaining { get; private set; } = budget;
        public void Charge(TimeSpan elapsed) =>
            Remaining = elapsed >= Remaining ? TimeSpan.Zero : Remaining - elapsed;
    }

    private sealed class RetryBudgetScope(RetryAllowance? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                RequestRetryBudget.Value = previous;
        }
    }

    private struct RetryWindow
    {
        private readonly RetryAllowance? _shared = RequestRetryBudget.Value;
        private TimeSpan _localRemaining;
        private readonly TimeSpan _initial;
        private TimeSpan _delay = TimeSpan.FromMilliseconds(25);
        private TimeSpan _spent;
        public int Attempts { get; private set; }
        private TimeSpan Remaining => _shared is not null && _shared.Remaining < _localRemaining
            ? _shared.Remaining : _localRemaining;

        public RetryWindow(TimeSpan? explicitBudget)
        {
            var budget = explicitBudget ?? TimeSpan.FromMilliseconds(OperationPolicy.DefaultRetryBudgetMs);
            if (explicitBudget is null && _shared is not null)
                budget = _shared.Remaining;
            if (budget < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(explicitBudget));
            _localRemaining = budget;
            _initial = Remaining;
        }

        public long BeginAttempt()
        {
            Attempts++;
            return System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private void Charge(long since)
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(since);
            _spent += elapsed;
            _localRemaining = elapsed >= _localRemaining ? TimeSpan.Zero : _localRemaining - elapsed;
            _shared?.Charge(elapsed);
        }

        public bool TryBackoff(long attemptStarted)
        {
            Charge(attemptStarted);
            // Do not sleep out the remainder and then dispatch beyond the budget.
            if (Remaining <= _delay) return false;
            var since = System.Diagnostics.Stopwatch.GetTimestamp();
            Thread.Sleep(_delay);
            Charge(since);
            _delay = TimeSpan.FromMilliseconds(Math.Min(_delay.TotalMilliseconds * 2, 250));
            return Remaining > TimeSpan.Zero;
        }

        public IReadOnlyList<EvidenceItem> Evidence(string stage) =>
        [
            new("com_retry", System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                stage,
                attempts = Attempts,
                budgetMs = _initial.TotalMilliseconds,
                spentMs = _spent.TotalMilliseconds,
                remainingMs = Remaining.TotalMilliseconds
            }))
        ];
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid lpclsid);

    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int GetActiveObject(
        ref Guid rclsid,
        IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    public static object AttachActive()
    {
        EnsureSta();

        var clsidHr = CLSIDFromProgID(ProgId, out var clsid);
        Marshal.ThrowExceptionForHR(clsidHr);

        var activeHr = GetActiveObject(ref clsid, IntPtr.Zero, out var instance);
        Marshal.ThrowExceptionForHR(activeHr);
        return instance;
    }

    public static object Activate(string progId)
    {
        EnsureSta();
        ArgumentException.ThrowIfNullOrWhiteSpace(progId);

        var type = Type.GetTypeFromProgID(
            progId,
            throwOnError: true)
            ?? throw new COMException(
                $"COM ProgID '{progId}' did not resolve to a registered class.");

        return Activator.CreateInstance(type)
            ?? throw new COMException(
                $"COM activation for '{progId}' returned null.");
    }

    public static void EnsureSta()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Adobe COM automation is Windows-only.");

        var apartment = Thread.CurrentThread.GetApartmentState();
        if (apartment != ApartmentState.STA)
        {
            throw new HostAdapterException(
                "invalid_com_apartment",
                $"Illustrator COM worker requires STA; current apartment is {apartment}.",
                retryable: false,
                ExecutionState.NotStarted);
        }
    }

    public static string ExecuteJavaScript(
        object application,
        string source,
        int executionMode,
        TimeSpan? rejectionRetryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(source);
        EnsureSta();

        var value = DispatchMutation(
            () => InvokeDoJavaScriptOnce(application, source, executionMode),
            rejectionRetryBudget, "script_dispatch");

        // The host accepted the call. A conversion failure is never grounds
        // for dispatching the script again, even if its HRESULT is rejected.
        try
        {
            return value as string
                ?? Convert.ToString(value, CultureInfo.InvariantCulture)
                ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new HostAdapterException(
                "script_result_conversion_failed",
                "Illustrator accepted the script but its return value could not be converted.",
                retryable: false, ExecutionState.Ambiguous, ex.HResult, ex,
                [new EvidenceItem("com_dispatch", System.Text.Json.JsonSerializer.SerializeToElement(
                    new { stage = "script_result_conversion", accepted = true }))]);
        }
    }

    public static object? ReadProperty(
        object target,
        string property,
        TimeSpan? retryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        EnsureSta();

        return RetryRead(
            () => InvokePropertyGetOnce(target, property),
            retryBudget);
    }

    public static T RetryRead<T>(
        Func<T> operation,
        TimeSpan? retryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var window = new RetryWindow(retryBudget);
        var sawTransportFailure = false;
        while (true)
        {
            var attempt = window.BeginAttempt();
            try { return operation(); }
            catch (COMException ex) when (IsRetryableBusy(ex.HResult))
            {
                sawTransportFailure |= !IsDefinitelyRejectedBeforeExecution(ex.HResult);
                if (window.TryBackoff(attempt)) continue;
                var rejected = !sawTransportFailure;
                throw new HostAdapterException(
                    rejected ? "host_busy" : "host_read_transport_failed",
                    ex.Message, retryable: rejected,
                    rejected ? ExecutionState.NotStarted : ExecutionState.Started,
                    ex.HResult, ex, window.Evidence("read"));
            }
            catch (COMException ex)
            {
                throw new HostAdapterException(Classify(ex.HResult), ex.Message,
                    retryable: false, ExecutionState.Started, ex.HResult, ex,
                    window.Evidence("read"));
            }
        }
    }

    public static object? InvokeMutationMethod(
        object target,
        string method,
        object?[] args,
        TimeSpan? rejectionRetryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        ArgumentNullException.ThrowIfNull(args);
        EnsureSta();
        return DispatchMutation(() => InvokeMethodOnce(target, method, args),
            rejectionRetryBudget, "method_dispatch");
    }

    /// <summary>Retry only certified pre-dispatch rejection; never replay accepted puts.</summary>
    public static void PutMutationProperty(
        object target,
        string property,
        object? value,
        TimeSpan? rejectionRetryBudget = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(property);
        EnsureSta();
        DispatchMutation<object?>(() =>
        {
            InvokePropertyPutOnce(target, property, value);
            return null;
        }, rejectionRetryBudget, "property_dispatch");
    }

    private static T DispatchMutation<T>(Func<T> operation, TimeSpan? budget, string stage)
    {
        var window = new RetryWindow(budget);
        while (true)
        {
            var attempt = window.BeginAttempt();
            try { return operation(); }
            catch (COMException ex) when (IsDefinitelyRejectedBeforeExecution(ex.HResult))
            {
                if (window.TryBackoff(attempt)) continue;
                throw new HostAdapterException("host_busy", ex.Message, retryable: true,
                    ExecutionState.NotStarted, ex.HResult, ex, window.Evidence(stage));
            }
            catch (COMException ex)
            {
                throw new HostAdapterException(Classify(ex.HResult), ex.Message,
                    retryable: false, ExecutionState.Ambiguous, ex.HResult, ex, window.Evidence(stage));
            }
            catch (TargetInvocationException ex)
            {
                // Reflection entered the target method. A managed exception from
                // inside it is not a signature mismatch or a safe replay signal.
                throw new HostAdapterException("com_dispatch_failed", ex.Message,
                    retryable: false, ExecutionState.Ambiguous,
                    ex.InnerException?.HResult ?? ex.HResult, ex, window.Evidence(stage));
            }
            catch (Exception ex) when (ex is MissingMemberException or TargetException or
                TargetParameterCountException or ArgumentException)
            {
                throw new HostAdapterException("com_signature_mismatch", ex.Message,
                    retryable: false, ExecutionState.NotStarted, ex.HResult, ex, window.Evidence(stage));
            }
        }
    }

    public static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value))
            return;

        try
        {
            Marshal.FinalReleaseComObject(value);
        }
        catch
        {
            // Worker teardown owns final recovery. Release failure is not proof
            // that the host target itself is inconsistent.
        }
    }

    private static object? InvokeDoJavaScriptOnce(
        object application,
        string source,
        int executionMode)
    {
        try
        {
            return application
                .GetType()
                .InvokeMember(
                    "DoJavaScript",
                    BindingFlags.InvokeMethod |
                    BindingFlags.OptionalParamBinding,
                    binder: null,
                    target: application,
                    args:
                    [
                        source,
                        Type.Missing,
                        executionMode
                    ],
                    modifiers: null,
                    culture: CultureInfo.InvariantCulture,
                    namedParameters: null);
        }
        catch (TargetInvocationException ex)
            when (ex.InnerException is COMException comException)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(comException)
                .Throw();

            throw;
        }
    }

    private static object? InvokePropertyGetOnce(
        object target,
        string property)
    {
        try
        {
            return target
                .GetType()
                .InvokeMember(
                    property,
                    BindingFlags.GetProperty |
                    BindingFlags.OptionalParamBinding,
                    binder: null,
                    target,
                    args: [],
                    modifiers: null,
                    culture: CultureInfo.InvariantCulture,
                    namedParameters: null);
        }
        catch (TargetInvocationException ex)
            when (ex.InnerException is COMException comException)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(comException)
                .Throw();

            throw;
        }
    }

    private static object? InvokeMethodOnce(
        object target,
        string method,
        object?[] args)
    {
        try
        {
            return target
                .GetType()
                .InvokeMember(
                    method,
                    BindingFlags.InvokeMethod |
                    BindingFlags.OptionalParamBinding,
                    binder: null,
                    target,
                    args,
                    modifiers: null,
                    culture: CultureInfo.InvariantCulture,
                    namedParameters: null);
        }
        catch (TargetInvocationException ex)
            when (ex.InnerException is COMException comException)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(comException)
                .Throw();

            throw;
        }
    }

    private static void InvokePropertyPutOnce(
        object target,
        string property,
        object? value)
    {
        try
        {
            target.GetType().InvokeMember(
                property,
                BindingFlags.SetProperty |
                BindingFlags.OptionalParamBinding,
                binder: null,
                target,
                [value],
                modifiers: null,
                culture: CultureInfo.InvariantCulture,
                namedParameters: null);
        }
        catch (TargetInvocationException ex)
            when (ex.InnerException is COMException comException)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(comException)
                .Throw();

            throw;
        }
    }

    private static bool IsDefinitelyRejectedBeforeExecution(int hresult) =>
        hresult is RpcECallRejected or RpcEServerCallRetryLater;

    private static bool IsRetryableBusy(int hresult) =>
        hresult is RpcECallRejected or
            RpcEServerCallRetryLater or
            RpcSCallFailed or
            RpcSServerUnavailable;

    private static string Classify(int hresult) =>
        hresult switch
        {
            unchecked((int)0x80010105) => "host_server_fault",
            _ => "com_failure"
        };
}
