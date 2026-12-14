using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using MimeKit;
using TOEICMaster.Application.Email;

namespace TOEICMaster.Infrastructure.Email;

public sealed class ResendMailSender(
    HttpClient httpClient,
    IOptions<ResendOptions> resendOptions,
    IOptions<SmtpOptions> smtpOptions) : IMailSender
{
    private const int MaxTransientRetries = 2;

    public async Task SendAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.To);
        ArgumentException.ThrowIfNullOrWhiteSpace(message.Subject);

        var resend = resendOptions.Value;
        var smtp = smtpOptions.Value;
        var apiKey = resend.ApiKey?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Resend API key is not configured.");

        var fromAddress = !string.IsNullOrWhiteSpace(resend.FromAddress)
            ? resend.FromAddress.Trim()
            : smtp.FromAddress.Trim();
        if (string.IsNullOrWhiteSpace(fromAddress))
            throw new InvalidOperationException("Sender from-address is not configured.");

        var fromName = !string.IsNullOrWhiteSpace(resend.FromName)
            ? resend.FromName.Trim()
            : smtp.FromName.Trim();

        var endpoint = ResolveEndpoint(resend.BaseUrl);
        var payload = new ResendEmailRequest(
            FormatFrom(fromName, fromAddress),
            [message.To.Trim()],
            message.Subject,
            message.TextBody);

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            if (!httpClient.DefaultRequestHeaders.UserAgent.Any())
                request.Headers.UserAgent.ParseAdd("TOEICMaster-Api/1.0");
            request.Content = JsonContent.Create(payload);

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return;

            if (attempt < MaxTransientRetries && IsRetryableStatusCode(response.StatusCode))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)), cancellationToken);
                continue;
            }

            var detail = await ReadErrorDetailAsync(response, cancellationToken);
            var errorMessage = string.IsNullOrEmpty(detail)
                ? $"Resend API returned HTTP {(int)response.StatusCode} ({response.StatusCode})."
                : $"Resend API returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {detail}";
            throw new HttpRequestException(errorMessage, null, response.StatusCode);
        }
    }

    private Uri ResolveEndpoint(string baseUrl)
    {
        if (httpClient.BaseAddress is not null)
            return new Uri("emails", UriKind.Relative);

        var normalizedBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.resend.com/"
            : baseUrl.TrimEnd('/') + "/";
        return new Uri(new Uri(normalizedBaseUrl, UriKind.Absolute), "emails");
    }

    private static string FormatFrom(string fromName, string fromAddress)
    {
        if (string.IsNullOrWhiteSpace(fromName))
            return fromAddress;

        var sanitizedName = fromName.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
        if (sanitizedName.Length == 0)
            return fromAddress;

        return sanitizedName.IndexOfAny(['"', '<', '>', ',']) >= 0
            ? new MailboxAddress(sanitizedName, fromAddress).ToString()
            : $"{sanitizedName} <{fromAddress}>";
    }

    private static bool IsRetryableStatusCode(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    private static async Task<string> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
                return string.Empty;

            var normalized = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return normalized.Length > 400 ? normalized[..400] : normalized;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private sealed record ResendEmailRequest(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("text")] string Text);
}
