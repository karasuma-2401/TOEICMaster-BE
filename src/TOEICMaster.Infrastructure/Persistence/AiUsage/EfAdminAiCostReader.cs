using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.AiUsage;

public sealed class EfAdminAiCostReader(ToeicDbContext db) : IAdminAiCostReader
{
    public async Task<AdminAiCostSummaryDto> GetSummaryAsync(AdminAiCostRange range, CancellationToken cancellationToken)
    {
        var groups = await Filter(range).GroupBy(log => new { log.Feature, log.Provider })
            .Select(group => new
            {
                Breakdown = new AdminAiFeatureBreakdownDto(group.Key.Feature, group.Key.Provider, group.Count(),
                    group.Count(log => log.Status == AiUsageStatus.Succeeded),
                    group.Count(log => log.Status == AiUsageStatus.Retried),
                    group.Count(log => log.Status == AiUsageStatus.Failed),
                    group.Sum(log => (long?)log.InputTokens) ?? 0L, group.Sum(log => (long?)log.OutputTokens) ?? 0L,
                    group.Sum(log => (long?)log.TotalTokens) ?? 0L, group.Sum(log => log.AudioDurationSeconds) ?? 0m,
                    group.Sum(log => log.EstimatedCostUsd)),
                Latency = group.Sum(log => (long)log.LatencyMs)
            }).ToListAsync(cancellationToken);

        var breakdown = groups.Select(group => group.Breakdown).OrderBy(row => row.Feature).ThenBy(row => row.Provider).ToArray();
        var gemini = breakdown.Where(row => row.Provider == AiProvider.Gemini).ToArray();
        var azure = breakdown.Where(row => row.Provider == AiProvider.AzureSpeech).ToArray();
        var seconds = azure.Sum(row => row.AudioSeconds);
        var calls = breakdown.Sum(row => row.TotalCalls);
        var retried = breakdown.Sum(row => row.RetriedCalls);
        var failed = breakdown.Sum(row => row.FailedCalls);
        return new AdminAiCostSummaryDto(range.FromUtc, range.ToUtc, breakdown.Sum(row => row.EstimatedCostUsd),
            gemini.Sum(row => row.EstimatedCostUsd), azure.Sum(row => row.EstimatedCostUsd),
            gemini.Sum(row => row.InputTokens), gemini.Sum(row => row.OutputTokens), gemini.Sum(row => row.TotalTokens),
            seconds, seconds / 60m, calls, breakdown.Sum(row => row.SucceededCalls), retried, failed,
            calls == 0 ? 0m : (decimal)(retried + failed) / calls,
            calls == 0 ? 0m : (decimal)groups.Sum(group => group.Latency) / calls, breakdown);
    }

    public async Task<AdminAiCostDailyTrendDto> GetDailyTrendAsync(AdminAiCostRange range, CancellationToken cancellationToken)
    {
        var rows = await Filter(range).GroupBy(log => DateOnly.FromDateTime(log.CreatedAtUtc.UtcDateTime))
            .Select(group => new
            {
                Day = group.Key,
                TotalCost = group.Sum(log => log.EstimatedCostUsd),
                GeminiCost = group.Sum(log => log.Provider == AiProvider.Gemini ? log.EstimatedCostUsd : 0m),
                AzureCost = group.Sum(log => log.Provider == AiProvider.AzureSpeech ? log.EstimatedCostUsd : 0m),
                GeminiTokens = group.Sum(log => log.Provider == AiProvider.Gemini ? (long?)log.TotalTokens : 0L) ?? 0L,
                AzureSeconds = group.Sum(log => log.Provider == AiProvider.AzureSpeech ? log.AudioDurationSeconds : 0m) ?? 0m,
                Calls = group.Count(),
                FailedOrRetried = group.Count(log => log.Status != AiUsageStatus.Succeeded)
            }).ToListAsync(cancellationToken);

        var byDay = rows.ToDictionary(row => row.Day);
        var first = DateOnly.FromDateTime(range.FromUtc.UtcDateTime).DayNumber;
        var last = DateOnly.FromDateTime(range.ToUtc.UtcDateTime).DayNumber;
        var points = new List<AdminAiCostDailyPointDto>(last - first + 1);
        for (var dayNumber = first; dayNumber <= last; dayNumber++)
        {
            var day = DateOnly.FromDayNumber(dayNumber);
            points.Add(byDay.TryGetValue(day, out var row)
                ? new AdminAiCostDailyPointDto(day, row.TotalCost, row.GeminiCost, row.AzureCost, row.GeminiTokens,
                    row.AzureSeconds / 60m, row.Calls, row.FailedOrRetried)
                : new AdminAiCostDailyPointDto(day, 0m, 0m, 0m, 0L, 0m, 0, 0));
        }

        return new AdminAiCostDailyTrendDto(range.FromUtc, range.ToUtc, points);
    }

    public async Task<AdminAiUsageLogPageDto> GetLogsAsync(AdminAiCostRange range, GetAdminAiUsageLogsQuery query,
        CancellationToken cancellationToken)
    {
        var logs = Filter(range);
        if (query.Status is { } status)
            logs = logs.Where(log => log.Status == status);
        if (query.UserId is { } userId)
            logs = logs.Where(log => log.UserId == userId);
        if (query.AttemptId is { } attemptId)
            logs = logs.Where(log => log.AttemptId == attemptId);
        if (!string.IsNullOrWhiteSpace(query.Model))
        {
            var term = query.Model.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            logs = logs.Where(log => EF.Functions.ILike(log.Model, $"%{term}%", "\\"));
        }

        var total = await logs.CountAsync(cancellationToken);
        var pages = (int)Math.Ceiling((decimal)total / query.PageSize);
        var offset = (long)(query.Page - 1) * query.PageSize;
        if (offset >= total)
            return new AdminAiUsageLogPageDto([], query.Page, query.PageSize, total, pages);

        var page = logs.OrderByDescending(log => log.CreatedAtUtc).ThenByDescending(log => log.Id)
            .Skip((int)offset).Take(query.PageSize);
        var items = await page.LeftJoin(db.Users.AsNoTracking(), log => log.UserId, user => (Guid?)user.Id,
            (log, user) => new { Log = log, User = user })
            .OrderByDescending(row => row.Log.CreatedAtUtc).ThenByDescending(row => row.Log.Id)
            .Select(row => new AdminAiUsageLogItemDto(row.Log.Id, row.Log.Provider, row.Log.Feature, row.Log.Model,
                row.Log.InputTokens, row.Log.OutputTokens, row.Log.TotalTokens, row.Log.AudioDurationSeconds,
                row.Log.EstimatedCostUsd, row.Log.Status, row.Log.FailureCode, row.Log.LatencyMs, row.Log.AttemptId,
                row.Log.UserId, row.User == null ? null : row.User.Email, row.Log.CreatedAtUtc))
            .ToListAsync(cancellationToken);
        return new AdminAiUsageLogPageDto(items, query.Page, query.PageSize, total, pages);
    }

    private IQueryable<AiUsageLog> Filter(AdminAiCostRange range)
    {
        var logs = db.AiUsageLogs.AsNoTracking().Where(log =>
            log.CreatedAtUtc >= range.FromUtc && log.CreatedAtUtc <= range.ToUtc);
        if (range.Provider is { } provider)
            logs = logs.Where(log => log.Provider == provider);
        if (range.Feature is { } feature)
            logs = logs.Where(log => log.Feature == feature);
        return logs;
    }
}
