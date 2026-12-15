using System.Runtime.InteropServices;
using System.Text.Json;
using ComTool.Hosts.Abstractions;
using ComTool.Protocol;

namespace ComTool.Hosts.Illustrator.Tests;

public sealed class IllustratorRetryBudgetTests
{
    private const int RpcECallRejected = unchecked((int)0x80010001);

    [Fact]
    public void ZeroBudgetAttemptsRejectedComCallExactlyOnceAndDoesNotLeak()
    {
        RunSta(() =>
        {
            var identity = Identity();
            var remainingRejects = 1;
            var attempts = 0;
            var session = new IllustratorSession(
                identity,
                new object(),
                (_, _, _) => IllustratorComInterop.RetryRead(
                    () =>
                    {
                        attempts++;
                        if (remainingRejects > 0)
                        {
                            remainingRejects--;
                            throw new COMException(
                                "Illustrator is busy.",
                                RpcECallRejected);
                        }

                        return """{"ok":true,"result":42}""";
                    }));

            try
            {
                var zeroBudget = session.ExecuteAsync(
                        ScriptRequest(
                            identity,
                            "retry-zero",
                            retryBudgetMs: 0))
                    .GetAwaiter()
                    .GetResult();

                Assert.False(zeroBudget.Ok);
                Assert.Equal(OperationStatus.HostBusy, zeroBudget.Status);
                Assert.Equal("host_busy", zeroBudget.Error?.Kind);
                Assert.Equal(
                    ExecutionState.NotStarted,
                    zeroBudget.Error?.Execution);
                Assert.Equal(1, attempts);

                remainingRejects = 1;
                var defaultBudget = session.ExecuteAsync(
                        ScriptRequest(identity, "retry-default"))
                    .GetAwaiter()
                    .GetResult();

                Assert.True(defaultBudget.Ok, defaultBudget.Error?.Message);
                Assert.Equal(OperationStatus.Completed, defaultBudget.Status);
                Assert.Equal(3, attempts);
                Assert.Equal(
                    42,
                    defaultBudget.Result!.Value!.Value.GetInt32());
            }
            finally
            {
                session.DisposeAsync()
                    .GetAwaiter()
                    .GetResult();
            }

            return true;
        });
    }

    [Fact]
    public void DirectSessionRejectsOutOfRangeRetryBudgetBeforeCom()
    {
        RunSta(() =>
        {
            var identity = Identity();
            var calls = 0;
            var session = new IllustratorSession(
                identity,
                new object(),
                (_, _, _) =>
                {
                    calls++;
                    return """{"ok":true,"result":42}""";
                });

            try
            {
                var result = session.ExecuteAsync(
                        ScriptRequest(
                            identity,
                            "retry-invalid",
                            retryBudgetMs:
                                OperationPolicy.MaxRetryBudgetMs + 1))
                    .GetAwaiter()
                    .GetResult();

                Assert.False(result.Ok);
                Assert.Equal(
                    OperationStatus.InvalidRequest,
                    result.Status);
                Assert.Equal(
                    "invalid_retry_budget",
                    result.Error?.Kind);
                Assert.Equal(0, calls);
            }
            finally
            {
                session.DisposeAsync()
                    .GetAwaiter()
                    .GetResult();
            }

            return true;
        });
    }

    [Fact]
    public void ExhaustedScopeCannotBeReplenishedByAnotherHelperOrExplicitOverride()
    {
        RunSta(() =>
        {
            using var scope = IllustratorComInterop.PushRetryBudget(10);
            var attempts = 0;
            var first = Assert.Throws<HostAdapterException>(() => IllustratorComInterop.RetryRead<int>(() =>
            {
                attempts++;
                Thread.Sleep(30);
                throw new COMException("busy", RpcECallRejected);
            }));
            Assert.Equal(1, attempts);
            var second = Assert.Throws<HostAdapterException>(() => IllustratorComInterop.RetryRead<int>(() =>
            {
                attempts++;
                throw new COMException("busy", RpcECallRejected);
            }, TimeSpan.FromSeconds(10)));
            Assert.Equal(2, attempts);
            Assert.Equal("host_busy", second.Kind);
            Assert.Equal(0, Assert.Single(second.Evidence!).Value.GetProperty("budgetMs").GetDouble());
            Assert.Equal(1, Assert.Single(first.Evidence!).Value.GetProperty("attempts").GetInt32());
            return true;
        });
    }

