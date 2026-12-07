using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.Exams;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed class LrReadingDataSeeder(
    ToeicDbContext db,
    TimeProvider clock,
    Func<IExamMediaStore>? getMediaStore = null)
{
    public const string ExamCode = "TOEIC-LR-PRACTICE-01";
    private const string ExamTitle = "TOEIC Listening & Reading Practice Test 01";
    private const long SeedLockKey = 0x544F4549434C5231;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<LrReadingSeedResult> SeedAsync(Stream dataset, Guid actorId, Guid? listeningRevisionId,
        CancellationToken cancellationToken)
    {
        var reading = await JsonSerializer.DeserializeAsync<ReadingDataset>(dataset, JsonOptions, cancellationToken);
        if (reading is not { Version: 1 or 2, Blocks: not null })
            throw new InvalidDataException("The Reading dataset is missing or uses an unsupported version.");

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

        var illustrations = await RegisterIllustrationsAsync(reading, now, cancellationToken);
        var exam = Exam.Create(ExamCode, ExamTitle, source?.ScoreProfileId ?? Guid.NewGuid(), now);
        var revision = exam.Revisions.Single();
        var readingByNumber = ApplyReading(revision, reading, illustrations);

        var practiceBlocks = revision.Blocks.Where(block => block.Part >= 5).ToList();
        var mediaKeys = illustrations.Values.ToDictionary(asset => asset.Id, asset => asset.ObjectKey);
        if (source is not null && existing is null)
        {
            CopyListening(source, revision);
            var profile = await db.ScoreProfiles.AsNoTracking().Include(item => item.Conversions)
                .SingleAsync(item => item.Id == source.ScoreProfileId, cancellationToken);
            var errors = revision.GetPublicationErrors(profile.IsComplete);
            if (errors.Count > 0)
                throw new InvalidDataException("The merged test cannot be published: " + string.Join(" ", errors));
            var listeningBlocks = revision.Blocks.Where(block => block.Part <= 4).ToArray();
            foreach (var (assetId, key) in await ReadMediaKeysAsync(listeningBlocks, cancellationToken))
                mediaKeys[assetId] = key;
            practiceBlocks.AddRange(listeningBlocks);
            exam.PublishDraft(revision.Id);
            db.Exams.Add(exam);
        }
        else if (source is not null && existing?.Published == true && illustrations.Count > 0)
        {
            await UpdatePublishedExamIllustrationsAsync(existing.Id, readingByNumber, illustrations, now, cancellationToken);
        }

        var itemCodes = practiceBlocks.Select(block => PracticeCode(block.Key)).ToArray();
        var existingItems = await db.LrExerciseBankItems.Where(item => itemCodes.Contains(item.Code))
            .ToDictionaryAsync(item => item.Code, cancellationToken);
        var additions = practiceBlocks
            .Where(block => !existingItems.ContainsKey(PracticeCode(block.Key)))
            .Select(block => CreatePracticeItem(block, readingByNumber, mediaKeys, actorId, now))
            .ToArray();
        var illustrated = 0;
        foreach (var block in practiceBlocks.Where(block => block.Part >= 6))
        {
            if (readingByNumber[block.FirstQuestionNumber].Illustration is not { } illustration ||
                !existingItems.TryGetValue(PracticeCode(block.Key), out var item) ||
                !string.IsNullOrWhiteSpace(item.ImageUrl))
                continue;

            item.UpdateMediaAndStatus(item.AudioUrl, illustration.ObjectKey, item.Status, actorId, now);
            illustrated++;
        }

        db.LrExerciseBankItems.AddRange(additions);
        await db.SaveChangesAsync(cancellationToken);

        return new LrReadingSeedResult(source is not null && existing is null || existing?.Published == true,
            additions.Length, illustrated);
    }

    private async Task<Dictionary<string, ExamMediaAsset>> RegisterIllustrationsAsync(ReadingDataset dataset,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var illustrated = dataset.Blocks.Where(block => block.Illustration is not null).ToArray();
        if (illustrated.Length == 0)
            return [];
        if (dataset.Version != 2 || illustrated.Any(block => block.Part is not (6 or 7) ||
                string.IsNullOrWhiteSpace(block.Illustration!.AltText) || block.Illustration.AltText.Length > 500 ||
                block.Illustration.ObjectKey is not { Length: <= 256 } key ||
                !key.StartsWith("exam-media/seed/toeic-lr/reading/", StringComparison.Ordinal) ||
                key.Contains("..", StringComparison.Ordinal) || key.Any(char.IsControl)))
            throw new InvalidDataException("Reading illustrations require a version 2 grouped block, a Reading object key, and alt text.");

        var keys = illustrated.Select(block => block.Illustration!.ObjectKey).Distinct(StringComparer.Ordinal).ToArray();
        var assets = await db.ExamMediaAssets.AsNoTracking().Where(asset => keys.Contains(asset.ObjectKey))
            .ToDictionaryAsync(asset => asset.ObjectKey, cancellationToken);
        var store = GetMediaStore();
        foreach (var key in keys)
        {
            var metadata = await store.GetMetadataAsync(key, cancellationToken);
            if (metadata is null || metadata.ByteSize <= 0 ||
                metadata.ContentType is not ("image/jpeg" or "image/png" or "image/webp"))
                throw new InvalidDataException($"Reading illustration '{key}' is missing or is not a supported image.");

            if (assets.TryGetValue(key, out var asset))
            {
                if (asset.Kind != ExamMediaKind.Image)
                    throw new InvalidDataException($"Reading illustration '{key}' is registered as a different media kind.");
                continue;
            }

            var image = ExamMediaAsset.Create(key, metadata.ContentType, now, ExamMediaKind.Image, metadata.ByteSize);
            db.ExamMediaAssets.Add(image);
            assets.Add(key, image);
        }

        return assets;
    }

    private async Task UpdatePublishedExamIllustrationsAsync(Guid examId,
        Dictionary<int, ReadingBlock> reading, Dictionary<string, ExamMediaAsset> illustrations,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var exam = await db.Exams
            .Include(item => item.Revisions).ThenInclude(revision => revision.Blocks).ThenInclude(block => block.Questions)
            .Include(item => item.Revisions).ThenInclude(revision => revision.Blocks).ThenInclude(block => block.ContextBlocks)
            .AsSplitQuery()
            .SingleAsync(item => item.Id == examId, cancellationToken);
        var published = exam.Revisions.SingleOrDefault(revision => revision.Status == ExamRevisionStatus.Published);
        if (published is null || exam.Revisions.Any(revision => revision.Status == ExamRevisionStatus.Draft))
            return;

        var missingImages = published.Blocks.Where(block => block.Part >= 6 &&
            reading[block.FirstQuestionNumber].Illustration is not null &&
            block.ContextBlocks.All(context => context.Type != ExamContextType.Image)).ToArray();
        if (missingImages.Length == 0)
            return;

        var draft = exam.CreateDraftRevision(published.Id, now);
        foreach (var block in missingImages)
        {
            var illustration = reading[block.FirstQuestionNumber].Illustration!;
            var contexts = block.ContextBlocks.OrderBy(context => context.Ordinal)
                .Select(context => new ExamContextContent(context.Ordinal, context.Type, context.Text,
                    context.ImageAssetId, context.AltText, context.ImageRequired)).ToList();
            contexts.Add(IllustrationContext(contexts.Count + 1, illustration, illustrations));
            draft.ReplaceContextBlocks(block.Key, contexts);
        }
        exam.PublishDraft(draft.Id);
        db.Set<ExamRevision>().Add(draft);
    }

    private static Dictionary<int, ReadingBlock> ApplyReading(ExamRevision revision, ReadingDataset dataset,
        Dictionary<string, ExamMediaAsset> illustrations)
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
                var contexts = entry.Contexts.Select((text, index) =>
                    new ExamContextContent(index + 1, ExamContextType.Text, text, null, null)).ToList();
                if (entry.Illustration is { } illustration)
                    contexts.Add(IllustrationContext(contexts.Count + 1, illustration, illustrations));
                revision.ReplaceContextBlocks(block.Key, contexts);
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
        var mediaStore = GetMediaStore();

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

    private IExamMediaStore GetMediaStore() => getMediaStore?.Invoke() ??
        throw new InvalidOperationException("Configure the exam media store to seed illustrated Reading or Listening.");

    private static ExamContextContent IllustrationContext(int ordinal, ReadingIllustration illustration,
        Dictionary<string, ExamMediaAsset> illustrations) =>
        new(ordinal, ExamContextType.Image, null, illustrations[illustration.ObjectKey].Id,
            illustration.AltText, ImageRequired: true);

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
        ReadingQuestion[] Questions, ReadingIllustration? Illustration);

    private sealed record ReadingIllustration(string ObjectKey, string AltText);

    private sealed record ReadingQuestion(int Number, string Stem, string[] Options, string CorrectKey,
        string? Translation, string Explanation);
}

public sealed record LrReadingSeedResult(bool ExamPublished, int PracticeItemsCreated, int PracticeItemsIllustrated);
