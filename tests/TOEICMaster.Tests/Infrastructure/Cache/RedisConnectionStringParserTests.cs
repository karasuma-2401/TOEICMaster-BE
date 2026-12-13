using System.Net;
using TOEICMaster.Infrastructure.Cache;

namespace TOEICMaster.Tests.Infrastructure.Cache;

public sealed class RedisConnectionStringParserTests
{
    [Theory]
    [InlineData("rediss://default:test-password@cache.example.test:6379/0", true, 6379, "default", "test-password", 0, false)]
    [InlineData("redis://cache.example.test", false, 6379, null, null, null, false)]
    [InlineData("REDISS://user%40test:encoded%3A%2F%2B%25@cache.example.test:6380/2?abortConnect=true", true, 6380, "user@test", "encoded:/+%", 2, true)]
    [InlineData("redis://:test-password@cache.example.test/", false, 6379, null, "test-password", null, false)]
    [InlineData("redis://default@cache.example.test?abortConnect=false", false, 6379, "default", null, null, false)]
    public void Parse_handles_redis_uris(string value, bool ssl, int port, string? username,
        string? password, int? database, bool abortOnConnectFail)
    {
        var options = RedisConnectionStringParser.Parse(value);

        var endpoint = Assert.IsType<DnsEndPoint>(Assert.Single(options.EndPoints));
        Assert.Equal("cache.example.test", endpoint.Host);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal(ssl, options.Ssl);
        Assert.Equal(username, options.User);
        Assert.Equal(password, options.Password);
        Assert.Equal(database, options.DefaultDatabase);
        Assert.Equal(abortOnConnectFail, options.AbortOnConnectFail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_preserves_standard_stackexchange_options(bool abortOnConnectFail)
    {
        var options = RedisConnectionStringParser.Parse(
            $"localhost:6379,password=test-password,ssl=True,abortConnect={abortOnConnectFail},connectTimeout=100");

        Assert.Equal(new DnsEndPoint("localhost", 6379), Assert.Single(options.EndPoints));
        Assert.Equal("test-password", options.Password);
        Assert.True(options.Ssl);
        Assert.Equal(abortOnConnectFail, options.AbortOnConnectFail);
        Assert.Equal(100, options.ConnectTimeout);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public void Parse_rejects_missing_connection_strings(string? value)
    {
        Assert.ThrowsAny<ArgumentException>(() => RedisConnectionStringParser.Parse(value!));
    }

    [Theory]
    [InlineData("redis:/cache.example.test")]
    [InlineData("rediss:///0")]
    [InlineData("redis://cache.example.test/invalid")]
    [InlineData("redis://cache.example.test/-1")]
    [InlineData("redis://cache.example.test/1/2")]
    [InlineData("redis://cache.example.test/1/../2")]
    [InlineData("redis://cache.example.test/2147483648")]
    [InlineData("rediss://cache.example.test:invalid")]
    [InlineData("rediss://cache.example.test:")]
    [InlineData("rediss://cache.example.test:0")]
    [InlineData("redis://cache.example.test:65536")]
    [InlineData("redis://cache.example.test?abortConnect=not-a-boolean")]
    [InlineData("redis://cache.example.test#fragment")]
    [InlineData("rediss://default:%XX@cache.example.test")]
    public void Parse_rejects_malformed_redis_uris(string value)
    {
        Assert.Throws<FormatException>(() => RedisConnectionStringParser.Parse(value));
    }

    [Theory]
    [InlineData("rediss://default:test-password@cache.example.test/bad-index")]
    [InlineData("localhost:6379,password=test-password,ssl=test-password")]
    [InlineData("password=test-password")]
    public void Parse_errors_do_not_expose_credentials(string value)
    {
        var exception = Assert.Throws<FormatException>(() => RedisConnectionStringParser.Parse(value));

        Assert.DoesNotContain("test-password", exception.ToString());
    }
}
