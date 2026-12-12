using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;
using TOEICMaster.Infrastructure.Security;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class DemoProfileDataSeederRegressionTests
{
    private const string DatasetPath = "seed-data/demo-profile/demo-profile-dataset.json";
    private const string PackagerPath = "scripts/package-demo-profile-bundle.py";

    [Fact]
    public async Task Cli_rejects_conflicting_process_and_command_line_targets_without_writes_to_either_database()
    {
        await using var selected = await DemoProfileSeedTestDatabase.CreateAsync();
        await using var alternate = await DemoProfileSeedTestDatabase.CreateAsync();
        var selectedBefore = await CountWritesAsync(selected);
        var alternateBefore = await CountWritesAsync(alternate);

        foreach (var (environment, argument) in new (string? Environment, string? Argument)[]
        {
            (alternate.ConnectionString, null),
            (null, alternate.ConnectionString),
            (alternate.ConnectionString, selected.ConnectionString)
        })
        {
            var result = await RunSeedCliAsync(selected.ConnectionString, selected.Password, environment, argument);
            Assert.Equal(selectedBefore, await CountWritesAsync(selected));
            Assert.Equal(alternateBefore, await CountWritesAsync(alternate));
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("conflicts", result.Output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(selected.ConnectionString, result.Output);
            Assert.DoesNotContain(alternate.ConnectionString, result.Output);
            Assert.DoesNotContain(selected.Password, result.Output);
        }
    }

    [Fact]
    public async Task Cli_rejects_a_missing_or_blank_file_target_without_writes_to_the_ambient_database()
    {
        await using var ambient = await DemoProfileSeedTestDatabase.CreateAsync();
        var before = await CountWritesAsync(ambient);
        foreach (var fileTarget in new string?[] { null, " " })
        {
            var result = await RunSeedCliAsync(fileTarget, ambient.Password, ambient.ConnectionString);
            Assert.Equal(before, await CountWritesAsync(ambient));
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("must define a nonblank PostgreSQL connection string", result.Output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ambient.ConnectionString, result.Output);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Flat_published_score_profile_is_skipped_or_fails_before_any_writes(bool hasProgressiveRevision)
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        Guid progressiveRevisionId;
        await using (var setup = fixture.Open())
        {
            var progressiveExam = await setup.Exams.Include(exam => exam.Revisions).SingleAsync();
            progressiveRevisionId = Assert.Single(progressiveExam.Revisions).Id;
            if (!hasProgressiveRevision)
                progressiveExam.WithdrawPublishedRevision(progressiveRevisionId);

            var createdAt = DemoProfileDataSeederTests.Anchor.AddDays(-45);
            var flatProfile = ScoreProfile.Create("Complete flat scale", createdAt);
            foreach (var raw in Enumerable.Range(0, 101))
            {
                flatProfile.SetScore(ExamSkill.Listening, raw, 250);
                flatProfile.SetScore(ExamSkill.Reading, raw, 250);
            }
            Assert.True(flatProfile.IsComplete);
            var flatExam = Exam.Create("DEMO-FLAT-LR", "Demo flat scale L&R", flatProfile.Id, createdAt);
            var flatRevision = Assert.Single(flatExam.Revisions);
            foreach (var block in flatRevision.Blocks)
                foreach (var question in block.Questions)
                    flatRevision.UpdateQuestion(question.Number, new ExamQuestionContent($"FLAT-Q-{question.Number}", "Select the best answer.",
                        "First answer", "Second answer", "Third answer", block.Part == 2 ? null : "Fourth answer", "B", null, null, null));
            flatExam.PublishDraft(flatRevision.Id);
            setup.AddRange(flatProfile, flatExam);
            await setup.SaveChangesAsync();
        }

        var before = await CountWritesAsync(fixture);
        await using var db = fixture.Open();
        var seeder = new DemoProfileDataSeeder(db, new BcryptPasswordHasher(), TimeProvider.System);
        var dataset = ParseDataset(DemoProfileDataSeederTests.CreateDataset());
        var options = new DemoProfileSeedOptions(dataset.Learner.DefaultEmail, fixture.Password, AnchorUtc: DemoProfileDataSeederTests.Anchor);
        if (!hasProgressiveRevision)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync(dataset, options));
            Assert.Equal(before, await CountWritesAsync(fixture));
            Assert.Contains("positive net gain", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Publish", error.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }

        var result = await seeder.SeedAsync(dataset, options);
        Assert.Equal(6, result.LrAttemptsCreated);
        var attempts = await db.ExamAttempts.AsNoTracking().OrderBy(attempt => attempt.StartedAtUtc).ToArrayAsync();
        Assert.All(attempts, attempt => Assert.Equal(progressiveRevisionId, attempt.RevisionId));
        var totals = attempts.Select(attempt => Assert.IsType<int>(attempt.TotalScaledScore)).ToArray();
        Assert.Equal(totals.Order(), totals);
        Assert.True(totals[^1] > totals[0]);
    }

    [Fact]
    public async Task Complete_seed_reruns_unchanged_after_its_only_lr_revision_is_withdrawn()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var dataset = ParseDataset(DemoProfileDataSeederTests.CreateDataset());
        var anchor = DemoProfileDataSeederTests.Anchor;
        var options = new DemoProfileSeedOptions(dataset.Learner.DefaultEmail, fixture.Password, AnchorUtc: anchor);
        DemoProfileSeedResult first;
        await using (var setup = fixture.Open())
        {
            var seeder = new DemoProfileDataSeeder(setup, new BcryptPasswordHasher(), TimeProvider.System);
            first = await seeder.SeedAsync(dataset, options);
            Assert.Equal(dataset.LrAttempts.Count, first.LrAttemptsCreated);

            var exam = await setup.Exams.Include(item => item.Revisions).SingleAsync();
            var revision = Assert.Single(exam.Revisions);
            exam.WithdrawPublishedRevision(revision.Id);
            await setup.SaveChangesAsync();
            Assert.False(await setup.ExamRevisions.AnyAsync(item => item.Status == ExamRevisionStatus.Published));
        }

        var counts = await CountWritesAsync(fixture);
        await using var db = fixture.Open();
        var before = await ReadAttemptsAsync(db, first.LearnerUserId);
        var rerun = new DemoProfileDataSeeder(db, new BcryptPasswordHasher(), TimeProvider.System);
        var result = await rerun.SeedAsync(dataset, options with { Password = null, AnchorUtc = anchor.AddDays(14) });
        var after = await ReadAttemptsAsync(db, first.LearnerUserId);

        Assert.Equal(new DemoProfileSeedResult(first.LearnerUserId, first.LearnerEmail, false, 0, 0, 0, 0, 0, 0), result);
        Assert.Equal(counts, await CountWritesAsync(fixture));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Writing_answer_boundary_is_enforced_by_dataset_and_seed_before_reading_the_database()
    {
        var json = DemoProfileDataSeederTests.CreateDataset();
        SetWritingAnswer(json, 12_000);
        DemoProfileDataSeeder.ValidateDataset(ParseDataset(json));
        SetWritingAnswer(json, 12_001);
        var invalid = ParseDataset(json);

        var error = Assert.Throws<InvalidDataException>(() => DemoProfileDataSeeder.ValidateDataset(invalid));
        Assert.Contains("12,000", error.Message);
        await using var dbWithoutProvider = new ToeicDbContext(new DbContextOptionsBuilder<ToeicDbContext>().Options);
        var seeder = new DemoProfileDataSeeder(dbWithoutProvider, new BcryptPasswordHasher(), TimeProvider.System);
        var seedError = await Assert.ThrowsAsync<InvalidDataException>(() => seeder.SeedAsync(invalid, new DemoProfileSeedOptions(invalid.Learner.DefaultEmail)));
        Assert.Equal(error.Message, seedError.Message);
    }

    [Theory]
    [InlineData(12_000, true)]
    [InlineData(12_001, false)]
    public async Task Offline_check_enforces_the_same_writing_answer_boundary(int length, bool accepted)
    {
        var directory = Directory.CreateTempSubdirectory("toeic-demo-writing-boundary-");
        try
        {
            var packager = Path.Combine(directory.FullName, PackagerPath);
            Directory.CreateDirectory(Path.GetDirectoryName(packager)!);
            File.Copy(Path.Combine(RepositoryRoot(), PackagerPath), packager);
            var dataset = Path.Combine(directory.FullName, DatasetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(dataset)!);
            var json = DemoProfileDataSeederTests.CreateDataset();
            SetWritingAnswer(json, length);
            await File.WriteAllTextAsync(dataset, json.ToJsonString());

            var result = await RunAsync(new ProcessStartInfo("python3") { ArgumentList = { packager, "--check" } });
            Assert.Equal(accepted, result.ExitCode == 0);
            Assert.Contains(accepted ? "dataset is valid" : "12,000", result.Output);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void SetWritingAnswer(JsonObject json, int length) =>
        json["writingAttempts"]![0]!["questions"]![0]!["answer"] = new string('a', length);

    private static DemoProfileSeedDataset ParseDataset(JsonObject json) =>
        Assert.IsType<DemoProfileSeedDataset>(json.Deserialize<DemoProfileSeedDataset>(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static async Task<AttemptTimestamps[]> ReadAttemptsAsync(ToeicDbContext db, Guid learnerId) =>
        [
            .. await db.ExamAttempts.Where(attempt => attempt.UserId == learnerId).OrderBy(attempt => attempt.Id)
                .Select(attempt => new AttemptTimestamps(attempt.Id, attempt.CreatedAtUtc, attempt.StartedAtUtc, attempt.SubmittedAtUtc)).ToArrayAsync(),
            .. await db.SpeakingAttempts.Where(attempt => attempt.OwnerUserId == learnerId).OrderBy(attempt => attempt.Id)
                .Select(attempt => new AttemptTimestamps(attempt.Id, attempt.CreatedAtUtc, attempt.UpdatedAtUtc, attempt.SubmittedAtUtc)).ToArrayAsync(),
            .. await db.WritingAttempts.Where(attempt => attempt.UserId == learnerId).OrderBy(attempt => attempt.Id)
                .Select(attempt => new AttemptTimestamps(attempt.Id, attempt.CreatedAtUtc, attempt.UpdatedAtUtc, attempt.SubmittedAtUtc)).ToArrayAsync()
        ];

    private sealed record AttemptTimestamps(Guid Id, DateTimeOffset CreatedAtUtc, DateTimeOffset ActivityAtUtc, DateTimeOffset? SubmittedAtUtc);

    private static async Task<int[]> CountWritesAsync(DemoProfileSeedTestDatabase fixture)
    {
        await using var db = fixture.Open();
        return [.. await fixture.CountsAsync(), await db.FlashcardDecks.CountAsync(), await db.FlashcardCards.CountAsync()];
    }

    private static async Task<(int ExitCode, string Output)> RunSeedCliAsync(string? fileTarget, string password,
        string? environmentTarget, string? commandLineTarget = null)
    {
        var directory = Directory.CreateTempSubdirectory("toeic-demo-target-");
        try
        {
            var environment = Path.Combine(directory.FullName, "seed.env");
            await File.WriteAllLinesAsync(environment, fileTarget is null
                ? [] : [$"ConnectionStrings__Postgres={fileTarget}"]);
            var api = Path.Combine(RepositoryRoot(), "src", "TOEICMaster.Api");
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var assembly = Path.Combine(api, "bin", configuration, "net10.0", "TOEICMaster.Api.dll");
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory.FullName,
                ArgumentList = { assembly, "--seed-demo-profile", $"--DemoProfileSeed:DatasetPath={Path.Combine(RepositoryRoot(), DatasetPath)}" }
            };
            if (commandLineTarget is not null)
                start.ArgumentList.Add($"--ConnectionStrings:Postgres={commandLineTarget}");

            var path = start.Environment["PATH"];
            start.Environment.Clear();
            start.Environment["PATH"] = path;
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["TOEICMASTER_SEED_ENV_FILE"] = environment,
                ["DemoProfileSeed__Password"] = password,
                ["ConnectionStrings__Redis"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100,syncTimeout=100",
                ["Jwt__Issuer"] = "TOEICMaster.Tests",
                ["Jwt__Audience"] = "TOEICMaster.Tests.Client",
                ["Jwt__SigningKey"] = Guid.NewGuid().ToString("N"),
                ["EmailVerification__HashKey"] = Guid.NewGuid().ToString("N"),
                ["Minio__Endpoint"] = "127.0.0.1:1",
                ["Minio__PublicEndpoint"] = "127.0.0.1:1",
                ["Minio__AccessKey"] = Guid.NewGuid().ToString("N"),
                ["Minio__SecretKey"] = Guid.NewGuid().ToString("N"),
                ["Google__ClientId"] = "test-client.apps.googleusercontent.com",
                ["Smtp__Host"] = "127.0.0.1",
                ["Smtp__Port"] = "1",
                ["Smtp__FromAddress"] = "noreply@test.invalid",
                ["Smtp__Security"] = "None"
            })
                start.Environment[key] = value;
            if (environmentTarget is not null)
                start.Environment["ConnectionStrings__Postgres"] = environmentTarget;
            return await RunAsync(start);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo start)
    {
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {start.FileName}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"{start.FileName} did not exit within 30 seconds.");
        }
        return (process.ExitCode, $"{await output}\n{await errors}");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TOEICMaster.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("TOEICMaster.slnx was not found.");
    }
}
