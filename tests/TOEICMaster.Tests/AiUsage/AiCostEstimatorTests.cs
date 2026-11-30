using Microsoft.Extensions.Options;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.AiUsage;

namespace TOEICMaster.Tests.AiUsage;

public sealed class AiCostEstimatorTests
{
    private static readonly AiCostEstimator Estimator = new(Options.Create(new AiPricingOptions
    {
        GeminiModels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["gemini-2.5-pro"] = new() { InputUsdPerMillion = 1.25m, OutputUsdPerMillion = 10m }
        }
    }));

    [Fact]
    public void Gemini_uses_model_overrides_or_fallback_rates()
    {
        Assert.Equal(1.125m, Estimator.EstimateCostUsd(AiProvider.Gemini, AiUsageFeature.WritingEvaluation,
            "models/GEMINI-2.5-PRO", 100_000, 100_000, null, true));
        Assert.Equal(0.05m, Estimator.EstimateCostUsd(AiProvider.Gemini, AiUsageFeature.SpeakingLanguage,
            "unknown-model", 100_000, 100_000, null, true));
        Assert.Equal(0.01m, Estimator.EstimateCostUsd(AiProvider.Gemini, AiUsageFeature.SpeakingLanguage,
            "unknown-model", 100_000, null, null, true));
    }

    [Fact]
    public void Azure_rates_depend_on_model_and_round_to_eight_decimals()
    {
        Assert.Equal(0.00036111m, Estimator.EstimateCostUsd(AiProvider.AzureSpeech, AiUsageFeature.SpeakingSpeech,
            AiCostEstimator.AzurePronunciationModel, null, null, 1m, true));
        Assert.Equal(0.00027778m, Estimator.EstimateCostUsd(AiProvider.AzureSpeech, AiUsageFeature.SpeakingSpeech,
            AiCostEstimator.AzureSttModel, null, null, 1m, true));
    }

    [Fact]
    public void Non_billable_or_unreported_usage_costs_nothing()
    {
        Assert.Equal(0m, Estimator.EstimateCostUsd(AiProvider.AzureSpeech, AiUsageFeature.Pronunciation,
            AiCostEstimator.AzurePronunciationModel, null, null, 2m, false));
        Assert.Equal(0m, Estimator.EstimateCostUsd(AiProvider.Gemini, AiUsageFeature.WritingEvaluation,
            "gemini-2.5-pro", 1000, 1000, null, false));
        Assert.Equal(0m, Estimator.EstimateCostUsd(AiProvider.Gemini, AiUsageFeature.WritingEvaluation,
            "gemini-2.5-pro", null, null, null, true));
    }
}
