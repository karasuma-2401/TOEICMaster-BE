using Microsoft.Extensions.Options;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.AiUsage;

public sealed class AiCostEstimator(IOptions<AiPricingOptions> options) : IAiCostEstimator
{
    public const string AzurePronunciationModel = "azure-speech-pronunciation-assessment";
    public const string AzureSttModel = "azure-speech-stt";

    public decimal EstimateCostUsd(AiProvider provider, AiUsageFeature feature, string model,
        int? inputTokens, int? outputTokens, decimal? audioDurationSeconds, bool isBillable)
    {
        if (!isBillable)
            return 0m;

        var pricing = options.Value;
        var cost = provider switch
        {
            AiProvider.Gemini => EstimateGemini(pricing, model, inputTokens, outputTokens),
            AiProvider.AzureSpeech => Math.Max(0m, audioDurationSeconds ?? 0m) / 3600m *
                (model == AzureSttModel ? pricing.AzureSttUsdPerHour : pricing.AzurePronunciationUsdPerHour),
            _ => 0m
        };
        return decimal.Round(cost, 8, MidpointRounding.AwayFromZero);
    }

    private static decimal EstimateGemini(AiPricingOptions pricing, string model, int? inputTokens, int? outputTokens)
    {
        var modelName = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model[7..] : model;
        var rates = pricing.GeminiModels.GetValueOrDefault(modelName) ?? pricing.GeminiDefault;
        return (Math.Max(0, inputTokens ?? 0) * rates.InputUsdPerMillion +
            Math.Max(0, outputTokens ?? 0) * rates.OutputUsdPerMillion) / 1_000_000m;
    }
}
