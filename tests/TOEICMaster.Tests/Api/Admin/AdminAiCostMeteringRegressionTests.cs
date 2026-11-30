using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Application.Pronunciation;
using TOEICMaster.Application.Speaking.Evaluations;
using TOEICMaster.Application.Writing.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.AiUsage;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Speaking;
using TOEICMaster.Infrastructure.Persistence.Writing;
using TOEICMaster.Infrastructure.Pronunciation;
using TOEICMaster.Infrastructure.Speaking.Evaluations;
using TOEICMaster.Infrastructure.Writing.Evaluations;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Api.Admin;

public sealed class AdminAiCostMeteringRegressionTests(AdminAiCostsPostgresFixture fixture)
    : IClassFixture<AdminAiCostsPostgresFixture>
{
    private const string Model = "gemini-2.5-flash-lite";
    private const string RecordingKey = "speaking-metering.webm";
    private const string RecordingContentType = "audio/webm";
    private const string Range = "fromUtc=2026-11-04T00:00:00Z&toUtc=2026-11-04T23:59:59Z";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task Parseable_invalid_gemini_rubrics_schedule_worker_retries_and_persist_one_paid_call_each()
    {
        using var writingHttp = GeminiClient("""{"summary":"Feedback","strengths":[],"improvements":[],"feedback":[]}""", out var writingProvider);
        using var speakingHttp = GeminiClient("""{"summary":"Feedback","strengths":[],"improvements":[],"items":[]}""", out var speakingProvider);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<IAiUsageLogger>();
        var clock = fixture.Clock;
        var now = clock.GetUtcNow();
        var owner = User.CreateExternal("Gemini Learner", "gemini@example.test", "GEMINI@EXAMPLE.TEST", now);
        var writing = QueueWriting(db, owner.Id, now);
        byte[] recording = [1, 2, 3];
        var speaking = QueueSpeaking(db, owner.Id, now, recording);
        db.Users.Add(owner);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var gemini = Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test-key" });
        var writingEvaluator = new GeminiWritingEvaluator(writingHttp, gemini, new EmptyWritingAdminRepository(),
            new EmptyWritingImageStore(), logger, clock);
        var writingWorker = new WritingEvaluationProcessor(new EfWritingEvaluationRepository(db), writingEvaluator, clock);
        var speakingEvaluator = new GeminiSpeakingLanguageEvaluator(speakingHttp, gemini, logger, clock);
        var speech = new FakeSpeechAssessor();
        var media = new InMemorySpeaking();
        await media.UploadAsync(SpeakingMediaKind.Recording, RecordingKey, recording, RecordingContentType, CancellationToken.None);
        var speakingWorker = new SpeakingEvaluationProcessor(new EfSpeakingEvaluationRepository(db), media,
            speech, speakingEvaluator, clock);

        Assert.True(await writingWorker.ProcessNextAsync(CancellationToken.None));
        Assert.True(await speakingWorker.ProcessNextAsync(CancellationToken.None));

        var writingResult = await db.WritingEvaluations.AsNoTracking().SingleAsync(item => item.Id == writing.Id);
        var speakingResult = await db.Set<SpeakingEvaluation>().AsNoTracking().SingleAsync(item => item.Id == speaking.Id);
        Assert.Equal((WritingEvaluationStatus.Retrying, 1, "INVALID_RESPONSE", now.AddMinutes(1)),
            (writingResult.Status, writingResult.RetryCount, writingResult.FailureCode, writingResult.NextAttemptAtUtc));
        Assert.Equal((SpeakingEvaluationStatus.Retrying, 1, "INVALID_RESPONSE", now.AddMinutes(1)),
            (speakingResult.Status, speakingResult.RetryCount, speakingResult.FailureCode, speakingResult.NextAttemptAtUtc));
        Assert.Equal(1, writingProvider.Calls);
        Assert.Equal(1, speakingProvider.Calls);
        Assert.Equal(1, speech.Calls);

        using var client = fixture.CreateClient("Admin");
        var summary = await GetAsync<AdminAiCostSummaryDto>(client, $"summary?{Range}&provider=Gemini");
        Assert.Equal((2, 0, 2, 0, 1m, 240L, 0.000036m), (summary.TotalCalls, summary.SucceededCalls,
            summary.RetriedCalls, summary.FailedCalls, summary.FailureRetryRate, summary.GeminiTotalTokens, summary.GeminiCostUsd));
        var logs = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&provider=Gemini&userId={owner.Id}");
        Assert.Equal(2, logs.TotalItems);
        Assert.Equal((writing.WritingAttemptId, speaking.AttemptId),
            (Assert.Single(logs.Items, row => row.Feature == AiUsageFeature.WritingEvaluation).AttemptId,
                Assert.Single(logs.Items, row => row.Feature == AiUsageFeature.SpeakingLanguage).AttemptId));
        Assert.All(logs.Items, row => Assert.Equal((AiUsageStatus.Retried, "INVALID_RESPONSE", 100, 20, 120, 0.000018m),
            (row.Status, row.FailureCode, row.InputTokens, row.OutputTokens, row.TotalTokens, row.EstimatedCostUsd)));
    }

    [Fact]
    public async Task Azure_caller_cancellation_after_http_200_is_billed_but_before_dispatch_is_not_logged()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetRequiredService<IAiUsageLogger>();
        using var cancellation = new CancellationTokenSource();
        using var stream = new WaitingForCancellationStream();
        var provider = new StubProvider(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var http = new HttpClient(provider);
        var assessor = PronunciationAssessor(http, logger);
        using var client = fixture.CreateClient("Operator");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AssessAsync(assessor, new CancellationToken(true)));
        Assert.Equal(0, provider.Calls);
        Assert.Empty((await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&feature=Pronunciation")).Items);

        var pending = AssessAsync(assessor, cancellation.Token);
        try
        {
            await stream.Reading.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await cancellation.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, provider.Calls);

        var page = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{Range}&feature=Pronunciation");
        var row = Assert.Single(page.Items);
        Assert.Equal((AiUsageStatus.Failed, "CANCELLED", 2.5m, 0.00090278m),
            (row.Status, row.FailureCode, row.AudioDurationSeconds, row.EstimatedCostUsd));
        var summary = await GetAsync<AdminAiCostSummaryDto>(client, $"summary?{Range}&feature=Pronunciation");
        Assert.Equal((1, 0, 1, 1m, 2.5m, 0.00090278m), (summary.TotalCalls, summary.SucceededCalls, summary.FailedCalls,
            summary.FailureRetryRate, summary.AzureAudioSeconds, summary.AzureSpeechCostUsd));
    }

    [Fact]
    public async Task Azure_invalid_response_and_network_failure_are_distinct_in_admin_logs_and_costs()
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetRequiredService<IAiUsageLogger>();
        using var invalid = new HttpClient(new StubProvider(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"RecognitionStatus":"Success","NBest":[{"Display":"Think.","AccuracyScore":70}]}""")
        }));
        using var network = new HttpClient(new StubProvider(() => throw new HttpRequestException("network unavailable")));
        var clock = fixture.Clock;
        var original = clock.Now;
        clock.Now = original.AddDays(1);
        try
        {
            await Assert.ThrowsAsync<PronunciationAssessmentException>(() => AssessAsync(PronunciationAssessor(invalid, logger), CancellationToken.None));
            await Assert.ThrowsAsync<PronunciationAssessmentException>(() => AssessAsync(PronunciationAssessor(network, logger), CancellationToken.None));
        }
        finally
        {
            clock.Now = original;
        }

        const string nextDay = "fromUtc=2026-11-05T00:00:00Z&toUtc=2026-11-05T23:59:59Z";
        using var client = fixture.CreateClient("Admin");
        var page = await GetAsync<AdminAiUsageLogPageDto>(client, $"logs?{nextDay}&feature=Pronunciation");
        Assert.Equal(2, page.TotalItems);
        Assert.All(page.Items, row => Assert.Equal(AiUsageStatus.Failed, row.Status));
        var invalidRow = Assert.Single(page.Items, row => row.FailureCode == "INVALID_RESPONSE");
        var networkRow = Assert.Single(page.Items, row => row.FailureCode == "NETWORK_ERROR");
        Assert.Equal((2.5m, 0.00090278m), (invalidRow.AudioDurationSeconds, invalidRow.EstimatedCostUsd));
        Assert.Null(networkRow.AudioDurationSeconds);
        Assert.Equal(0m, networkRow.EstimatedCostUsd);
        var summary = await GetAsync<AdminAiCostSummaryDto>(client, $"summary?{nextDay}&feature=Pronunciation");
        Assert.Equal((2, 2, 2.5m, 0.00090278m), (summary.TotalCalls, summary.FailedCalls,
            summary.AzureAudioSeconds, summary.AzureSpeechCostUsd));
    }

    [Fact]
    public async Task Pronunciation_api_returns_safe_502_and_admin_retains_exact_response_and_transport_costs()
    {
        var clock = fixture.Clock;
        var original = clock.Now;
        var testDay = original.AddDays(2);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
        var learner = User.CreateExternal("Pronunciation Learner", "speech@example.test", "SPEECH@EXAMPLE.TEST", testDay);
        db.Users.Add(learner);
        await db.SaveChangesAsync();

        var responses = new Queue<Func<HttpResponseMessage>>([
            () => JsonResponse("""{"RecognitionStatus":"Success"}"""),
            () => JsonResponse("""{"RecognitionStatus":"Success","NBest":{}}"""),
            TruncatedHttpResponse.Ok,
            () => throw new HttpRequestException(TruncatedHttpResponse.TransportDetail)
        ]);
        var provider = new StubProvider(() => responses.Dequeue()());
        using var providerHttp = new HttpClient(provider);
        await using var app = fixture.WithTestServices(services =>
        {
            services.RemoveAll<IPronunciationAssessor>();
            services.AddTransient<IPronunciationAssessor>(providerServices =>
                PronunciationAssessor(providerHttp, providerServices.GetRequiredService<IAiUsageLogger>()));
        });
        using var learnerClient = app.CreateClient();
        learnerClient.DefaultRequestHeaders.Add("X-Test-Role", "User");
        learnerClient.DefaultRequestHeaders.Add("X-Test-User-Id", learner.Id.ToString("D"));

        try
        {
            for (var index = 0; index < 4; index++)
            {
                clock.Now = testDay.AddSeconds(index);
                using var form = new MultipartFormDataContent();
                form.Add(new ByteArrayContent([0x1a, 0x45, 0xdf, 0xa3, 1]), "file", "sample.webm");
                form.Add(new StringContent("think"), "referenceText");
                using var response = await learnerClient.PostAsync("/api/v1/pronunciation/assessments", form);

                Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
                Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
                var body = await response.Content.ReadAsStringAsync();
                using var problem = JsonDocument.Parse(body);
                Assert.Equal("SPEECH_PROVIDER_ERROR", problem.RootElement.GetProperty("code").GetString());
                Assert.Equal("Pronunciation could not be scored right now.", problem.RootElement.GetProperty("title").GetString());
                Assert.DoesNotContain(TruncatedHttpResponse.TransportDetail, body);
            }
        }
        finally
        {
            clock.Now = original;
        }
        Assert.Equal(4, provider.Calls);

        const string filter = "fromUtc=2026-11-06T00:00:00Z&toUtc=2026-11-06T23:59:59Z&feature=Pronunciation";
        using var admin = fixture.CreateClient("Admin");
        var logs = await GetAsync<AdminAiUsageLogPageDto>(admin, $"logs?{filter}");
        Assert.Equal(4, logs.TotalItems);
        Assert.All(logs.Items, row => Assert.Equal(
            (AiProvider.AzureSpeech, AiUsageFeature.Pronunciation, AiCostEstimator.AzurePronunciationModel,
                AiUsageStatus.Failed, learner.Id, learner.Email, (Guid?)null),
            (row.Provider, row.Feature, row.Model, row.Status, row.UserId, row.UserEmail, row.AttemptId)));
        Assert.Equal(new (string?, decimal?, decimal)[]
        {
            ("INVALID_RESPONSE", 2.5m, 0.00090278m),
            ("INVALID_RESPONSE", 2.5m, 0.00090278m),
            ("NETWORK_ERROR", 2.5m, 0.00090278m),
            ("NETWORK_ERROR", null, 0m)
        }, logs.Items.OrderBy(row => row.CreatedAtUtc).Select(row => (row.FailureCode, row.AudioDurationSeconds, row.EstimatedCostUsd)));

        var summary = await GetAsync<AdminAiCostSummaryDto>(admin, $"summary?{filter}");
        Assert.Equal((4, 0, 0, 4, 1m, 7.5m, 0.00270834m, 0.00270834m), (summary.TotalCalls, summary.SucceededCalls,
            summary.RetriedCalls, summary.FailedCalls, summary.FailureRetryRate, summary.AzureAudioSeconds,
            summary.AzureSpeechCostUsd, summary.TotalEstimatedCostUsd));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static WritingEvaluation QueueWriting(ToeicDbContext db, Guid ownerId, DateTimeOffset now)
    {
        var attemptId = Guid.NewGuid();
        var question = WritingAttemptQuestion.Create(attemptId, Guid.NewGuid(), 1, WritingPart.Part3, 0, 300, "{}");
        var attempt = WritingAttempt.Create(attemptId, Guid.NewGuid(), "WRITING-METER", "Writing Metering",
            WritingAttemptMode.Part3, ownerId, null, [question], now);
        attempt.SaveAnswer(1, "A submitted essay.", now);
        attempt.Submit(now);
        var evaluation = WritingEvaluation.Create(attemptId, "gemini", Model, "v1", now);
        evaluation.GrantConsentAndQueue(now, "gemini", Model, "v1");
        db.AddRange(attempt, evaluation);
        return evaluation;
    }

    private static SpeakingEvaluation QueueSpeaking(ToeicDbContext db, Guid ownerId, DateTimeOffset now, byte[] recording)
    {
        var attemptId = Guid.NewGuid();
        var test = SpeakingTest.Create("SPEAKING-METER", "Speaking Metering", "Sample test", SpeakingTestContentMode.Direct, ownerId, now);
        var question = SpeakingAttemptQuestion.Create(attemptId, 1, 5, 0, null, "{}", "{}");
        var attempt = SpeakingAttempt.Create(attemptId, test.Id, SpeakingAttemptMode.Part5, ownerId, null, [question], now);
        attempt.Submit(now);
        var asset = SpeakingMediaAsset.Create(SpeakingMediaKind.Recording, RecordingKey, RecordingContentType,
            recording.Length, Convert.ToHexString(SHA256.HashData(recording)), ownerId, now);
        attempt.AttachRecording(1, asset.Id, 12, now);
        var evaluation = SpeakingEvaluation.Create(attemptId, "azure", "en-US", "gemini", Model, "v1", now);
        db.AddRange(test, asset, attempt, evaluation);
        return evaluation;
    }

    private static HttpClient GeminiClient(string candidate, out StubProvider provider)
    {
        provider = new StubProvider(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = candidate } } } } },
                usageMetadata = new { promptTokenCount = 100, candidatesTokenCount = 20, totalTokenCount = 120 }
            })
        });
        return new HttpClient(provider) { BaseAddress = new Uri("https://example.test/") };
    }

    private AzurePronunciationAssessor PronunciationAssessor(HttpClient http, IAiUsageLogger logger) => new(http,
        Options.Create(new PronunciationSpeechOptions { Enabled = true, Key = "test-key", Region = "southeastasia" }),
        new StubAudioConverter(), logger, fixture.Clock);

    private static Task<PronunciationAssessmentDto> AssessAsync(AzurePronunciationAssessor assessor, CancellationToken cancellationToken) =>
        assessor.AssessAsync([1], "audio/webm", "think", "en-US", cancellationToken);

    private static async Task<T> GetAsync<T>(HttpClient client, string route)
    {
        using var response = await client.GetAsync($"/api/v1/admin/ai-costs/{route}");
        Assert.True(response.IsSuccessStatusCode, $"{route}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(JsonOptions))!;
    }

    private sealed class StubProvider(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(response());
        }
    }

    private sealed class StubAudioConverter : IPronunciationAudioConverter
    {
        public Task<PronunciationWav> ToWavAsync(byte[] audio, string contentType, CancellationToken cancellationToken) =>
            Task.FromResult(new PronunciationWav(audio, 2.5));
    }

    private sealed class WaitingForCancellationStream : MemoryStream
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => _reading.Task;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
