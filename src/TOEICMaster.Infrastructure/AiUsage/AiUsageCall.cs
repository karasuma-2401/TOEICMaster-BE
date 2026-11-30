using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.AiUsage;

internal sealed class AiUsageCall(IAiUsageLogger? logger, TimeProvider clock, AiProvider provider,
    AiUsageFeature feature, string model, Guid? attemptId, Guid? userId)
{
    private readonly long started = clock.GetTimestamp();
    private AiUsageStatus status = AiUsageStatus.Failed;
    private string? failureCode = "PROVIDER_ERROR";

    public GeminiUsageMetadata Tokens { get; set; }
    public decimal? BilledAudioSeconds { get; set; }

    public void Succeed()
    {
        status = AiUsageStatus.Succeeded;
        failureCode = null;
    }

    public void Fail(string code, bool retry)
    {
        status = retry ? AiUsageStatus.Retried : AiUsageStatus.Failed;
        failureCode = code;
    }

    public Task LogAsync(CancellationToken cancellationToken)
    {
        var latency = (int)Math.Clamp(clock.GetElapsedTime(started).TotalMilliseconds, 0, int.MaxValue);
        return (logger ?? NullAiUsageLogger.Instance).LogAsync(new AiUsageRecord(provider, feature, model,
            Tokens.InputTokens, Tokens.OutputTokens, Tokens.TotalTokens, BilledAudioSeconds, status, failureCode,
            latency, attemptId, userId, BilledAudioSeconds.HasValue || Tokens.InputTokens.HasValue ||
                Tokens.OutputTokens.HasValue || Tokens.TotalTokens.HasValue), cancellationToken);
    }
}
