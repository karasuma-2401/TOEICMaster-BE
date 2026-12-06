using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Minio;
using Minio.DataModel.Args;
using TOEICMaster.Application.Exams;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed class LrReadingDataSeeder(
    ToeicDbContext db,
    IMinioClient storage,
    IExamMediaStore mediaStore,
    TimeProvider clock)
{
    public const string ReadingObjectKey = "seed/toeic-lr/reading-v1.json";
    public const string ExamCode = "TOEIC-LR-PRACTICE-01";
    private const string ExamTitle = "TOEIC Listening & Reading Practice Test 01";
    private const long SeedLockKey = 0x544F4549434C5231;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<LrReadingSeedResult> SeedAsync(Guid actorId, Guid? listeningRevisionId,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await storage.GetObjectAsync(new GetObjectArgs().WithBucket("exam-media").WithObject(ReadingObjectKey)
            .WithCallbackStream(stream => stream.CopyTo(buffer)), cancellationToken);
        buffer.Position = 0;
        var reading = await JsonSerializer.DeserializeAsync<ReadingDataset>(buffer, JsonOptions, cancellationToken);
        if (reading is not { Version: 1, Blocks: not null })
            throw new InvalidDataException("The R2 Reading dataset is missing or uses an unsupported version.");

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({SeedLockKey})", token);
                var result = await SeedCoreAsync(reading, actorId, listeningRevisionId, token);
                await transaction.CommitAsync(token);
                return result;
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }, cancellationToken);
    }

    private async Task<LrReadingSeedResult> SeedCoreAsync(ReadingDataset reading, Guid actorId,
        Guid? listeningRevisionId, CancellationToken cancellationToken)
    {
        if (!await db.Users.AnyAsync(user => user.Id == actorId && user.IsActive && user.Role == UserRole.Admin,
                cancellationToken))
            throw new InvalidOperationException("LrSeed:ActorUserId must identify an active administrator.");

        var now = clock.GetUtcNow();
        var existing = await db.Exams.AsNoTracking()
            .Where(exam => exam.Code == ExamCode)
            .Select(exam => new { exam.Id, Published = exam.Revisions.Any(r => r.Status == ExamRevisionStatus.Published) })
            .SingleOrDefaultAsync(cancellationToken);
        ExamRevision? source = null;
        if (listeningRevisionId is { } sourceId)
        {
            source = await db.Set<ExamRevision>().AsNoTracking()
                .Include(revision => revision.Blocks).ThenInclude(block => block.Questions)
                .Include(revision => revision.Blocks).ThenInclude(block => block.ContextBlocks)
                .AsSplitQuery()
                .SingleOrDefaultAsync(revision => revision.Id == sourceId, cancellationToken)
                ?? throw new InvalidOperationException("The Listening source revision was not found.");
            if (source.ExamId == existing?.Id)
                throw new InvalidOperationException("Select a Listening source revision from a different exam.");
        }

        var exam = Exam.Create(ExamCode, ExamTitle, source?.ScoreProfileId ?? Guid.NewGuid(), now);
        var revision = exam.Revisions.Single();
        var readingByNumber = ApplyReading(revision, reading);

        var practiceBlocks = revision.Blocks.Where(block => block.Part >= 5).ToList();
        var mediaKeys = new Dictionary<Guid, string>();
        if (source is not null && existing is null)
        {
            CopyListening(source, revision);
            var profile = await db.ScoreProfiles.AsNoTracking().Include(item => item.Conversions)
                .SingleAsync(item => item.Id == source.ScoreProfileId, cancellationToken);
            var errors = revision.GetPublicationErrors(profile.IsComplete);
            if (errors.Count > 0)
                throw new InvalidDataException("The merged test cannot be published: " + string.Join(" ", errors));
            var listeningBlocks = revision.Blocks.Where(block => block.Part <= 4).ToArray();
            mediaKeys = await ReadMediaKeysAsync(listeningBlocks, cancellationToken);
            practiceBlocks.AddRange(listeningBlocks);
            exam.PublishDraft(revision.Id);
            db.Exams.Add(exam);
        }

        var itemCodes = practiceBlocks.Select(block => PracticeCode(block.Key)).ToArray();
        var existingItems = (await db.LrExerciseBankItems.AsNoTracking()
                .Where(item => itemCodes.Contains(item.Code)).Select(item => item.Code).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        var additions = practiceBlocks
            .Where(block => !existingItems.Contains(PracticeCode(block.Key)))
            .Select(block => CreatePracticeItem(block, readingByNumber, mediaKeys, actorId, now))
            .ToArray();
        db.LrExerciseBankItems.AddRange(additions);
        await db.SaveChangesAsync(cancellationToken);

        return new LrReadingSeedResult(source is not null && existing is null || existing?.Published == true,
            additions.Length);
    }

    private static Dictionary<int, ReadingBlock> ApplyReading(ExamRevision revision, ReadingDataset dataset)
    {
        var expectedBlocks = revision.Blocks.Where(block => block.Part >= 5).ToArray();
        if (dataset.Blocks.Length != expectedBlocks.Length ||
            dataset.Blocks.Select(block => block.FirstQuestionNumber).Distinct().Count() != expectedBlocks.Length)
            throw new InvalidDataException("Reading must contain 49 distinct blocks for Parts 5–7.");

        var byNumber = dataset.Blocks.ToDictionary(block => block.FirstQuestionNumber);
        foreach (var block in expectedBlocks)
        {
            if (!byNumber.TryGetValue(block.FirstQuestionNumber, out var entry) || entry.Part != block.Part ||
                string.IsNullOrWhiteSpace(entry.Topic) || entry.Topic.Length > 100 ||
                entry.Contexts is null || entry.Questions is null)
                throw new InvalidDataException($"Reading block {block.Key} is missing or invalid.");

            var expectedContexts = block.Part == 5 ? 0 : block.FirstQuestionNumber switch
            {
                < 176 => 1,
                < 186 => 2,
                _ => 3
            };
            if (entry.Contexts.Length != expectedContexts || entry.Contexts.Any(string.IsNullOrWhiteSpace) ||
                !entry.Questions.Select(question => question.Number).Order()
                    .SequenceEqual(block.Questions.Select(question => question.Number).Order()))
                throw new InvalidDataException($"Reading block {block.Key} has mismatched passages or questions.");

            if (entry.Contexts.Length > 0)
            {
                revision.ReplaceContextBlocks(block.Key, entry.Contexts.Select((text, index) =>
                    new ExamContextContent(index + 1, ExamContextType.Text, text, null, null)).ToArray());
            }

            foreach (var question in entry.Questions)
            {
                if (question.Options is not { Length: 4 } ||
                    question.Options.Any(string.IsNullOrWhiteSpace) ||
                    question.Options.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4 ||
                    question.CorrectKey is not ("A" or "B" or "C" or "D") ||
                    string.IsNullOrWhiteSpace(question.Explanation))
                    throw new InvalidDataException($"Reading question {question.Number} has invalid choices or feedback.");

                revision.UpdateQuestion(question.Number, new ExamQuestionContent(
                    $"LR01-R-Q{question.Number}", question.Stem, question.Options[0], question.Options[1],
                    question.Options[2], question.Options[3], question.CorrectKey, question.Translation,
                    question.Explanation, null));
            }
        }

        return byNumber;
    }

    private static void CopyListening(ExamRevision source, ExamRevision target)
    {
        foreach (var block in source.Blocks.Where(block => block.Part <= 4))
        {
            if (block.AudioAssetId is { } audioId)
                target.AttachAudioAsset(block.Key, audioId);
            if (block.ContextBlocks.Count > 0)
            {
                target.ReplaceContextBlocks(block.Key, block.ContextBlocks.OrderBy(context => context.Ordinal)
                    .Select(context => new ExamContextContent(context.Ordinal, context.Type, context.Text,
                        context.ImageAssetId, context.AltText)).ToArray());
                foreach (var context in block.ContextBlocks.Where(context => context.ImageRequired))
                    target.ConfigureContextImageRequirement(block.Key, context.Ordinal, true);
            }

            foreach (var question in block.Questions)
            {
                if (question.Code is null || question.Stem is null || question.OptionA is null ||
                    question.OptionB is null || question.OptionC is null || question.CorrectKey is null)
                    throw new InvalidDataException($"Listening question {question.Number} is incomplete.");

                target.UpdateQuestion(question.Number, new ExamQuestionContent($"LR01-L-Q{question.Number}",
                    question.Stem, question.OptionA, question.OptionB, question.OptionC, question.OptionD,
                    question.CorrectKey, question.Translation, question.Explanation, question.ImageAssetId));
                if (block.Part == 1 || question.ImageRequired)
                    target.ConfigureQuestionImageRequirement(question.Number, true);
            }
        }
    }

    private async Task<Dictionary<Guid, string>> ReadMediaKeysAsync(ExamBlock[] blocks,
        CancellationToken cancellationToken)
    {
        var ids = blocks.SelectMany(block => block.Questions.Select(q => q.ImageAssetId)
                .Concat(block.ContextBlocks.Select(context => context.ImageAssetId)).Append(block.AudioAssetId))
            .OfType<Guid>().Distinct().ToArray();
        var keys = await db.ExamMediaAssets.AsNoTracking().Where(asset => ids.Contains(asset.Id))
            .ToDictionaryAsync(asset => asset.Id, asset => asset.ObjectKey, cancellationToken);
        if (keys.Count != ids.Length || keys.Values.Any(key => !key.StartsWith("exam-media/", StringComparison.Ordinal)))
            throw new InvalidDataException("Listening media must reference registered exam-media object keys.");

        foreach (var key in keys.Values.Distinct(StringComparer.Ordinal))
        {
            if (await mediaStore.GetMetadataAsync(key, cancellationToken) is null)
                throw new InvalidDataException($"Listening media object '{key}' is missing from exam-media.");
        }

        return keys;
    }

    private static string PracticeCode(string blockKey) => $"LR01-PRACTICE-{blockKey}";

    private static LrExerciseBankItem CreatePracticeItem(ExamBlock block,
        Dictionary<int, ReadingBlock> reading, Dictionary<Guid, string> mediaKeys, Guid actorId, DateTimeOffset now)
    {
        var topic = reading.TryGetValue(block.FirstQuestionNumber, out var entry) ? entry.Topic : ExamTitle;
        var context = block.IsGrouped
            ? string.Join("\n\n", block.ContextBlocks.OrderBy(item => item.Ordinal)
                .Select(item => item.Text).Where(text => !string.IsNullOrWhiteSpace(text)))
            : null;
        if (block.IsGrouped && string.IsNullOrEmpty(context))
            context = "Listen to the recording and answer the questions.";
        var images = block.Questions.Select(question => question.ImageAssetId)
            .Concat(block.ContextBlocks.Select(item => item.ImageAssetId)).OfType<Guid>().Distinct().ToArray();
        if (images.Length > 1)
            throw new InvalidDataException($"Practice block {block.Key} supports only one image.");

        var items = block.Questions.OrderBy(question => question.Number)
            .Select(question => new LrExerciseBankQuestionInput($"LR01-PRACTICE-Q{question.Number}", question.Stem!,
                question.OptionA!, question.OptionB!, question.OptionC!, question.OptionD, question.CorrectKey!,
                question.Translation, question.Explanation)).ToArray();
        return LrExerciseBankItem.Create((LrExercisePart)block.Part, PracticeCode(block.Key), topic,
            LrExerciseDifficulty.Medium, LrExerciseStatus.Published, context,
            block.AudioAssetId is { } audioId ? mediaKeys[audioId] : null,
            images.Length == 1 ? mediaKeys[images[0]] : null, items, actorId, now);
    }

    private sealed record ReadingDataset(int Version, ReadingBlock[] Blocks);

    private sealed record ReadingBlock(int Part, int FirstQuestionNumber, string Topic, string[] Contexts,
        ReadingQuestion[] Questions);

    private sealed record ReadingQuestion(int Number, string Stem, string[] Options, string CorrectKey,
        string? Translation, string Explanation);
}

public sealed record LrReadingSeedResult(bool ExamPublished, int PracticeItemsCreated);
