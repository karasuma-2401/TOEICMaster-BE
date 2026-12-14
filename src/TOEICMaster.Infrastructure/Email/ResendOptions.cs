using System.ComponentModel.DataAnnotations;

namespace TOEICMaster.Infrastructure.Email;

public sealed class ResendOptions
{
    public const string SectionName = "Resend";

    public bool Enabled { get; init; }
    public string? ApiKey { get; init; }
    public string BaseUrl { get; init; } = "https://api.resend.com/";
    public string? FromAddress { get; init; }
    public string? FromName { get; init; }
    [Range(1, 120)] public int TimeoutSeconds { get; init; } = 15;

    public bool IsActive => Enabled || !string.IsNullOrWhiteSpace(ApiKey);
}
