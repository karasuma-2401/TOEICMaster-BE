using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.AiUsage;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Tests.Api.Accounts;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Api.Admin;

public sealed class AdminAiCostsApiTests(AdminAiCostsPostgresFixture fixture) : IClassFixture<AdminAiCostsPostgresFixture>
{
    private const string Endpoint = "/api/v1/admin/ai-costs";
    private const string Range = "fromUtc=2026-11-01T00:00:00Z&toUtc=2026-11-03T23:59:59Z";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("User", HttpStatusCode.Forbidden)]
    [InlineData("Admin", HttpStatusCode.OK)]
    [InlineData("Operator", HttpStatusCode.OK)]
    public async Task All_routes_enforce_the_monitoring_policy(string? role, HttpStatusCode expected)
    {
        using var client = fixture.CreateClient(role);
        foreach (var route in new[] { "summary", "trends/daily", "logs" })
        {
            using var response = await client.GetAsync($"{Endpoint}/{route}");
            Assert.True(expected == response.StatusCode, $"{role ?? "anonymous"} {route}: expected {expected}, got {response.StatusCode}");
        }
    }

    [Theory]
    [InlineData("summary?fromUtc=2026-11-03T00:00:00Z&toUtc=2026-11-02T00:00:00Z", "fromUtc")]
    [InlineData("trends/daily?fromUtc=2024-01-01T00:00:00Z&toUtc=2026-01-01T00:00:00Z", "fromUtc")]
    [InlineData("summary?provider=invalid", "provider")]
    [InlineData("logs?status=invalid", "status")]
    [InlineData("logs?attemptId=invalid", "attemptId")]
    [InlineData("logs?page=0", "page")]
    [InlineData("logs?pageSize=0", "pageSize")]
    [InlineData("logs?pageSize=101", "pageSize")]
    public async Task Invalid_filters_return_validation_problem_details(string route, string field)
    {
        using var client = fixture.CreateClient("Admin");
        using var response = await client.GetAsync($"{Endpoint}/{route}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(400, body.RootElement.GetProperty("status").GetInt32());
        Assert.True(body.RootElement.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task Persistent_usage_drives_summary_trends_and_logs_and_survives_user_deletion()
    {
        var attemptId = Guid.NewGuid();
        var clock = fixture.Clock;
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
        var logger = Assert.IsType<EfAiUsageLogger>(scope.ServiceProvider.GetRequiredService<IAiUsageLogger>());
        var user = User.CreateExternal("Usage Learner", "usage@example.test", "USAGE@EXAMPLE.TEST", clock.GetUtcNow());
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var uncommittedUser = User.CreateExternal("Other Learner", "other@example.test", "OTHER@EXAMPLE.TEST", clock.GetUtcNow());
        db.Users.Add(uncommittedUser);

        clock.Now = new DateTimeOffset(2026, 11, 1, 23, 59, 59, TimeSpan.Zero);
        await logger.LogAsync(new AiUsageRecord(AiProvider.Gemini, AiUsageFeature.WritingEvaluation,
            "gemini-2.5-flash", 100_000, 20_000, 120_000, null, AiUsageStatus.Succeeded, null, 40, attemptId, user.Id));
        await logger.LogAsync(new AiUsageRecord(AiProvider.Gemini, AiUsageFeature.SpeakingLanguage,
            "gemini-2.5-flash", null, null, null, null, AiUsageStatus.Failed, "AUTHENTICATION", 20, null, null, false));

        clock.Now = new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
        await logger.LogAsync(new AiUsageRecord(AiProvider.AzureSpeech, AiUsageFeature.SpeakingSpeech,
            AiCostEstimator.AzurePronunciationModel, null, null, null, 30m, AiUsageStatus.Retried,
            "HTTP_400_FALLBACK", 10, attemptId, user.Id, false));
        await logger.LogAsync(new AiUsageRecord(AiProvider.AzureSpeech, AiUsageFeature.SpeakingSpeech,
            AiCostEstimator.AzureSttModel, null, null, null, 60m, AiUsageStatus.Succeeded, null, 80, attemptId, user.Id));
        await logger.LogAsync(new AiUsageRecord(AiProvider.AzureSpeech, AiUsageFeature.Pronunciation,
            AiCostEstimator.AzurePronunciationModel, null, null, null, 30m, AiUsageStatus.Succeeded, null, 100, null, user.Id));
        await logger.LogAsync(new AiUsageRecord(AiProvider.AzureSpeech, AiUsageFeature.Pronunciation,
            AiCostEstimator.AzurePronunciationModel, null, null, null, 1m, AiUsageStatus.Succeeded, null, 30, null, Guid.NewGuid()));
        Assert.Equal(EntityState.Added, db.Entry(uncommittedUser).State);
        Assert.Empty(db.ChangeTracker.Entries<AiUsageLog>());
        Assert.False(await db.Users.AnyAsync(item => item.Id == uncommittedUser.Id));

        using var client = fixture.CreateClient("Operator");
        var summary = await GetAsync<AdminAiCostSummaryDto>(client, $"summary?{Range}");
        Assert.Equal((0.1075m, 0.08m, 0.0275m), (summary.TotalEstimatedCostUsd, summary.GeminiCostUsd, summary.AzureSpeechCostUsd));
        Assert.Equal((100_000L, 20_000L, 120_000L), (summary.GeminiInputTokens, summary.GeminiOutputTokens, summary.GeminiTotalTokens));
        Assert.Equal((90m, 1.5m), (summary.AzureAudioSeconds, summary.AzureAudioMinutes));
        Assert.Equal((5, 3, 1, 1, 0.4m, 50m), (summary.TotalCalls, summary.SucceededCalls, summary.RetriedCalls,
            summary.FailedCalls, summary.FailureRetryRate, summary.AverageLatencyMs));
        Assert.Equal(4, summary.FeatureBreakdown.Count);
        var speech = Assert.Single(summary.FeatureBreakdown, row => row.Feature == AiUsageFeature.SpeakingSpeech);
        Assert.Equal((AiProvider.AzureSpeech, 2, 1, 60m, 0.01666667m), (speech.Provider, speech.TotalCalls, speech.RetriedCalls,
            speech.AudioSeconds, speech.EstimatedCostUsd));
        var filtered = await GetAsync<AdminAiCostSummaryDto>(client, $"summary?{Range}&provider=AzureSpeech&feature=SpeakingSpeech");
        Assert.Equal(speech, Assert.Single(filtered.FeatureBreakdown));
        Assert.Equal(0m, filtered.GeminiCostUsd);

        var trend = await GetAsync<AdminAiCostDailyTrendDto>(client,
            "trends/daily?fromUtc=2026-11-02T00:30:00%2B01:00&toUtc=2026-11-03T23:59:59Z");
        Assert.Equal(TimeSpan.Zero, trend.FromUtc.Offset);
        Assert.Collection(trend.Points,
            point => Assert.Equal(new AdminAiCostDailyPointDto(new DateOnly(2026, 11, 1), 0.08m, 0.08m, 0m, 120_000L, 0m, 2, 1), point),
            point => Assert.Equal(new AdminAiCostDailyPointDto(new DateOnly(2026, 11, 2), 0m, 0m, 0m, 0L, 0m, 0, 0), point),
            point => Assert.Equal(new AdminAiCostDailyPointDto(new DateOnly(2026, 11, 3), 0.0275m, 0m, 0.0275m, 0L, 1.5m, 3, 1), point));

        var page = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&userId={user.Id}&pageSize=1");
        var first = Assert.Single(page.Items);
        Assert.Equal((1, 1, 4, 4), (page.Page, page.PageSize, page.TotalItems, page.TotalPages));
        Assert.Equal(user.Email, first.UserEmail);
        var second = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&userId={user.Id}&pageSize=1&page=2");
        Assert.NotEqual(first.Id, Assert.Single(second.Items).Id);
        var pastEnd = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&page=2147483647&pageSize=100");
        Assert.Empty(pastEnd.Items);
        Assert.Equal(5, pastEnd.TotalItems);
        var retry = Assert.Single((await GetAsync<AdminAiUsageLogPageDto>(client,
            $"logs?{Range}&attemptId={attemptId}&status=Retried&model=PRONUNCIATION-ASSESSMENT")).Items);
        Assert.Equal((attemptId, "HTTP_400_FALLBACK", 0m), (retry.AttemptId, retry.FailureCode, retry.EstimatedCostUsd));
        Assert.Null(retry.AudioDurationSeconds);
        var literal = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&model=%25");
        Assert.Empty(literal.Items);

        Assert.Equal(1, await db.Users.Where(item => item.Id == user.Id).ExecuteDeleteAsync());
        var retained = Assert.Single((await GetAsync<AdminAiUsageLogPageDto>(client,
            $"logs?{Range}&attemptId={attemptId}&status=Retried")).Items);
        Assert.Equal(retry.Id, retained.Id);
        Assert.Null(retained.UserId);
        Assert.Null(retained.UserEmail);
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string route)
    {
        using var response = await client.GetAsync($"{Endpoint}/{route}");
        Assert.True(response.IsSuccessStatusCode, $"{route}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }
}

public sealed class AdminAiCostsPostgresFixture : IAsyncLifetime
{
    private readonly AdminUsersApiFactory _baseFactory = new();
    private readonly DbContextOptions<ToeicDbContext> _options;
    private readonly WebApplicationFactory<Program> _factory;

    public MutableTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero));
    public IServiceProvider Services => _factory.Services;

    public WebApplicationFactory<Program> WithTestServices(Action<IServiceCollection> configureServices) =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(configureServices));

    public AdminAiCostsPostgresFixture()
    {
        var baseConnection = Environment.GetEnvironmentVariable("TOEICMASTER_TEST_POSTGRES")
            ?? throw new InvalidOperationException("TOEICMASTER_TEST_POSTGRES is required for Postgres tests.");
        var connection = new NpgsqlConnectionStringBuilder(baseConnection)
        {
            Database = $"toeicmaster_aicosts_{Guid.NewGuid():N}",
            Pooling = false,
            Timezone = "Asia/Ho_Chi_Minh"
        }.ConnectionString;
        _options = new DbContextOptionsBuilder<ToeicDbContext>().UseNpgsql(connection).Options;
        _factory = _baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Startup:SkipSeeders"] = "true", ["ConnectionStrings:Postgres"] = connection }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
            });
        });
    }

    public async Task InitializeAsync()
    {
        await using var db = new ToeicDbContext(_options);
        await db.Database.MigrateAsync();
    }

    public HttpClient CreateClient(string? role)
    {
        var client = _factory.CreateClient();
        if (role is not null)
            client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _baseFactory.DisposeAsync();
        await using var db = new ToeicDbContext(_options);
        await db.Database.EnsureDeletedAsync();
    }
}
