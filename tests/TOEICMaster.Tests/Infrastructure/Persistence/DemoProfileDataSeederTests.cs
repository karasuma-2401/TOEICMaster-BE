using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;
using TOEICMaster.Infrastructure.Security;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class DemoProfileDataSeederTests
{
    internal const string Email = "demo-profile@test.invalid";
    internal static readonly DateTimeOffset Anchor = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private const string Namespace = "TOEICMaster.Infrastructure.Persistence.Seeders.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Accepts_a_complete_independent_dataset() => Validate(CreateDataset());

    [Theory]
    [InlineData("lrAttempts/1/key", "lr-0")]
    [InlineData("speakingAttempts/1/key", "speaking-0")]
    [InlineData("writingAttempts/1/key", "writing-0")]
    [InlineData("lrAttempts/0/listeningRawCorrect", "101")]
    [InlineData("lrAttempts/0/readingRawCorrect", "-1")]
    [InlineData("lrAttempts/5/daysAgo", "0")]
    [InlineData("lrAttempts/0/daysAgo", "31")]
    [InlineData("lrAttempts/2/daysAgo", "28")]
    [InlineData("speakingAttempts/5/daysAgo", "0")]
    [InlineData("speakingAttempts/0/daysAgo", "31")]
    [InlineData("speakingAttempts/2/daysAgo", "28")]
    [InlineData("writingAttempts/5/daysAgo", "0")]
    [InlineData("writingAttempts/0/daysAgo", "31")]
    [InlineData("writingAttempts/2/daysAgo", "28")]
    [InlineData("speakingAttempts/5/estimatedScore", "210")]
    [InlineData("speakingAttempts/0/estimatedScore", "-10")]
    [InlineData("speakingAttempts/0/estimatedScore", "91")]
    [InlineData("writingAttempts/5/estimatedScore", "210")]
    [InlineData("writingAttempts/0/estimatedScore", "-10")]
    [InlineData("writingAttempts/0/estimatedScore", "81")]
    [InlineData("speakingAttempts/0/items/0/rawScore", "4")]
    [InlineData("speakingAttempts/0/items/10/rawScore", "6")]
    [InlineData("writingAttempts/0/questions/0/criterionScore", "4")]
    [InlineData("writingAttempts/0/questions/5/criterionScore", "5")]
    [InlineData("writingAttempts/0/questions/7/criterionScore", "6")]
    [InlineData("flashcardProgress/0/status", "unknown-status")]
    [InlineData("customFlashcardDecks/0/category", "unknown-category")]
    [InlineData("customFlashcardDecks/0/cards/0/level", "unknown-level")]
    [InlineData("flashcardMatchRecords/0/bestTimeMs", "0")]
    [InlineData("flashcardMatchRecords/0/playCount", "0")]
    public void Rejects_one_invalid_dataset_field(string path, string value)
    {
        var dataset = CreateDataset();
        Validate(dataset);
        var segments = path.Split('/');
        JsonNode parent = dataset;
        foreach (var segment in segments[..^1])
            parent = (parent is JsonArray array ? array[int.Parse(segment)] : parent[segment])
                ?? throw new InvalidOperationException($"Invalid fixture path: {path}.");
        parent[segments[^1]] = int.TryParse(value, out var number) ? JsonValue.Create(number) : JsonValue.Create(value);

        Assert.Throws<InvalidDataException>(() => Validate(dataset));
    }

    [Fact]
    public async Task Persists_a_complete_profile_with_grading_evaluations_and_flashcard_progress()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var result = await SeedAsync(fixture, CreateDataset(), fixture.Password);
        var learnerId = result.GetProperty("learnerUserId").GetGuid();
        Assert.Equal(Email, result.GetProperty("learnerEmail").GetString());
        Assert.True(result.GetProperty("learnerCreated").GetBoolean());
        Assert.Equal(new[] { 6, 6, 6, 2, 64, 8 }, Counts(result));

        await using var db = fixture.Open();
        var learner = await db.Users.SingleAsync(user => user.Id == learnerId);
        Assert.Equal((Email, UserRole.User, true, 850), (learner.Email, learner.Role, learner.IsActive, learner.TargetScore));
        Assert.NotNull(learner.EmailVerifiedAtUtc);
        Assert.NotEqual(fixture.Password, learner.PasswordHash);
        Assert.True(new BcryptPasswordHasher().Verify(fixture.Password, learner.PasswordHash));
        Assert.Equal(new[] { 2, 6, 1200, 6, 66, 6, 66, 6, 48, 6, 48, 2, 16, 64, 8 }, await fixture.CountsAsync());

        var lr = await db.ExamAttempts.Include(attempt => attempt.Answers)
            .OrderBy(attempt => attempt.StartedAtUtc).ToListAsync();
        Assert.Equal(Enumerable.Range(0, 6).Select(index => (int?)(45 + 7 * index)), lr.Select(attempt => attempt.ListeningRawScore));
        Assert.Equal(Enumerable.Range(0, 6).Select(index => (int?)(40 + 8 * index)), lr.Select(attempt => attempt.ReadingRawScore));
        Assert.All(lr, attempt =>
        {
            Assert.Equal(ExamAttemptStatus.Completed, attempt.Status);
            Assert.Equal(200, attempt.Answers.Count);
            Assert.Equal(learnerId, attempt.UserId);
            Assert.Equal(DemoProfileSeedTestDatabase.Scale(Assert.IsType<int>(attempt.ListeningRawScore)), attempt.ListeningScaledScore);
            Assert.Equal(DemoProfileSeedTestDatabase.Scale(Assert.IsType<int>(attempt.ReadingRawScore)), attempt.ReadingScaledScore);
            Assert.Equal(attempt.ListeningScaledScore + attempt.ReadingScaledScore, attempt.TotalScaledScore);
        });
        Assert.Equal(6, await db.FlashcardDecks.CountAsync(deck => deck.OwnerUserId == null));
        var custom = await db.FlashcardDecks.Include(deck => deck.Cards).Where(deck => deck.OwnerUserId == learnerId).ToListAsync();
        Assert.All(custom, deck => Assert.Equal(8, deck.Cards.Count));
        var progress = await db.UserFlashcardProgress.Where(item => item.UserId == learnerId).ToListAsync();
        Assert.Equal(new[] { "learning", "mastered", "new", "review" }, progress.Select(item => item.Status).Distinct().Order());
        Assert.Contains(progress, item => item.Starred);
        Assert.Contains(progress, item => item.ReviewCount > 1);
        Assert.All(await db.UserFlashcardMatchRecords.Where(item => item.UserId == learnerId).ToListAsync(), item =>
        {
            Assert.True(item.BestTimeMs > 0);
            Assert.True(item.PlayCount > 0);
        });
    }

    [Fact]
    public async Task Later_clock_rerun_creates_nothing_and_keeps_original_timestamps()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var first = await SeedAsync(fixture, CreateDataset(), fixture.Password);
        Assert.True(first.GetProperty("learnerCreated").GetBoolean());
        var counts = await fixture.CountsAsync();
        await using var db = fixture.Open();
        var before = await db.ExamAttempts.OrderBy(attempt => attempt.Id).Select(attempt => attempt.StartedAtUtc).ToArrayAsync();

        var second = await SeedAsync(fixture, CreateDataset(), null, Anchor.AddDays(14));

        Assert.False(second.GetProperty("learnerCreated").GetBoolean());
        Assert.Equal(first.GetProperty("learnerUserId").GetGuid(), second.GetProperty("learnerUserId").GetGuid());
        Assert.Equal(new int[6], Counts(second));
        Assert.Equal(counts, await fixture.CountsAsync());
        Assert.Equal(before, await db.ExamAttempts.OrderBy(attempt => attempt.Id).Select(attempt => attempt.StartedAtUtc).ToArrayAsync());
    }

    [Fact]
    public async Task Concurrent_runs_use_one_learner_and_one_complete_seed()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var results = await Task.WhenAll(SeedAsync(fixture, CreateDataset(), fixture.Password),
            SeedAsync(fixture, CreateDataset(), fixture.Password));
        Assert.Single(results.Select(result => result.GetProperty("learnerUserId").GetGuid()).Distinct());
        var created = Assert.Single(results, result => result.GetProperty("learnerCreated").GetBoolean());
        var reused = Assert.Single(results, result => !result.GetProperty("learnerCreated").GetBoolean());
        Assert.Equal(new[] { 6, 6, 6, 2, 64, 8 }, Counts(created));
        Assert.Equal(new int[6], Counts(reused));
    }

    [Theory]
    [InlineData("lr", "L\\s*&\\s*R|\\bLR\\b|Listening")]
    [InlineData("speaking", "Speaking")]
    [InlineData("writing", "Writing")]
    [InlineData("password", "password")]
    [InlineData("inactive", "active")]
    [InlineData("unverified", "verif")]
    [InlineData("deck", "deck")]
    public async Task Rolls_back_each_isolated_prerequisite_failure(string fault, string diagnostic)
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync(fault);
        var before = await fixture.CountsAsync();
        var error = await Record.ExceptionAsync(() => SeedAsync(fixture, CreateDataset(), fault == "password" ? null : fixture.Password));
        Assert.NotNull(error);
        Assert.True(error is InvalidOperationException or InvalidDataException, error.ToString());
        Assert.Matches($"(?i){diagnostic}", error.Message);
        Assert.Equal(before, await fixture.CountsAsync());
    }

    [Fact]
    public async Task Reuses_an_active_verified_learner_without_changing_credentials()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync("existing");
        await using var db = fixture.Open();
        var existing = await db.Users.AsNoTracking().SingleAsync(user => user.Email == Email);
        var result = await SeedAsync(fixture, CreateDataset(), null);
        var current = await db.Users.AsNoTracking().SingleAsync(user => user.Email == Email);
        Assert.False(result.GetProperty("learnerCreated").GetBoolean());
        Assert.Equal(existing.Id, result.GetProperty("learnerUserId").GetGuid());
        Assert.Equal((existing.PasswordHash, existing.Role), (current.PasswordHash, current.Role));
        Assert.Equal(new[] { 6, 6, 6, 2, 64, 8 }, Counts(result));
    }

    internal static JsonObject CreateDataset()
    {
        int[] days = [29, 24, 19, 13, 7, 1];
        int[] speakingParts = [1, 1, 2, 2, 3, 3, 3, 4, 4, 4, 5];
        int[] writingParts = [1, 1, 1, 1, 1, 2, 2, 3];
        var deckSlugs = new[] { "demo-profile-office", "demo-profile-travel" };
        var decks = FlashcardDataSeeder.BuildDefaultDecks().Select(deck => (deck.Slug, Count: deck.Cards.Count))
            .Concat(deckSlugs.Select(slug => (Slug: slug, Count: 8))).ToArray();
        string[] statuses = ["new", "learning", "review", "mastered"];
        var fixture = JsonSerializer.SerializeToNode(new
        {
            schemaVersion = "1",
            learner = new { defaultEmail = Email, displayName = "Demo Learner Fixture", targetScore = 850 },
            lrAttempts = days.Select((daysAgo, index) => new
            {
                key = $"lr-{index}",
                daysAgo,
                durationMinutes = 110,
                listeningRawCorrect = 45 + 7 * index,
                readingRawCorrect = 40 + 8 * index
            }),
            speakingAttempts = days.Select((daysAgo, index) => new
            {
                key = $"speaking-{index}",
                daysAgo,
                durationMinutes = 20,
                estimatedScore = 90 + 10 * index,
                summary = "Speech is becoming clearer.",
                strengths = new[] { "Clear opening" },
                improvements = new[] { "Develop details" },
                items = speakingParts.Select((part, position) => new
                {
                    position = position + 1,
                    part,
                    transcript = "The meeting starts at noon.",
                    audioSeconds = 10,
                    accuracyScore = 80,
                    fluencyScore = 75,
                    pronunciationScore = 80,
                    completenessScore = 85,
                    prosodyScore = 80,
                    grammarScore = 2,
                    vocabularyScore = 2,
                    relevanceScore = 2,
                    rawScore = 2,
                    feedback = "Include a time and reason.",
                    suggestedResponse = "The meeting starts at noon in the lobby.",
                    wordIssues = new[] { new { word = "noon", accuracyScore = 65 } }
                })
            }),
            writingAttempts = days.Select((daysAgo, index) => new
            {
                key = $"writing-{index}",
                daysAgo,
                durationMinutes = 55,
                estimatedScore = 80 + 10 * index,
                summary = "Writing is becoming more specific.",
                strengths = new[] { "Clear purpose" },
                improvements = new[] { "Add an example" },
                questions = writingParts.Select((part, position) => new
                {
                    position = position + 1,
                    part,
                    answer = "The team meets in the office on Monday.",
                    criterionScore = 2,
                    feedback = "Use a concrete example.",
                    suggestedRevision = "The design team meets in the main office on Monday."
                })
            }),
            customFlashcardDecks = deckSlugs.Select(slug => new
            {
                slug,
                title = slug,
                description = "Independent seed contract fixture.",
                category = "custom",
                targetScore = "850+",
                estimatedMinutes = 10,
                cards = Enumerable.Range(1, 8).Select(ordinal => new
                {
                    ordinal,
                    term = $"office phrase {ordinal}",
                    phonetic = "/office/",
                    partOfSpeech = "noun",
                    meaningVi = "van phong",
                    exampleEn = "The office opens early.",
                    exampleVi = "Van phong mo cua som.",
                    collocations = new[] { "main office" },
                    toeicPart = "Part 5",
                    level = "A2"
                })
            }),
            flashcardProgress = decks.SelectMany(deck => Enumerable.Range(1, deck.Count).Select(ordinal => new
            {
                deckSlug = deck.Slug,
                cardOrdinal = ordinal,
                status = statuses[(ordinal - 1) % 4],
                starred = ordinal % 2 == 0,
                reviewCount = (ordinal - 1) % 4,
                daysAgo = 4
            })),
            flashcardMatchRecords = decks.Select(deck => new { deckSlug = deck.Slug, bestTimeMs = 26000, bestCombo = 5, playCount = 2, daysAgo = 3 })
        }, Json);
        return Assert.IsType<JsonObject>(fixture);
    }

    private static Type Export(string name) => typeof(ToeicDbContext).Assembly.GetType(Namespace + name)
        ?? throw new Xunit.Sdk.XunitException($"The specified demo-profile export {name} is not implemented.");

    private static object Dataset(JsonObject dataset) => dataset.Deserialize(Export("DemoProfileSeedDataset"), Json)
        ?? throw new InvalidOperationException("The independent demo fixture must deserialize.");

    private static void Validate(JsonObject dataset)
    {
        var validate = Export("DemoProfileDataSeeder").GetMethod("ValidateDataset", [Export("DemoProfileSeedDataset")]);
        Assert.NotNull(validate);
        Invoke(validate, null, [Dataset(dataset)]);
    }

    internal static async Task<JsonElement> SeedAsync(DemoProfileSeedTestDatabase fixture, JsonObject dataset, string? password,
        DateTimeOffset? now = null)
    {
        var seederType = Export("DemoProfileDataSeeder");
        var optionsType = Export("DemoProfileSeedOptions");
        var seed = seederType.GetMethod("SeedAsync", [Export("DemoProfileSeedDataset"), optionsType, typeof(CancellationToken)]);
        Assert.NotNull(seed);
        await using var db = fixture.Open();
        var seeder = Activator.CreateInstance(seederType, db, new BcryptPasswordHasher(), new MutableTimeProvider(now ?? Anchor));
        var options = Activator.CreateInstance(optionsType, Email, password, null, null, null);
        var task = Assert.IsAssignableFrom<Task>(Invoke(seed, seeder, [Dataset(dataset), options, CancellationToken.None]));
        await task;
        var result = task.GetType().GetProperty("Result");
        Assert.NotNull(result);
        return JsonSerializer.SerializeToElement(result.GetValue(task), Json);
    }

    private static object? Invoke(MethodInfo method, object? target, object?[] arguments)
    {
        try
        {
            return method.Invoke(target, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static int[] Counts(JsonElement result) => new[]
    {
        "lrAttemptsCreated", "speakingAttemptsCreated", "writingAttemptsCreated", "customFlashcardDecksCreated",
        "flashcardProgressCreated", "flashcardMatchRecordsCreated"
    }.Select(name => result.GetProperty(name).GetInt32()).ToArray();
}
