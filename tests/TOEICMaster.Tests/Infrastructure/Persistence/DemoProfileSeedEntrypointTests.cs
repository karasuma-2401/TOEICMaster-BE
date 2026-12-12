using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TOEICMaster.Application.Writing.Attempts;
using TOEICMaster.Tests.Api.Common;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class DemoProfileSeedEntrypointTests
{
    private const string DatasetPath = "seed-data/demo-profile/demo-profile-dataset.json";
    private const string PackagerPath = "scripts/package-demo-profile-bundle.py";
    private const string RunbookPath = "docs/runbooks/demo-profile-seed-data.md";
    private static readonly string Root = FindRepositoryRoot();

    [Fact]
    public async Task History_result_review_flashcards_and_profile_read_seeded_data_through_http()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var seed = await DemoProfileDataSeederTests.SeedAsync(fixture, DemoProfileDataSeederTests.CreateDataset(), fixture.Password);
        using var factory = new SeededApiFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        const string api = "/api/v1";
        using var login = await client.PostAsJsonAsync($"{api}/auth/login", new { email = DemoProfileDataSeederTests.Email, password = fixture.Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("accessToken").GetString());

        var profile = await GetAsync(client, $"{api}/profile");
        Assert.Equal(seed.GetProperty("learnerUserId").GetGuid(), profile.GetProperty("id").GetGuid());
        Assert.Equal(850, profile.GetProperty("targetScore").GetInt32());
        Assert.True(profile.GetProperty("hasPassword").GetBoolean());

        var history = await GetAsync(client, $"{api}/exam-attempts/history");
        var lr = AssertChart(history, "totalScaledScore", 990, "Completed");
        foreach (var attempt in lr)
        {
            var attemptId = attempt.GetProperty("attemptId").GetGuid();
            var result = await GetAsync(client, $"{api}/exam-attempts/{attemptId}/result");
            var review = await GetAsync(client, $"{api}/exam-attempts/{attemptId}/review");
            Assert.Equal(attempt.GetProperty("totalScaledScore").GetInt32(), result.GetProperty("totalScaledScore").GetInt32());
            Assert.Equal(990, result.GetProperty("maxScaledScore").GetInt32());
            Assert.Equal(0, result.GetProperty("totalSkipped").GetInt32());
            var questions = review.GetProperty("blocks").EnumerateArray()
                .SelectMany(block => block.GetProperty("questions").EnumerateArray()).ToArray();
            Assert.Equal(200, questions.Length);
            Assert.Equal(result.GetProperty("totalCorrect").GetInt32(), questions.Count(question =>
                string.Equals(question.GetProperty("status").GetString(), "correct", StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var (skill, count, evaluationItems, expectedScores) in new[]
        {
            ("speaking", 11, "items", Enumerable.Range(0, 6).Select(index => 90 + 10 * index)),
            ("writing", 8, "feedback", Enumerable.Range(0, 6).Select(index => 80 + 10 * index))
        })
        {
            var historyPath = $"{api}/{skill}/attempts";
            var attemptHistory = await GetAsync(client, historyPath);
            var attempts = AssertChart(attemptHistory, "estimatedScore", 200, "Completed", "evaluationStatus");
            Assert.Equal(expectedScores, attempts.Select(attempt => attempt.GetProperty("estimatedScore").GetInt32()));
            foreach (var attempt in attempts)
            {
                Assert.Equal("FULL", attempt.GetProperty("mode").GetString());
                Assert.Equal(count, attempt.GetProperty("questionCount").GetInt32());
                if (skill == "writing")
                    Assert.False(attempt.GetProperty("isPractice").GetBoolean());
                Assert.Equal(skill == "speaking" ? "SUBMITTED" : "SUBMITTED_AWAITING_EVALUATION", attempt.GetProperty("status").GetString());
                var attemptId = attempt.GetProperty("id").GetGuid();
                var detail = await GetAsync(client, $"{historyPath}/{attemptId}");
                Assert.Equal(count, detail.GetProperty("questions").GetArrayLength());
                var reviewQuestions = detail.GetProperty("reviewQuestions");
                if (skill == "speaking")
                {
                    Assert.Equal(11, reviewQuestions.GetArrayLength());
                }
                else
                {
                    Assert.Empty(reviewQuestions.EnumerateArray());
                    await using var db = fixture.Open();
                    var snapshots = await db.WritingAttemptQuestions
                        .Where(question => question.WritingAttemptId == attemptId)
                        .Select(question => question.ReviewSnapshotJson)
                        .ToArrayAsync();
                    Assert.Equal(8, snapshots.Length);
                    Assert.All(snapshots, json =>
                    {
                        var snapshot = JsonSerializer.Deserialize<WritingAttemptReviewSnapshot>(json);
                        Assert.NotNull(snapshot);
                        Assert.False(string.IsNullOrWhiteSpace(snapshot.ModelAnswer));
                        Assert.False(string.IsNullOrWhiteSpace(snapshot.RubricNotes));
                    });
                }
                var evaluation = detail.GetProperty("evaluation");
                Assert.Equal("Completed", evaluation.GetProperty("status").GetString(), ignoreCase: true);
                Assert.Equal(count, evaluation.GetProperty(evaluationItems).GetArrayLength());
                Assert.False(string.IsNullOrWhiteSpace(evaluation.GetProperty("summary").GetString()));
                Assert.NotEmpty(evaluation.GetProperty("strengths").EnumerateArray());
                Assert.NotEmpty(evaluation.GetProperty("improvements").EnumerateArray());
            }
        }

        var flashcards = await GetAsync(client, $"{api}/flashcards/decks");
        Assert.Equal(8, flashcards.GetProperty("decks").GetArrayLength());
        var progress = flashcards.GetProperty("progress");
        Assert.Equal(JsonValueKind.Object, progress.ValueKind);
        Assert.Equal(64, progress.EnumerateObject().Count());
        var matchRecords = flashcards.GetProperty("matchRecords");
        Assert.Equal(JsonValueKind.Object, matchRecords.ValueKind);
        Assert.Equal(8, matchRecords.EnumerateObject().Count());
    }

    [Fact]
    public async Task Cli_honors_the_flag_environment_file_and_configured_learner_overrides()
    {
        await using var fixture = await DemoProfileSeedTestDatabase.CreateAsync();
        var directory = Directory.CreateTempSubdirectory("toeic-demo-profile-cli-");
        try
        {
            var dataset = Path.Combine(directory.FullName, "dataset.json");
            var environmentFile = Path.Combine(directory.FullName, "seed.env");
            await File.WriteAllTextAsync(dataset, DemoProfileDataSeederTests.CreateDataset().ToJsonString());
            await File.WriteAllLinesAsync(environmentFile,
            [
                "DemoProfileSeed__Email=cli-demo@test.invalid", $"DemoProfileSeed__Password={fixture.Password}",
                "DemoProfileSeed__DisplayName=CLI Demo Learner", "DemoProfileSeed__TargetScore=900"
            ]);
            var apiDirectory = Path.Combine(Root, "src", "TOEICMaster.Api");
            foreach (var config in Directory.EnumerateFiles(apiDirectory, "appsettings*.json"))
                File.Copy(config, Path.Combine(directory.FullName, Path.GetFileName(config)));
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
                ?? throw new DirectoryNotFoundException("The test build configuration was not found.");
            var assembly = Path.Combine(apiDirectory, "bin", configuration, "net10.0", "TOEICMaster.Api.dll");
            var start = StartInfo("dotnet", directory.FullName, assembly, "--seed-demo-profile", $"--DemoProfileSeed:DatasetPath={dataset}",
                $"--DemoProfileSeed:AnchorUtc={DemoProfileDataSeederTests.Anchor:O}", "--urls=http://127.0.0.1:0");
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["DOTNET_ENVIRONMENT"] = "Development",
                ["TOEICMASTER_SEED_ENV_FILE"] = environmentFile,
                ["ConnectionStrings__Postgres"] = fixture.ConnectionString,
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
            var result = await RunAsync(start, TimeSpan.FromSeconds(30));
            Assert.DoesNotContain(fixture.Password, result.Output);
            Assert.True(result.ExitCode == 0, $"The seed-only CLI must exit successfully. {result.Output.Replace(fixture.Password, "<redacted>", StringComparison.Ordinal)}");
            await using var db = fixture.Open();
            var learner = await db.Users.SingleAsync(user => user.Email == "cli-demo@test.invalid");
            Assert.Equal(("CLI Demo Learner", 900), (learner.DisplayName, learner.TargetScore));
            var starts = await db.ExamAttempts.Where(attempt => attempt.UserId == learner.Id).Select(attempt => attempt.StartedAtUtc).ToArrayAsync();
            Assert.Equal(6, starts.Length);
            Assert.Equal(DemoProfileDataSeederTests.Anchor.AddDays(-29).Date, starts.Min().Date);
            Assert.Equal(DemoProfileDataSeederTests.Anchor.AddDays(-1).Date, starts.Max().Date);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Standalone_bundle_validates_offline_and_packages_all_upload_artifacts_without_env_files()
    {
        var directory = Directory.CreateTempSubdirectory("toeic-demo-profile-bundle-");
        try
        {
            foreach (var relative in new[] { PackagerPath, DatasetPath, RunbookPath, "seed-data/demo-profile/README.md" })
            {
                var source = Path.Combine(Root, relative);
                Assert.True(File.Exists(source), $"The required bundle input {relative} is not implemented.");
                var destination = Path.Combine(directory.FullName, relative);
                Directory.CreateDirectory(Path.Combine(directory.FullName, Path.GetDirectoryName(relative) ?? string.Empty));
                File.Copy(source, destination);
            }

            var check = await RunAsync(StartInfo("python3", directory.FullName, PackagerPath, "--check"), TimeSpan.FromSeconds(30));
            Assert.True(check.ExitCode == 0, check.Output);
            var package = await RunAsync(StartInfo("python3", directory.FullName, PackagerPath, "--package"), TimeSpan.FromSeconds(30));
            Assert.True(package.ExitCode == 0, package.Output);

            var outputs = Path.Combine(directory.FullName, "outputs");
            var archivePath = Assert.Single(Directory.EnumerateFiles(outputs, "demo-profile*.zip", SearchOption.AllDirectories));
            using var archive = ZipFile.OpenRead(archivePath);
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Split('/').Any(segment => segment.StartsWith(".env", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains(archive.Entries, entry => entry.Name.EndsWith(".sh", StringComparison.Ordinal));
            Assert.Contains(archive.Entries, entry => entry.Name.EndsWith(".ps1", StringComparison.Ordinal));
            Assert.Contains(archive.Entries, entry => entry.Name.Equals("README.md", StringComparison.OrdinalIgnoreCase));
            var manifest = Assert.Single(archive.Entries, entry => entry.Name == "manifest.json");
            using var manifestStream = manifest.Open();
            using var manifestJson = await JsonDocument.ParseAsync(manifestStream);
            Assert.NotEmpty(manifestJson.RootElement.EnumerateObject());
            var archiveDataset = Assert.Single(archive.Entries, entry => entry.Name == Path.GetFileName(DatasetPath));
            using var serializedDataset = archiveDataset.Open();
            using var json = await JsonDocument.ParseAsync(serializedDataset);
            Assert.DoesNotContain("password", json.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.True(json.RootElement.EnumerateObject().Single(property =>
                property.Name.Equals("lrAttempts", StringComparison.OrdinalIgnoreCase)).Value.GetArrayLength() >= 6);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static JsonElement[] AssertChart(JsonElement history, string scoreProperty, int maxScore, string status,
        string statusProperty = "status")
    {
        var attempts = history.GetProperty("items").EnumerateArray()
            .OrderBy(attempt => attempt.GetProperty("submittedAtUtc").GetDateTimeOffset()).ToArray();
        Assert.Equal(6, attempts.Length);
        var timestamps = attempts.Select(attempt => attempt.GetProperty("submittedAtUtc").GetDateTimeOffset()).ToArray();
        Assert.Equal(28, (timestamps[^1].Date - timestamps[0].Date).TotalDays);
        Assert.All(attempts, attempt => Assert.Equal(status, attempt.GetProperty(statusProperty).GetString(), ignoreCase: true));
        var scores = attempts.Select(attempt => attempt.GetProperty(scoreProperty).GetInt32()).ToArray();
        Assert.All(scores, score => Assert.InRange(score, 0, maxScore));
        Assert.Equal(scores.Order(), scores);
        Assert.True(scores[^1] > scores[0]);
        return attempts;
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {path}: {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "TOEICMaster.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("TOEICMaster.slnx was not found.");
    }

    private static ProcessStartInfo StartInfo(string command, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(command) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo start, TimeSpan timeout)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {start.FileName}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return (-1, $"The command did not exit as a seed-only process. {await output}\n{await errors}");
        }
        return (process.ExitCode, $"{await output}\n{await errors}");
    }

    private sealed class SeededApiFactory(string connectionString) : ApiFactory
    {
        protected override bool UseDatabaseAccessTokenValidation => true;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["Startup:SkipSeeders"] = "true"
            }));
        }
    }
}
