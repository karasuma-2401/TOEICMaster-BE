using System.Security.Cryptography;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

/// <summary>Explicit, transactional seed from a local bundle containing object keys, never media bytes.</summary>
public sealed class WritingDataSeeder(ToeicDbContext db, ISender sender, IWritingImageStore images, TimeProvider clock)
{
    private const long LockKey = 0x57524954494E47;
    private const string Prefix = "seed/toeic-writing/cnpmcs-81/";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WritingSeedResult> SeedAsync(string bundleDirectory, Guid? actorId,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(bundleDirectory, "writing-dataset.json");
        await using var file = File.OpenRead(path);
        var data = await JsonSerializer.DeserializeAsync<WritingSeedDataset>(file, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Missing Writing dataset.");
        ValidateDataset(data);
        // Verify storage before opening a transaction or registering any media.
        foreach (var media in data.Media)
        {
            var image = await images.DownloadAsync(media.ObjectKey, cancellationToken);
            if (image.ContentType != "image/jpeg" || image.Data.LongLength != media.ByteSize ||
                !image.Data.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff }) ||
                !Convert.ToHexString(SHA256.HashData(image.Data)).Equals(media.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Writing image differs from manifest: {media.ObjectKey}");
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey})", token);
                var admins = await db.Users.AsNoTracking()
                    .Where(user => user.IsActive && user.Role == UserRole.Admin && (!actorId.HasValue || user.Id == actorId))
                    .OrderBy(user => user.CreatedAtUtc).ThenBy(user => user.Id)
                    .Select(user => user.Id).Take(1).ToArrayAsync(token);
                if (admins.Length != 1)
                    throw new InvalidOperationException("Set WritingSeed:ActorUserId to an active administrator ID.");
                var actor = admins[0];
                var assets = new Dictionary<string, Guid>(StringComparer.Ordinal);
                var mediaCreated = 0;
                foreach (var media in data.Media)
                {
                    var asset = await db.WritingMediaAssets.SingleOrDefaultAsync(item => item.ObjectKey == media.ObjectKey, token);
                    if (asset is null)
                    {
                        asset = WritingMediaAsset.Create(media.ObjectKey, Path.GetFileName(media.ObjectKey),
                            "image/jpeg", media.ByteSize, actor, clock.GetUtcNow());
                        db.WritingMediaAssets.Add(asset);
                        mediaCreated++;
                    }
                    else if (asset.ByteLength != media.ByteSize || asset.ContentType != "image/jpeg")
                        throw new InvalidDataException("Existing Writing media metadata does not match the bundle.");
                    assets.Add(media.ObjectKey, asset.Id);
                }
                await db.SaveChangesAsync(token);
                var bankCreated = 0;
                var testsCreated = 0;
                var resolved = new List<WritingTestInput>();
                foreach (var test in data.Tests)
                {
                    var questions = new List<WritingTestQuestionInput>();
                    var sequences = new int[4];
                    foreach (var question in test.Questions)
                    {
                        var input = question.Deserialize<WritingExerciseInput>(JsonOptions)!;
                        input = input with { ImageAssetId = input.Part == 1 ? assets[question.GetProperty("imageObjectKey").GetString()!] : null };
                        var existing = await db.WritingExercises.AsNoTracking().SingleOrDefaultAsync(item => item.Code == input.Code, token);
                        if (existing is null)
                        {
                            await sender.Send(new CreateWritingExerciseCommand(actor, input), token);
                            bankCreated++;
                        }
                        else
                        {
                            var actual = JsonSerializer.SerializeToElement(existing.ToSnapshot(), JsonOptions).Deserialize<WritingExerciseInput>(JsonOptions)!;
                            // Status is absent from a snapshot; compare it independently.
                            if (!SameContent(actual with { Status = input.Status }, input) || existing.Status != WritingExerciseStatus.Published)
                                throw new InvalidDataException($"Existing bank content differs: {input.Code}. No data was overwritten.");
                        }
                        questions.Add(new WritingTestQuestionInput(null, input.Part, ++sequences[input.Part], input));
                    }
                    var testInput = new WritingTestInput(test.Code, test.Title, test.Description, questions);
                    var existingTest = await db.WritingTests.AsNoTracking().Include(item => item.Questions)
                        .SingleOrDefaultAsync(item => item.Code == test.Code, token);
                    if (existingTest is null)
                    {
                        var created = await sender.Send(new CreateWritingTestCommand(actor, testInput), token);
                        await sender.Send(new PublishWritingTestCommand(actor, created.Id, created.Version), token);
                        testsCreated++;
                    }
                    else
                    {
                        if (existingTest.Status != WritingTestStatus.Published || existingTest.Title != test.Title ||
                            existingTest.Description != test.Description || existingTest.Questions.Count != 8)
                            throw new InvalidDataException($"Existing test differs: {test.Code}.");
                        foreach (var expected in questions)
                        {
                            var saved = existingTest.Questions.SingleOrDefault(q => (int)q.Part == expected.Part && q.SequenceNumber == expected.SequenceNumber);
                            var actual = saved?.SnapshotJson is { } json ? JsonSerializer.Deserialize<WritingExerciseInput>(json, JsonOptions) : null;
                            if (actual is null || !SameContent(actual with { Status = expected.Content!.Status }, expected.Content))
                                throw new InvalidDataException($"Existing test content differs: {test.Code}. No data was overwritten.");
                        }
                    }
                    resolved.Add(testInput);
                }
                await transaction.CommitAsync(token);
                return new WritingSeedResult(mediaCreated, bankCreated, testsCreated, resolved);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }, cancellationToken);
    }

    private static bool SameContent(WritingExerciseInput actual, WritingExerciseInput expected)
    {
        // Application commands trim text and normalize difficulty before persistence.
        // Compare their canonical values so harmless source whitespace remains idempotent.
        var saved = JsonSerializer.SerializeToElement(actual, JsonOptions);
        return JsonSerializer.SerializeToElement(expected, JsonOptions).EnumerateObject().All(property =>
        {
            var value = saved.GetProperty(property.Name);
            if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                return string.Equals(value.GetString()?.Trim() ?? "", property.Value.GetString()?.Trim() ?? "",
                    property.Name == "difficulty" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            return value.GetRawText() == property.Value.GetRawText();
        });
    }

    public static void ValidateDataset(WritingSeedDataset data)
    {
        if (data.Version != 1 || data.Tests is not { Count: 3 } || data.Media is not { Count: 15 })
            throw new InvalidDataException("Writing seed requires version 1, three tests and 15 media objects.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var media in data.Media)
        {
            if (!media.ObjectKey.StartsWith(Prefix, StringComparison.Ordinal) || media.ObjectKey.Length > 256 ||
                !media.ObjectKey.EndsWith(".jpg", StringComparison.Ordinal) || media.ObjectKey.Contains("..", StringComparison.Ordinal) ||
                media.ObjectKey.Any(char.IsControl) || !keys.Add(media.ObjectKey) || media.ByteSize is <= 0 or > 5 * 1024 * 1024 ||
                media.Sha256.Length != 64 || media.Sha256.Any(c => !char.IsAsciiHexDigit(c)))
                throw new InvalidDataException("Invalid Writing media manifest.");
        }
        if (data.Media.Select(m => m.Sha256.ToUpperInvariant()).Distinct(StringComparer.Ordinal).Count() != 15)
            throw new InvalidDataException("Writing seed images must be distinct.");
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var test in data.Tests)
        {
            if (test.Code is null || !test.Code.StartsWith("WRT-C81-", StringComparison.Ordinal) || !codes.Add(test.Code) ||
                test.Questions is not { Count: 8 })
                throw new InvalidDataException("Invalid or duplicate Writing test.");
            var questions = new List<WritingTestQuestionInput>();
            var sequences = new int[4];
            foreach (var question in test.Questions)
            {
                var input = question.Deserialize<WritingExerciseInput>(JsonOptions)
                    ?? throw new InvalidDataException("Missing Writing question.");
                if (input.Part is < 1 or > 3 || input.Code is null || !input.Code.StartsWith("WRT-C81-", StringComparison.Ordinal) ||
                    !codes.Add(input.Code) || input.Status != "PUBLISHED" || string.IsNullOrWhiteSpace(input.RubricNotes) ||
                    string.IsNullOrWhiteSpace(input.ModelAnswer))
                    throw new InvalidDataException("Invalid Writing question metadata.");
                if (input.Part == 1)
                {
                    var key = question.GetProperty("imageObjectKey").GetString()!;
                    if (!keys.Contains(key) || !usedKeys.Add(key))
                        throw new InvalidDataException("Each Part 1 question needs a distinct manifest image.");
                    input = input with { ImageAssetId = Guid.Parse("11111111-1111-4111-8111-111111111111") };
                }
                if (!new WritingExerciseInputValidator().Validate(input).IsValid ||
                    input.Part == 3 && (input.MinimumWordCount != 300 || input.ModelAnswer.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < 300))
                    throw new InvalidDataException("Writing question failed application or dataset validation.");
                questions.Add(new WritingTestQuestionInput(null, input.Part, ++sequences[input.Part], input));
            }
            if (!sequences.Skip(1).SequenceEqual(new[] { 5, 2, 1 }) ||
                !new WritingTestInputValidator().Validate(new WritingTestInput(test.Code, test.Title, test.Description, questions)).IsValid)
                throw new InvalidDataException("Each Writing test must have 5/2/1 valid questions.");
        }
    }
}

public sealed record WritingSeedDataset(int Version, IReadOnlyList<WritingSeedMedia> Media, IReadOnlyList<WritingSeedTest> Tests);
public sealed record WritingSeedMedia(string ObjectKey, long ByteSize, string Sha256);
public sealed record WritingSeedTest(string Code, string Title, string Description, IReadOnlyList<JsonElement> Questions);
public sealed record WritingSeedResult(int MediaCreated, int PracticeItemsCreated, int TestsPublished,
    IReadOnlyList<WritingTestInput> Tests);
