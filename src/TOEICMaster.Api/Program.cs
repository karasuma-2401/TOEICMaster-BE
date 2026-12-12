using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;
using MediatR;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using TOEICMaster.Api.Configuration;
using TOEICMaster.Api.ExceptionHandling;
using TOEICMaster.Application;
using TOEICMaster.Application.Common.Interfaces;
using TOEICMaster.Application.Common.Security;
using TOEICMaster.Application.Exams;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Infrastructure;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;

var runAdminSeed = args.Any(argument => argument.Equals("--seed-admin", StringComparison.OrdinalIgnoreCase));
var runFlashcardSeed = args.Any(argument => argument.Equals("--seed-flashcards", StringComparison.OrdinalIgnoreCase));
var runLrReadingSeed = args.Any(argument => argument.Equals("--seed-lr-reading", StringComparison.OrdinalIgnoreCase));
var runLrListeningSeed = args.Any(argument => argument.Equals("--seed-lr-listening", StringComparison.OrdinalIgnoreCase));
var runLrTranslationsSeed = args.Any(argument => argument.Equals("--seed-lr-translations", StringComparison.OrdinalIgnoreCase));
var runWritingSeed = args.Any(argument => argument.Equals("--seed-writing", StringComparison.OrdinalIgnoreCase));
var runDemoProfileSeed = args.Any(argument => argument.Equals("--seed-demo-profile", StringComparison.OrdinalIgnoreCase));
var configurationArgs = args.Where(argument =>
    !argument.Equals("--seed-admin", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-flashcards", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-lr-reading", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-lr-listening", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-lr-translations", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-writing", StringComparison.OrdinalIgnoreCase) &&
    !argument.Equals("--seed-demo-profile", StringComparison.OrdinalIgnoreCase))
    .ToArray();
var builder = WebApplication.CreateBuilder(configurationArgs);
var dotEnvPath = Environment.GetEnvironmentVariable("TOEICMASTER_SEED_ENV_FILE") is { Length: > 0 } seedEnvFile
    && (runLrReadingSeed || runLrListeningSeed || runLrTranslationsSeed || runAdminSeed || runWritingSeed || runDemoProfileSeed)
    ? seedEnvFile
    : DotEnvConfiguration.FindFile(Directory.GetCurrentDirectory(), builder.Environment.ContentRootPath);
if (runDemoProfileSeed && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TOEICMASTER_SEED_ENV_FILE")) &&
    !File.Exists(dotEnvPath))
    throw new InvalidOperationException("TOEICMASTER_SEED_ENV_FILE must point to an existing configuration file.");
if (dotEnvPath is not null)
{
    builder.Configuration.AddToeicMasterDotEnvFile(dotEnvPath);
}
builder.Configuration.AddEnvironmentVariables();
if (configurationArgs.Length > 0)
    builder.Configuration.AddCommandLine(configurationArgs);
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

builder.Services.AddControllers()
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi(options =>
    options.AddOperationTransformer<MultipartFormFileOpenApiTransformer>());
builder.Services.AddForwardedHeadersConfiguration(builder.Configuration);
builder.Services.AddAuthRateLimiting();
builder.Services.AddSpeakingRateLimiting();
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    context.ProblemDetails.Extensions["traceId"] = Activity.Current?.Id ?? context.HttpContext.TraceIdentifier);
builder.Services.AddExceptionHandler<ValidationExceptionHandler>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddExceptionHandler(options => options.StatusCodeSelector = _ => StatusCodes.Status500InternalServerError);
builder.Services.AddApplication(builder.Configuration["MediatR:LicenseKey"]);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddPronunciation(builder.Configuration);
builder.Services.AddAuthorization(options => options.AddPolicy("AccountAdministration",
    policy => policy.RequireAuthenticatedUser().RequireRole("Admin")));
builder.Services.AddAuthorization(options => options.AddPolicy("AiCostMonitoring",
    policy => policy.RequireAuthenticatedUser().RequireRole("Admin", "Operator")));
builder.Services.AddAuthorization(options => options.AddPolicy("WritingAdministration",
    policy => policy.RequireAuthenticatedUser().RequireRole("Admin")));
builder.Services.AddAuthorization(options => options.AddPolicy("SpeakingAdministration",
    policy => policy.RequireAuthenticatedUser().RequireRole("Admin")));
