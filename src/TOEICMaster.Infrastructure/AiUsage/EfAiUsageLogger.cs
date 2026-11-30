using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;

namespace TOEICMaster.Infrastructure.AiUsage;

public sealed partial class EfAiUsageLogger(IServiceScopeFactory scopeFactory, IAiCostEstimator estimator,
    TimeProvider timeProvider, ILogger<EfAiUsageLogger> logger) : IAiUsageLogger
{
    public async Task LogAsync(AiUsageRecord record, CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider);
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
            db.AiUsageLogs.Add(new AiUsageLog
            {
                Id = Guid.NewGuid(),
                Provider = record.Provider,
                Feature = record.Feature,
                Model = record.Model,
                InputTokens = record.InputTokens,
                OutputTokens = record.OutputTokens,
                TotalTokens = record.TotalTokens,
                AudioDurationSeconds = record.IsBillable ? record.AudioDurationSeconds : null,
                EstimatedCostUsd = estimator.EstimateCostUsd(record.Provider, record.Feature, record.Model,
                    record.InputTokens, record.OutputTokens, record.AudioDurationSeconds, record.IsBillable),
                Status = record.Status,
                FailureCode = record.FailureCode,
                LatencyMs = record.LatencyMs,
                AttemptId = record.AttemptId,
                UserId = record.UserId,
                CreatedAtUtc = timeProvider.GetUtcNow()
            });
            await db.SaveChangesAsync(deadline.Token);
        }
        catch (Exception exception)
        {
            LogPersistenceFailure(logger, record.Provider, record.Feature, exception.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist AI usage for {Provider}/{Feature} ({ErrorType}).")]
    private static partial void LogPersistenceFailure(ILogger logger, AiProvider provider, AiUsageFeature feature, string errorType);
}
