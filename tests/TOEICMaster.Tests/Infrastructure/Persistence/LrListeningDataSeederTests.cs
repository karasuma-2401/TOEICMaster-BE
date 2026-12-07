using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TOEICMaster.Application.Exams;
using TOEICMaster.Application.Exams.Importing;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.ExerciseBank;
using TOEICMaster.Infrastructure.Persistence.Seeders;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class LrListeningDataSeederTests
{
    [Fact]
    public async Task SeedAsync_seeds_score_profile_three_published_exams_and_practice_bank_idempotently()
    {
        var configuredConnection = Environment.GetEnvironmentVariable("TOEICMASTER_TEST_POSTGRES")
            ?? throw new InvalidOperationException("TOEICMASTER_TEST_POSTGRES is required for persistence tests.");

        var (bundleDir, isRealBundle, cleanupDir) = ResolveOrCreateBundleDirectory();
        var connection = new NpgsqlConnectionStringBuilder(configuredConnection)
        {
            Database = $"toeicmaster_lr_listen_{Guid.NewGuid():N}",
            Pooling = false
        };
        var options = new DbContextOptionsBuilder<ToeicDbContext>()
            .UseNpgsql(connection.ConnectionString, provider => provider.EnableRetryOnFailure(3)).Options;

        await using var firstDb = new ToeicDbContext(options);
        try
        {
            await firstDb.Database.MigrateAsync();

            var admin = User.CreateByAdmin(
                "Seed Admin",
                "seed-admin@toeicmaster.local",
                "SEED-ADMIN@TOEICMASTER.LOCAL",
                "hashed-password-placeholder",
                UserRole.Admin,
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            firstDb.Users.Add(admin);
            await firstDb.SaveChangesAsync();

            var mediaStore = FakeExamMediaStore.FromBundle(bundleDir, includeCollinsReadingPngs: true);
            var seeder1 = new LrListeningDataSeeder(firstDb, TimeProvider.System, () => mediaStore);
            var firstResult = await seeder1.SeedAsync(bundleDir);

            Assert.True(firstResult.ScoreProfileCreated);
            Assert.Equal(3, firstResult.ExamsPublished);

            await using var secondDb = new ToeicDbContext(options);
            var seeder2 = new LrListeningDataSeeder(secondDb, TimeProvider.System, () => mediaStore);
            var secondResult = await seeder2.SeedAsync(bundleDir);

            Assert.False(secondResult.ScoreProfileCreated);
            Assert.Equal(0, secondResult.MediaAssetsCreated);
            Assert.Equal(0, secondResult.ExamsPublished);
            Assert.Equal(0, secondResult.PracticeItemsCreated);

            await using var verifyDb = new ToeicDbContext(options);
            var profile = await verifyDb.ScoreProfiles
                .Include(p => p.Conversions)
                .SingleAsync(p => p.Name == "Collins ETS Score Profile");
            Assert.True(profile.IsComplete);
            Assert.Equal(202, profile.Conversions.Count);

            var exams = await verifyDb.Exams
                .Include(e => e.Revisions)
                    .ThenInclude(r => r.Blocks)
                        .ThenInclude(b => b.Questions)
                .Include(e => e.Revisions)
                    .ThenInclude(r => r.Blocks)
                        .ThenInclude(b => b.ContextBlocks)
                .Where(e => e.Code.StartsWith("TOEIC-LR-PRACTICE-"))
                .OrderBy(e => e.Code)
                .ToListAsync();
            Assert.Equal(3, exams.Count);

            foreach (var exam in exams)
            {
                var publishedRevision = Assert.Single(exam.Revisions, r => r.Status == ExamRevisionStatus.Published);
                Assert.Equal(103, publishedRevision.Blocks.Count);
                Assert.Empty(publishedRevision.GetPublicationErrors(scoreProfileIsComplete: true));

                var allQuestions = publishedRevision.Blocks.SelectMany(b => b.Questions).OrderBy(q => q.Number).ToList();
                Assert.Equal(200, allQuestions.Count);

                Assert.All(publishedRevision.Blocks.Where(b => b.Part is >= 1 and <= 4),
                    block => Assert.NotNull(block.AudioAssetId));
                Assert.All(allQuestions.Where(q => q.Number is >= 1 and <= 6),
                    q => Assert.NotNull(q.ImageAssetId));
                Assert.All(allQuestions.Where(q => q.Number is >= 7 and <= 31),
                    q => Assert.Null(q.OptionD));
            }

            var bankItems = await verifyDb.LrExerciseBankItems
                .Include(i => i.Questions)
                .Where(i => i.Status == LrExerciseStatus.Published && i.Code.StartsWith("COLLINS-L-"))
                .ToListAsync();

            if (isRealBundle)
            {
                Assert.Equal(112, bankItems.Count);
                Assert.Equal(196, bankItems.Sum(i => i.Questions.Count));
                Assert.Equal(20, bankItems.Count(i => i.Part == LrExercisePart.Part1));
                Assert.Equal(50, bankItems.Count(i => i.Part == LrExercisePart.Part2));
                Assert.Equal(21, bankItems.Count(i => i.Part == LrExercisePart.Part3));
                Assert.Equal(21, bankItems.Count(i => i.Part == LrExercisePart.Part4));
            }
            else
            {
                Assert.Equal(54, bankItems.Count);
                Assert.Equal(100, bankItems.Sum(i => i.Questions.Count));
            }
        }
        finally
        {
            await firstDb.Database.EnsureDeletedAsync();
            if (cleanupDir is not null && Directory.Exists(cleanupDir))
                Directory.Delete(cleanupDir, recursive: true);
        }
    }

    [Fact]
    public void Generated_xlsx_workbooks_parse_cleanly_with_official_readers()
    {
        var bundleDir = Environment.GetEnvironmentVariable("TOEICMASTER_LR_LISTENING_BUNDLE_DIR");
        if (string.IsNullOrWhiteSpace(bundleDir) || !Directory.Exists(bundleDir))
            return;

        var xlsxDir = Path.Combine(bundleDir, "xlsx");
        foreach (var examCode in new[] { "TOEIC-LR-PRACTICE-01", "TOEIC-LR-PRACTICE-02", "TOEIC-LR-PRACTICE-03" })
        {
            var path = Path.Combine(xlsxDir, $"{examCode}.xlsx");
            Assert.True(File.Exists(path), $"Missing workbook: {path}");

            var workbook = XlsxExamWorkbookReader.Read(File.ReadAllBytes(path));
            var draft = ImportedExamDraftBuilder.Build(workbook, DateTimeOffset.UtcNow);
            Assert.Equal(examCode, draft.Code);
            Assert.Equal(103, workbook.Blocks.Count);
            Assert.Equal(200, workbook.Questions.Count);
        }

        var bankParser = new XlsxLrExerciseBankImportParser();
        var expectedCounts = new Dictionary<LrExercisePart, (int Items, int Questions)>
        {
            [LrExercisePart.Part1] = (20, 20),
            [LrExercisePart.Part2] = (50, 50),
            [LrExercisePart.Part3] = (21, 63),
            [LrExercisePart.Part4] = (21, 63)
        };

        for (var partNum = 1; partNum <= 4; partNum++)
        {
            var part = (LrExercisePart)partNum;
            var fileName = $"Collins-Listening-Practice-Part{partNum}.xlsx";
            var path = Path.Combine(xlsxDir, fileName);
            Assert.True(File.Exists(path), $"Missing bank workbook: {path}");

            var parsed = bankParser.Parse(partNum, fileName, File.ReadAllBytes(path));
            var (expectedItems, expectedQuestions) = expectedCounts[part];
            Assert.Equal(expectedItems, parsed.Count);
            Assert.Equal(expectedQuestions, parsed.Sum(p => p.Questions.Count));
            Assert.All(parsed, item => Assert.StartsWith("exam-media/", item.AudioUrl));
        }
    }

    private static (string BundleDir, bool IsRealBundle, string? CleanupDir) ResolveOrCreateBundleDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("TOEICMASTER_LR_LISTENING_BUNDLE_DIR");
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
            return (configured, true, null);

        var tempDir = Path.Combine(Path.GetTempPath(), $"toeicmaster_lr_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(Path.Combine(tempDir, "reading-inputs", "collins-zip"));

        var listeningTable = Enumerable.Range(0, 101).ToDictionary(i => i.ToString(), i => Math.Min(495, Math.Max(5, (i / 2) * 10 + 5)));
        var readingTable = Enumerable.Range(0, 101).ToDictionary(i => i.ToString(), i => Math.Min(495, Math.Max(5, (i / 2) * 10 + 5)));

        var media = new List<object>();
        var blocks = new List<object>();
        var examIds = new List<string>();

        for (var i = 1; i <= 6; i++)
        {
            var id = $"syn-p1-{i:D2}";
            var imgId = $"img-{id}";
            media.Add(new { id, kind = "audio", part = 1, objectKey = $"exam-media/seed/syn/{id}.mp3", contentType = "audio/mpeg", byteSize = 102400L, durationMs = 18000 });
            media.Add(new { id = imgId, kind = "image", part = 1, objectKey = $"exam-media/seed/syn/{id}.png", contentType = "image/png", byteSize = 51200L, durationMs = (int?)null });
            blocks.Add(new
            {
                id,
                code = $"COLLINS-L-P1-{i:D2}",
                part = 1,
                topic = "Office",
                difficulty = "Easy",
                context = (string?)null,
                audioId = id,
                imageId = imgId,
                questions = new[]
                {
                    new { code = $"COLLINS-L-P1-{i:D2}-Q1", stem = "Select photo.", optionA = "Option A", optionB = "Option B", optionC = "Option C", optionD = "Option D", correctKey = "A", translation = "Vi trans", explanation = "Vi expl" }
                }
            });
            examIds.Add(id);
        }

        for (var i = 1; i <= 25; i++)
        {
            var id = $"syn-p2-{i:D2}";
            media.Add(new { id, kind = "audio", part = 2, objectKey = $"exam-media/seed/syn/{id}.mp3", contentType = "audio/mpeg", byteSize = 102400L, durationMs = 16000 });
            blocks.Add(new
            {
                id,
                code = $"COLLINS-L-P2-{i:D2}",
                part = 2,
                topic = "Office",
                difficulty = "Easy",
                context = (string?)null,
                audioId = id,
                imageId = (string?)null,
                questions = new[]
                {
                    new { code = $"COLLINS-L-P2-{i:D2}-Q1", stem = $"Question {i}?", optionA = "Answer A", optionB = "Answer B", optionC = "Answer C", optionD = (string?)null, correctKey = "B", translation = "Vi trans", explanation = "Vi expl" }
                }
            });
            examIds.Add(id);
        }

        for (var i = 1; i <= 13; i++)
        {
            var id = $"syn-p3-{i:D2}";
            media.Add(new { id, kind = "audio", part = 3, objectKey = $"exam-media/seed/syn/{id}.mp3", contentType = "audio/mpeg", byteSize = 204800L, durationMs = 30000 });
            blocks.Add(new
            {
                id,
                code = $"COLLINS-L-P3-{i:D2}",
                part = 3,
                topic = "Office",
                difficulty = "Medium",
                context = "Man: Hello.\nWoman: Hi there.",
                audioId = id,
                imageId = (string?)null,
                questions = Enumerable.Range(1, 3).Select(qi => new
                {
                    code = $"COLLINS-L-P3-{i:D2}-Q{qi}",
                    stem = $"P3 stem {i}.{qi}?",
                    optionA = "Opt A",
                    optionB = "Opt B",
                    optionC = "Opt C",
                    optionD = "Opt D",
                    correctKey = "C",
                    translation = "Vi trans",
                    explanation = "Vi expl"
                }).ToArray()
            });
            examIds.Add(id);
        }

        for (var i = 1; i <= 10; i++)
        {
            var id = $"syn-p4-{i:D2}";
            media.Add(new { id, kind = "audio", part = 4, objectKey = $"exam-media/seed/syn/{id}.mp3", contentType = "audio/mpeg", byteSize = 307200L, durationMs = 45000 });
            blocks.Add(new
            {
                id,
                code = $"COLLINS-L-P4-{i:D2}",
                part = 4,
                topic = "Announcements",
                difficulty = "Medium",
                context = "Welcome everyone to the tour.",
                audioId = id,
                imageId = (string?)null,
                questions = Enumerable.Range(1, 3).Select(qi => new
                {
                    code = $"COLLINS-L-P4-{i:D2}-Q{qi}",
                    stem = $"P4 stem {i}.{qi}?",
                    optionA = "Opt A",
                    optionB = "Opt B",
                    optionC = "Opt C",
                    optionD = "Opt D",
                    correctKey = "D",
                    translation = "Vi trans",
                    explanation = "Vi expl"
                }).ToArray()
            });
            examIds.Add(id);
        }

        var fullExams = new[]
        {
            new { testCode = "TOEIC-LR-PRACTICE-01", title = "Synthetic 01", listeningBlockIds = examIds, readingSource = "toeic-reading-v2", shuffleReadingSeed = (int?)null },
            new { testCode = "TOEIC-LR-PRACTICE-02", title = "Synthetic 02", listeningBlockIds = examIds, readingSource = "collins-reading-practice", shuffleReadingSeed = (int?)null },
            new { testCode = "TOEIC-LR-PRACTICE-03", title = "Synthetic 03", listeningBlockIds = examIds, readingSource = "collins-reading-practice", shuffleReadingSeed = (int?)3 }
        };

        File.WriteAllText(Path.Combine(tempDir, "collins-listening-dataset.json"), JsonSerializer.Serialize(new
        {
            version = "synthetic-v1",
            scoreProfile = new { name = "Collins ETS Score Profile", listening = listeningTable, reading = readingTable },
            media,
            blocks,
            fullExams
        }));

        var readingBlocks = new List<object>();
        for (var i = 0; i < 30; i++)
            readingBlocks.Add(new { part = 5, contexts = Array.Empty<string>(), questions = new[] { new { stem = $"R5 {i}", options = new[] { "a", "b", "c", "d" }, correctKey = "A", translation = "tr", explanation = "ex" } } });
        for (var i = 0; i < 4; i++)
            readingBlocks.Add(new { part = 6, contexts = new[] { "Reading passage 6." }, questions = Enumerable.Range(1, 4).Select(q => new { stem = $"R6 {i}.{q}", options = new[] { "a", "b", "c", "d" }, correctKey = "B", translation = "tr", explanation = "ex" }).ToArray() });
        foreach (var qCount in new[] { 2, 2, 2, 2, 3, 3, 3, 4, 4, 4, 5, 5, 5, 5, 5 })
            readingBlocks.Add(new { part = 7, contexts = new[] { "Reading passage 7." }, questions = Enumerable.Range(1, qCount).Select(q => new { stem = $"R7 {q}", options = new[] { "a", "b", "c", "d" }, correctKey = "C", translation = "tr", explanation = "ex" }).ToArray() });

        var readingPayload = JsonSerializer.Serialize(new { blocks = readingBlocks });
        File.WriteAllText(Path.Combine(tempDir, "reading-inputs", "toeic-reading-v2.json"), readingPayload);
        File.WriteAllText(Path.Combine(tempDir, "reading-inputs", "collins-zip", "collins-reading-practice.json"), readingPayload);

        return (tempDir, false, tempDir);
    }

    private sealed class FakeExamMediaStore : IExamMediaStore
    {
        private readonly Dictionary<string, ExamMediaObjectMetadata> _objects;

        private FakeExamMediaStore(Dictionary<string, ExamMediaObjectMetadata> objects)
        {
            _objects = objects;
        }

        public static FakeExamMediaStore FromBundle(string bundleDir, bool includeCollinsReadingPngs)
        {
            var dict = new Dictionary<string, ExamMediaObjectMetadata>(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(bundleDir, "collins-listening-dataset.json")));
            foreach (var m in doc.RootElement.GetProperty("media").EnumerateArray())
            {
                var key = m.GetProperty("objectKey").GetString()!;
                var ctype = m.GetProperty("contentType").GetString()!;
                var size = m.GetProperty("byteSize").GetInt64();
                dict[key] = new ExamMediaObjectMetadata(size, ctype, "\"fake-etag\"");
            }

            if (includeCollinsReadingPngs)
            {
                var collinsPath = Path.Combine(bundleDir, "reading-inputs", "collins-zip", "collins-reading-practice.json");
                if (File.Exists(collinsPath))
                {
                    using var rdoc = JsonDocument.Parse(File.ReadAllText(collinsPath));
                    foreach (var blk in rdoc.RootElement.GetProperty("blocks").EnumerateArray())
                    {
                        if (blk.TryGetProperty("imageObjectKey", out var kProp) && kProp.ValueKind == JsonValueKind.String)
                        {
                            var rk = kProp.GetString();
                            if (!string.IsNullOrWhiteSpace(rk))
                                dict[rk!] = new ExamMediaObjectMetadata(120000L, "image/png", "\"fake-png-etag\"");
                        }
                    }
                }
            }

            return new FakeExamMediaStore(dict);
        }

        public Task UploadAsync(string objectKey, byte[] content, string contentType, CancellationToken cancellationToken)
        {
            _objects[objectKey] = new ExamMediaObjectMetadata(content.Length, contentType, "\"fake\"");
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken)
        {
            _objects.Remove(objectKey);
            return Task.CompletedTask;
        }

        public Task<ExamMediaObjectMetadata?> GetMetadataAsync(string objectKey, CancellationToken cancellationToken)
            => Task.FromResult(_objects.GetValueOrDefault(objectKey));
    }
}
