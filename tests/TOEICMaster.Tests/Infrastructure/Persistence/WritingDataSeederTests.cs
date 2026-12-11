using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TOEICMaster.Application;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;
using TOEICMaster.Infrastructure.Persistence.Writing;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class WritingDataSeederTests
{
    [Fact]
    public async Task Seeds_idempotently_and_rolls_back_on_existing_content_conflict()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TOEICMASTER_TEST_POSTGRES")
            ?? throw new InvalidOperationException("TOEICMASTER_TEST_POSTGRES is required for persistence tests."))
        { Database = $"writing_seed_{Guid.NewGuid():N}", Pooling = false };
        var directory = Path.Combine(Path.GetTempPath(), $"writing-seed-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var data = CreateDataset();
        var photos = data.Media.Select((media, i) => (media.ObjectKey, Content: new byte[] { 0xff, 0xd8, 0xff, (byte)i }))
            .ToDictionary(item => item.ObjectKey, item => item.Content);
        data = data with
        {
            Media = data.Media.Select(media => media with
            { ByteSize = photos[media.ObjectKey].Length, Sha256 = Convert.ToHexString(SHA256.HashData(photos[media.ObjectKey])) }).ToArray()
        };
        var datasetPath = Path.Combine(directory, "writing-dataset.json");
        await File.WriteAllTextAsync(datasetPath, JsonSerializer.Serialize(data));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplication();
        services.AddDbContext<ToeicDbContext>(options => options.UseNpgsql(connection.ConnectionString,
            provider => provider.EnableRetryOnFailure(3)));
        services.AddScoped<IWritingAdminRepository, EfWritingAdminRepository>();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<IWritingImageStore>(new SeedImageStore(photos));
        await using var provider = services.BuildServiceProvider();
        await using var setup = provider.CreateAsyncScope();
        var db = setup.ServiceProvider.GetRequiredService<ToeicDbContext>();
        try
        {
            await db.Database.MigrateAsync();
            var now = TimeProvider.System.GetUtcNow();
            var admin = User.CreateByAdmin("Seed test admin", "writing-seed@test.invalid", "WRITING-SEED@TEST.INVALID",
                "test-only-hash", UserRole.Admin, true, now, now);
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            async Task<WritingSeedResult> RunAsync()
            {
                await using var scope = provider.CreateAsyncScope();
                var s = scope.ServiceProvider;
                return await new WritingDataSeeder(s.GetRequiredService<ToeicDbContext>(), s.GetRequiredService<ISender>(),
                    s.GetRequiredService<IWritingImageStore>(), TimeProvider.System).SeedAsync(directory, admin.Id, CancellationToken.None);
            }
            var first = await RunAsync();
            Assert.Equal((15, 24, 3), (first.MediaCreated, first.PracticeItemsCreated, first.TestsPublished));
            var second = await RunAsync();
            Assert.Equal((0, 0, 0), (second.MediaCreated, second.PracticeItemsCreated, second.TestsPublished));
            Assert.Equal(24, await db.WritingExercises.CountAsync());
            Assert.Equal(24, await db.WritingTestQuestions.CountAsync());
            Assert.Equal(3, await db.WritingTests.CountAsync(test => test.Status == WritingTestStatus.Published));
            Assert.False(await db.WritingTestQuestions.AnyAsync(question => question.ExerciseId != null));

            var changed = JsonNode.Parse(await File.ReadAllTextAsync(datasetPath))!;
            changed["Tests"]![0]!["Questions"]![0]!["code"] = "WRT-C81-EXTRA";
            await File.WriteAllTextAsync(datasetPath, changed.ToJsonString());
            await Assert.ThrowsAsync<InvalidDataException>(RunAsync);
            Assert.Equal(24, await db.WritingExercises.CountAsync());
            Assert.False(await db.WritingExercises.AnyAsync(item => item.Code == "WRT-C81-EXTRA"));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Validates_three_distinct_tests_with_complete_5_2_1_content() =>
        WritingDataSeeder.ValidateDataset(CreateDataset());

    [Fact]
    public void Rejects_reused_photos_even_when_object_keys_differ()
    {
        var data = CreateDataset();
        var media = data.Media.ToArray();
        media[1] = media[1] with { Sha256 = media[0].Sha256 };
        Assert.Throws<InvalidDataException>(() => WritingDataSeeder.ValidateDataset(data with { Media = media }));
    }

    [Theory]
    [InlineData("https://example.com/photo.jpg")]
    [InlineData("seed/toeic-writing/cnpmcs-81/../private.jpg")]
    public void Rejects_urls_and_unsafe_object_keys(string key)
    {
        var data = CreateDataset();
        var media = data.Media.ToArray();
        media[0] = media[0] with { ObjectKey = key };
        Assert.Throws<InvalidDataException>(() => WritingDataSeeder.ValidateDataset(data with { Media = media }));
    }

    [Fact]
    public void Rejects_missing_question_before_any_database_writes()
    {
        var data = CreateDataset();
        var tests = data.Tests.ToArray();
        tests[0] = tests[0] with { Questions = tests[0].Questions.Skip(1).ToArray() };
        Assert.Throws<InvalidDataException>(() => WritingDataSeeder.ValidateDataset(data with { Tests = tests }));
    }

    [Fact]
    public void Rejects_duplicate_codes_across_tests()
    {
        var data = CreateDataset();
        var tests = data.Tests.ToArray();
        tests[1] = tests[1] with { Code = tests[0].Code };
        Assert.Throws<InvalidDataException>(() => WritingDataSeeder.ValidateDataset(data with { Tests = tests }));
    }

    private static WritingSeedDataset CreateDataset()
    {
        var media = Enumerable.Range(1, 15).Select(i => new WritingSeedMedia(
            $"seed/toeic-writing/cnpmcs-81/photo-{i}.jpg", 1_000, i.ToString("x64"))).ToArray();
        var tests = Enumerable.Range(0, 3).Select(t =>
        {
            var questions = Enumerable.Range(0, 8).Select(q => JsonSerializer.SerializeToElement(new
            {
                part = q < 5 ? 1 : q < 7 ? 2 : 3,
                code = $"WRT-C81-T{t}-Q{q}",
                topic = "Workplace",
                difficulty = "MEDIUM",
                status = "PUBLISHED",
                rubricNotes = "Use both keywords; score relevance and grammar.",
                modelAnswer = string.Join(' ', Enumerable.Repeat("A complete model response supports its position with relevant examples.", 31)),
                imageObjectKey = q < 5 ? media[t * 5 + q].ObjectKey : null,
                imageAlt = " A person working at a desk. ",
                keywordOne = "person",
                keywordTwo = "desk",
                sender = "Project coordinator",
                recipient = "Team member",
                subject = "Meeting",
                emailBody = "Please help arrange the meeting.",
                directions = "Reply with a time and two questions.",
                prompt = "Should employees choose their work location?",
                minimumWordCount = 300,
                outline = "Position, reasons, examples, conclusion."
            })).ToArray();
            return new WritingSeedTest($"WRT-C81-TEST-{t}", "Writing test", "Original practice material.", questions);
        }).ToArray();
        return new WritingSeedDataset(1, media, tests);
    }

    private sealed class SeedImageStore(Dictionary<string, byte[]> photos) : IWritingImageStore
    {
        public Task<WritingImageContent> DownloadAsync(string objectKey, CancellationToken cancellationToken) =>
            Task.FromResult(new WritingImageContent(photos[objectKey], "image/jpeg"));
        public Task UploadAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