    [Fact]
    public void SuccessfulCallsDoNotSpendRetryAllowance()
    {
        RunSta(() =>
        {
            using var scope = IllustratorComInterop.PushRetryBudget(1000);
            Assert.Equal(42, IllustratorComInterop.RetryRead(() => { Thread.Sleep(25); return 42; }));
            var failure = Assert.Throws<HostAdapterException>(() =>
                IllustratorComInterop.RetryRead<int>(() => throw new COMException("busy", RpcECallRejected), TimeSpan.Zero));
            Assert.Equal(0, Assert.Single(failure.Evidence!).Value.GetProperty("budgetMs").GetDouble());
            var calls = 0;
            Assert.Equal(42, IllustratorComInterop.RetryRead(() =>
            {
                if (++calls == 1) throw new COMException("busy", RpcECallRejected);
                return 42;
            }));
            Assert.Equal(2, calls);
            return true;
        });
    }

    [Fact]
    public void AcceptedScriptConversionFailureCannotReplayScript()
    {
        RunSta(() =>
        {
            var app = new ConversionFaultApplication();
            var error = Assert.Throws<HostAdapterException>(() =>
                IllustratorComInterop.ExecuteJavaScript(app, "6*7", 1));
            Assert.Equal(1, app.Calls);
            Assert.Equal("script_result_conversion_failed", error.Kind);
            Assert.Equal(ExecutionState.Ambiguous, error.Execution);
            Assert.False(error.Retryable);
            return true;
        });
    }

    [Fact]
    public void ReadTransportFailureIsNotMisreportedAsHostBusy()
    {
        var error = Assert.Throws<HostAdapterException>(() =>
            IllustratorComInterop.RetryRead<int>(() => throw new COMException("RPC lost",
                unchecked((int)0x800706BE)), TimeSpan.Zero));
        Assert.Equal("host_read_transport_failed", error.Kind);
        Assert.False(error.Retryable);
        Assert.Equal(ExecutionState.Started, error.Execution);
    }

    [Fact]
    public void ManagedExceptionAfterMethodEntryIsAmbiguousAndNeverRetried()
    {
        RunSta(() =>
        {
            var target = new ConversionFaultApplication();
            var error = Assert.Throws<HostAdapterException>(() =>
                IllustratorComInterop.InvokeMutationMethod(target, "Mutate", []));
            Assert.Equal(1, target.Calls);
            Assert.Equal("com_dispatch_failed", error.Kind);
            Assert.Equal(ExecutionState.Ambiguous, error.Execution);
            Assert.False(error.Retryable);
            return true;
        });
    }

    public sealed class ConversionFaultApplication
    {
        public int Calls { get; private set; }
        public void Mutate()
        {
            Calls++;
            throw new ArgumentException("failure from inside mutation");
        }
        public object DoJavaScript(string source, [Optional] object args, int mode)
        {
            Calls++;
            return new ConversionFaultValue();
        }
    }

    private sealed class ConversionFaultValue
    {
        public override string ToString() => throw new COMException("busy during conversion", RpcECallRejected);
    }

    private static OperationRequest ScriptRequest(
        HostTargetIdentity identity,
        string id,
        int? retryBudgetMs = null)
    {
        using var input = JsonDocument.Parse(
            """
            {
              "kind":"expression",
              "source":"6*7",
              "effects":"unknown"
            }
            """);

        return new OperationRequest
        {
            ProtocolVersion = ProtocolVersion.Current,
            Id = id,
            Target = new TargetRef(
                identity.Host,
                identity.TargetId,
                Generation: 0),
            Operation = "script.eval",
            Input = input.RootElement.Clone(),
            Policy = retryBudgetMs is null
                ? null
                : new OperationPolicy(
                    RetryBudgetMs: retryBudgetMs)
        };
    }

    private static HostTargetIdentity Identity() =>
        new()
        {
            Host = IllustratorAdapter.HostName,
            ProcessId = 4242,
            ProcessStartedAt =
                DateTimeOffset.Parse("2026-09-27T12:00:00Z"),
            ExecutablePath = @"C:\Adobe\Illustrator.exe",
            HostVersion = "30.6.0",
            AdapterVersion = IllustratorAdapter.CurrentAdapterVersion,
            EndpointIdentity = IllustratorComInterop.ProgId
        };

    private static T RunSta<T>(Func<T> action)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure =
            null;
        T? result = default;
        var completed = false;

        var thread = new Thread(() =>
        {
            try
            {
                result = action();
                completed = true;
            }
            catch (Exception ex)
            {
                failure =
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo
                        .Capture(ex);
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("STA test thread did not finish.");

        failure?.Throw();
        if (!completed)
        {
            throw new InvalidOperationException(
                "STA test function did not complete.");
        }

        return result!;
    }

}
