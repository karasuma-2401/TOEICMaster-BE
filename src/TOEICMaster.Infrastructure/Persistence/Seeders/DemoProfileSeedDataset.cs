namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed record DemoProfileSeedOptions(
    string Email,
    string? Password = null,
    string? DisplayName = null,
    int? TargetScore = null,
    DateTimeOffset? AnchorUtc = null);

public sealed record DemoProfileSeedResult(
    Guid LearnerUserId,
    string LearnerEmail,
    bool LearnerCreated,
    int LrAttemptsCreated,
    int SpeakingAttemptsCreated,
    int WritingAttemptsCreated,
    int CustomFlashcardDecksCreated,
    int FlashcardProgressCreated,
    int FlashcardMatchRecordsCreated);

public sealed record DemoProfileSeedDataset(
    string SchemaVersion,
    DemoLearnerProfileSeed Learner,
    IReadOnlyList<DemoLrAttemptSeed> LrAttempts,
    IReadOnlyList<DemoSpeakingAttemptSeed> SpeakingAttempts,
    IReadOnlyList<DemoWritingAttemptSeed> WritingAttempts,
    IReadOnlyList<DemoCustomFlashcardDeckSeed> CustomFlashcardDecks,
    IReadOnlyList<DemoFlashcardProgressSeed> FlashcardProgress,
    IReadOnlyList<DemoFlashcardMatchRecordSeed> FlashcardMatchRecords);

public sealed record DemoLearnerProfileSeed(
    string DefaultEmail,
    string DisplayName,
    int TargetScore);

public sealed record DemoLrAttemptSeed(
    string Key,
    int DaysAgo,
    int DurationMinutes,
    int ListeningRawCorrect,
    int ReadingRawCorrect);

public sealed record DemoSpeakingAttemptSeed(
    string Key,
    int DaysAgo,
    int DurationMinutes,
    int EstimatedScore,
    string Summary,
    IReadOnlyList<string> Strengths,
    IReadOnlyList<string> Improvements,
    IReadOnlyList<DemoSpeakingEvaluationItemSeed> Items);

public sealed record DemoSpeakingEvaluationItemSeed(
    int Position,
    int Part,
    string Transcript,
    double AudioSeconds,
    double AccuracyScore,
    double FluencyScore,
    double PronunciationScore,
    double CompletenessScore,
    double ProsodyScore,
    int GrammarScore,
    int VocabularyScore,
    int RelevanceScore,
    int RawScore,
    string Feedback,
    string SuggestedResponse,
    IReadOnlyList<DemoSpeakingWordIssueSeed> WordIssues);

public sealed record DemoSpeakingWordIssueSeed(string Word, double AccuracyScore);

public sealed record DemoWritingAttemptSeed(
    string Key,
    int DaysAgo,
    int DurationMinutes,
    int EstimatedScore,
    string Summary,
    IReadOnlyList<string> Strengths,
    IReadOnlyList<string> Improvements,
    IReadOnlyList<DemoWritingQuestionResponseSeed> Questions);

public sealed record DemoWritingQuestionResponseSeed(
    int Position,
    int Part,
    string Answer,
    int CriterionScore,
    string Feedback,
    string SuggestedRevision);

public sealed record DemoCustomFlashcardDeckSeed(
    string Slug,
    string Title,
    string Description,
    string Category,
    string TargetScore,
    int EstimatedMinutes,
    IReadOnlyList<DemoFlashcardCardSeed> Cards);

public sealed record DemoFlashcardCardSeed(
    int Ordinal,
    string Term,
    string Phonetic,
    string PartOfSpeech,
    string MeaningVi,
    string ExampleEn,
    string ExampleVi,
    IReadOnlyList<string> Collocations,
    string ToeicPart,
    string Level);

public sealed record DemoFlashcardProgressSeed(
    string DeckSlug,
    int CardOrdinal,
    string Status,
    bool Starred,
    int ReviewCount,
    int DaysAgo);

public sealed record DemoFlashcardMatchRecordSeed(
    string DeckSlug,
    int BestTimeMs,
    int BestCombo,
    int PlayCount,
    int DaysAgo);
