namespace TOEICMaster.Infrastructure.AiUsage;

public sealed class AiPricingOptions
{
    public const string SectionName = "AiPricing";

    public GeminiTokenPricing GeminiDefault { get; set; } = new();
    public Dictionary<string, GeminiTokenPricing> GeminiModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public decimal AzurePronunciationUsdPerHour { get; set; } = 1.30m;
    public decimal AzureSttUsdPerHour { get; set; } = 1.00m;
}

public sealed class GeminiTokenPricing
{
    public decimal InputUsdPerMillion { get; set; } = 0.10m;
    public decimal OutputUsdPerMillion { get; set; } = 0.40m;
}
