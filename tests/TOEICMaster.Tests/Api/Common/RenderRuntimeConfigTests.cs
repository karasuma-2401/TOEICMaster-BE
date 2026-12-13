using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace TOEICMaster.Tests.Api.Common;

public sealed class RenderRuntimeConfigTests
{
    [Theory]
    [InlineData(null, "api.onrender.com", HttpStatusCode.BadRequest)]
    [InlineData(null, "localhost", HttpStatusCode.OK)]
    [InlineData("api.onrender.com", "api.onrender.com", HttpStatusCode.OK)]
    [InlineData("api.onrender.com", "other.onrender.com", HttpStatusCode.BadRequest)]
    [InlineData("*", "api.onrender.com", HttpStatusCode.OK)]
    public async Task Liveness_respects_allowed_hosts(string? allowedHosts, string host, HttpStatusCode expectedStatus)
    {
        var settings = new Dictionary<string, string?>();
        if (allowedHosts is not null)
            settings["AllowedHosts"] = allowedHosts;

        using var factory = new ApiFactory();
        using var configuredFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings)));
        using var client = configuredFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
    }

    [Theory]
    [InlineData("false", "192.0.2.100", "http")]
    [InlineData("true", "198.51.100.2", "https")]
    public async Task Forwarded_headers_respect_proxy_trust_and_the_two_hop_limit(
        string trustAllProxies, string expectedAddress, string expectedScheme)
    {
        using var factory = new ApiFactory();
        using var configuredFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ForwardedHeaders:TrustAllProxies"] = trustAllProxies,
                    ["ForwardedHeaders:ForwardLimit"] = "2",
                    ["ForwardedHeaders:KnownProxies:0"] = "192.0.2.200",
                    ["ForwardedHeaders:KnownNetworks:0"] = "198.51.100.0/24"
                })));

        var response = await configuredFactory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.100");
            context.Request.Method = HttpMethods.Get;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/health/live";
            context.Request.Headers["X-Forwarded-For"] = "203.0.113.1, 198.51.100.2, 192.0.2.3";
            context.Request.Headers["X-Forwarded-Proto"] = "http, https, http";
        });
        await using var responseBody = response.Response.Body;

        Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
        Assert.Equal(IPAddress.Parse(expectedAddress), response.Connection.RemoteIpAddress);
        Assert.Equal(expectedScheme, response.Request.Scheme);
    }
}
