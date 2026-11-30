using TOEICMaster.Application.AiUsage;

namespace TOEICMaster.Tests.TestDoubles;

internal sealed class RecordingAiUsageLogger : IAiUsageLogger
{
    public List<AiUsageRecord> Records { get; } = [];

    public Task LogAsync(AiUsageRecord record, CancellationToken cancellationToken = default)
    {
        Records.Add(record);
        return Task.CompletedTask;
    }
}
