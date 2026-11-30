namespace TOEICMaster.Domain.Entities;

public enum AiProvider { Gemini, AzureSpeech }
public enum AiUsageFeature { WritingEvaluation, SpeakingSpeech, SpeakingLanguage, Pronunciation }
public enum AiUsageStatus { Succeeded, Retried, Failed }

public sealed class AiUsageLog
{
    public Guid Id { get; init; }
    public AiProvider Provider { get; init; }
    public AiUsageFeature Feature { get; init; }
    public required string Model { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? TotalTokens { get; init; }
    public decimal? AudioDurationSeconds { get; init; }
    public decimal EstimatedCostUsd { get; init; }
    public AiUsageStatus Status { get; init; }
    public string? FailureCode { get; init; }
    public int LatencyMs { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid? UserId { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
}
