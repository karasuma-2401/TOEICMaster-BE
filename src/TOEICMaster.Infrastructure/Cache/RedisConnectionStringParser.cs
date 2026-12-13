using System.Globalization;
using StackExchange.Redis;

namespace TOEICMaster.Infrastructure.Cache;

public static class RedisConnectionStringParser
{
    public static ConfigurationOptions Parse(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        connectionString = connectionString.Trim();

        if (connectionString.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) ||
            connectionString.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            return ParseUri(connectionString);
        }

        ConfigurationOptions options;
        try
        {
            options = ConfigurationOptions.Parse(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new FormatException("Invalid StackExchange.Redis connection string.");
        }

        if (options.EndPoints.Count == 0)
            throw new FormatException("The Redis connection string must specify at least one endpoint.");

        return options;
    }

    private static ConfigurationOptions ParseUri(string connectionString)
    {
        if (!Uri.TryCreate(connectionString, UriKind.Absolute, out var uri) ||
            !uri.IsWellFormedOriginalString() || string.IsNullOrEmpty(uri.Host) ||
            uri.Port == 0 || uri.Fragment.Length > 0)
        {
            throw new FormatException("Invalid Redis URI. Use redis:// or rediss:// with a valid host and optional port.");
        }

        var abortOnConnectFail = false;
        const string abortConnectOption = "?abortConnect=";
        if (uri.Query.Length > 0 &&
            (!uri.Query.StartsWith(abortConnectOption, StringComparison.OrdinalIgnoreCase) ||
             !bool.TryParse(uri.Query.AsSpan(abortConnectOption.Length), out abortOnConnectFail)))
        {
            throw new FormatException("The only supported Redis URI query option is abortConnect=true or abortConnect=false.");
        }

        var options = new ConfigurationOptions
        {
            Ssl = uri.Scheme == "rediss",
            AbortOnConnectFail = abortOnConnectFail
        };
        options.EndPoints.Add(uri.IdnHost, uri.IsDefaultPort ? 6379 : uri.Port);

        var userInfo = uri.UserInfo.AsSpan();
        var credentialSeparator = userInfo.IndexOf(':');
        var username = credentialSeparator < 0 ? userInfo : userInfo[..credentialSeparator];
        if (!username.IsEmpty)
            options.User = Uri.UnescapeDataString(username.ToString());
        if (credentialSeparator >= 0 && credentialSeparator < userInfo.Length - 1)
            options.Password = Uri.UnescapeDataString(userInfo[(credentialSeparator + 1)..].ToString());

        // Inspect the original path because Uri may normalize away invalid dot segments.
        var authorityStart = uri.Scheme.Length + "://".Length;
        var authorityAndPath = connectionString.AsSpan(authorityStart..(connectionString.Length - uri.Query.Length));
        var pathStart = authorityAndPath.IndexOf('/');
        var authority = pathStart < 0 ? authorityAndPath : authorityAndPath[..pathStart];
        if (authority.EndsWith(":"))
            throw new FormatException("A Redis URI port must be a number between 1 and 65535.");

        if (pathStart >= 0 && pathStart < authorityAndPath.Length - 1)
        {
            if (!int.TryParse(authorityAndPath[(pathStart + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var database))
                throw new FormatException("The Redis URI path must be a single non-negative database index.");

            options.DefaultDatabase = database;
        }

        return options;
    }
}
