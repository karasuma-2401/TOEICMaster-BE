using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.Exams;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed record LrListeningSeedResult(
    bool ScoreProfileCreated,
    int MediaAssetsCreated,
    int ExamsPublished,
    int PracticeItemsCreated);

public sealed class LrListeningDataSeeder(
    ToeicDbContext db,
    TimeProvider timeProvider,
    Func<IExamMediaStore> mediaStoreFactory)
{
    private const long AdvisoryLockKey = 0x4C52_4C53L;
    private static readonly int[] ExpectedPart7Counts = [2, 2, 2, 2, 3, 3, 3, 4, 4, 4, 5, 5, 5, 5, 5];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<LrListeningSeedResult> SeedAsync(
        string bundleDirectory,
        Guid? actorUserId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        var bundleRoot = Path.GetFullPath(bundleDirectory);
        var datasetPath = Path.Combine(bundleRoot, "collins-listening-dataset.json");
        var readingV2Path = Path.Combine(bundleRoot, "reading-inputs", "toeic-reading-v2.json");
        var readingCollinsPath = Path.Combine(bundleRoot, "reading-inputs", "collins-zip", "collins-reading-practice.json");

        if (!File.Exists(datasetPath))
            throw new FileNotFoundException($"Collins Listening dataset JSON not found: {datasetPath}", datasetPath);
        if (!File.Exists(readingV2Path))
            throw new FileNotFoundException($"Reading v2 dataset JSON not found: {readingV2Path}", readingV2Path);
        if (!File.Exists(readingCollinsPath))
            throw new FileNotFoundException($"Collins Reading dataset JSON not found: {readingCollinsPath}", readingCollinsPath);

        var dataset = JsonSerializer.Deserialize<ListeningDatasetRoot>(
                          await File.ReadAllTextAsync(datasetPath, cancellationToken), JsonOptions)
                      ?? throw new InvalidOperationException("Unable to deserialize collins-listening-dataset.json.");
        var readingV2 = JsonSerializer.Deserialize<ReadingDatasetRoot>(
                            await File.ReadAllTextAsync(readingV2Path, cancellationToken), JsonOptions)
                        ?? throw new InvalidOperationException("Unable to deserialize toeic-reading-v2.json.");
        var readingCollins = JsonSerializer.Deserialize<ReadingDatasetRoot>(
                                 await File.ReadAllTextAsync(readingCollinsPath, cancellationToken), JsonOptions)
                             ?? throw new InvalidOperationException("Unable to deserialize collins-reading-practice.json.");

        ValidateDataset(dataset);

        var mediaStore = mediaStoreFactory();
        var verifiedMediaMeta = new Dictionary<string, ExamMediaObjectMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var media in dataset.Media)
        {
            var meta = await mediaStore.GetMetadataAsync(media.ObjectKey, cancellationToken);
            if (meta is null)
            {
                throw new InvalidOperationException(
                    $"Required Listening media object '{media.ObjectKey}' is missing in object storage. Upload media first via scripts/upload-lr-listening-media.py.");
            }
            verifiedMediaMeta[media.ObjectKey] = meta;
        }

        // Probe optional Reading illustrations without failing if optional v2 keys are absent in R2.
        var optionalReadingKeys = readingV2.Blocks
            .Concat(readingCollins.Blocks)
            .Select(ResolveReadingImageKey)
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)!
            .ToArray();

        foreach (var readingKey in optionalReadingKeys)
        {
            var meta = await mediaStore.GetMetadataAsync(readingKey!, cancellationToken);
            if (meta is not null)
                verifiedMediaMeta[readingKey!] = meta;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                $"SELECT pg_advisory_xact_lock({AdvisoryLockKey});",
                cancellationToken);

            var resolvedActorId = await ResolveActorUserIdAsync(actorUserId, cancellationToken);
            var now = timeProvider.GetUtcNow();

            // 1. Ensure Complete Collins ETS Score Profile
            var (scoreProfile, scoreProfileCreated) = await EnsureScoreProfileAsync(dataset.ScoreProfile, now, cancellationToken);

            // 2. Ensure ExamMediaAssets for all verified Listening (+ available Reading) objects
            var (assetsByKey, mediaCreated) = await EnsureMediaAssetsAsync(
                dataset.Media, verifiedMediaMeta, now, cancellationToken);

            // 3. Seed 112 Published Listening Practice Bank items
            var mediaById = dataset.Media.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
            var practiceCreated = await EnsurePracticeBankAsync(
                dataset.Blocks, mediaById, resolvedActorId, now, cancellationToken);

            // 4. Seed & Publish 3 Full 200-question L&R Exams
            var blocksById = dataset.Blocks.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
            var readingMap = new Dictionary<string, IReadOnlyList<ReadingBlockSpec>>(StringComparer.OrdinalIgnoreCase)
            {
                ["toeic-reading-v2"] = readingV2.Blocks,
                ["collins-reading-practice"] = readingCollins.Blocks
            };

            var examsPublished = 0;
            foreach (var examSpec in dataset.FullExams)
            {
                var published = await EnsureFullExamAsync(
                    examSpec,
                    scoreProfile,
                    blocksById,
                    mediaById,
                    readingMap[examSpec.ReadingSource],
                    assetsByKey,
                    now,
                    cancellationToken);
                if (published)
                    examsPublished++;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return new LrListeningSeedResult(scoreProfileCreated, mediaCreated, examsPublished, practiceCreated);
        });
    }

    private async Task<Guid> ResolveActorUserIdAsync(Guid? actorUserId, CancellationToken cancellationToken)
    {
        if (actorUserId is { } explicitId && explicitId != Guid.Empty)
        {
            var exists = await db.Users.AnyAsync(u => u.Id == explicitId, cancellationToken);
            if (!exists)
                throw new InvalidOperationException($"Specified actor user '{explicitId}' does not exist in users table.");
            return explicitId;
        }

        var admin = await db.Users
            .OrderBy(u => u.CreatedAtUtc)
            .FirstOrDefaultAsync(u => u.Role == UserRole.Admin && u.IsActive, cancellationToken)
            ?? await db.Users
                .OrderBy(u => u.CreatedAtUtc)
                .FirstOrDefaultAsync(u => u.Role == UserRole.Admin, cancellationToken);

        return admin?.Id ?? throw new InvalidOperationException(
            "No Admin user found in database. Run `--seed-admin` before running `--seed-lr-listening`.");
    }

    private async Task<(ScoreProfile Profile, bool Created)> EnsureScoreProfileAsync(
        ScoreProfileSpec spec,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existing = await db.ScoreProfiles
            .Include(s => s.Conversions)
            .FirstOrDefaultAsync(s => s.Name == spec.Name, cancellationToken);

        var created = false;
        if (existing is null)
        {
            existing = ScoreProfile.Create(spec.Name, now);
            db.ScoreProfiles.Add(existing);
            created = true;
        }

        if (!existing.IsComplete)
        {
            for (var raw = 0; raw <= 100; raw++)
            {
                var key = raw.ToString();
                if (spec.Listening.TryGetValue(key, out var lcScore))
                    existing.SetScore(ExamSkill.Listening, raw, lcScore);
                if (spec.Reading.TryGetValue(key, out var rcScore))
                    existing.SetScore(ExamSkill.Reading, raw, rcScore);
            }
        }

        if (!existing.IsComplete)
            throw new InvalidOperationException($"Score profile '{spec.Name}' is still incomplete after population.");

        return (existing, created);
    }

    private async Task<(Dictionary<string, ExamMediaAsset> ByKey, int Created)> EnsureMediaAssetsAsync(
        IReadOnlyList<MediaItemSpec> listeningMedia,
        Dictionary<string, ExamMediaObjectMetadata> verifiedMeta,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var allKeys = verifiedMeta.Keys.ToList();
        var existingAssets = await db.ExamMediaAssets
            .Where(a => allKeys.Contains(a.ObjectKey))
            .ToListAsync(cancellationToken);

        var byKey = existingAssets.ToDictionary(a => a.ObjectKey, StringComparer.OrdinalIgnoreCase);
        var listeningByKey = listeningMedia.ToDictionary(m => m.ObjectKey, StringComparer.OrdinalIgnoreCase);
        var created = 0;

        foreach (var (key, meta) in verifiedMeta)
        {
            if (byKey.ContainsKey(key))
                continue;

            ExamMediaAsset asset;
            if (listeningByKey.TryGetValue(key, out var spec))
            {
                var kind = spec.Kind.Equals("audio", StringComparison.OrdinalIgnoreCase)
                    ? ExamMediaKind.Audio
                    : ExamMediaKind.Image;
                asset = ExamMediaAsset.Create(
                    spec.ObjectKey,
                    spec.ContentType,
                    now,
                    kind,
                    meta.ByteSize > 0 ? meta.ByteSize : spec.ByteSize,
                    kind == ExamMediaKind.Audio ? spec.DurationMs : null);
            }
            else
            {
                var contentType = string.IsNullOrWhiteSpace(meta.ContentType) ? "image/png" : meta.ContentType;
                asset = ExamMediaAsset.Create(
                    key,
                    contentType,
                    now,
                    ExamMediaKind.Image,
                    meta.ByteSize);
            }

            db.ExamMediaAssets.Add(asset);
            byKey[key] = asset;
            created++;
        }

        return (byKey, created);
    }

    private async Task<int> EnsurePracticeBankAsync(
        IReadOnlyList<ListeningBlockSpec> blocks,
        Dictionary<string, MediaItemSpec> mediaById,
        Guid actorUserId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var codes = blocks.Select(b => b.Code).ToList();
        var existingCodes = (await db.LrExerciseBankItems
                .Where(item => codes.Contains(item.Code))
                .Select(item => item.Code)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var created = 0;
        foreach (var block in blocks)
        {
            if (existingCodes.Contains(block.Code))
                continue;

            var part = MapPart(block.Part);
            var difficulty = Enum.Parse<LrExerciseDifficulty>(block.Difficulty, ignoreCase: true);
            var audioKey = mediaById[block.AudioId].ObjectKey;
            var imageKey = !string.IsNullOrWhiteSpace(block.ImageId)
                ? mediaById[block.ImageId!].ObjectKey
                : null;

            var questions = block.Questions
                .Select(q => new LrExerciseBankQuestionInput(
                    q.Code,
                    q.Stem,
                    q.OptionA,
                    q.OptionB,
                    q.OptionC,
                    block.Part == 2 ? null : q.OptionD,
                    q.CorrectKey,
                    q.Translation,
                    q.Explanation))
                .ToArray();

            var item = LrExerciseBankItem.Create(
                part,
                block.Code,
                block.Topic,
                difficulty,
                LrExerciseStatus.Published,
                block.Part is 3 or 4 ? LrListeningTranslations.Translate(block.Code, block.Context) : null,
                audioKey,
                imageKey,
                questions,
                actorUserId,
                now);

            db.LrExerciseBankItems.Add(item);
            created++;
        }

        return created;
    }

    private async Task<bool> EnsureFullExamAsync(
        FullExamSpec examSpec,
        ScoreProfile scoreProfile,
        Dictionary<string, ListeningBlockSpec> listeningById,
        Dictionary<string, MediaItemSpec> mediaById,
        IReadOnlyList<ReadingBlockSpec> rawReadingBlocks,
        Dictionary<string, ExamMediaAsset> assetsByKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var existingExam = await db.Exams
            .Include(e => e.Revisions)
            .FirstOrDefaultAsync(e => e.Code == examSpec.TestCode, cancellationToken);

        if (existingExam is not null && existingExam.Revisions.Any(r => r.Status == ExamRevisionStatus.Published))
            return false;

        var exam = existingExam ?? Exam.Create(examSpec.TestCode, examSpec.Title, scoreProfile.Id, now);
        if (existingExam is null)
            db.Exams.Add(exam);

        var revision = exam.Revisions.FirstOrDefault(r => r.Status == ExamRevisionStatus.Draft)
            ?? exam.CreateDraftRevision(exam.Revisions.OrderByDescending(r => r.VersionNumber).First().Id, now);

        var orderedListening = examSpec.ListeningBlockIds.Select(id => listeningById[id]).ToList();
        var orderedReading = OrderReadingBlocks(rawReadingBlocks, examSpec.ShuffleReadingSeed);
        var slotBlocks = revision.Blocks.OrderBy(b => b.FirstQuestionNumber).ToList();

        if (slotBlocks.Count != 103 || orderedListening.Count != 54 || orderedReading.Count != 49)
            throw new InvalidOperationException($"Invalid block counts for exam {examSpec.TestCode}.");

        var examPrefix = examSpec.TestCode.Replace("TOEIC-LR-PRACTICE-", "LR", StringComparison.OrdinalIgnoreCase);

        // Populate Parts 1-4
        for (var i = 0; i < 54; i++)
        {
            var slot = slotBlocks[i];
            var src = orderedListening[i];
            if (slot.Part != src.Part || slot.Questions.Count != src.Questions.Count)
            {
                throw new InvalidOperationException(
                    $"Listening slot mismatch at {slot.Key} in {examSpec.TestCode}: expected P{slot.Part}/{slot.Questions.Count} Qs, got P{src.Part}/{src.Questions.Count} Qs.");
            }

            var audioAsset = assetsByKey[mediaById[src.AudioId].ObjectKey];
            revision.AttachAudioAsset(slot.Key, audioAsset.Id);

            Guid? p1ImageId = null;
            if (src.Part == 1 && !string.IsNullOrWhiteSpace(src.ImageId))
                p1ImageId = assetsByKey[mediaById[src.ImageId!].ObjectKey].Id;

            if (src.Part is 3 or 4)
            {
                revision.ReplaceContextBlocks(slot.Key,
                [
                    new ExamContextContent(1, ExamContextType.Text, src.Context, null, null, false)
                ]);
            }

            var slotQuestions = slot.Questions.OrderBy(q => q.Number).ToList();
            for (var qi = 0; qi < slotQuestions.Count; qi++)
            {
                var qNum = slotQuestions[qi].Number;
                var srcQ = src.Questions[qi];
                var qCode = $"{examPrefix}-Q{qNum:D3}";
                revision.UpdateQuestion(qNum, new ExamQuestionContent(
                    qCode,
                    srcQ.Stem,
                    srcQ.OptionA,
                    srcQ.OptionB,
                    srcQ.OptionC,
                    src.Part == 2 ? null : srcQ.OptionD,
                    srcQ.CorrectKey,
                    srcQ.Translation,
                    srcQ.Explanation,
                    p1ImageId,
                    src.Part == 1));

                if (src.Part == 1)
                    revision.ConfigureQuestionImageRequirement(qNum, true);
            }
        }

        // Populate Parts 5-7
        for (var i = 0; i < 49; i++)
        {
            var slot = slotBlocks[54 + i];
            var src = orderedReading[i];
            if (slot.Part != src.Part || slot.Questions.Count != src.Questions.Count)
            {
                throw new InvalidOperationException(
                    $"Reading slot mismatch at {slot.Key} in {examSpec.TestCode}: expected P{slot.Part}/{slot.Questions.Count} Qs, got P{src.Part}/{src.Questions.Count} Qs.");
            }

            if (src.Part is 6 or 7)
            {
                var contexts = new List<ExamContextContent>();
                var ordinal = 1;
                if (src.Contexts is { Count: > 0 })
                {
                    foreach (var text in src.Contexts)
                    {
                        if (!string.IsNullOrWhiteSpace(text))
                            contexts.Add(new ExamContextContent(ordinal++, ExamContextType.Text, text.Trim(), null, null, false));
                    }
                }

                var imageKey = ResolveReadingImageKey(src);
                int? requiredImgOrdinal = null;
                if (!string.IsNullOrWhiteSpace(imageKey) && assetsByKey.TryGetValue(imageKey!, out var imgAsset))
                {
                    requiredImgOrdinal = ordinal;
                    var alt = src.Illustration?.AltText ?? $"Passage illustration for {slot.Key}";
                    contexts.Add(new ExamContextContent(ordinal++, ExamContextType.Image, null, imgAsset.Id, alt, true));
                }

                if (contexts.Count == 0)
                    contexts.Add(new ExamContextContent(1, ExamContextType.Text, $"Reading passage for {slot.Key}", null, null, false));

                revision.ReplaceContextBlocks(slot.Key, contexts);
                if (requiredImgOrdinal is { } reqOrd)
                    revision.ConfigureContextImageRequirement(slot.Key, reqOrd, true);
            }

            var slotQuestions = slot.Questions.OrderBy(q => q.Number).ToList();
            for (var qi = 0; qi < slotQuestions.Count; qi++)
            {
                var qNum = slotQuestions[qi].Number;
                var srcQ = src.Questions[qi];
                if (srcQ.Options.Count != 4)
                    throw new InvalidOperationException($"Reading Q{qNum} in {examSpec.TestCode} must have 4 options.");

                var qCode = $"{examPrefix}-Q{qNum:D3}";
                revision.UpdateQuestion(qNum, new ExamQuestionContent(
                    qCode,
                    srcQ.Stem,
                    srcQ.Options[0],
                    srcQ.Options[1],
                    srcQ.Options[2],
                    srcQ.Options[3],
                    srcQ.CorrectKey,
                    srcQ.Translation,
                    srcQ.Explanation,
                    null,
                    false));
            }
        }

        var errors = revision.GetPublicationErrors(scoreProfileIsComplete: true);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Exam '{examSpec.TestCode}' failed publication validation: {string.Join("; ", errors)}");
        }

        exam.PublishDraft(revision.Id);
        return true;
    }

    private static List<ReadingBlockSpec> OrderReadingBlocks(IReadOnlyList<ReadingBlockSpec> source, int? shuffleSeed)
    {
        var p5 = source.Where(b => b.Part == 5).ToList();
        var p6 = source.Where(b => b.Part == 6).ToList();
        var p7 = source.Where(b => b.Part == 7).ToList();

        if (p5.Count != 30 || p6.Count != 4 || p7.Count != 15)
            throw new InvalidOperationException($"Unexpected reading block counts: P5={p5.Count}, P6={p6.Count}, P7={p7.Count}.");

        if (shuffleSeed is null)
            return [.. p5, .. p6, .. p7];

        var rng = new Random(shuffleSeed.Value);
        ShuffleInPlace(p5, rng);
        ShuffleInPlace(p6, rng);

        var buckets = p7.GroupBy(b => b.Questions.Count).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var list in buckets.Values)
            ShuffleInPlace(list, rng);

        var p7Ordered = new List<ReadingBlockSpec>(15);
        foreach (var qCount in ExpectedPart7Counts)
        {
            var bucket = buckets[qCount];
            p7Ordered.Add(bucket[0]);
            bucket.RemoveAt(0);
        }

        return [.. p5, .. p6, .. p7Ordered];
    }

    private static void ShuffleInPlace<T>(IList<T> items, Random rng)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static string? ResolveReadingImageKey(ReadingBlockSpec block)
    {
        if (!string.IsNullOrWhiteSpace(block.ImageObjectKey))
            return block.ImageObjectKey.Trim();
        if (!string.IsNullOrWhiteSpace(block.Illustration?.ObjectKey))
            return block.Illustration.ObjectKey.Trim();
        return null;
    }

    private static LrExercisePart MapPart(int part) => part switch
    {
        1 => LrExercisePart.Part1,
        2 => LrExercisePart.Part2,
        3 => LrExercisePart.Part3,
        4 => LrExercisePart.Part4,
        _ => throw new ArgumentOutOfRangeException(nameof(part), $"Invalid Listening part {part}.")
    };

    private static void ValidateDataset(ListeningDatasetRoot dataset)
    {
        if (dataset.Media.Count == 0 || dataset.Blocks.Count == 0 || dataset.FullExams.Count == 0)
            throw new InvalidOperationException("Collins listening dataset is missing media, blocks, or fullExams.");
    }

    private sealed class ListeningDatasetRoot
    {
        public string Version { get; init; } = string.Empty;
        public ScoreProfileSpec ScoreProfile { get; init; } = new();
        public List<MediaItemSpec> Media { get; init; } = [];
        public List<ListeningBlockSpec> Blocks { get; init; } = [];
        public List<FullExamSpec> FullExams { get; init; } = [];
    }

    private sealed class ScoreProfileSpec
    {
        public string Name { get; init; } = string.Empty;
        public Dictionary<string, int> Listening { get; init; } = [];
        public Dictionary<string, int> Reading { get; init; } = [];
    }

    private sealed class MediaItemSpec
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string ObjectKey { get; init; } = string.Empty;
        public string ContentType { get; init; } = string.Empty;
        public long ByteSize { get; init; }
        public int? DurationMs { get; init; }
    }

    private sealed class ListeningBlockSpec
    {
        public string Id { get; init; } = string.Empty;
        public string Code { get; init; } = string.Empty;
        public int Part { get; init; }
        public string Topic { get; init; } = string.Empty;
        public string Difficulty { get; init; } = string.Empty;
        public string? Context { get; init; }
        public string AudioId { get; init; } = string.Empty;
        public string? ImageId { get; init; }
        public List<ListeningQuestionSpec> Questions { get; init; } = [];
    }

    private sealed class ListeningQuestionSpec
    {
        public string Code { get; init; } = string.Empty;
        public string Stem { get; init; } = string.Empty;
        public string OptionA { get; init; } = string.Empty;
        public string OptionB { get; init; } = string.Empty;
        public string OptionC { get; init; } = string.Empty;
        public string? OptionD { get; init; }
        public string CorrectKey { get; init; } = string.Empty;
        public string? Translation { get; init; }
        public string? Explanation { get; init; }
    }

    private sealed class FullExamSpec
    {
        public string TestCode { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public List<string> ListeningBlockIds { get; init; } = [];
        public string ReadingSource { get; init; } = string.Empty;
        public int? ShuffleReadingSeed { get; init; }
    }

    private sealed class ReadingDatasetRoot
    {
        public List<ReadingBlockSpec> Blocks { get; init; } = [];
    }

    private sealed class ReadingBlockSpec
    {
        public int Part { get; init; }
        public List<string>? Contexts { get; init; }
        public List<ReadingQuestionSpec> Questions { get; init; } = [];
        public string? ImageObjectKey { get; init; }
        public ReadingIllustrationSpec? Illustration { get; init; }
    }

    private sealed class ReadingIllustrationSpec
    {
        public string? ObjectKey { get; init; }
        public string? AltText { get; init; }
    }

    private sealed class ReadingQuestionSpec
    {
        public string Stem { get; init; } = string.Empty;
        public List<string> Options { get; init; } = [];
        public string CorrectKey { get; init; } = string.Empty;
        public string? Translation { get; init; }
        public string? Explanation { get; init; }
    }
}
