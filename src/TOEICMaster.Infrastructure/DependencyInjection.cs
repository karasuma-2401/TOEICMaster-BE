using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Minio;
using TOEICMaster.Application.Accounts;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Application.Common.Interfaces;
using TOEICMaster.Application.Common.Security;
using TOEICMaster.Application.Email;
using TOEICMaster.Application.ExamAttempts;
using TOEICMaster.Application.Exams;
using TOEICMaster.Application.ExerciseBank;
using TOEICMaster.Application.Flashcards;
using TOEICMaster.Application.Knowledge.Admin;
using TOEICMaster.Application.Profile;
using TOEICMaster.Application.Speaking;
using TOEICMaster.Application.Speaking.Admin;
using TOEICMaster.Application.Speaking.Attempts;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Application.Writing.Attempts;
using TOEICMaster.Application.Writing.Evaluations;
using TOEICMaster.Infrastructure.AiUsage;
using TOEICMaster.Infrastructure.Cache;
using TOEICMaster.Infrastructure.Email;
using TOEICMaster.Infrastructure.Health;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Accounts;
using TOEICMaster.Infrastructure.Persistence.AiUsage;
using TOEICMaster.Infrastructure.Persistence.ExamAttempts;
using TOEICMaster.Infrastructure.Persistence.Exams;
using TOEICMaster.Infrastructure.Persistence.ExerciseBank;
using TOEICMaster.Infrastructure.Persistence.Flashcards;
using TOEICMaster.Infrastructure.Persistence.Knowledge;
using TOEICMaster.Infrastructure.Persistence.Profiles;
using TOEICMaster.Infrastructure.Persistence.Speaking;
using TOEICMaster.Infrastructure.Persistence.Writing;
using TOEICMaster.Infrastructure.Repositories;
using TOEICMaster.Infrastructure.Security;
using TOEICMaster.Infrastructure.Speaking.Evaluations;
using TOEICMaster.Infrastructure.Storage;
using TOEICMaster.Infrastructure.Writing.Evaluations;