builder.Services.AddAuthorization(options => options.AddPolicy("KnowledgeAdministration",
    policy => policy.RequireAuthenticatedUser().RequireRole("Admin")));
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();
if (app.Environment.IsDevelopment() && !runAdminSeed && !runFlashcardSeed && !runLrReadingSeed && !runLrListeningSeed && !runLrTranslationsSeed && !runWritingSeed && !runDemoProfileSeed
    && !app.Configuration.GetValue<bool>("Startup:SkipSeeders"))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
    await ExamDataSeeder.SeedSampleExamAsync(db, app.Lifetime.ApplicationStopping);
    await FlashcardDataSeeder.SeedBuiltInDecksAsync(db, app.Lifetime.ApplicationStopping);
}
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
    app.UseHsts();
app.Use((context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
        context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
        context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
        return Task.CompletedTask;
    });
    return next(context);
});
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors("Frontend");
app.UseAuthentication();
app.UseAuthLoginRateLimitContext();
app.UseRateLimiter();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(options => options
        .WithTitle("TOEICMaster API")
        .DisableAgent());
}
app.MapControllers();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

if (runDemoProfileSeed)
{
    var settings = app.Configuration.GetSection("DemoProfileSeed");
    var datasetPath = settings["DatasetPath"] ?? DemoProfileDataSeeder.DefaultDatasetRelativePath;
    if (settings["DatasetPath"] is null && !File.Exists(datasetPath))
    {
        for (var directory = new DirectoryInfo(app.Environment.ContentRootPath); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, DemoProfileDataSeeder.DefaultDatasetRelativePath);
            if (!File.Exists(candidate))
                continue;
            datasetPath = candidate;
            break;
        }
    }

    int? target = null;
    if (settings["TargetScore"] is { } rawTarget)
        target = int.TryParse(rawTarget, NumberStyles.Integer, CultureInfo.InvariantCulture, out var score) ? score
            : throw new InvalidOperationException("DemoProfileSeed:TargetScore must be an integer.");
    DateTimeOffset? anchor = null;
    if (settings["AnchorUtc"] is { } rawAnchor)
        anchor = DateTimeOffset.TryParse(rawAnchor, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant) ? instant
            : throw new InvalidOperationException("DemoProfileSeed:AnchorUtc must be an ISO 8601 date and time.");

    var dataset = DemoProfileDataSeeder.LoadDataset(datasetPath);
    DemoProfileDataSeeder.ValidateDataset(dataset);
    await using var scope = app.Services.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var seeder = new DemoProfileDataSeeder(services.GetRequiredService<ToeicDbContext>(),
        services.GetRequiredService<IPasswordHasher>(), services.GetRequiredService<TimeProvider>());
    var result = await seeder.SeedAsync(dataset, new DemoProfileSeedOptions(settings["Email"] ?? dataset.Learner.DefaultEmail,
        settings["Password"], settings["DisplayName"], target, anchor), app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Demo profile seed completed for {LearnerId}: learner created {LearnerCreated}, {Lr} L&R attempts, {Speaking} Speaking attempts, {Writing} Writing attempts, {Decks} decks, {Progress} progress records, {Matches} match records.",
        result.LearnerUserId, result.LearnerCreated, result.LrAttemptsCreated, result.SpeakingAttemptsCreated,
        result.WritingAttemptsCreated, result.CustomFlashcardDecksCreated, result.FlashcardProgressCreated, result.FlashcardMatchRecordsCreated);
    return;
}

if (runWritingSeed)
{
    var directory = app.Configuration["WritingSeed:BundleDirectory"];
    if (string.IsNullOrWhiteSpace(directory))
        throw new InvalidOperationException("Set WritingSeed:BundleDirectory to the local Writing bundle directory.");
    Guid? actor = null;
    if (app.Configuration["WritingSeed:ActorUserId"] is { Length: > 0 } rawActor)
        actor = Guid.TryParse(rawActor, out var id) && id != Guid.Empty ? id
            : throw new InvalidOperationException("WritingSeed:ActorUserId must be an administrator UUID.");
    await using var scope = app.Services.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var seeder = new WritingDataSeeder(services.GetRequiredService<ToeicDbContext>(),
        services.GetRequiredService<ISender>(), services.GetRequiredService<IWritingImageStore>(),
        services.GetRequiredService<TimeProvider>());
    var result = await seeder.SeedAsync(directory, actor, app.Lifetime.ApplicationStopping);
    // Environment-specific asset UUIDs for XLSX import; no secrets or signed URLs.
    await File.WriteAllTextAsync(Path.Combine(directory, "resolved-tests.json"),
        System.Text.Json.JsonSerializer.Serialize(result.Tests, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        { WriteIndented = true }), app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Writing seed completed: {Media} media, {Bank} practice items, {Tests} published tests created.",
        result.MediaCreated, result.PracticeItemsCreated, result.TestsPublished);
    return;
}

