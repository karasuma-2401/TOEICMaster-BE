using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public static class LrListeningTranslations
{
    private static readonly IReadOnlyDictionary<string, Translation> Translations = Load();

    // Keep Context plain text so existing importers, admin forms and API clients remain compatible.
    // Only append a translation when both the item code and the entire original transcript match.
    public static string? Translate(string code, string? context)
    {
        if (context is null || !Translations.TryGetValue(code, out var translation)) return context;
        var english = context.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(english)));
        if (!hash.Equals(translation.EnglishSha256, StringComparison.OrdinalIgnoreCase)) return context;
        return "English:\n" + english + "\n\nTiếng Việt:\n" + translation.Vietnamese;
    }

    private static IReadOnlyDictionary<string, Translation> Load()
    {
        using var stream = typeof(LrListeningTranslations).Assembly.GetManifestResourceStream(
            "TOEICMaster.Infrastructure.Persistence.Seeders.Data.collins-listening-translations.vi.json")
            ?? throw new InvalidOperationException("Listening transcript translations are missing.");
        var entries = JsonSerializer.Deserialize<Translation[]>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Listening transcript translations are invalid.");
        if (entries.Any(entry => entry.EnglishSha256.Length != 64 || string.IsNullOrWhiteSpace(entry.Vietnamese)))
            throw new InvalidOperationException("Listening transcript translations are incomplete.");
        return entries.ToDictionary(entry => entry.Code, StringComparer.Ordinal);
    }

    private sealed record Translation(string Code, string EnglishSha256, string Vietnamese);
}
