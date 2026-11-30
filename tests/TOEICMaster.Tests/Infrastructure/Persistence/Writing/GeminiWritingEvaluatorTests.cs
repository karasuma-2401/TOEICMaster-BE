using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TOEICMaster.Application.Writing.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Writing.Evaluations;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Infrastructure.Persistence.Writing;

public sealed class GeminiWritingEvaluatorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Part_one_sends_its_image_and_only_sends_reference_when_enabled(bool includeReference)
    {
        var asset = WritingMediaAsset.Create("image-key", "picture.png", "image/png", 3, Guid.NewGuid(), DateTimeOffset.UtcNow);
        var http = new CaptureHandler();
        var logger = new RecordingAiUsageLogger();
        var attemptId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var evaluator = new GeminiWritingEvaluator(new HttpClient(http) { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test", UseWritingReferenceAnswers = includeReference }),
            new EmptyWritingAdminRepository { MediaAsset = asset }, new EmptyWritingImageStore { Data = [1, 2, 3] }, logger);
        var work = new WritingEvaluationWork(Guid.NewGuid(), "gemini", "test-model", "v1",
            [new WritingEvaluationAnswer(1, 1, $"{{\"Part\":1,\"ImageAssetId\":\"{asset.Id}\"}}",
                "{\"ModelAnswer\":\"REFERENCE_SECRET\",\"RubricNotes\":\"Check keywords\"}", "My answer")],
            WritingAttemptId: attemptId, UserId: userId);

        var result = await evaluator.EvaluateAsync(work, CancellationToken.None);

        Assert.Equal("Feedback", result.Summary);
        Assert.Contains("AQID", http.Body, StringComparison.Ordinal);
        Assert.Contains("image/png", http.Body, StringComparison.Ordinal);
        Assert.Equal("test", http.ApiKey);
        Assert.DoesNotContain("test", http.Query, StringComparison.Ordinal);
        Assert.Equal(includeReference, http.Body.Contains("REFERENCE_SECRET", StringComparison.Ordinal));
        Assert.Contains("Check keywords", http.Body, StringComparison.Ordinal);
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiProvider.Gemini, AiUsageFeature.WritingEvaluation, "test-model", AiUsageStatus.Succeeded),
            (usage.Provider, usage.Feature, usage.Model, usage.Status));
        Assert.Equal((10, 5, 15), (usage.InputTokens, usage.OutputTokens, usage.TotalTokens));
        Assert.Equal((attemptId, userId), (usage.AttemptId, usage.UserId));
        Assert.Null(usage.AudioDurationSeconds);
        Assert.Null(usage.FailureCode);
        Assert.True(usage.IsBillable);
        Assert.True(usage.LatencyMs >= 0);
    }

    [Fact]
    public async Task Blank_answers_score_zero_without_network_or_image_access()
    {
        var http = new CaptureHandler();
        var logger = new RecordingAiUsageLogger();
        var evaluator = new GeminiWritingEvaluator(new HttpClient(http) { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test" }),
            new EmptyWritingAdminRepository(), new EmptyWritingImageStore(), logger);
        var result = await evaluator.EvaluateAsync(new WritingEvaluationWork(Guid.NewGuid(), "gemini", "test", "v2",
            [new(1, 1, "{}", "{}", " \n ")]), CancellationToken.None);
        Assert.Equal(0, Assert.Single(result.Feedback).CriterionScore);
        Assert.Empty(http.Body);
        Assert.Empty(logger.Records);
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{\"summary\":5}")]
    [InlineData("""{"summary":"Feedback","strengths":[],"improvements":[],"feedback":[]}""")]
    public async Task Malformed_output_has_a_safe_retryable_failure(string output)
    {
        var http = new CaptureHandler { Output = output };
        var logger = new RecordingAiUsageLogger();
        var evaluator = new GeminiWritingEvaluator(new HttpClient(http) { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test" }),
            new EmptyWritingAdminRepository(), new EmptyWritingImageStore(), logger);
        var error = await Assert.ThrowsAsync<WritingEvaluatorException>(() => evaluator.EvaluateAsync(
            new WritingEvaluationWork(Guid.NewGuid(), "gemini", "test", "v2",
                [new(1, 3, "{}", "{}", "My essay")]), CancellationToken.None));
        Assert.Equal("INVALID_RESPONSE", error.FailureCode);
        Assert.True(error.IsTransient);
        Assert.DoesNotContain(output, error.SafeMessage, StringComparison.Ordinal);
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiUsageStatus.Retried, "INVALID_RESPONSE", 15, true),
            (usage.Status, usage.FailureCode, usage.TotalTokens, usage.IsBillable));
    }

    [Fact]
    public async Task Normalizes_rubric_feedback_before_classifying_success()
    {
        var http = new CaptureHandler
        {
            Output = JsonSerializer.Serialize(new
            {
                summary = new string('a', 2_100),
                strengths = new[] { "  Clear.  " },
                improvements = Array.Empty<string>(),
                feedback = new[] { new { questionPosition = 1, criterionScore = 2, feedback = "  Feedback  ", suggestedRevision = "Example" } }
            })
        };
        var logger = new RecordingAiUsageLogger();
        var evaluator = new GeminiWritingEvaluator(new HttpClient(http) { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test" }),
            new EmptyWritingAdminRepository(), new EmptyWritingImageStore(), logger);
        var work = new WritingEvaluationWork(Guid.NewGuid(), "gemini", "test", "v2",
            [new(1, 3, "{}", "{}", "My essay"), new(2, 3, "{}", "{}", " ")]);

        var result = await evaluator.EvaluateAsync(work, CancellationToken.None);

        Assert.Equal(2_000, result.Summary.Length);
        Assert.Equal("Clear.", Assert.Single(result.Strengths));
        Assert.Equal("Feedback", result.Feedback[0].Feedback);
        Assert.Equal(0, result.Feedback[1].CriterionScore);
        Assert.Equal(AiUsageStatus.Succeeded, Assert.Single(logger.Records).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "AUTHENTICATION", AiUsageStatus.Failed)]
    [InlineData(HttpStatusCode.TooManyRequests, "QUOTA", AiUsageStatus.Retried)]
    public async Task Rejected_calls_are_nonbillable(HttpStatusCode status, string code, AiUsageStatus outcome)
    {
        var logger = new RecordingAiUsageLogger();
        var evaluator = new GeminiWritingEvaluator(new HttpClient(new CaptureHandler { Status = status })
        { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test" }),
            new EmptyWritingAdminRepository(), new EmptyWritingImageStore(), logger);

        await Assert.ThrowsAsync<WritingEvaluatorException>(() => evaluator.EvaluateAsync(
            new WritingEvaluationWork(Guid.NewGuid(), "gemini", "test", "v2", [new(1, 3, "{}", "{}", "My essay")]),
            CancellationToken.None));
        var usage = Assert.Single(logger.Records);
        Assert.Equal((outcome, code, false), (usage.Status, usage.FailureCode, usage.IsBillable));
        Assert.Null(usage.TotalTokens);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        public string? ApiKey { get; private set; }
        public string Query { get; private set; } = "";
        public string? Output { get; init; }
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKey = request.Headers.GetValues("x-goog-api-key").Single();
            Query = request.RequestUri!.Query;
            var feedback = JsonSerializer.Serialize(new
            {
                summary = "Feedback",
                strengths = Array.Empty<string>(),
                improvements = Array.Empty<string>(),
                feedback = new[] { new { questionPosition = 1, criterionScore = 2, feedback = "Feedback", suggestedRevision = "Example" } }
            });
            return new HttpResponseMessage(Status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = Output ?? feedback } } } } },
                    usageMetadata = new { promptTokenCount = 10, candidatesTokenCount = 5, totalTokenCount = 15 }
                }))
            };
        }
    }
}
