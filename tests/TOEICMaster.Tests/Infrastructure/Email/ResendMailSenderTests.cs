using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TOEICMaster.Application.Email;
using TOEICMaster.Infrastructure;
using TOEICMaster.Infrastructure.Email;
using TOEICMaster.Infrastructure.Health;

namespace TOEICMaster.Tests.Infrastructure.Email;

public sealed class ResendMailSenderTests
{
    [Fact]
    public async Task Sender_delivers_message_over_resend_http_api()
    {
        var handler = new StubHttpMessageHandler((_, attempt) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"email_123"}""", Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.resend.com/")
        };
        var sender = new ResendMailSender(
            httpClient,
            Options.Create(new ResendOptions
            {
                Enabled = true,
                ApiKey = "re_test_key_123",
                FromAddress = "noreply@toeicmaster.test",
                FromName = "TOEICMaster Support"
            }),
            Options.Create(new SmtpOptions()));

        await sender.SendAsync(new MailMessage("student@toeicmaster.test", "Verify email", "Code: 123456"));

        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("https://api.resend.com/emails", captured.Uri);
        Assert.Equal("Bearer re_test_key_123", captured.Authorization);
        Assert.False(string.IsNullOrWhiteSpace(captured.UserAgent));

        using var payload = JsonDocument.Parse(captured.Body);
        Assert.Equal("TOEICMaster Support <noreply@toeicmaster.test>", payload.RootElement.GetProperty("from").GetString());
        Assert.Equal(["student@toeicmaster.test"],
            payload.RootElement.GetProperty("to").EnumerateArray().Select(item => item.GetString()!).ToArray());
        Assert.Equal("Verify email", payload.RootElement.GetProperty("subject").GetString());
        Assert.Equal("Code: 123456", payload.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Sender_falls_back_to_smtp_from_fields_when_resend_from_is_omitted()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);
        var sender = new ResendMailSender(
            httpClient,
            Options.Create(new ResendOptions
            {
                ApiKey = "re_test_key_123",
                BaseUrl = "https://api.resend.test"
            }),
            Options.Create(new SmtpOptions
            {
                FromAddress = "fallback@toeicmaster.test",
                FromName = "Fallback Sender"
            }));

        await sender.SendAsync(new MailMessage("student@toeicmaster.test", "Reset", "Token"));

        var captured = Assert.Single(handler.Requests);
        Assert.Equal("https://api.resend.test/emails", captured.Uri);
        using var payload = JsonDocument.Parse(captured.Body);
        Assert.Equal("Fallback Sender <fallback@toeicmaster.test>", payload.RootElement.GetProperty("from").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Sender_retries_transient_http_errors_and_succeeds(HttpStatusCode transientStatus)
    {
        var handler = new StubHttpMessageHandler((_, attempt) =>
        {
            if (attempt < 2)
            {
                return Task.FromResult(new HttpResponseMessage(transientStatus)
                {
                    Content = new StringContent("""{"message":"rate limited"}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var httpClient = new HttpClient(handler);
        var sender = new ResendMailSender(
            httpClient,
            Options.Create(new ResendOptions { ApiKey = "re_test_key", FromAddress = "noreply@toeicmaster.test" }),
            Options.Create(new SmtpOptions()));

        await sender.SendAsync(new MailMessage("student@toeicmaster.test", "Verify", "Code"));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Sender_does_not_retry_permanent_403_failure_and_redacts_api_key()
    {
        const string secretKey = "re_super_secret_token";
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"name":"validation_error","message":"Domain not verified"}""",
                    Encoding.UTF8, "application/json")
            }));
        using var httpClient = new HttpClient(handler);
        var sender = new ResendMailSender(
            httpClient,
            Options.Create(new ResendOptions { ApiKey = secretKey, FromAddress = "noreply@toeicmaster.test" }),
            Options.Create(new SmtpOptions()));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            sender.SendAsync(new MailMessage("student@toeicmaster.test", "Verify", "Code")));

        Assert.Single(handler.Requests);
        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.Contains("Domain not verified", exception.Message);
        Assert.DoesNotContain(secretKey, exception.Message);
    }

    [Fact]
    public async Task Infrastructure_resolves_resend_sender_without_smtp_host_and_skips_smtp_health_check()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=127.0.0.1",
                ["Jwt:SigningKey"] = "12345678901234567890123456789012",
                ["EmailVerification:HashKey"] = "12345678901234567890123456789012",
                ["Resend:ApiKey"] = "re_test_key_123",
                ["Resend:FromAddress"] = "noreply@toeicmaster.test"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddInfrastructure(configuration)
            .BuildServiceProvider();

        var sender = provider.GetRequiredService<IMailSender>();
        var smtpOptions = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
        var resendOptions = provider.GetRequiredService<IOptions<ResendOptions>>().Value;
        var healthResult = await new SmtpHealthCheck(
            Options.Create(smtpOptions),
            Options.Create(resendOptions)).CheckHealthAsync(new HealthCheckContext());

        Assert.IsType<ResendMailSender>(sender);
        Assert.Equal(HealthStatus.Healthy, healthResult.Status);
        Assert.Contains("Resend", healthResult.Description);
    }

    [Fact]
    public void Infrastructure_prefers_development_mail_sink_even_when_resend_is_configured()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=127.0.0.1",
                ["Smtp:UseDevelopmentSink"] = "true",
                ["Resend:ApiKey"] = "re_test_key_123",
                ["Resend:FromAddress"] = "noreply@toeicmaster.test"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddInfrastructure(configuration)
            .BuildServiceProvider();

        var sender = provider.GetRequiredService<IMailSender>();
        Assert.IsType<DevelopmentMailSink>(sender);
    }

    [Fact]
    public void Infrastructure_rejects_enabled_resend_without_api_key()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=127.0.0.1",
                ["Resend:Enabled"] = "true",
                ["Resend:FromAddress"] = "noreply@toeicmaster.test"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddLogging()
            .AddInfrastructure(configuration)
            .BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<ResendOptions>>().Value);
        Assert.Contains("Resend API key", exception.Message);
    }

    [Fact]
    public void Outbox_processor_classifies_http_and_timeout_failures()
    {
        Assert.True(EmailOutboxProcessor.IsTransientFailure(
            new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests)));
        Assert.True(EmailOutboxProcessor.IsTransientFailure(
            new HttpRequestException("unavailable", null, HttpStatusCode.ServiceUnavailable)));
        Assert.True(EmailOutboxProcessor.IsTransientFailure(
            new HttpRequestException("network failure")));
        Assert.True(EmailOutboxProcessor.IsTransientFailure(
            new TaskCanceledException("timed out", new TimeoutException())));
        Assert.False(EmailOutboxProcessor.IsTransientFailure(
            new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden)));
        Assert.False(EmailOutboxProcessor.IsTransientFailure(
            new HttpRequestException("unprocessable", null, HttpStatusCode.UnprocessableEntity)));
    }

    private sealed record CapturedRequest(HttpMethod Method, string Uri, string? Authorization, string UserAgent, string Body);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                request.Headers.Authorization?.ToString(),
                request.Headers.UserAgent.ToString(),
                body));
            return await responder(request, Requests.Count);
        }
    }
}