namespace TOEICMaster.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ConnectionStringsOptions>().Bind(configuration.GetSection("ConnectionStrings"))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddDbContext<ToeicDbContext>((provider, options) => options.UseNpgsql(
            provider.GetRequiredService<IOptions<ConnectionStringsOptions>>().Value.Postgres,
            provider => provider.EnableRetryOnFailure(3)));
        services.AddScoped<IExamAttemptRepository, EfExamAttemptRepository>();
        services.AddScoped<IAdminUserReader, AdminUserReader>();
        services.AddScoped<IAdminAiCostReader, EfAdminAiCostReader>();
        services.AddOptions<AiPricingOptions>().Bind(configuration.GetSection(AiPricingOptions.SectionName))
            .Validate(options => options.AzurePronunciationUsdPerHour >= 0 && options.AzureSttUsdPerHour >= 0 &&
                options.GeminiModels.Values.Append(options.GeminiDefault)
                    .All(rate => rate.InputUsdPerMillion >= 0 && rate.OutputUsdPerMillion >= 0),
                "AI pricing rates must be nonnegative.").ValidateOnStart();
        services.AddSingleton<IAiCostEstimator, AiCostEstimator>();
        services.AddSingleton<IAiUsageLogger, EfAiUsageLogger>();
        services.AddScoped<IAdminUserRepository, EfAdminUserRepository>();
        services.AddScoped<IExamRepository, EfExamRepository>();
        services.AddScoped<ILrExerciseBankRepository, EfLrExerciseBankRepository>();
        services.AddScoped<ILrPracticeAttemptRepository, EfLrPracticeAttemptRepository>();
        services.AddScoped<IFlashcardRepository, EfFlashcardRepository>();
        services.AddSingleton<ILrExerciseBankImportParser, XlsxLrExerciseBankImportParser>();
        services.AddScoped<IExamMediaStore, MinioExamMediaStore>();
        services.AddHostedService<ExamMediaUploadIntentRetentionWorker>();
        services.AddScoped<IProfileRepository, EfProfileRepository>();
        services.AddScoped<IAvatarStore, MinioAvatarStore>();
        services.AddScoped<IWritingAdminRepository, EfWritingAdminRepository>();
        services.AddScoped<IWritingAttemptRepository, EfWritingAttemptRepository>();
        services.AddScoped<IWritingEvaluationRepository, EfWritingEvaluationRepository>();
        services.AddScoped<IWritingImageStore, MinioWritingImageStore>();
        services.AddScoped<IKnowledgeAdminRepository, EfKnowledgeAdminRepository>();
        services.AddScoped<TOEICMaster.Application.Knowledge.IKnowledgeReader, EfKnowledgeReader>();
        services.AddScoped<IKnowledgeMediaStore, MinioKnowledgeMediaStore>();
        services.AddSingleton<IWritingExerciseImportParser, XlsxWritingExerciseImportParser>();
        services.AddSingleton<IWritingTestImportParser, XlsxWritingTestImportParser>();
        services.AddScoped<ISpeakingAdminRepository, EfSpeakingAdminRepository>();
        services.AddScoped<ISpeakingAttemptRepository, EfSpeakingAttemptRepository>();
        services.AddScoped<ISpeakingMediaStore, MinioSpeakingMediaStore>();
        services.AddHostedService<SpeakingRecordingRetentionWorker>();
        services.AddSpeakingEvaluation(configuration);
        services.AddOptions<GeminiOptions>().Bind(configuration.GetSection(GeminiOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(options => !options.Enabled || !string.IsNullOrWhiteSpace(options.ApiKey),
                "Gemini API key is required when Gemini is enabled.")
            .ValidateOnStart();
        services.AddHttpClient<GeminiWritingEvaluator>(client =>
        {
            client.BaseAddress = new Uri("https://generativelanguage.googleapis.com/");
        });
        services.AddScoped<IWritingEvaluator>(provider => provider.GetRequiredService<IOptions<GeminiOptions>>().Value.Enabled
            ? provider.GetRequiredService<GeminiWritingEvaluator>()
            : new DisabledWritingEvaluator());
        services.AddScoped<IWritingEvaluationSettings, GeminiWritingEvaluationSettings>();
        services.AddScoped<IWritingEvaluationProcessor, WritingEvaluationProcessor>();
        services.AddHostedService<WritingEvaluationWorker>();
        var redisConnectionString = configuration.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(redisConnectionString))
        {
            services.AddDistributedMemoryCache();
        }
        else
        {
            var redisOptions = RedisConnectionStringParser.Parse(redisConnectionString);
            services.AddStackExchangeRedisCache(options =>
            {
                options.InstanceName = "toeicmaster:";
                options.ConfigurationOptions = redisOptions;
            });
        }
        services.AddOptions<MinioOptions>().Bind(configuration.GetSection(MinioOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IMinioClient>(provider =>
        {
            var options = provider.GetRequiredService<IOptions<MinioOptions>>().Value;
            return new MinioClient().WithEndpoint(options.Endpoint)
                .WithCredentials(options.AccessKey, options.SecretKey).WithSSL(options.UseSsl).Build();
        });
        services.AddOptions<ResendOptions>().Bind(configuration.GetSection(ResendOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(options => !options.Enabled || !string.IsNullOrWhiteSpace(options.ApiKey),
                "Resend API key is required when Resend is enabled.")
            .Validate(options => !options.IsActive ||
                                 (Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
                                  uri.Scheme is "http" or "https"),
                "Resend base URL must be a valid HTTP or HTTPS URI.")
            .Validate(options => string.IsNullOrWhiteSpace(options.FromAddress) ||
                                 new EmailAddressAttribute().IsValid(options.FromAddress),
                "Resend from-address must be a valid email address.")
            .ValidateOnStart();
        services.AddOptions<SmtpOptions>().Bind(configuration.GetSection(SmtpOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate<IOptions<ResendOptions>>(
                (smtp, resend) => smtp.UseDevelopmentSink || resend.Value.IsActive || !string.IsNullOrWhiteSpace(smtp.Host),
                "SMTP host is required unless the development mail sink or Resend is enabled.")
            .Validate<IOptions<ResendOptions>>(
                (smtp, resend) => HasValidMailFromAddress(smtp, resend.Value),
                "A valid mail from-address is required unless the development mail sink is enabled.")
            .Validate(options => Enum.IsDefined(options.Security), "Invalid SMTP security mode.")
            .Validate(options => string.IsNullOrEmpty(options.Username) == string.IsNullOrEmpty(options.Password),
                "Configure both SMTP username and password, or neither.")
            .ValidateOnStart();
        services.AddHttpClient<ResendMailSender>((provider, client) =>
        {
            var resend = provider.GetRequiredService<IOptions<ResendOptions>>().Value;
            if (Uri.TryCreate(resend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
                client.BaseAddress = baseUri;
            client.Timeout = TimeSpan.FromSeconds(resend.TimeoutSeconds);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("TOEICMaster-Api/1.0");
        });
        services.AddTransient<SmtpMailSender>();
        services.AddTransient<DevelopmentMailSink>();
        services.AddTransient<IMailSender>(provider =>
        {
            var smtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
            if (smtp.UseDevelopmentSink)
                return provider.GetRequiredService<DevelopmentMailSink>();

            var resend = provider.GetRequiredService<IOptions<ResendOptions>>().Value;
            return resend.IsActive
                ? provider.GetRequiredService<ResendMailSender>()
                : provider.GetRequiredService<SmtpMailSender>();
        });
        services.AddScoped<IEmailOutboxProcessor, EmailOutboxProcessor>();
        services.AddHostedService<EmailOutboxWorker>();
        services.AddOptions<JwtOptions>().Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(options => options.RememberMeRefreshTokenDays >= options.RefreshTokenDays,
                "Remember-me session lifetime must not be shorter than the standard session lifetime.")
            .ValidateOnStart();
        services.AddOptions<GoogleIdentityOptions>().Bind(configuration.GetSection(GoogleIdentityOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<EmailVerificationOptions>()
            .Bind(configuration.GetSection(EmailVerificationOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<PasswordResetOptions>()
            .Bind(configuration.GetSection(PasswordResetOptions.SectionName))
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AdminBootstrapOptions>().Bind(configuration.GetSection(AdminBootstrapOptions.SectionName));
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>>((bearerOptions, jwtOptions) =>
            {
                var jwt = jwtOptions.Value;
                bearerOptions.MapInboundClaims = false;
                bearerOptions.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = JwtRegisteredClaimNames.Name,
                    RoleClaimType = ClaimTypes.Role
                };
                bearerOptions.Events = new JwtBearerEvents
                {
                    OnTokenValidated = async context =>
                    {
                        var subject = context.Principal?.FindFirstValue(JwtRegisteredClaimNames.Sub);
                        var role = context.Principal?.FindFirstValue(ClaimTypes.Role);
                        var securityStamp = context.Principal?.FindFirstValue(SecurityClaimTypes.SecurityStamp);
                        if (!Guid.TryParse(subject, out var userId))
                        {
                            context.Fail("Access token subject is missing or invalid.");
                            return;
                        }

                        var validator = context.HttpContext.RequestServices
                            .GetRequiredService<IAccessTokenPrincipalValidator>();
                        if (!await validator.IsValidAsync(userId, role, securityStamp, context.HttpContext.RequestAborted))
                            context.Fail("Access token is no longer valid.");
                    }
                };
            });
        services.AddAuthorization();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
        services.AddSingleton<IAuthenticationTokenService, JwtAuthenticationTokenService>();
        services.AddScoped<IAccessTokenPrincipalValidator, EfAccessTokenPrincipalValidator>();
        services.AddScoped<IAdminBootstrapSeeder, AdminBootstrapSeeder>();
        services.AddSingleton<IGoogleIdentityVerifier, GoogleIdentityVerifier>();
        services.AddSingleton<IEmailVerificationCodeService, EmailVerificationCodeService>();
        services.AddSingleton<IPasswordResetTokenService, PasswordResetTokenService>();
        services.AddScoped<IUserRegistrationRepository, EfUserRegistrationRepository>();
        services.AddScoped<IAuthenticationRepository, EfAuthenticationRepository>();
        services.AddScoped<IExternalLoginRepository, EfExternalLoginRepository>();
        services.AddScoped<IPasswordResetRepository, EfPasswordResetRepository>();
        services.AddHealthChecks()
            .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"], timeout: TimeSpan.FromSeconds(10))
            .AddCheck<RedisHealthCheck>("redis", tags: ["ready"], timeout: TimeSpan.FromSeconds(10))
            .AddCheck<MinioHealthCheck>("minio", tags: ["ready"], timeout: TimeSpan.FromSeconds(10))
            .AddCheck<SmtpHealthCheck>("smtp", tags: ["ready"], timeout: TimeSpan.FromSeconds(10));
        return services;
    }

    private static bool HasValidMailFromAddress(SmtpOptions smtp, ResendOptions resend)
    {
        if (smtp.UseDevelopmentSink)
            return true;

        var effectiveFromAddress = resend.IsActive && !string.IsNullOrWhiteSpace(resend.FromAddress)
            ? resend.FromAddress
            : smtp.FromAddress;
        return !string.IsNullOrWhiteSpace(effectiveFromAddress) &&
               new EmailAddressAttribute().IsValid(effectiveFromAddress);
    }
}
