using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Application.AiUsage;

public sealed record AiUsageRecord(AiProvider Provider, AiUsageFeature Feature, string Model,
    int? InputTokens, int? OutputTokens, int? TotalTokens, decimal? AudioDurationSeconds,
    AiUsageStatus Status, string? FailureCode, int LatencyMs, Guid? AttemptId, Guid? UserId,
    bool IsBillable = true);

public interface IAiUsageLogger
{
    Task LogAsync(AiUsageRecord record, CancellationToken cancellationToken = default);
}

public interface IAiCostEstimator
{
    decimal EstimateCostUsd(AiProvider provider, AiUsageFeature feature, string model,
        int? inputTokens, int? outputTokens, decimal? audioDurationSeconds, bool isBillable);
}

public sealed class NullAiUsageLogger : IAiUsageLogger
{
    public static NullAiUsageLogger Instance { get; } = new();

    public Task LogAsync(AiUsageRecord record, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
