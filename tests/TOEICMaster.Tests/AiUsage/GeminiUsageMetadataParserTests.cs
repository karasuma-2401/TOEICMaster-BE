using System.Text.Json;
using TOEICMaster.Infrastructure.AiUsage;

namespace TOEICMaster.Tests.AiUsage;

public sealed class GeminiUsageMetadataParserTests
{
    [Theory]
    [InlineData("""{"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":20,"totalTokenCount":30}}""", 10, 20, 30)]
    [InlineData("""{"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":20,"thoughtsTokenCount":5,"totalTokenCount":36}}""", 10, 25, 36)]
    [InlineData("""{"usageMetadata":{"thoughtsTokenCount":5}}""", null, 5, null)]
    [InlineData("""{"usageMetadata":{"promptTokenCount":-1,"candidatesTokenCount":"3","totalTokenCount":7}}""", null, null, 7)]
    [InlineData("""{"usageMetadata":{"promptTokenCount":2147483648,"candidatesTokenCount":1.5}}""", null, null, null)]
    [InlineData("""{"usageMetadata":[]}""", null, null, null)]
    [InlineData("{}", null, null, null)]
    [InlineData("null", null, null, null)]
    public void Extracts_only_valid_usage_counts(string json, int? input, int? output, int? total)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new GeminiUsageMetadata(input, output, total), GeminiUsageMetadataParser.Parse(document.RootElement));
    }
}
