using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Minio;
using TOEICMaster.Infrastructure.Persistence;

namespace TOEICMaster.Infrastructure.Health;

public sealed class PostgresHealthCheck(IServiceScopeFactory scopeFactory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
        return await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("PostgreSQL unavailable.");
    }
}

public sealed class RedisHealthCheck(IDistributedCache cache, IOptions<ConnectionStringsOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Redis))
            return HealthCheckResult.Healthy("Redis is not configured; using in-memory distributed cache.");

        await cache.GetAsync("health-probe", cancellationToken);
        return HealthCheckResult.Healthy();
    }
}

public sealed class MinioHealthCheck(IMinioClient client) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await client.ListBucketsAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
