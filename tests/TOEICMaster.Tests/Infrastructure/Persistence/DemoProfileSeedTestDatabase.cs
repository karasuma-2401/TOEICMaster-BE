using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TOEICMaster.Application.Speaking;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;
using TOEICMaster.Infrastructure.Security;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

internal sealed class DemoProfileSeedTestDatabase(string connectionString) : IAsyncDisposable
{
    internal string ConnectionString => connectionString;
    internal string Password { get; } = $"Aa1!{Guid.NewGuid():N}";

    internal static async Task<DemoProfileSeedTestDatabase> CreateAsync(string? fault = null)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TOEICMASTER_TEST_POSTGRES")
            ?? throw new InvalidOperationException("TOEICMASTER_TEST_POSTGRES is required for demo profile tests."))
        { Database = $"demo_profile_{Guid.NewGuid():N}", Pooling = false };
        var fixture = new DemoProfileSeedTestDatabase(connection.ConnectionString);
        try
        {
            await fixture.InitializeAsync(fault);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(string? fault)
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        var now = DemoProfileDataSeederTests.Anchor.AddDays(-60);
        var passwordHash = new BcryptPasswordHasher().Hash(Password);
        var actor = User.CreateByAdmin("Fixture Administrator", "fixture-admin@test.invalid", "FIXTURE-ADMIN@TEST.INVALID",
            passwordHash, UserRole.Admin, true, now, now);
        db.Users.Add(actor);
        if (fault is "existing" or "inactive" or "unverified")
        {
            var email = DemoProfileDataSeederTests.Email;
            db.Users.Add(User.CreateByAdmin("Existing Learner", email, email.ToUpperInvariant(), passwordHash,
                UserRole.User, fault != "inactive", fault == "unverified" ? null : now, now));
        }

        var scoreProfile = ScoreProfile.Create("Demo profile fixture scale", now);
        foreach (var raw in Enumerable.Range(0, 101))
        {
            scoreProfile.SetScore(ExamSkill.Listening, raw, Scale(raw));
            scoreProfile.SetScore(ExamSkill.Reading, raw, Scale(raw));
        }
        var exam = Exam.Create("DEMO-FIXTURE-LR", "Demo fixture L&R", scoreProfile.Id, now);
        var revision = Assert.Single(exam.Revisions);
        foreach (var block in revision.Blocks)
        {
            foreach (var question in block.Questions)
            {
                var number = question.Number;
                var correct = number <= 100 ? "B" : "C";
                revision.UpdateQuestion(number, new ExamQuestionContent($"DEMO-Q-{number}", $"Fixture question {number}?",
                    "First answer", "Second answer", "Third answer", block.Part == 2 ? null : "Fourth answer", correct,
                    "Fixture translation", "Fixture explanation", null));
            }
        }
        if (fault != "lr")
            exam.PublishDraft(revision.Id);
        db.AddRange(scoreProfile, exam);

        var speaking = SpeakingTest.Create("DEMO-FIXTURE-S", "Demo fixture Speaking", "Full test",
            SpeakingTestContentMode.Direct, actor.Id, now);
        for (var part = 1; part <= 5; part++)
        {
            var slots = part <= 2 ? 2 : 1;
            for (var sequence = 1; sequence <= slots; sequence++)
            {
                var content = new SpeakingContentDto(part, Passage: $"Read aloud {sequence}.", ImageAlt: "The office in the morning",
                    Context: "Discuss a meeting.", Questions: ["When?", "Where?", "Why?"], DocumentTitle: "Meeting schedule",
                    DocumentRows: [new SpeakingInfoRowDto("Time", "12:00")], CallerIntro: "I have a question about this schedule.",
                    Prompt: "Which option would you choose and why?");
                var serialized = SpeakingJson.Serialize(content);
                var slot = SpeakingTestExercise.CreateDirect(speaking.Id, part, sequence, serialized, null);
                slot.Freeze(serialized);
                db.SpeakingTestExercises.Add(slot);
            }
        }
        if (fault != "speaking")
            speaking.Publish(actor.Id, now);
        db.SpeakingTests.Add(speaking);

        var writing = WritingTest.Create("DEMO-FIXTURE-W", "Demo fixture Writing", "Full test", actor.Id, now);
        int[] writingParts = [1, 1, 1, 1, 1, 2, 2, 3];
        writing.SetInitialQuestions(writingParts.Select((part, index) =>
        {
            var snapshot = new WritingExerciseSnapshot(Guid.NewGuid(), part, $"DEMO-W-{index + 1}", "Workplace", "EASY",
                "Use an example.", "A model answer with details.", null, "Workers at a desk", "meeting", "office", "Team Lead",
                "Staff", "Schedule", "Please confirm the schedule.", "Reply with a proposed time.", "Are meetings useful?", 300, "Introduction");
            return WritingTestQuestion.CreateInline(writing.Id, (WritingPart)part, index + 1, JsonSerializer.Serialize(snapshot), null);
        }).ToArray());
        if (fault != "writing")
            writing.Publish(now, actor.Id);
        db.WritingTests.Add(writing);

        if (fault == "deck")
        {
            var deck = FlashcardDeck.CreateCustom(actor.Id, "Unrelated owner deck", "Existing deck",
                [new FlashcardCardInput("meeting", null, "noun", "cuoc hop", null, null, null, null, null)], now);
            db.FlashcardDecks.Add(deck);
            db.Entry(deck).Property(item => item.Slug).CurrentValue = "demo-profile-office";
        }
        await db.SaveChangesAsync();

        if (fault is not (null or "existing"))
            await FlashcardDataSeeder.SeedBuiltInDecksAsync(db, CancellationToken.None);
    }

    internal ToeicDbContext Open() => new(new DbContextOptionsBuilder<ToeicDbContext>()
        .UseNpgsql(connectionString, provider => provider.EnableRetryOnFailure(3)).Options);

    internal static int Scale(int raw) => 5 * (1 + raw * 98 / 100);

    internal async Task<int[]> CountsAsync()
    {
        await using var db = Open();
        return [await db.Users.CountAsync(), await db.ExamAttempts.CountAsync(), await db.ExamAttemptAnswers.CountAsync(),
            await db.SpeakingAttempts.CountAsync(), await db.SpeakingAttemptQuestions.CountAsync(),
            await db.Set<SpeakingEvaluation>().CountAsync(), await db.Set<SpeakingEvaluationItem>().CountAsync(),
            await db.WritingAttempts.CountAsync(), await db.WritingAttemptQuestions.CountAsync(),
            await db.WritingEvaluations.CountAsync(), await db.WritingEvaluationFeedback.CountAsync(),
            await db.FlashcardDecks.CountAsync(deck => deck.OwnerUserId != null),
            await db.FlashcardCards.CountAsync(card => db.FlashcardDecks.Any(deck => deck.Id == card.DeckId && deck.OwnerUserId != null)),
            await db.UserFlashcardProgress.CountAsync(), await db.UserFlashcardMatchRecords.CountAsync()];
    }

    public async ValueTask DisposeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureDeletedAsync();
    }
}
