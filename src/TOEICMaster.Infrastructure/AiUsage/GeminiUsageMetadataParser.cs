using System.Text.Json;

namespace TOEICMaster.Infrastructure.AiUsage;

internal readonly record struct GeminiUsageMetadata(int? InputTokens, int? OutputTokens, int? TotalTokens);

internal static class GeminiUsageMetadataParser
{
    public static GeminiUsageMetadata Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usageMetadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object)
            return default;

        var output = ReadCount(metadata, "candidatesTokenCount");
        var thinking = ReadCount(metadata, "thoughtsTokenCount");
        if (thinking is not null)
            output = (int)Math.Min(int.MaxValue, (long)(output ?? 0) + thinking.Value);

        return new GeminiUsageMetadata(ReadCount(metadata, "promptTokenCount"), output,
            ReadCount(metadata, "totalTokenCount"));
    }

    private static int? ReadCount(JsonElement metadata, string property) =>
        metadata.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var count) && count >= 0 ? count : null;
}
