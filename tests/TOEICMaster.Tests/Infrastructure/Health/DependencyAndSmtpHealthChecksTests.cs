using System.Net;
using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TOEICMaster.Infrastructure;
using TOEICMaster.Infrastructure.Email;
using TOEICMaster.Infrastructure.Health;

namespace TOEICMaster.Tests.Infrastructure.Health;

public sealed class DependencyAndSmtpHealthChecksTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Unconfigured_redis_uses_the_memory_cache_and_reports_healthy(string? redis)
    {
        using var services = BuildInfrastructure(redis);
        var cache = Assert.IsType<MemoryDistributedCache>(services.GetRequiredService<IDistributedCache>());
        await cache.SetStringAsync("cache-test", "stored-value");

        var result = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync(IsRedisReadinessCheck);

        Assert.Equal("stored-value", await cache.GetStringAsync("cache-test"));
        var check = Assert.Single(result.Entries).Value;
        Assert.Equal(HealthStatus.Healthy, check.Status);
        Assert.Equal("Redis is not configured; using in-memory distributed cache.", check.Description);
    }

    [Fact]
    public async Task Configured_redis_uses_prefixed_redis_cache_and_probes_it()
    {
        const string redis = "rediss://cache.example.test";
        using var services = BuildInfrastructure(redis);
        Assert.IsAssignableFrom<RedisCache>(services.GetRequiredService<IDistributedCache>());
        var options = services.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
        Assert.Equal("toeicmaster:", options.InstanceName);
        Assert.True(options.ConfigurationOptions?.Ssl);

        var cache = new ProbeCache();
        var check = new RedisHealthCheck(cache, services.GetRequiredService<IOptions<ConnectionStringsOptions>>());
        using var cancellation = new CancellationTokenSource();
        var result = await check.CheckHealthAsync(new HealthCheckContext(), cancellation.Token);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("health-probe", cache.ProbedKey);
        Assert.Equal(cancellation.Token, cache.ProbeCancellationToken);
    }

    [Fact]
    public async Task Disabled_smtp_readiness_does_not_connect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new SmtpOptions
        {
            EnableHealthCheck = false,
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port
        };

        var result = await new SmtpHealthCheck(Options.Create(settings)).CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("SMTP readiness probe is disabled.", result.Description);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Enabled_by_default_smtp_readiness_connects_and_observes_an_unavailable_server()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new SmtpOptions
        {
            Host = IPAddress.Loopback.ToString(),
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Security = SecureSocketOptions.None
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var check = new SmtpHealthCheck(Options.Create(settings)).CheckHealthAsync(new HealthCheckContext(), timeout.Token);
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        await client.GetStream().WriteAsync("421 Test SMTP unavailable\r\n"u8.ToArray(), timeout.Token);

        var exception = await Assert.ThrowsAsync<SmtpCommandException>(() => check);
        Assert.Equal(SmtpStatusCode.ServiceNotAvailable, exception.StatusCode);
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public void Environment_settings_only_disable_smtp_readiness_in_production(string environment, bool enabled)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json")
            .AddJsonFile($"appsettings.{environment}.json")
            .Build();

        var settings = configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions();

        Assert.Equal(enabled, settings.EnableHealthCheck);
    }

    private static ServiceProvider BuildInfrastructure(string? redis)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = "Host=127.0.0.1" };
        if (redis is not null)
            values["ConnectionStrings:Redis"] = redis;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddLogging().AddInfrastructure(configuration).BuildServiceProvider();
    }

    private static bool IsRedisReadinessCheck(HealthCheckRegistration registration) =>
        registration.Name == "redis" && registration.Tags.Contains("ready");

    private sealed class ProbeCache : IDistributedCache
    {
        public string? ProbedKey { get; private set; }
        public CancellationToken ProbeCancellationToken { get; private set; }

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
        {
            ProbedKey = key;
            ProbeCancellationToken = token;
            return Task.FromResult<byte[]?>(null);
        }

        public byte[]? Get(string key) => throw new NotSupportedException();
        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw new NotSupportedException();
        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw new NotSupportedException();
        public void Refresh(string key) => throw new NotSupportedException();
        public Task RefreshAsync(string key, CancellationToken token = default) => throw new NotSupportedException();
        public void Remove(string key) => throw new NotSupportedException();
        public Task RemoveAsync(string key, CancellationToken token = default) => throw new NotSupportedException();
    }
}
