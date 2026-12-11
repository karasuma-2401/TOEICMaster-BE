using Microsoft.EntityFrameworkCore;
using Npgsql;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Infrastructure.Persistence;
using TOEICMaster.Infrastructure.Persistence.Seeders;

namespace TOEICMaster.Tests.Infrastructure.Persistence;

public sealed class LrListeningTranslationTests
{
    private const string English = """
        Man: I have a dentist appointment this afternoon. I was planning to walk there, but now it looks like it might rain.
        Woman: Is it downtown? Because I'm going to pick up a few things at the mall and I could give you a ride in my car.
        Man: Actually, it's in the opposite direction. I'll just take a bus. There's one that goes directly there.
        Woman: OK. Maybe I'll see you later this evening, then, at the party.
        """;

    [Fact]
    public void Known_transcript_preserves_English_adds_full_Vietnamese_and_is_idempotent()
    {
        var translated = LrListeningTranslations.Translate("COLLINS-L-P3-01", English)!;
        Assert.StartsWith("English:\n" + English, translated);
        Assert.Contains("Tiếng Việt:\nNam: Chiều nay tôi có hẹn khám nha sĩ.", translated);
        Assert.EndsWith("ở bữa tiệc.", translated);
        Assert.Equal(translated, LrListeningTranslations.Translate("COLLINS-L-P3-01", translated));
        Assert.Equal(translated, LrListeningTranslations.Translate("COLLINS-L-P3-01", English.Replace("\n", "\r\n")));
    }

    [Fact]
    public void Changed_unknown_or_missing_context_is_never_overwritten()
    {
        var changed = English + "\nUser-authored correction.";
        Assert.Equal(changed, LrListeningTranslations.Translate("COLLINS-L-P3-01", changed));
        Assert.Equal(English, LrListeningTranslations.Translate("CUSTOM-P3", English));
        Assert.Null(LrListeningTranslations.Translate("COLLINS-L-P3-01", null));
    }

    [Fact]
    public void Context_update_preserves_questions_and_media_and_advances_audit_version()
    {
        var actor = Guid.NewGuid();
        var now = DateTimeOffset.Parse("2026-12-11T00:00:00Z");
        var questions = Enumerable.Range(1, 3).Select(index => new LrExerciseBankQuestionInput(
            "P3-Q" + index, "Question?", "A", "B", "C", "D", "A", null, null)).ToArray();
        var item = LrExerciseBankItem.Create(LrExercisePart.Part3, "COLLINS-L-P3-01", "Office",
            LrExerciseDifficulty.Easy, LrExerciseStatus.Published, English, "existing/audio.mp3", null,
            questions, actor, now);
        var ids = item.Questions.Select(q => q.Id).ToArray();
        item.UpdateSharedContext(LrListeningTranslations.Translate(item.Code, item.Context)!, actor, now.AddMinutes(1));
        Assert.Equal("existing/audio.mp3", item.AudioUrl);
        Assert.Equal(ids, item.Questions.Select(q => q.Id));
        Assert.Equal(LrExerciseStatus.Published, item.Status);
        Assert.Equal(2, item.Version);
        Assert.Equal(now.AddMinutes(1), item.UpdatedAtUtc);
        Assert.Throws<ArgumentException>(() => item.UpdateSharedContext("", actor, now));
        Assert.Throws<ArgumentException>(() => item.UpdateSharedContext(new string('x', 12_001), actor, now));
        Assert.Throws<ArgumentOutOfRangeException>(() => item.UpdateSharedContext("Context", Guid.Empty, now));
    }

    [Fact]
    public async Task Repair_is_persistent_idempotent_and_does_not_overwrite_changed_or_unknown_items()
    {
        var configured = Environment.GetEnvironmentVariable("TOEICMASTER_TEST_POSTGRES")
            ?? throw new InvalidOperationException("TOEICMASTER_TEST_POSTGRES is required.");
        var connection = new NpgsqlConnectionStringBuilder(configured)
        {
            Database = "toeicmaster_translations_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        Assert.Contains(connection.Host, new[] { "127.0.0.1", "localhost" });
        await using var db = new ToeicDbContext(new DbContextOptionsBuilder<ToeicDbContext>()
            .UseNpgsql(connection.ConnectionString, provider => provider.EnableRetryOnFailure(3)).Options);
        try
        {
            await db.Database.MigrateAsync();
            var now = DateTimeOffset.Parse("2026-12-11T00:00:00Z");
            var admin = User.CreateByAdmin("QA Admin", "translations@example.com", "TRANSLATIONS@EXAMPLE.COM",
                "test-hash", UserRole.Admin, true, now, now);
            db.Users.Add(admin);
            foreach (var code in new[] { "COLLINS-L-P3-01", "COLLINS-L-P3-02", "COLLINS-L-P3-99" })
            {
                var questions = Enumerable.Range(1, 3).Select(index => new LrExerciseBankQuestionInput(
                    code + "-Q" + index, "Question?", "A", "B", "C", "D", "A", null, null)).ToArray();
                db.LrExerciseBankItems.Add(LrExerciseBankItem.Create(LrExercisePart.Part3, code, "Office",
                    LrExerciseDifficulty.Easy, LrExerciseStatus.Published,
                    code.EndsWith("02", StringComparison.Ordinal) ? "User-authored correction." : English,
                    "existing/audio.mp3", null, questions, admin.Id, now));
            }
            await db.SaveChangesAsync();
            var seeder = new LrListeningTranslationSeeder(db, TimeProvider.System);
            var first = await seeder.SeedAsync(admin.Id);
            var second = await seeder.SeedAsync(admin.Id);
            Assert.Equal(new LrListeningTranslationSeedResult(3, 1), first);
            Assert.Equal(new LrListeningTranslationSeedResult(3, 0), second);
            var rows = await db.LrExerciseBankItems.AsNoTracking().Include(item => item.Questions).OrderBy(item => item.Code).ToArrayAsync();
            Assert.Equal(2, rows[0].Version);
            Assert.Contains("Tiếng Việt:", rows[0].Context!);
            Assert.Equal("User-authored correction.", rows[1].Context);
            Assert.Equal(English, rows[2].Context);
            Assert.All(rows, item =>
            {
                Assert.Equal("existing/audio.mp3", item.AudioUrl);
                Assert.Equal(3, item.Questions.Count);
                Assert.All(item.Questions, question => Assert.Equal("A", question.CorrectKey));
            });
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
