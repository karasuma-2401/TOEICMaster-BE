using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Application.Speaking.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.AiUsage;

namespace TOEICMaster.Infrastructure.Speaking.Evaluations;

/// <summary>
/// Azure Speech-to-text REST API for short audio with the pronunciation-assessment extension. Each answer is
/// converted to WAV and split into chunks of at most 30 seconds (the REST limit for pronunciation assessment);
/// chunk scores are combined weighted by duration. Answers are open-ended, so assessment runs unscripted.
/// </summary>
public sealed class AzureSpeakingSpeechAssessor(HttpClient httpClient, IOptions<AzureSpeechOptions> options,
    ISpeakingAudioConverter converter, IAiUsageLogger? usageLogger = null, TimeProvider? timeProvider = null)
    : ISpeakingSpeechAssessor
{
    private const string WavContentType = "audio/wav; codecs=audio/pcm; samplerate=16000";
    private const double IssueThreshold = 60;
    private static readonly string[] NoSpeechStatuses = ["NoMatch", "InitialSilenceTimeout", "BabbleTimeout"];

    public async Task<SpeakingSpeechResult> AssessAsync(byte[] audio, string contentType, string locale,
        CancellationToken cancellationToken, SpeakingSpeechUsageContext? usageContext = null)
    {
        var configuration = options.Value;
        if (!configuration.Enabled || string.IsNullOrWhiteSpace(configuration.Key))
            throw new SpeakingEvaluatorException("NOT_CONFIGURED",
                "Speaking AI evaluation service is not configured. Your attempt is still saved.", false);

        var chunks = await converter.ToWavChunksAsync(audio, contentType, cancellationToken);
        var results = new List<ChunkResult>();
        foreach (var chunk in chunks)
            results.Add(await AssessChunkAsync(chunk, locale, usageContext, cancellationToken));
        return Combine(results);
    }

    private async Task<ChunkResult> AssessChunkAsync(SpeakingWavChunk chunk, string locale,
        SpeakingSpeechUsageContext? usageContext, CancellationToken cancellationToken)
    {
        var prosody = locale.Equals("en-US", StringComparison.OrdinalIgnoreCase);
        var assessment = await SendAsync(chunk, locale, Assessment(null, prosody), true, usageContext, cancellationToken);
        if (assessment is not null)
            return assessment;

        // Some resources reject unscripted assessment. Recognize the speech, then assess it against its transcript.
        var recognized = (await SendAsync(chunk, locale, null, false, usageContext, cancellationToken))!;
        if (!recognized.Recognized)
            return recognized;
        return (await SendAsync(chunk, locale, Assessment(recognized.Lexical, prosody), false, usageContext,
            cancellationToken))!;
    }

    private async Task<ChunkResult?> SendAsync(SpeakingWavChunk chunk, string locale, string? assessmentHeader,
        bool canFallback, SpeakingSpeechUsageContext? usageContext, CancellationToken cancellationToken)
    {
        var configuration = options.Value;
        var uri = new Uri(configuration.SpeechToTextBaseUri(),
            "speech/recognition/conversation/cognitiveservices/v1?language=" + Uri.EscapeDataString(locale) +
            "&format=detailed");
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.Add("Ocp-Apim-Subscription-Key", configuration.Key);
        request.Headers.Accept.ParseAdd("application/json");
        if (assessmentHeader is not null)
            request.Headers.Add("Pronunciation-Assessment", assessmentHeader);
        request.Content = new ByteArrayContent(chunk.Wav);
        request.Content.Headers.TryAddWithoutValidation("Content-Type", WavContentType);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(configuration.RequestTimeoutSeconds));
        cancellationToken.ThrowIfCancellationRequested();
        var usage = new AiUsageCall(usageLogger, timeProvider ?? TimeProvider.System, AiProvider.AzureSpeech,
            AiUsageFeature.SpeakingSpeech, assessmentHeader is null ? AiCostEstimator.AzureSttModel : AiCostEstimator.AzurePronunciationModel,
            usageContext?.AttemptId, usageContext?.UserId);
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.BadRequest && canFallback)
            {
                usage.Fail("HTTP_400_FALLBACK", true);
                return null;
            }
            if (!response.IsSuccessStatusCode)
                throw ToProviderException(response);

            usage.BilledAudioSeconds = (decimal)chunk.Seconds;
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                cancellationToken: timeout.Token);
            var result = Recognition(body.RootElement, chunk.Seconds, requireScores: assessmentHeader is not null);
            usage.Succeed();
            return result;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            usage.Fail("SPEECH_TIMEOUT", true);
            throw new SpeakingEvaluatorException("SPEECH_TIMEOUT",
                "Speech recognition is taking longer than expected. The system will retry.", true,
                innerException: exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            usage.Fail("SPEECH_NETWORK_ERROR", true);
            throw new SpeakingEvaluatorException("SPEECH_NETWORK_ERROR",
                "Could not connect to the speech recognition service. The system will retry.", true, innerException: exception);
        }
        catch (SpeakingEvaluatorException exception)
        {
            usage.Fail(exception.FailureCode, exception.IsTransient);
            throw;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            var failure = InvalidResponse(exception);
            usage.Fail(failure.FailureCode, failure.IsTransient);
            throw failure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            usage.Fail("CANCELLED", true);
            throw;
        }
        finally
        {
            await usage.LogAsync(cancellationToken);
        }
    }

    /// <summary>Base64 JSON parameters of the Pronunciation-Assessment header.</summary>
    private static string Assessment(string? referenceText, bool prosody)
    {
        var parameters = new Dictionary<string, object>
        {
            ["GradingSystem"] = "HundredMark",
            ["Granularity"] = "Word",
            ["Dimension"] = "Comprehensive",
            ["EnableMiscue"] = false,
            ["EnableProsodyAssessment"] = prosody
        };
        if (referenceText is not null)
            parameters["ReferenceText"] = referenceText;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(parameters)));
    }

    internal static ChunkResult Recognition(JsonElement root, double seconds, bool requireScores)
    {
        var status = root.TryGetProperty("RecognitionStatus", out var value) ? value.GetString() : null;
        if (status is not null && NoSpeechStatuses.Contains(status))
            return ChunkResult.Silent(seconds);
        if (status != "Success")
            throw new SpeakingEvaluatorException("SPEECH_PROVIDER_ERROR",
                "The speech recognition service is experiencing an issue. The system will retry.", true);
        if (!root.TryGetProperty("NBest", out var candidates) || candidates.ValueKind != JsonValueKind.Array ||
            candidates.GetArrayLength() == 0)
            return ChunkResult.Silent(seconds);

        var best = candidates[0];
        var display = Text(best, "Display") ?? Text(root, "DisplayText") ?? string.Empty;
        var lexical = Text(best, "Lexical") ?? display;
        if (string.IsNullOrWhiteSpace(display))
            return ChunkResult.Silent(seconds);
        var accuracy = Score(best, "AccuracyScore");
        var fluency = Score(best, "FluencyScore");
        var pronunciation = Score(best, "PronScore");
        if (requireScores && (accuracy is null || fluency is null || pronunciation is null))
            throw new SpeakingEvaluatorException("PRONUNCIATION_UNAVAILABLE",
                "The speech recognition service did not return pronunciation scores. Please check the Azure Speech configuration.", false);

        var issues = new List<SpeakingWordIssue>();
        if (best.TryGetProperty("Words", out var words) && words.ValueKind == JsonValueKind.Array)
            foreach (var word in words.EnumerateArray())
            {
                var text = Text(word, "Word");
                var score = Score(word, "AccuracyScore");
                var errorType = Text(word, "ErrorType") ??
                                (word.TryGetProperty("PronunciationAssessment", out var assessment)
                                    ? Text(assessment, "ErrorType")
                                    : null);
                if (!string.IsNullOrWhiteSpace(text) && score is { } accuracyScore &&
                    (errorType == "Mispronunciation" || accuracyScore < IssueThreshold))
                    issues.Add(new SpeakingWordIssue(text, Math.Round(accuracyScore, 1)));
            }
        return new ChunkResult(true, display.Trim(), lexical.Trim(), seconds, accuracy ?? 0, fluency ?? 0,
            Score(best, "ProsodyScore"), pronunciation ?? 0, issues);
    }

    internal static SpeakingSpeechResult Combine(IReadOnlyList<ChunkResult> chunks)
    {
        var totalSeconds = Math.Round(chunks.Sum(chunk => chunk.Seconds), 2);
        var spoken = chunks.Where(chunk => chunk.Recognized).ToArray();
        if (spoken.Length == 0)
            return new SpeakingSpeechResult(SpeakingRecognitionStatus.NoSpeech, string.Empty, string.Empty,
                totalSeconds, 0, 0, null, 0, []);

        double Weighted(Func<ChunkResult, double> score) =>
            spoken.Sum(chunk => score(chunk) * chunk.Seconds) / spoken.Sum(chunk => chunk.Seconds);
        var withProsody = spoken.Where(chunk => chunk.Prosody is not null).ToArray();
        double? prosody = withProsody.Length == 0
            ? null
            : withProsody.Sum(chunk => chunk.Prosody!.Value * chunk.Seconds) / withProsody.Sum(chunk => chunk.Seconds);
        var issues = spoken.SelectMany(chunk => chunk.Issues).OrderBy(issue => issue.AccuracyScore)
            .DistinctBy(issue => issue.Word.ToLowerInvariant()).Take(20).ToArray();
        return new SpeakingSpeechResult(SpeakingRecognitionStatus.Recognized,
            string.Join(' ', spoken.Select(chunk => chunk.Display)), string.Join(' ', spoken.Select(chunk => chunk.Lexical)),
            totalSeconds, Weighted(chunk => chunk.Accuracy), Weighted(chunk => chunk.Fluency), prosody,
            Weighted(chunk => chunk.Pronunciation), issues);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Reads a score placed either on the element or in its nested PronunciationAssessment object.</summary>
    private static double? Score(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value) && value.TryGetDouble(out var score))
            return score;
        return element.TryGetProperty("PronunciationAssessment", out var assessment) &&
               assessment.ValueKind == JsonValueKind.Object && assessment.TryGetProperty(name, out var nested) &&
               nested.TryGetDouble(out var nestedScore)
            ? nestedScore
            : null;
    }

    private static SpeakingEvaluatorException ToProviderException(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            (int)response.StatusCode >= 500)
            return new SpeakingEvaluatorException(
                response.StatusCode == HttpStatusCode.TooManyRequests ? "SPEECH_QUOTA" : "SPEECH_PROVIDER_ERROR",
                "The speech recognition service is busy. The system will retry.", true, response.Headers.RetryAfter?.Delta);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new SpeakingEvaluatorException("SPEECH_AUTHENTICATION",
                "The speech recognition service is not configured properly.", false);
        return new SpeakingEvaluatorException("SPEECH_REJECTED",
            "The speech recognition service could not process this recording.", false);
    }

    private static SpeakingEvaluatorException InvalidResponse(Exception innerException) => new(
        "SPEECH_INVALID_RESPONSE", "The speech recognition service returned an invalid response. The system will retry.",
        true, innerException: innerException);

    internal sealed record ChunkResult(bool Recognized, string Display, string Lexical, double Seconds,
        double Accuracy, double Fluency, double? Prosody, double Pronunciation, IReadOnlyList<SpeakingWordIssue> Issues)
    {
        public static ChunkResult Silent(double seconds) => new(false, string.Empty, string.Empty, seconds, 0, 0,
            null, 0, []);
    }
}
