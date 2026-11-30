using FluentValidation;
using MediatR;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Application.AiUsage;

public sealed record AdminAiCostFilters(DateTimeOffset? FromUtc, DateTimeOffset? ToUtc,
    AiProvider? Provider, AiUsageFeature? Feature)
{
    public AdminAiCostRange Resolve(TimeProvider timeProvider)
    {
        var to = (ToUtc ?? timeProvider.GetUtcNow()).ToUniversalTime();
        var from = FromUtc?.ToUniversalTime() ?? to.AddTicks(-Math.Min(to.Ticks, TimeSpan.FromDays(30).Ticks));
        return new AdminAiCostRange(from, to, Provider, Feature);
    }
}

public sealed record AdminAiCostRange(DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    AiProvider? Provider, AiUsageFeature? Feature);

public sealed record GetAdminAiCostSummaryQuery(AdminAiCostFilters Filters) : IRequest<AdminAiCostSummaryDto>;

public sealed record GetAdminAiCostDailyTrendQuery(AdminAiCostFilters Filters) : IRequest<AdminAiCostDailyTrendDto>;

public sealed record GetAdminAiUsageLogsQuery(AdminAiCostFilters Filters, AiUsageStatus? Status, string? Model,
    Guid? UserId, Guid? AttemptId, int Page = 1, int PageSize = 20) : IRequest<AdminAiUsageLogPageDto>;

public sealed record AdminAiCostSummaryDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    decimal TotalEstimatedCostUsd, decimal GeminiCostUsd, decimal AzureSpeechCostUsd,
    long GeminiInputTokens, long GeminiOutputTokens, long GeminiTotalTokens, decimal AzureAudioSeconds,
    decimal AzureAudioMinutes, int TotalCalls, int SucceededCalls, int RetriedCalls, int FailedCalls,
    decimal FailureRetryRate, decimal AverageLatencyMs, IReadOnlyList<AdminAiFeatureBreakdownDto> FeatureBreakdown);

public sealed record AdminAiFeatureBreakdownDto(AiUsageFeature Feature, AiProvider Provider, int TotalCalls,
    int SucceededCalls, int RetriedCalls, int FailedCalls, long InputTokens, long OutputTokens, long TotalTokens,
    decimal AudioSeconds, decimal EstimatedCostUsd);

public sealed record AdminAiCostDailyTrendDto(DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    IReadOnlyList<AdminAiCostDailyPointDto> Points);

public sealed record AdminAiCostDailyPointDto(DateOnly Date, decimal TotalEstimatedCostUsd, decimal GeminiCostUsd,
    decimal AzureSpeechCostUsd, long GeminiTotalTokens, decimal AzureAudioMinutes, int TotalCalls,
    int FailedOrRetriedCalls);

public sealed record AdminAiUsageLogPageDto(IReadOnlyList<AdminAiUsageLogItemDto> Items, int Page, int PageSize,
    int TotalItems, int TotalPages);

public sealed record AdminAiUsageLogItemDto(Guid Id, AiProvider Provider, AiUsageFeature Feature, string Model,
    int? InputTokens, int? OutputTokens, int? TotalTokens, decimal? AudioDurationSeconds, decimal EstimatedCostUsd,
    AiUsageStatus Status, string? FailureCode, int LatencyMs, Guid? AttemptId, Guid? UserId, string? UserEmail,
    DateTimeOffset CreatedAtUtc);

public interface IAdminAiCostReader
{
    Task<AdminAiCostSummaryDto> GetSummaryAsync(AdminAiCostRange range, CancellationToken cancellationToken);
    Task<AdminAiCostDailyTrendDto> GetDailyTrendAsync(AdminAiCostRange range, CancellationToken cancellationToken);
    Task<AdminAiUsageLogPageDto> GetLogsAsync(AdminAiCostRange range, GetAdminAiUsageLogsQuery query,
        CancellationToken cancellationToken);
}

public sealed class AdminAiCostQueryHandler(IAdminAiCostReader reader, TimeProvider timeProvider) :
    IRequestHandler<GetAdminAiCostSummaryQuery, AdminAiCostSummaryDto>,
    IRequestHandler<GetAdminAiCostDailyTrendQuery, AdminAiCostDailyTrendDto>,
    IRequestHandler<GetAdminAiUsageLogsQuery, AdminAiUsageLogPageDto>
{
    public Task<AdminAiCostSummaryDto> Handle(GetAdminAiCostSummaryQuery request, CancellationToken cancellationToken) =>
        reader.GetSummaryAsync(request.Filters.Resolve(timeProvider), cancellationToken);

    public Task<AdminAiCostDailyTrendDto> Handle(GetAdminAiCostDailyTrendQuery request, CancellationToken cancellationToken) =>
        reader.GetDailyTrendAsync(request.Filters.Resolve(timeProvider), cancellationToken);

    public Task<AdminAiUsageLogPageDto> Handle(GetAdminAiUsageLogsQuery request, CancellationToken cancellationToken) =>
        reader.GetLogsAsync(request.Filters.Resolve(timeProvider), request, cancellationToken);
}

public abstract class AdminAiCostQueryValidator<T> : AbstractValidator<T>
{
    protected AdminAiCostQueryValidator(Func<T, AdminAiCostFilters> filters, TimeProvider timeProvider)
    {
        RuleFor(request => request).Custom((request, context) =>
        {
            var range = filters(request).Resolve(timeProvider);
            if (range.FromUtc > range.ToUtc)
                context.AddFailure("fromUtc", "fromUtc must be on or before toUtc.");
            else if (range.ToUtc - range.FromUtc > TimeSpan.FromDays(366))
                context.AddFailure("fromUtc", "The date range cannot exceed 366 days.");
            if (range.Provider is { } provider && !Enum.IsDefined(provider))
                context.AddFailure("provider", "Invalid AI provider.");
            if (range.Feature is { } feature && !Enum.IsDefined(feature))
                context.AddFailure("feature", "Invalid AI feature.");
        });
    }
}

public sealed class GetAdminAiCostSummaryQueryValidator(TimeProvider timeProvider)
    : AdminAiCostQueryValidator<GetAdminAiCostSummaryQuery>(request => request.Filters, timeProvider);

public sealed class GetAdminAiCostDailyTrendQueryValidator(TimeProvider timeProvider)
    : AdminAiCostQueryValidator<GetAdminAiCostDailyTrendQuery>(request => request.Filters, timeProvider);

public sealed class GetAdminAiUsageLogsQueryValidator : AdminAiCostQueryValidator<GetAdminAiUsageLogsQuery>
{
    public GetAdminAiUsageLogsQueryValidator(TimeProvider timeProvider) : base(request => request.Filters, timeProvider)
    {
        RuleFor(request => request.Status).IsInEnum().OverridePropertyName("status");
        RuleFor(request => request.Model).MaximumLength(128).OverridePropertyName("model");
        RuleFor(request => request.Page).GreaterThanOrEqualTo(1).OverridePropertyName("page");
        RuleFor(request => request.PageSize).InclusiveBetween(1, 100).OverridePropertyName("pageSize");
    }
}
