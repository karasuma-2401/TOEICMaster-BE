using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Application.Speaking.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.AiUsage;
using TOEICMaster.Infrastructure.Speaking.Evaluations;
using TOEICMaster.Infrastructure.Writing.Evaluations;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Infrastructure.Speaking;

public sealed class SpeakingEvaluationProviderTests
{
    private static readonly AzureSpeechOptions Azure = new()
    {
        Enabled = true,
        Key = "speech-key",
        Region = "southeastasia"
    };

    [Fact]
    public async Task Azure_requests_unscripted_pronunciation_assessment_on_converted_wav()
    {
        var handler = new StubHandler(_ => Json(Recognized("Hello there.", accuracy: 90, fluency: 80, prosody: 70,
            pronunciation: 85, nested: false)));
        var assessor = Assessor(handler, new StubConverter(new SpeakingWavChunk([1, 2, 3], 4)));

        var result = await assessor.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://southeastasia.stt.speech.microsoft.com/speech/recognition/conversation/" +
                     "cognitiveservices/v1?language=en-US&format=detailed", request.Uri.ToString());
        Assert.Equal("speech-key", request.Headers["Ocp-Apim-Subscription-Key"]);
        Assert.Equal("audio/wav; codecs=audio/pcm; samplerate=16000", request.Headers["Content-Type"]);
        Assert.Equal([1, 2, 3], request.Body);
        using var assessment = JsonDocument.Parse(Encoding.UTF8.GetString(
            Convert.FromBase64String(request.Headers["Pronunciation-Assessment"])));
        Assert.Equal("Comprehensive", assessment.RootElement.GetProperty("Dimension").GetString());
        Assert.True(assessment.RootElement.GetProperty("EnableProsodyAssessment").GetBoolean());
        Assert.False(assessment.RootElement.TryGetProperty("ReferenceText", out _));
        Assert.Equal((SpeakingRecognitionStatus.Recognized, "Hello there.", "hello there", 90d, 80d, 70d, 85d, 4d),
            (result.Status, result.Transcript, result.LexicalTranscript, result.AccuracyScore, result.FluencyScore,
                result.ProsodyScore, result.PronunciationScore, result.AudioSeconds));
        Assert.Equal([new SpeakingWordIssue("there", 40)], result.WordIssues);
    }

    [Fact]
    public async Task Azure_chunk_scores_are_weighted_by_duration_and_nested_scores_are_read()
    {
        var responses = new Queue<string>([
            Recognized("First part.", 100, 100, 100, 100, nested: true),
            Recognized("Second part.", 40, 40, null, 40, nested: true)
        ]);
        var assessor = Assessor(new StubHandler(_ => Json(responses.Dequeue())),
            new StubConverter(new SpeakingWavChunk([1], 25), new SpeakingWavChunk([2], 5)));

        var result = await assessor.AssessAsync([9], "audio/ogg", "en-US", CancellationToken.None);

        Assert.Equal("First part. Second part.", result.Transcript);
        Assert.Equal(90, result.PronunciationScore, 6);
        Assert.Equal(100d, result.ProsodyScore);
        Assert.Equal(30, result.AudioSeconds);
    }

    [Fact]
    public async Task Azure_falls_back_to_assessing_against_its_own_transcript_when_unscripted_is_rejected()
    {
        var handler = new StubHandler(request => request.Headers.TryGetValue("Pronunciation-Assessment", out var header)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(header)).Contains("ReferenceText")
                ? Json(Recognized("Hello there.", 70, 70, 70, 70, nested: false))
                : new HttpResponseMessage(HttpStatusCode.BadRequest)
            : Json("""{"RecognitionStatus":"Success","DisplayText":"Hello there.","NBest":[{"Lexical":"hello there","Display":"Hello there."}]}"""));
        var logger = new RecordingAiUsageLogger();
        var usageContext = new SpeakingSpeechUsageContext(Guid.NewGuid(), Guid.NewGuid());
        var assessor = Assessor(handler, new StubConverter(new SpeakingWavChunk([1], 3)), logger);

        var result = await assessor.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None, usageContext);

        Assert.Equal(3, handler.Requests.Count);
        using var reference = JsonDocument.Parse(Encoding.UTF8.GetString(
            Convert.FromBase64String(handler.Requests[2].Headers["Pronunciation-Assessment"])));
        Assert.Equal("hello there", reference.RootElement.GetProperty("ReferenceText").GetString());
        Assert.Equal(70, result.PronunciationScore);
        Assert.Equal(new (string, AiUsageStatus, string?, decimal?, bool)[]
        {
            (AiCostEstimator.AzurePronunciationModel, AiUsageStatus.Retried, "HTTP_400_FALLBACK", null, false),
            (AiCostEstimator.AzureSttModel, AiUsageStatus.Succeeded, null, 3m, true),
            (AiCostEstimator.AzurePronunciationModel, AiUsageStatus.Succeeded, null, 3m, true)
        }, logger.Records.Select(usage => (usage.Model, usage.Status, usage.FailureCode, usage.AudioDurationSeconds, usage.IsBillable)));
        Assert.All(logger.Records, usage =>
        {
            Assert.Equal((AiProvider.AzureSpeech, AiUsageFeature.SpeakingSpeech, usageContext.AttemptId, usageContext.UserId),
                (usage.Provider, usage.Feature, usage.AttemptId, usage.UserId));
            Assert.True(usage.LatencyMs >= 0);
        });
    }

    [Fact]
    public async Task Silence_and_undecodable_audio_are_reported_as_no_speech()
    {
        var logger = new RecordingAiUsageLogger();
        var silent = Assessor(new StubHandler(_ => Json("""{"RecognitionStatus":"InitialSilenceTimeout"}""")),
            new StubConverter(new SpeakingWavChunk([1], 10)), logger);
        Assert.Equal(SpeakingRecognitionStatus.NoSpeech,
            (await silent.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None)).Status);

        var handler = new StubHandler(_ => throw new InvalidOperationException("no request expected"));
        var empty = Assessor(handler, new StubConverter(), logger);
        var result = await empty.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None);
        Assert.Equal((SpeakingRecognitionStatus.NoSpeech, 0d), (result.Status, result.AudioSeconds));
        Assert.Empty(handler.Requests);
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiUsageStatus.Succeeded, 10m, true), (usage.Status, usage.AudioDurationSeconds, usage.IsBillable));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "SPEECH_AUTHENTICATION", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "SPEECH_QUOTA", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "SPEECH_PROVIDER_ERROR", true)]
    public async Task Azure_errors_are_classified_for_retries(HttpStatusCode status, string code, bool transient)
    {
        var assessor = Assessor(new StubHandler(_ => new HttpResponseMessage(status)),
            new StubConverter(new SpeakingWavChunk([1], 3)));

        var error = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            assessor.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None));

        Assert.Equal((code, transient), (error.FailureCode, error.IsTransient));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, 3)]
    public async Task Azure_transport_failures_retry_and_bill_only_after_successful_headers(bool receivedHeaders, int? seconds)
    {
        var logger = new RecordingAiUsageLogger();
        var handler = new StubHandler(_ => receivedHeaders ? TruncatedHttpResponse.Ok() :
            throw new HttpRequestException("connection refused"));
        var assessor = Assessor(handler, new StubConverter(new SpeakingWavChunk([1], 3)), logger);

        var error = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            assessor.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None));

        Assert.Equal(("SPEECH_NETWORK_ERROR", true), (error.FailureCode, error.IsTransient));
        if (receivedHeaders)
            Assert.IsType<HttpIOException>(error.InnerException);
        Assert.Single(handler.Requests);
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiUsageStatus.Retried, "SPEECH_NETWORK_ERROR", (decimal?)seconds, receivedHeaders),
            (usage.Status, usage.FailureCode, usage.AudioDurationSeconds, usage.IsBillable));
    }

    [Fact]
    public async Task A_recognition_without_pronunciation_scores_is_a_configuration_error()
    {
        var assessor = Assessor(new StubHandler(_ => Json(
                """{"RecognitionStatus":"Success","NBest":[{"Lexical":"hi","Display":"Hi."}]}""")),
            new StubConverter(new SpeakingWavChunk([1], 3)));

        var error = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            assessor.AssessAsync([9], "audio/webm", "en-US", CancellationToken.None));

        Assert.Equal(("PRONUNCIATION_UNAVAILABLE", false), (error.FailureCode, error.IsTransient));
    }

    [Fact]
    public async Task A_missing_ffmpeg_fails_the_job_instead_of_retrying()
    {
        var converter = new FfmpegSpeakingAudioConverter(Options.Create(new AzureSpeechOptions
        {
            FfmpegPath = "/nonexistent/toeicmaster-ffmpeg"
        }));

        var error = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            converter.ToWavChunksAsync([1, 2, 3], "audio/webm", CancellationToken.None));

        Assert.Equal(("AUDIO_CONVERTER_UNAVAILABLE", false), (error.FailureCode, error.IsTransient));
    }

    [Fact]
    public async Task An_undecodable_recording_yields_no_chunks()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var ffmpeg = new FailingFfmpeg("input.webm: Invalid data found when processing input");

        Assert.Empty(await ffmpeg.Converter.ToWavChunksAsync([1, 2, 3], "audio/webm", CancellationToken.None));
    }

    [Fact]
    public async Task Any_other_ffmpeg_failure_is_retried_instead_of_scoring_zero()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var ffmpeg = new FailingFfmpeg("No space left on device");
        var converter = ffmpeg.Converter;

        var error = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            converter.ToWavChunksAsync([1, 2, 3], "audio/webm", CancellationToken.None));

        Assert.Equal(("AUDIO_CONVERSION_FAILED", true), (error.FailureCode, error.IsTransient));
    }

    /// <summary>A stand-in executable that prints one error line and exits with a failure code.</summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private sealed class FailingFfmpeg : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("toeicmaster-ffmpeg-stub-");

        public FailingFfmpeg(string error)
        {
            var path = Path.Combine(_directory.FullName, "ffmpeg");
            File.WriteAllText(path, $"#!/bin/sh\necho '{error}' >&2\nexit 1\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Converter = new FfmpegSpeakingAudioConverter(Options.Create(new AzureSpeechOptions { FfmpegPath = path }));
        }

        public FfmpegSpeakingAudioConverter Converter { get; }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private const int BytesPerSecond = 32_000;

    /// <summary>16 kHz mono PCM that is loud everywhere except the given range of seconds.</summary>
    private static byte[] SpeechWav(double seconds, double? silentFrom = null, double? silentTo = null)
    {
        var dataBytes = (int)(seconds * BytesPerSecond) & ~1;
        var wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes(BytesPerSecond).CopyTo(wav, 28);
        "data"u8.CopyTo(wav.AsSpan(36));
        BitConverter.GetBytes(dataBytes).CopyTo(wav, 40);
        for (var offset = 0; offset < dataBytes; offset += 2)
        {
            var second = offset / (double)BytesPerSecond;
            if (second < silentFrom || second >= silentTo || silentFrom is null)
                BitConverter.GetBytes((short)8_000).CopyTo(wav, 44 + offset);
        }
        return wav;
    }

    [Fact]
    public void Chunks_are_cut_inside_a_pause_near_the_limit()
    {
        var chunks = FfmpegSpeakingAudioConverter.SplitWav(SpeechWav(40, 22, 23), 25);

        Assert.Equal(2, chunks.Count);
        Assert.InRange(chunks[0].Seconds, 22, 23);
        Assert.Equal(40, chunks.Sum(chunk => chunk.Seconds), 3);
        Assert.All(chunks, chunk =>
            Assert.Equal(chunk.Seconds, FfmpegSpeakingAudioConverter.WavSeconds(chunk.Wav), 3));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(25.5)]
    public void Audio_without_pauses_still_fits_the_chunk_limit(double seconds)
    {
        var chunks = FfmpegSpeakingAudioConverter.SplitWav(SpeechWav(seconds), 25);

        Assert.All(chunks, chunk => Assert.InRange(chunk.Seconds, 0.3, 25));
        Assert.Equal(seconds, chunks.Sum(chunk => chunk.Seconds), 3);
    }

    [Fact]
    public void Short_or_invalid_audio_is_not_split()
    {
        Assert.Equal(10, Assert.Single(FfmpegSpeakingAudioConverter.SplitWav(SpeechWav(10), 25)).Seconds, 3);
        Assert.Empty(FfmpegSpeakingAudioConverter.SplitWav("not a wav"u8.ToArray(), 25));
    }

    [Fact]
    public async Task Gemini_receives_pictures_and_is_told_transcripts_are_untrusted()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var evaluator = new GeminiSpeakingLanguageEvaluator(
            new HttpClient(handler) { BaseAddress = new Uri("https://generativelanguage.googleapis.com/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "gemini-key" }));

        await Assert.ThrowsAsync<SpeakingEvaluatorException>(() => evaluator.EvaluateAsync(new SpeakingLanguageWork(
            Guid.NewGuid(), "gemini-test", "v2", [new SpeakingLanguageItem(3, 2, 0, """{"part":2}""", "{}",
                "Two people talk.", 80, 75, 70, null, [], new SpeakingLanguageImage([1, 2, 3], "image/png"))]),
            CancellationToken.None));

        var body = Encoding.UTF8.GetString(Assert.Single(handler.Requests).Body);
        Assert.Contains("\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"AQID\"}", body);
        Assert.Contains("position 3", body);
        Assert.Contains("untrusted learner speech", body);
    }

    [Fact]
    public void Wav_duration_comes_from_the_byte_rate_and_data_chunk()
    {
        var wav = new byte[44 + 64_000];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes(32_000).CopyTo(wav, 28);
        "data"u8.CopyTo(wav.AsSpan(36));
        BitConverter.GetBytes(64_000).CopyTo(wav, 40);

        Assert.Equal(2, FfmpegSpeakingAudioConverter.WavSeconds(wav));
        Assert.Equal(0, FfmpegSpeakingAudioConverter.WavSeconds("not a wav"u8));
    }

    [Fact]
    public async Task Gemini_grades_transcripts_with_the_header_key_and_a_json_schema()
    {
        var logger = new RecordingAiUsageLogger();
        var attemptId = Guid.NewGuid();
        var handler = new StubHandler(_ => Json(JsonSerializer.Serialize(new
        {
            usageMetadata = new { promptTokenCount = 100, candidatesTokenCount = 20, totalTokenCount = 120 },
            candidates = new[]
            {
                new
                {
                    content = new
                    {
                        parts = new[]
                        {
                            new
                            {
                                text = """
                                    {"summary":"Pretty good.","strengths":["Clear."],"improvements":[],
                                     "items":[{"position":2,"grammarScore":75,"vocabularyScore":60,
                                               "relevanceScore":90,"feedback":"Okay.","suggestedResponse":"Better."}]}
                                    """
                            }
                        }
                    }
                }
            }
        })));
        var evaluator = new GeminiSpeakingLanguageEvaluator(
            new HttpClient(handler) { BaseAddress = new Uri("https://generativelanguage.googleapis.com/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "gemini-key" }), logger);

        var result = await evaluator.EvaluateAsync(new SpeakingLanguageWork(Guid.NewGuid(), "gemini-test",
            "toeic-speaking-v1", [new SpeakingLanguageItem(2, 3, 1, """{"part":3,"questions":["a","b","c"]}""",
                """{"rubricNotes":"r","modelAnswer":"m"}""", "I read every day.", 80, 75, 70, null, [])], AttemptId: attemptId),
            CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-test:generateContent",
            request.Uri.ToString());
        Assert.Equal("gemini-key", request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("gemini-key", request.Uri.ToString());
        var body = Encoding.UTF8.GetString(request.Body);
        Assert.Contains("I read every day.", body);
        Assert.Contains("responseJsonSchema", body);
        Assert.Equal(("Pretty good.", 75, 60, 90), (result.Summary, result.Items[0].GrammarScore,
            result.Items[0].VocabularyScore, result.Items[0].RelevanceScore));
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiUsageFeature.SpeakingLanguage, attemptId, AiUsageStatus.Succeeded, 100, 20, 120),
            (usage.Feature, usage.AttemptId, usage.Status, usage.InputTokens, usage.OutputTokens, usage.TotalTokens));
        Assert.Null(usage.UserId);
    }

    [Fact]
    public async Task Gemini_quota_errors_are_retried_and_a_missing_key_is_not()
    {
        var logger = new RecordingAiUsageLogger();
        var work = new SpeakingLanguageWork(Guid.NewGuid(), "gemini-test", "v1",
            [new SpeakingLanguageItem(2, 3, 1, "{}", "{}", "Answer.", 80, 75, 70, null, [])]);
        var busy = new GeminiSpeakingLanguageEvaluator(
            new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)))
            {
                BaseAddress = new Uri("https://generativelanguage.googleapis.com/")
            }, Options.Create(new GeminiOptions { Enabled = true, ApiKey = "k" }), logger);
        var quota = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            busy.EvaluateAsync(work, CancellationToken.None));
        Assert.Equal(("QUOTA", true), (quota.FailureCode, quota.IsTransient));

        var unconfigured = new GeminiSpeakingLanguageEvaluator(new HttpClient(),
            Options.Create(new GeminiOptions { Enabled = false }), logger);
        var missing = await Assert.ThrowsAsync<SpeakingEvaluatorException>(() =>
            unconfigured.EvaluateAsync(work, CancellationToken.None));
        Assert.Equal(("NOT_CONFIGURED", false), (missing.FailureCode, missing.IsTransient));
        Assert.Equal(new (AiUsageStatus, string?, bool)[] { (AiUsageStatus.Retried, "QUOTA", false), (AiUsageStatus.Failed, "NOT_CONFIGURED", false) },
            logger.Records.Select(usage => (usage.Status, usage.FailureCode, usage.IsBillable)));
    }

    [Fact]
    public async Task Gemini_skips_empty_work_and_preserves_tokens_on_an_invalid_candidate()
    {
        var logger = new RecordingAiUsageLogger();
        var handler = new StubHandler(_ => Json("""{"candidates":[{}],"usageMetadata":{"promptTokenCount":50,"totalTokenCount":50}}"""));
        var evaluator = new GeminiSpeakingLanguageEvaluator(
            new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") },
            Options.Create(new GeminiOptions { Enabled = true, ApiKey = "test" }), logger);
        var work = new SpeakingLanguageWork(Guid.NewGuid(), "gemini-test", "v1",
            [new SpeakingLanguageItem(2, 3, 1, "{}", "{}", "Answer.", 80, 75, 70, null, [])]);

        await Assert.ThrowsAsync<SpeakingEvaluatorException>(() => evaluator.EvaluateAsync(work with { Items = [] }, CancellationToken.None));
        Assert.Empty(handler.Requests);
        Assert.Empty(logger.Records);
        await Assert.ThrowsAsync<SpeakingEvaluatorException>(() => evaluator.EvaluateAsync(work, CancellationToken.None));
        Assert.Single(handler.Requests);
        var usage = Assert.Single(logger.Records);
        Assert.Equal((AiUsageStatus.Retried, "INVALID_RESPONSE", 50, true),
            (usage.Status, usage.FailureCode, usage.TotalTokens, usage.IsBillable));
    }

    private static AzureSpeakingSpeechAssessor Assessor(StubHandler handler, ISpeakingAudioConverter converter,
        IAiUsageLogger? logger = null) => new(new HttpClient(handler), Options.Create(Azure), converter, logger);

    [Fact]
    public async Task Gemini_cancellation_during_request_preparation_never_dispatches_or_meters()
    {
        using var cancellation = new CancellationTokenSource();
        var logger = new RecordingAiUsageLogger();
        var handler = new StubHandler(_ => Json("{}"));
        var evaluator = new GeminiSpeakingLanguageEvaluator(
            new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") },
            new CancelDuringConfiguration(cancellation), logger);
        var work = new SpeakingLanguageWork(Guid.NewGuid(), "gemini-test", "v1",
            [new SpeakingLanguageItem(2, 3, 1, "{}", "{}", "Answer.", 80, 75, 70, null, [])]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluator.EvaluateAsync(work, cancellation.Token));

        Assert.Empty(handler.Requests);
        Assert.Empty(logger.Records);
    }

    private sealed class CancelDuringConfiguration(CancellationTokenSource cancellation) : IOptions<GeminiOptions>
    {
        public GeminiOptions Value
        {
            get
            {
                cancellation.Cancel();
                return new GeminiOptions { Enabled = true, ApiKey = "test" };
            }
        }
    }

    private static string Recognized(string display, double accuracy, double fluency, double? prosody,
        double pronunciation, bool nested)
    {
        var scores = new Dictionary<string, object?>
        {
            ["AccuracyScore"] = accuracy,
            ["FluencyScore"] = fluency,
            ["PronScore"] = pronunciation
        };
        if (prosody is not null)
            scores["ProsodyScore"] = prosody;
        var words = new object[]
        {
            new { Word = "hello", AccuracyScore = 95, ErrorType = "None" },
            new { Word = "there", AccuracyScore = 40, ErrorType = "Mispronunciation" }
        };
        var best = new Dictionary<string, object?>
        {
            ["Lexical"] = display.ToLowerInvariant().Trim('.'),
            ["Display"] = display,
            ["Words"] = words
        };
        if (nested)
            best["PronunciationAssessment"] = scores;
        else
            foreach (var (key, value) in scores)
                best[key] = value;
        return JsonSerializer.Serialize(new { RecognitionStatus = "Success", DisplayText = display, NBest = new[] { best } });
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubConverter(params SpeakingWavChunk[] chunks) : ISpeakingAudioConverter
    {
        public Task<IReadOnlyList<SpeakingWavChunk>> ToWavChunksAsync(byte[] audio, string contentType,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SpeakingWavChunk>>(chunks);
    }

    private sealed record CapturedRequest(Uri Uri, Dictionary<string, string> Headers, byte[] Body);

    private sealed class StubHandler(Func<CapturedRequest, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ??
                                                 Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(header => header.Key, header => string.Join(", ", header.Value));
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var captured = new CapturedRequest(request.RequestUri!, headers, body);
            Requests.Add(captured);
            return respond(captured);
        }
    }
}
