using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Api.Controllers;

[ApiController]
[Route("api/v1/admin/ai-costs")]
[Authorize(Policy = "AiCostMonitoring")]
[ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
public sealed class AdminAiCostsController(ISender sender) : ControllerBase
{
    [HttpGet("summary")]
    [ProducesResponseType<AdminAiCostSummaryDto>(StatusCodes.Status200OK)]
    public Task<AdminAiCostSummaryDto> GetSummary([FromQuery] DateTimeOffset? fromUtc, [FromQuery] DateTimeOffset? toUtc,
        [FromQuery] AiProvider? provider, [FromQuery] AiUsageFeature? feature, CancellationToken cancellationToken) =>
        sender.Send(new GetAdminAiCostSummaryQuery(new AdminAiCostFilters(fromUtc, toUtc, provider, feature)), cancellationToken);

    [HttpGet("trends/daily")]
    [ProducesResponseType<AdminAiCostDailyTrendDto>(StatusCodes.Status200OK)]
    public Task<AdminAiCostDailyTrendDto> GetDailyTrend([FromQuery] DateTimeOffset? fromUtc, [FromQuery] DateTimeOffset? toUtc,
        [FromQuery] AiProvider? provider, [FromQuery] AiUsageFeature? feature, CancellationToken cancellationToken) =>
        sender.Send(new GetAdminAiCostDailyTrendQuery(new AdminAiCostFilters(fromUtc, toUtc, provider, feature)), cancellationToken);

    [HttpGet("logs")]
    [ProducesResponseType<AdminAiUsageLogPageDto>(StatusCodes.Status200OK)]
    public Task<AdminAiUsageLogPageDto> GetLogs([FromQuery] DateTimeOffset? fromUtc, [FromQuery] DateTimeOffset? toUtc,
        [FromQuery] AiProvider? provider, [FromQuery] AiUsageFeature? feature, [FromQuery] AiUsageStatus? status,
        [FromQuery] string? model, [FromQuery] Guid? userId, [FromQuery] Guid? attemptId,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, CancellationToken cancellationToken = default) =>
        sender.Send(new GetAdminAiUsageLogsQuery(new AdminAiCostFilters(fromUtc, toUtc, provider, feature),
            status, model, userId, attemptId, page, pageSize), cancellationToken);
}
