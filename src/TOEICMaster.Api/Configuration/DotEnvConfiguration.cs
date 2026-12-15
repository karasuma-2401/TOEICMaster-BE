using System.Text;

namespace TOEICMaster.Api.Configuration;

public static class DotEnvConfiguration
{
    internal const string PostgresKey = "ConnectionStrings:Postgres";
    private const string DatabaseConnectionStringAlias = "DATABASE_CONNECTION_STRING";

    private static readonly IReadOnlyDictionary<string, string> KeyMappings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [DatabaseConnectionStringAlias] = PostgresKey,
            ["JWT_SIGNING_KEY"] = "Jwt:SigningKey",
            ["GOOGLE_CLIENT_ID"] = "Google:ClientId",
            ["EMAIL_VERIFICATION_HASH_KEY"] = "EmailVerification:HashKey",
            ["SMTP_HOST"] = "Smtp:Host",
            ["SMTP_PORT"] = "Smtp:Port",
            ["SMTP_SECURITY"] = "Smtp:Security",
            ["SMTP_FROM_ADDRESS"] = "Smtp:FromAddress",
            ["SMTP_FROM_NAME"] = "Smtp:FromName",
            ["SMTP_USERNAME"] = "Smtp:Username",
            ["SMTP_PASSWORD"] = "Smtp:Password",
            ["RESEND_ENABLED"] = "Resend:Enabled",
            ["RESEND_API_KEY"] = "Resend:ApiKey",
            ["RESEND_BASE_URL"] = "Resend:BaseUrl",
            ["RESEND_FROM_ADDRESS"] = "Resend:FromAddress",
            ["RESEND_FROM_NAME"] = "Resend:FromName",
            ["RESEND_TIMEOUT_SECONDS"] = "Resend:TimeoutSeconds",
            ["MINIO_ROOT_USER"] = "Minio:AccessKey",
            ["MINIO_ROOT_PASSWORD"] = "Minio:SecretKey",
            ["MEDIATR_LICENSE_KEY"] = "MediatR:LicenseKey",
            ["GEMINI_ENABLED"] = "Gemini:Enabled",
            ["GEMINI_USE_WRITING_REFERENCE_ANSWERS"] = "Gemini:UseWritingReferenceAnswers",
            ["GEMINI_API_KEY"] = "Gemini:ApiKey",
            ["GEMINI_MODEL"] = "Gemini:Model",
            ["GEMINI_REQUEST_TIMEOUT_SECONDS"] = "Gemini:RequestTimeoutSeconds",
            ["GEMINI_RUBRIC_VERSION"] = "Gemini:RubricVersion",
            ["AZURE_SPEECH_ENABLED"] = "AzureSpeech:Enabled",
            ["AZURE_SPEECH_KEY"] = "AzureSpeech:Key",
            ["AZURE_SPEECH_REGION"] = "AzureSpeech:Region",
            ["AZURE_SPEECH_LOCALE"] = "AzureSpeech:Locale",
            ["AZURE_SPEECH_FFMPEG_PATH"] = "AzureSpeech:FfmpegPath",
            ["ADMIN_SEED_EMAIL"] = "AdminBootstrap:Email",
            ["ADMIN_SEED_PASSWORD"] = "AdminBootstrap:Password",
            ["ADMIN_SEED_DISPLAY_NAME"] = "AdminBootstrap:DisplayName"
        };

    public static string? FindFile(params string[] searchRoots)
    {
        foreach (var searchRoot in searchRoots.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var directory = new DirectoryInfo(Path.GetFullPath(searchRoot));
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, ".env");
                if (File.Exists(candidate))
                    return candidate;
                directory = directory.Parent;
            }
        }
        return null;
    }

    public static IConfigurationBuilder AddToeicMasterDotEnvFile(this IConfigurationBuilder configuration,
        string path) => configuration.AddInMemoryCollection(ReadFile(path));

    internal static void AddDemoProfileSeedConfiguration(this IConfigurationBuilder configuration, string path, string[] args)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException("TOEICMASTER_SEED_ENV_FILE must point to an existing configuration file.");

        var values = ReadFile(path);
        if (!values.TryGetValue(PostgresKey, out var target) || string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("TOEICMASTER_SEED_ENV_FILE must define a nonblank PostgreSQL connection string.");

        using var environment = new ConfigurationManager();
        environment.AddEnvironmentVariables();
        using var commandLine = new ConfigurationManager();
        commandLine.AddCommandLine(args);
        if (HasConflictingTarget(environment, target) || HasConflictingTarget(commandLine, target))
            throw new InvalidOperationException("A process environment or command-line PostgreSQL connection string conflicts with TOEICMASTER_SEED_ENV_FILE. Remove the conflicting override before seeding.");

        configuration.AddInMemoryCollection(values);
        configuration.AddEnvironmentVariables();
        configuration.AddCommandLine(args);
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [PostgresKey] = target });
    }

    private static bool HasConflictingTarget(IConfiguration source, string target) =>
        new[] { PostgresKey, "ConnectionStrings__Postgres", DatabaseConnectionStringAlias }
            .Any(key => source[key] is { } value && !string.Equals(value, target, StringComparison.Ordinal));

    private static Dictionary<string, string?> ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadLines(path, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
                line = line[7..].TrimStart();

            var separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            var key = line[..separator].Trim().TrimStart('\uFEFF');
            var value = Unquote(line[(separator + 1)..].Trim());
            if (key.Equals("REDIS_PASSWORD", StringComparison.OrdinalIgnoreCase))
            {
                values["ConnectionStrings:Redis"] =
                    $"localhost:6379,password={value},abortConnect=false,connectTimeout=3000,syncTimeout=3000";
                continue;
            }
            var configurationKey = KeyMappings.TryGetValue(key, out var mapped)
                ? mapped
                : key.Replace("__", ":", StringComparison.Ordinal);
            values[configurationKey] = value;
        }
        return values;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') ||
                                  (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1];
        return value;
    }
}
