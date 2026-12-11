using Microsoft.EntityFrameworkCore;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Seeders;

public sealed record LrListeningTranslationSeedResult(int ItemsChecked, int ItemsUpdated);

public sealed class LrListeningTranslationSeeder(ToeicDbContext db, TimeProvider timeProvider)
{
    public async Task<LrListeningTranslationSeedResult> SeedAsync(Guid? actorUserId = null,
        CancellationToken cancellationToken = default)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // This standalone repair owns the context; discard tracked values when a transient failure retries it.
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1280461907);", cancellationToken);
            var actor = await db.Users.Where(user => user.Role == UserRole.Admin && user.IsActive
                    && (actorUserId == null || user.Id == actorUserId))
                .OrderBy(user => user.CreatedAtUtc).Select(user => (Guid?)user.Id).FirstOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException("An active Admin is required to update transcript translations.");
            var items = await db.LrExerciseBankItems.Where(item => item.Code.StartsWith("COLLINS-L-")
                && (item.Part == LrExercisePart.Part3 || item.Part == LrExercisePart.Part4)).ToArrayAsync(cancellationToken);
            var updated = 0;
            var now = timeProvider.GetUtcNow();
            foreach (var item in items)
            {
                var bilingual = LrListeningTranslations.Translate(item.Code, item.Context);
                if (bilingual is null || bilingual == item.Context) continue;
                item.UpdateSharedContext(bilingual, actor, now);
                updated++;
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new LrListeningTranslationSeedResult(items.Length, updated);
        });
    }
}