if (runAdminSeed)
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("--seed-admin is only allowed in the Development environment.");

    await using var scope = app.Services.CreateAsyncScope();
    var result = await scope.ServiceProvider.GetRequiredService<IAdminBootstrapSeeder>()
        .SeedAsync(CancellationToken.None);
    app.Logger.LogInformation("Admin bootstrap completed with action {Action}.", result.Action);
    return;
}

if (runFlashcardSeed)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
    await FlashcardDataSeeder.SeedBuiltInDecksAsync(db, CancellationToken.None);
    app.Logger.LogInformation("Built-in flashcard decks seeding completed.");
    return;
}

if (runLrReadingSeed)
{
    if (!Guid.TryParse(app.Configuration["LrSeed:ActorUserId"], out var actorId) || actorId == Guid.Empty)
        throw new InvalidOperationException("Provide an administrator ID in LrSeed:ActorUserId.");
    var datasetPath = app.Configuration["LrSeed:ReadingDatasetPath"];
    if (string.IsNullOrWhiteSpace(datasetPath))
        throw new InvalidOperationException("Provide the local Reading JSON file path in LrSeed:ReadingDatasetPath.");

    Guid? listeningRevisionId = null;
    var source = app.Configuration["LrSeed:ListeningRevisionId"];
    if (!string.IsNullOrWhiteSpace(source))
    {
        if (!Guid.TryParse(source, out var sourceId) || sourceId == Guid.Empty)
            throw new InvalidOperationException("LrSeed:ListeningRevisionId must be a valid revision ID.");
        listeningRevisionId = sourceId;
    }

    await using var dataset = File.OpenRead(datasetPath);
    await using var scope = app.Services.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var seeder = new LrReadingDataSeeder(services.GetRequiredService<ToeicDbContext>(),
        services.GetRequiredService<TimeProvider>(), () => services.GetRequiredService<IExamMediaStore>());
    var result = await seeder.SeedAsync(dataset, actorId, listeningRevisionId,
        app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation(
        "L&R seed completed. Exam published: {ExamPublished}. Practice items created: {PracticeItemsCreated}. Existing Practice items illustrated: {PracticeItemsIllustrated}.",
        result.ExamPublished, result.PracticeItemsCreated, result.PracticeItemsIllustrated);
    return;
}

if (runLrTranslationsSeed)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ToeicDbContext>();
    var timeProvider = scope.ServiceProvider.GetRequiredService<TimeProvider>();
    var seeder = new LrListeningTranslationSeeder(db, timeProvider);
    var actorUserId = builder.Configuration.GetValue<Guid?>("LrSeed:ActorUserId");
    var result = await seeder.SeedAsync(actorUserId, app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Listening translations: checked {Checked}, updated {Updated} practice items.",
        result.ItemsChecked, result.ItemsUpdated);
    return;
}

if (runLrListeningSeed)
{
    var bundleDir = Environment.GetEnvironmentVariable("TOEICMASTER_LR_LISTENING_BUNDLE_DIR");
    if (string.IsNullOrWhiteSpace(bundleDir))
        bundleDir = app.Configuration["LrSeed:ListeningBundleDir"];
    if (string.IsNullOrWhiteSpace(bundleDir))
        throw new InvalidOperationException(
            "Provide the Listening seed bundle directory via TOEICMASTER_LR_LISTENING_BUNDLE_DIR or LrSeed:ListeningBundleDir.");

    Guid? actorId = null;
    var actorRaw = app.Configuration["LrSeed:ActorUserId"];
    if (!string.IsNullOrWhiteSpace(actorRaw))
    {
        if (!Guid.TryParse(actorRaw, out var parsedActor) || parsedActor == Guid.Empty)
            throw new InvalidOperationException("LrSeed:ActorUserId must be a valid non-empty GUID.");
        actorId = parsedActor;
    }

    await using var scope = app.Services.CreateAsyncScope();
    var services = scope.ServiceProvider;
    var seeder = new LrListeningDataSeeder(
        services.GetRequiredService<ToeicDbContext>(),
        services.GetRequiredService<TimeProvider>(),
        () => services.GetRequiredService<IExamMediaStore>());
    var result = await seeder.SeedAsync(bundleDir, actorId, app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation(
        "L&R Listening seed completed. ScoreProfileCreated: {ScoreProfileCreated}, MediaAssetsCreated: {MediaAssetsCreated}, ExamsPublished: {ExamsPublished}, PracticeItemsCreated: {PracticeItemsCreated}.",
        result.ScoreProfileCreated, result.MediaAssetsCreated, result.ExamsPublished, result.PracticeItemsCreated);
    return;
}

app.Run();

public partial class Program;
