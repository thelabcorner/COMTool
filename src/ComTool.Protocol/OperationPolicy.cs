using System.Text.Json.Serialization;

namespace ComTool.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OperationPolicy(
    int? WorkerWatchdogMs = null,
    string? LeaseId = null,
    int? RetryBudgetMs = null)
{
    public const int MinWorkerWatchdogMs = 100;
    public const int MaxWorkerWatchdogMs = 3_600_000;

    /// <summary>
    /// Shared operation allowance for failed retryable COM attempts and backoff.
    /// Mutations may retry only certified pre-execution rejection; read-only
    /// helpers may also retry transient transport failures. Zero permits initial
    /// calls but no retries. Successful calls do not consume this allowance.
    /// The independent worker watchdog bounds execution itself.
    /// </summary>
    public const int MinRetryBudgetMs = 0;
    public const int MaxRetryBudgetMs = 3_600_000;
    public const int DefaultRetryBudgetMs = 2_000;

    public static bool IsValidRetryBudget(int value) =>
        value is >= MinRetryBudgetMs and <= MaxRetryBudgetMs;
}
