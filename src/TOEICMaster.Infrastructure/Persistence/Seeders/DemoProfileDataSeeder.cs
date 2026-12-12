using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.Common.Security;
using TOEICMaster.Application.Speaking;
using TOEICMaster.Application.Speaking.Attempts;
using TOEICMaster.Application.Writing.Attempts;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed class DemoProfileDataSeeder(ToeicDbContext db, IPasswordHasher passwordHasher, TimeProvider timeProvider)
{
    public const string DefaultDatasetRelativePath = "seed-data/demo-profile/demo-profile-dataset.json";
    private const long LockKey = 0x44454D4F_50524F46L;
    private const string Provider = "demo-seed";
    private const string Model = "synthetic";
    private const string Rubric = "demo-v1";
    private const int WritingAnswerMaxLength = 12_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };
    private static readonly int[] SpeakingParts = [1, 1, 2, 2, 3, 3, 3, 4, 4, 4, 5];
    private static readonly int[] WritingParts = [1, 1, 1, 1, 1, 2, 2, 3];
    private static readonly string[] AnswerKeys = ["A", "B", "C", "D"];

    public static DemoProfileSeedDataset LoadDataset(string datasetPath)
    {
        using var stream = File.OpenRead(datasetPath);
        try
        {
            return JsonSerializer.Deserialize<DemoProfileSeedDataset>(stream, Json)
                ?? throw new InvalidDataException("The demo profile dataset is empty.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid demo profile dataset JSON at {error.Path}.", error);
        }
    }

    public static void ValidateDataset(DemoProfileSeedDataset dataset)
    {
        if (dataset?.SchemaVersion != "1" || dataset.Learner is not { } learner ||
            !IsEmail(learner.DefaultEmail) || !IsText(learner.DisplayName, 100) || !IsTarget(learner.TargetScore))
            throw new InvalidDataException("The demo profile needs schema version 1 and valid learner metadata.");

        ValidateAttempts(dataset.LrAttempts, 6, 120, "L&R", item => (item.Key, item.DaysAgo, item.DurationMinutes));
        ValidateAttempts(dataset.SpeakingAttempts, 5, 120, "Speaking", item => (item.Key, item.DaysAgo, item.DurationMinutes));
        ValidateAttempts(dataset.WritingAttempts, 5, 120, "Writing", item => (item.Key, item.DaysAgo, item.DurationMinutes));
        foreach (var item in dataset.LrAttempts)
            Require(item.ListeningRawCorrect is >= 0 and <= 100 && item.ReadingRawCorrect is >= 0 and <= 100,
                "L&R raw scores must range from 0 to 100 per section.");

        foreach (var attempt in dataset.SpeakingAttempts)
        {
            ValidateEvaluation(attempt.EstimatedScore, attempt.Summary, attempt.Strengths, attempt.Improvements);
            Require(HasParts(attempt.Items, SpeakingParts, item => (item.Position, item.Part)),
                "Speaking attempts must contain all 11 evaluation items in test order.");
            foreach (var item in attempt.Items)
                Require(IsText(item.Transcript, 5000) && double.IsFinite(item.AudioSeconds) && item.AudioSeconds > 0 &&
                    IsPercentage(item.AccuracyScore) && IsPercentage(item.FluencyScore) && IsPercentage(item.PronunciationScore) &&
                    IsPercentage(item.CompletenessScore) && IsPercentage(item.ProsodyScore) && IsPercentage(item.GrammarScore) &&
                    IsPercentage(item.VocabularyScore) && IsPercentage(item.RelevanceScore) &&
                    item.RawScore >= 0 && item.RawScore <= SpeakingMax(item.Part) &&
                    IsText(item.Feedback, 1500) && IsText(item.SuggestedResponse, 1500) && item.WordIssues is not null &&
                    item.WordIssues.All(issue => issue is not null && IsText(issue.Word) && IsPercentage(issue.AccuracyScore)),
                    "Speaking evaluation items need valid speech data, raw scores, and feedback.");
        }

        foreach (var attempt in dataset.WritingAttempts)
        {
            ValidateEvaluation(attempt.EstimatedScore, attempt.Summary, attempt.Strengths, attempt.Improvements);
            Require(HasParts(attempt.Questions, WritingParts, item => (item.Position, item.Part)),
                "Writing attempts must contain all eight responses in test order.");
            foreach (var item in attempt.Questions)
            {
                Require(IsText(item.Answer, WritingAnswerMaxLength),
                    "Writing answers must be nonblank and at most 12,000 characters.");
                Require(item.CriterionScore >= 0 && item.CriterionScore <= item.Part + 2 &&
                    IsText(item.Feedback, 1500) && IsText(item.SuggestedRevision, 1500),
                    "Writing responses need valid criterion scores and feedback.");
            }
        }

        ValidateFlashcards(dataset);
    }

    private static void ValidateFlashcards(DemoProfileSeedDataset dataset)
    {
        var decks = FlashcardDataSeeder.BuildDefaultDecks().ToDictionary(deck => deck.Slug, deck => deck.Cards.Count);
        Require(dataset.CustomFlashcardDecks is { Count: > 0 }, "Supply custom flashcard decks.");
        foreach (var deck in dataset.CustomFlashcardDecks)
        {
            Require(deck is not null && IsText(deck.Slug, 100) && deck.Slug == FlashcardDeck.Slugify(deck.Slug) &&
                IsText(deck.Title, 120) && IsText(deck.Description, 400) && IsText(deck.TargetScore, 32) &&
                FlashcardCategories.Allowed.Contains(deck.Category) && deck.EstimatedMinutes > 0 &&
                deck.Cards is { Count: >= 1 and <= FlashcardDeck.MaxCardsPerDeck } && decks.TryAdd(deck.Slug, deck.Cards.Count),
                "Custom flashcard decks need a unique slug, valid metadata, and at least one card.");
            Require(deck!.Cards.Select((card, index) => card is not null && card.Ordinal == index + 1 &&
                IsText(card.Term, 120) && IsText(card.MeaningVi, 300) && IsText(card.Phonetic, 120) &&
                IsText(card.PartOfSpeech, 40) && IsText(card.ExampleEn, 400) && IsText(card.ExampleVi, 400) &&
                HasTextItems(card.Collocations) && string.Join('|', card.Collocations).Length <= 500 &&
                IsText(card.ToeicPart, 64) && FlashcardCard.AllowedLevels.Contains(card.Level)).All(valid => valid),
                "Flashcard cards need consecutive ordinals, valid levels, and complete vocabulary content.");
        }

        var progressKeys = new HashSet<(string Slug, int Ordinal)>();
        Require(dataset.FlashcardProgress is { Count: > 0 } && dataset.FlashcardProgress.All(item => item is not null &&
            item.DeckSlug is not null && decks.TryGetValue(item.DeckSlug, out var count) &&
            item.CardOrdinal >= 1 && item.CardOrdinal <= count && progressKeys.Add((item.DeckSlug, item.CardOrdinal)) &&
            FlashcardMasteryStatus.Allowed.Contains(item.Status) && IsDay(item.DaysAgo) &&
            item.ReviewCount is >= 0 and <= 10000 &&
            (item.ReviewCount > 0 || string.Equals(item.Status, FlashcardMasteryStatus.New, StringComparison.OrdinalIgnoreCase))),
            "Flashcard progress needs unique valid cards, mastery statuses, review counts, and day offsets.");

        var matchKeys = new HashSet<string>(StringComparer.Ordinal);
        Require(dataset.FlashcardMatchRecords is { Count: > 0 } && dataset.FlashcardMatchRecords.All(item => item is not null &&
            item.DeckSlug is not null && decks.ContainsKey(item.DeckSlug) && matchKeys.Add(item.DeckSlug) &&
            item.BestTimeMs > 0 && item.BestCombo > 0 && item.PlayCount is >= 1 and <= 10000 && IsDay(item.DaysAgo)),
            "Flashcard match records need unique valid decks, positive records, and day offsets.");
    }

    public Task<DemoProfileSeedResult> SeedAsync(string datasetPath, DemoProfileSeedOptions options,
        CancellationToken cancellationToken = default) => SeedAsync(LoadDataset(datasetPath), options, cancellationToken);

    public async Task<DemoProfileSeedResult> SeedAsync(DemoProfileSeedDataset dataset, DemoProfileSeedOptions options,
        CancellationToken cancellationToken = default)
    {
        ValidateDataset(dataset);
        var email = options.Email.Trim();
        var displayName = options.DisplayName?.Trim() ?? dataset.Learner.DisplayName.Trim();
        var target = options.TargetScore ?? dataset.Learner.TargetScore;
        Require(IsEmail(email) && IsText(displayName, 100) && IsTarget(target), "Invalid demo learner options.");
        var anchor = (options.AnchorUtc ?? timeProvider.GetUtcNow()).ToUniversalTime();
        Require(anchor > DateTimeOffset.MinValue.AddDays(31), "The demo anchor must allow at least 30 days of history.");

        var normalizedEmail = email.ToUpperInvariant();
        var existingLearnerId = await db.Users.Where(user => user.NormalizedEmail == normalizedEmail)
            .Select(user => (Guid?)user.Id).SingleOrDefaultAsync(cancellationToken);
        LrSource? lrSource = null;
        if (existingLearnerId is not { } learnerId ||
            (await FindMissingLrSeedsAsync(learnerId, dataset.LrAttempts, cancellationToken)).Length > 0)
            lrSource = await FindLrSourceAsync(dataset.LrAttempts, cancellationToken);

        await FlashcardDataSeeder.SeedBuiltInDecksAsync(db, cancellationToken);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey})", token);
                var result = await SeedCoreAsync(dataset, options.Password, email, normalizedEmail, displayName, target, anchor, lrSource, token);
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

    private async Task<DemoProfileSeedResult> SeedCoreAsync(DemoProfileSeedDataset dataset, string? password, string email,
        string normalizedEmail, string displayName, int target, DateTimeOffset anchor, LrSource? lrSource, CancellationToken token)
    {
        var learner = await db.Users.AsNoTracking().SingleOrDefaultAsync(user => user.NormalizedEmail == normalizedEmail, token);
        var learnerCreated = learner is null;
        if (learner is null)
        {
            if (string.IsNullOrWhiteSpace(password) || Encoding.UTF8.GetByteCount(password) > 72)
                throw new InvalidOperationException("Provide DemoProfileSeed:Password (at most 72 UTF-8 bytes) to create the demo learner.");
            var createdAt = anchor.AddDays(-30);
            learner = User.CreateByAdmin(displayName, email, normalizedEmail, passwordHasher.Hash(password),
                UserRole.User, isActive: true, createdAt, createdAt);
            learner.UpdateProfile(displayName, null, null, target);
            db.Users.Add(learner);
        }
        else if (!learner.IsActive || learner.EmailVerifiedAtUtc is null || learner.Role != UserRole.User)
            throw new InvalidOperationException("The existing demo email must belong to an active, verified learner account.");

        var lrSeeds = await FindMissingLrSeedsAsync(learner.Id, dataset.LrAttempts, token);
        if (lrSeeds.Length > 0)
            AddLr(learner.Id, lrSeeds, anchor, lrSource ?? await FindLrSourceAsync(dataset.LrAttempts, token));

        var speakingSeeds = await MissingAsync(db.SpeakingAttempts, dataset.SpeakingAttempts, seed => StableId(learner.Id, "speaking", seed.Key),
            query => query.Select(attempt => attempt.Id), token);
        var writingSeeds = await MissingAsync(db.WritingAttempts, dataset.WritingAttempts, seed => StableId(learner.Id, "writing", seed.Key),
            query => query.Select(attempt => attempt.Id), token);

        if (speakingSeeds.Length > 0)
            await AddSpeakingAsync(learner.Id, speakingSeeds, anchor, token);
        if (writingSeeds.Length > 0)
            await AddWritingAsync(learner.Id, writingSeeds, anchor, token);
        var (decks, progress, matches) = await AddFlashcardsAsync(learner.Id, dataset, anchor, token);
        await db.SaveChangesAsync(token);
        return new DemoProfileSeedResult(learner.Id, learner.Email, learnerCreated,
            lrSeeds.Length, speakingSeeds.Length, writingSeeds.Length, decks, progress, matches);
    }

    private Task<(Guid Id, DemoLrAttemptSeed Seed)[]> FindMissingLrSeedsAsync(Guid learnerId,
        IReadOnlyList<DemoLrAttemptSeed> seeds, CancellationToken token) =>
        MissingAsync(db.ExamAttempts, seeds, seed => StableId(learnerId, "lr", seed.Key),
            query => query.Select(attempt => attempt.Id), token);

    private async Task<LrSource> FindLrSourceAsync(IReadOnlyList<DemoLrAttemptSeed> chronologicalSeeds,
        CancellationToken token)
    {
        var revisions = await db.ExamRevisions.AsNoTracking().Where(item => item.Status == ExamRevisionStatus.Published &&
                item.Blocks.SelectMany(block => block.Questions).Count() == 200)
            .OrderByDescending(item => item.CreatedAtUtc).ThenBy(item => item.Id)
            .Select(item => new { item.Id, item.ScoreProfileId }).ToListAsync(token);
        foreach (var revision in revisions)
        {
            var profile = await db.ScoreProfiles.AsNoTracking().Include(item => item.Conversions)
                .SingleOrDefaultAsync(item => item.Id == revision.ScoreProfileId, token);
            if (profile is not { IsComplete: true } || !HasProgressiveScores(profile, chronologicalSeeds))
                continue;

            var questions = await (from block in db.ExamBlocks.AsNoTracking()
                                   where block.RevisionId == revision.Id
                                   join question in db.ExamQuestions.AsNoTracking() on block.Id equals question.BlockId
                                   orderby question.Number
                                   select new LrQuestion(question.Id, question.Number, block.Part, question.CorrectKey,
                                       question.OptionD != null)).ToArrayAsync(token);
            if (!questions.Select(question => question.Number).SequenceEqual(Enumerable.Range(1, 200)) ||
                questions.Any(question => question.Key is not ("A" or "B" or "C" or "D") ||
                    (!question.HasFourthOption && question.Key == "D") ||
                    (question.Number <= 100 ? question.Part is < 1 or > 4 : question.Part is < 5 or > 7)))
                continue;

            return new LrSource(revision.Id, profile, questions);
        }
        throw new InvalidOperationException("Publish a full 200-question L&R exam with a complete score profile that converts the demo dataset to nondecreasing total scaled scores with a positive net gain.");
    }

    private static bool HasProgressiveScores(ScoreProfile profile, IReadOnlyList<DemoLrAttemptSeed> chronologicalSeeds)
    {
        var totals = chronologicalSeeds.Select(seed => profile.GetScore(ExamSkill.Listening, seed.ListeningRawCorrect) +
            profile.GetScore(ExamSkill.Reading, seed.ReadingRawCorrect)).ToArray();
        return totals[^1] > totals[0] && totals.SequenceEqual(totals.Order());
    }

    private void AddLr(Guid learnerId, (Guid Id, DemoLrAttemptSeed Seed)[] seeds, DateTimeOffset anchor, LrSource source)
    {
        var correctKeys = source.Questions.ToDictionary(question => question.Id, question => question.Key);
        foreach (var (id, seed) in seeds)
        {
            var startedAt = anchor.AddDays(-seed.DaysAgo);
            var attempt = new ExamAttempt(id, learnerId, source.RevisionId, source.Profile.Id, startedAt);
            var readingStartsAt = startedAt.AddMinutes(seed.DurationMinutes * 0.4);
            foreach (var question in source.Questions)
            {
                if (question.Number == 101)
                    attempt.StartReading(readingStartsAt);
                var reading = question.Number > 100;
                var sectionIndex = (question.Number - 1) % 100;
                var raw = reading ? seed.ReadingRawCorrect : seed.ListeningRawCorrect;
                var correct = ((sectionIndex * 37) + seed.DaysAgo) % 100 < raw;
                var wrongIndex = (sectionIndex + seed.DaysAgo) % (question.HasFourthOption ? 4 : 3);
                if (AnswerKeys[wrongIndex] == question.Key)
                    wrongIndex = (wrongIndex + 1) % (question.HasFourthOption ? 4 : 3);
                var answeredAt = reading
                    ? readingStartsAt.AddMinutes(seed.DurationMinutes * 0.6 * (sectionIndex + 1) / 101)
                    : startedAt.AddMinutes(seed.DurationMinutes * 0.4 * (sectionIndex + 1) / 101);
                attempt.UpsertAnswer(question.Id, question.Number, question.Part,
                    correct ? question.Key : AnswerKeys[wrongIndex], !correct && sectionIndex % 11 == 0, answeredAt);
            }
            attempt.GradeAndComplete(source.Profile, correctKeys, startedAt.AddMinutes(seed.DurationMinutes));
            db.ExamAttempts.Add(attempt);
        }
    }

    private async Task AddSpeakingAsync(Guid learnerId, (Guid Id, DemoSpeakingAttemptSeed Seed)[] seeds, DateTimeOffset anchor,
        CancellationToken token)
    {
        var tests = await db.SpeakingTests.AsNoTracking().Where(item => item.Status == SpeakingTestStatus.Published)
            .OrderByDescending(item => item.PublishedAtUtc).ThenBy(item => item.Id).Select(item => item.Id).ToListAsync(token);
        foreach (var testId in tests)
        {
            var slots = await db.SpeakingTestExercises.AsNoTracking().Where(item => item.TestId == testId).ToListAsync(token);
            if (slots.Count == 0 || slots.Any(slot => slot.SnapshotJson is null && slot.ContentJson is null))
                continue;
            var questions = SpeakingAttemptMapping.BuildQuestions(seeds[0].Id, slots);
            if (!HasParts(questions, SpeakingParts, item => (item.Position, item.Part)))
                continue;

            foreach (var (id, seed) in seeds)
            {
                var startedAt = anchor.AddDays(-seed.DaysAgo);
                var submittedAt = startedAt.AddMinutes(seed.DurationMinutes);
                var attempt = SpeakingAttempt.Create(id, testId, SpeakingAttemptMode.Full, learnerId, null,
                    id == seeds[0].Id ? questions : SpeakingAttemptMapping.BuildQuestions(id, slots), startedAt);
                attempt.Submit(submittedAt);
                var evaluation = SpeakingEvaluation.Create(id, Provider, "en-US", Provider, Model, Rubric, submittedAt);
                var leaseEndsAt = submittedAt.AddMinutes(2);
                evaluation.BeginProcessing(submittedAt, leaseEndsAt);
                foreach (var item in seed.Items)
                {
                    var result = SpeakingEvaluationItem.Recognized(evaluation.Id, item.Position, item.Part, item.Transcript,
                        item.AudioSeconds, item.AccuracyScore, item.FluencyScore, item.CompletenessScore, item.ProsodyScore,
                        item.PronunciationScore, SpeakingJson.Serialize(item.WordIssues), SpeakingMax(item.Part));
                    result.ApplyLanguageScores(item.GrammarScore, item.VocabularyScore, item.RelevanceScore, item.RawScore,
                        item.Feedback, item.SuggestedResponse);
                    evaluation.RecordSpeech(result, submittedAt, leaseEndsAt);
                }
                evaluation.Complete(seed.EstimatedScore, seed.Summary, seed.Strengths, seed.Improvements, submittedAt);
                db.SpeakingAttempts.Add(attempt);
                db.Set<SpeakingEvaluation>().Add(evaluation);
            }
            return;
        }
        throw new InvalidOperationException("Publish a full Speaking test with 11 questions and frozen content before seeding.");
    }

    private async Task AddWritingAsync(Guid learnerId, (Guid Id, DemoWritingAttemptSeed Seed)[] seeds, DateTimeOffset anchor,
        CancellationToken token)
    {
        var tests = await db.WritingTests.AsNoTracking().Where(item => item.Status == WritingTestStatus.Published && item.Questions.Count == 8)
            .OrderByDescending(item => item.PublishedAtUtc).ThenBy(item => item.Id)
            .Select(item => new { item.Id, item.Code, item.Title }).ToListAsync(token);
        foreach (var test in tests)
        {
            var source = await db.WritingTestQuestions.AsNoTracking().Where(item => item.WritingTestId == test.Id)
                .OrderBy(item => item.Part).ThenBy(item => item.SequenceNumber).ToArrayAsync(token);
            if (!source.Select(item => (int)item.Part).SequenceEqual(WritingParts) ||
                source.Any(item => string.IsNullOrWhiteSpace(item.SnapshotJson)))
                continue;

            var snapshots = source.Select(item => (Question: item, Timing: item.Part.TimingFor(),
                Prompt: WritingAttemptMapping.ToPromptSnapshotJson(item.SnapshotJson!),
                Review: WritingAttemptMapping.ToReviewSnapshotJson(item.SnapshotJson!))).ToArray();
            foreach (var (id, seed) in seeds)
            {
                var startedAt = anchor.AddDays(-seed.DaysAgo);
                var submittedAt = startedAt.AddMinutes(seed.DurationMinutes);
                var questions = snapshots.Select((item, index) => WritingAttemptQuestion.Create(id, item.Question.Id,
                    index + 1, item.Question.Part, item.Timing.PreparationSeconds, item.Timing.ResponseSeconds,
                    item.Prompt, item.Review)).ToArray();
                var attempt = WritingAttempt.Create(id, test.Id, test.Code, test.Title, WritingAttemptMode.Full,
                    learnerId, null, questions, startedAt);
                foreach (var question in questions)
                    question.SaveAnswer(seed.Questions[question.Position - 1].Answer, submittedAt);
                attempt.Submit(submittedAt);
                var evaluation = WritingEvaluation.Create(id, Provider, Model, Rubric, submittedAt);
                evaluation.GrantConsentAndQueue(submittedAt, Provider, Model, Rubric);
                evaluation.BeginProcessing(submittedAt, submittedAt.AddMinutes(2));
                evaluation.Complete(seed.EstimatedScore, seed.Summary, seed.Strengths, seed.Improvements,
                    seed.Questions.Select(item => WritingEvaluationFeedback.Create(evaluation.Id, item.Position,
                        item.CriterionScore, item.Feedback, item.SuggestedRevision)).ToArray(), submittedAt);
                db.WritingAttempts.Add(attempt);
                db.WritingEvaluations.Add(evaluation);
            }
            return;
        }
        throw new InvalidOperationException("Publish a full Writing test with eight questions and frozen content before seeding.");
    }

    private async Task<(int Decks, int Progress, int Matches)> AddFlashcardsAsync(Guid learnerId, DemoProfileSeedDataset dataset,
        DateTimeOffset anchor, CancellationToken token)
    {
        var builtIns = FlashcardDataSeeder.BuildDefaultDecks();
        var slugs = builtIns.Select(deck => deck.Slug).Concat(dataset.CustomFlashcardDecks.Select(deck => deck.Slug)).ToArray();
        var decks = (await db.FlashcardDecks.AsNoTracking().Where(deck => slugs.Contains(deck.Slug)).Include(deck => deck.Cards)
            .ToListAsync(token)).ToDictionary(deck => deck.Slug);
        foreach (var builtIn in builtIns)
            if (!decks.TryGetValue(builtIn.Slug, out var existing) || existing.Id != builtIn.Id || existing.OwnerUserId is not null ||
                !builtIn.Cards.All(card => existing.Cards.Any(actual => actual.Ordinal == card.Ordinal && actual.Id == card.Id)))
                throw new InvalidOperationException($"Restore the expected built-in flashcard deck and cards for '{builtIn.Slug}'.");

        var decksCreated = 0;
        foreach (var seed in dataset.CustomFlashcardDecks)
        {
            if (decks.TryGetValue(seed.Slug, out var existing))
            {
                if (existing.OwnerUserId != learnerId)
                    throw new InvalidOperationException($"Flashcard deck '{seed.Slug}' already belongs to a different owner.");
                continue;
            }
            var deck = FlashcardDeck.CreateCustom(StableId(learnerId, "deck", seed.Slug), learnerId, seed.Slug, seed.Title,
                seed.Description, seed.Category, seed.TargetScore, seed.EstimatedMinutes, seed.Cards.Select(card =>
                    (StableId(learnerId, seed.Slug, card.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        new FlashcardCardInput(card.Term, card.Phonetic, card.PartOfSpeech, card.MeaningVi, card.ExampleEn,
                            card.ExampleVi, card.Collocations, card.ToeicPart, card.Level))).ToArray(), anchor.AddDays(-30));
            db.FlashcardDecks.Add(deck);
            decks.Add(seed.Slug, deck);
            decksCreated++;
        }

        var cards = decks.Values.SelectMany(deck => deck.Cards.Select(card => (deck.Slug, Card: card)))
            .ToDictionary(item => (item.Slug, item.Card.Ordinal), item => item.Card.Id);
        var progressSeeds = dataset.FlashcardProgress.Select(seed =>
        {
            if (!cards.TryGetValue((seed.DeckSlug, seed.CardOrdinal), out var cardId))
                throw new InvalidOperationException($"Flashcard deck '{seed.DeckSlug}' is missing card {seed.CardOrdinal}.");
            return (CardId: cardId, Seed: seed);
        }).ToArray();
        var cardIds = progressSeeds.Select(item => item.CardId).ToArray();
        var progress = await db.UserFlashcardProgress.Where(item => item.UserId == learnerId && cardIds.Contains(item.CardId))
            .Select(item => item.CardId).ToHashSetAsync(token);
        foreach (var (cardId, seed) in progressSeeds.Where(item => !progress.Contains(item.CardId)))
        {
            var timestamp = anchor.AddDays(-seed.DaysAgo);
            var status = FlashcardMasteryStatus.Normalize(seed.Status);
            var initialStatus = status == FlashcardMasteryStatus.New && seed.ReviewCount > 0 ? FlashcardMasteryStatus.Learning : status;
            var item = UserFlashcardProgress.Create(learnerId, cardId, initialStatus, seed.Starred, timestamp);
            for (var review = item.ReviewCount; review < seed.ReviewCount; review++)
                item.Update(initialStatus, seed.Starred, timestamp);
            if (status != initialStatus)
                item.Update(status, seed.Starred, timestamp);
            db.UserFlashcardProgress.Add(item);
        }

        var matchIds = dataset.FlashcardMatchRecords.Select(seed => decks[seed.DeckSlug].Id).ToArray();
        var matches = await db.UserFlashcardMatchRecords.Where(item => item.UserId == learnerId && matchIds.Contains(item.DeckId))
            .Select(item => item.DeckId).ToHashSetAsync(token);
        foreach (var seed in dataset.FlashcardMatchRecords.Where(seed => !matches.Contains(decks[seed.DeckSlug].Id)))
        {
            var timestamp = anchor.AddDays(-seed.DaysAgo);
            var item = UserFlashcardMatchRecord.Create(learnerId, decks[seed.DeckSlug].Id, seed.BestTimeMs, seed.BestCombo, timestamp);
            for (var run = 1; run < seed.PlayCount; run++)
                item.RecordRun(seed.BestTimeMs, seed.BestCombo, timestamp);
            db.UserFlashcardMatchRecords.Add(item);
        }
        return (decksCreated, progressSeeds.Length - progress.Count, matchIds.Length - matches.Count);
    }

    private static async Task<(Guid Id, TSeed Seed)[]> MissingAsync<TSeed, TAttempt>(IQueryable<TAttempt> attempts,
        IEnumerable<TSeed> seeds, Func<TSeed, Guid> getId, Func<IQueryable<TAttempt>, IQueryable<Guid>> selectId,
        CancellationToken token)
    {
        var keyed = seeds.Select(seed => (Id: getId(seed), Seed: seed)).ToArray();
        var ids = keyed.Select(item => item.Id).ToArray();
        var existing = await selectId(attempts).Where(id => ids.Contains(id)).ToHashSetAsync(token);
        return keyed.Where(item => !existing.Contains(item.Id)).ToArray();
    }

    private static Guid StableId(Guid ownerId, string kind, string key)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"toeicmaster:demo-profile:{ownerId:N}:{kind}:{key}"));
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes.AsSpan(0, 16), bigEndian: true);
    }

    private static void ValidateAttempts<T>(IReadOnlyList<T> items, int minimum, int maxDuration, string skill,
        Func<T, (string Key, int DaysAgo, int Duration)> getFields)
    {
        Require(items is not null && items.Count >= minimum, $"Supply at least {minimum} {skill} attempts.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var previousDay = 31;
        foreach (var item in items!)
        {
            Require(item is not null, $"Null {skill} attempt.");
            var (key, day, duration) = getFields(item!);
            Require(IsText(key, 100) && key == key.Trim() && keys.Add(key) && IsDay(day) && day < previousDay &&
                duration > 0 && duration <= maxDuration, $"{skill} attempts need unique keys, descending offsets, and valid durations.");
            previousDay = day;
        }
    }

    private static bool HasParts<T>(IReadOnlyList<T> items, int[] parts, Func<T, (int Position, int Part)> fields) =>
        items is not null && items.Count == parts.Length && items.Select((item, index) =>
            item is not null && fields(item) == (index + 1, parts[index])).All(valid => valid);

    private static void ValidateEvaluation(int score, string summary, IReadOnlyList<string> strengths, IReadOnlyList<string> improvements) =>
        Require(score is >= 0 and <= 200 && score % 10 == 0 && IsText(summary, 2000) && HasTextItems(strengths) && HasTextItems(improvements),
            "Evaluation scores must be in 0-200 steps of 10, with summary, strengths, and improvements.");

    private static bool HasTextItems(IReadOnlyList<string> values) => values is { Count: > 0 } && values.All(item => IsText(item));
    private static bool IsDay(int day) => day is > 0 and <= 30;
    private static bool IsPercentage(double score) => score is >= 0 and <= 100;
    private static int SpeakingMax(int part) => part == 5 ? 5 : 3;
    private static bool IsText(string? text, int maxLength = int.MaxValue) => !string.IsNullOrWhiteSpace(text) && text.Length <= maxLength;
    private static bool IsEmail(string? email) => IsText(email, 254) && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email;
    private static bool IsTarget(int score) => score is >= 10 and <= 990 && score % 5 == 0;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }

    private sealed record LrSource(Guid RevisionId, ScoreProfile Profile, LrQuestion[] Questions);
    private sealed record LrQuestion(Guid Id, int Number, int Part, string? Key, bool HasFourthOption);
}
