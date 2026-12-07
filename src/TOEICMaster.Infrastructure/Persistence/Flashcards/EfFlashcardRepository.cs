using FluentValidation;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;
using TOEICMaster.Application.Flashcards;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Flashcards;

public sealed class EfFlashcardRepository(ToeicDbContext dbContext) : IFlashcardRepository
{
    public async Task<IReadOnlyList<FlashcardDeck>> GetVisibleDecksAsync(
        Guid? userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.FlashcardDecks
            .AsNoTracking()
            .Include(deck => deck.Cards)
            .AsSplitQuery()
            .Where(deck => deck.OwnerUserId == null || (userId.HasValue && deck.OwnerUserId == userId.Value))
            .ToListAsync(cancellationToken);
    }

    public async Task<FlashcardDeck?> GetVisibleDeckBySlugAsync(
        string slug,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.FlashcardDecks
            .AsNoTracking()
            .Include(deck => deck.Cards)
            .FirstOrDefaultAsync(
                deck => deck.Slug == slug
                    && (deck.OwnerUserId == null || (userId.HasValue && deck.OwnerUserId == userId.Value)),
                cancellationToken);
    }

    public Task<bool> DeckVisibleToUserAsync(
        Guid userId,
        Guid deckId,
        CancellationToken cancellationToken) =>
        dbContext.FlashcardDecks
            .AsNoTracking()
            .AnyAsync(
                deck => deck.Id == deckId && (deck.OwnerUserId == null || deck.OwnerUserId == userId),
                cancellationToken);

    public async Task<bool> CardExistsVisibleToUserAsync(
        Guid cardId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.FlashcardCards
            .AsNoTracking()
            .Join(
                dbContext.FlashcardDecks.AsNoTracking(),
                card => card.DeckId,
                deck => deck.Id,
                (card, deck) => new { card.Id, deck.OwnerUserId })
            .AnyAsync(
                item => item.Id == cardId
                    && (item.OwnerUserId == null || item.OwnerUserId == userId),
                cancellationToken);
    }

    public async Task<IReadOnlyList<UserFlashcardProgress>> GetUserProgressAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.UserFlashcardProgress
            .AsNoTracking()
            .Where(progress => progress.UserId == userId)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<UserFlashcardMatchRecord>> GetUserMatchRecordsAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.UserFlashcardMatchRecords
            .AsNoTracking()
            .Where(record => record.UserId == userId)
            .ToListAsync(cancellationToken);
    }

    public Task AddDeckAsync(FlashcardDeck deck, CancellationToken cancellationToken)
    {
        dbContext.FlashcardDecks.Add(deck);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteOwnedDeckAsync(Guid userId, Guid deckId, CancellationToken cancellationToken) =>
        MutateOwnedDeckAsync(userId, deckId, deck =>
        {
            dbContext.FlashcardDecks.Remove(deck);
            return true;
        }, cancellationToken);

    public Task<FlashcardDeckAddCardResult?> AddCardToOwnedDeckAsync(
        Guid userId,
        Guid deckId,
        FlashcardCardInput input,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        MutateOwnedDeckAsync<FlashcardDeckAddCardResult?>(userId, deckId, deck =>
        {
            if (deck.Cards.Count >= FlashcardDeck.MaxCardsPerDeck)
            {
                throw new ValidationException([
                    new ValidationFailure(
                        "Cards",
                        $"Each deck can contain at most {FlashcardDeck.MaxCardsPerDeck} cards.")
                ]);
            }

            var card = deck.AddCard(input, nowUtc);
            dbContext.FlashcardCards.Add(card);
            return new FlashcardDeckAddCardResult(deck.Slug, card);
        }, cancellationToken);

    public Task<FlashcardDeck?> EditOwnedDeckAsync(
        Guid userId, Guid deckId, string title, string? description, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        MutateOwnedDeckAsync<FlashcardDeck?>(userId, deckId, deck =>
        {
            deck.EditDetails(title, description, nowUtc);
            return deck;
        }, cancellationToken);

    public Task<FlashcardCard?> EditOwnedCardAsync(
        Guid userId, Guid deckId, Guid cardId, FlashcardCardInput input, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        MutateOwnedDeckAsync(userId, deckId, deck => deck.EditCard(cardId, input, nowUtc), cancellationToken);

    public Task<bool> DeleteOwnedCardAsync(
        Guid userId, Guid deckId, Guid cardId, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        MutateOwnedDeckAsync(userId, deckId, deck => deck.RemoveCard(cardId, nowUtc), cancellationToken);

    private Task<TResult> MutateOwnedDeckAsync<TResult>(
        Guid userId, Guid deckId, Func<FlashcardDeck, TResult> mutate, CancellationToken cancellationToken)
    {
        var lockKey = ComputeDeckLockKey(deckId);
        var executionStrategy = dbContext.Database.CreateExecutionStrategy();
        return executionStrategy.ExecuteAsync(async retryToken =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(retryToken);
            try
            {
                await dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock({lockKey})", retryToken);
                var deck = await dbContext.FlashcardDecks
                    .Include(item => item.Cards)
                    .SingleOrDefaultAsync(item => item.Id == deckId && item.OwnerUserId == userId, retryToken);
                if (deck is null)
                    return default!;

                var result = mutate(deck);
                await dbContext.SaveChangesAsync(retryToken);
                await transaction.CommitAsync(retryToken);
                return result;
            }
            catch
            {
                dbContext.ChangeTracker.Clear();
                throw;
            }
        }, cancellationToken);
    }

    public async Task<UserFlashcardProgress?> UpsertProgressAtomicAsync(
        Guid userId,
        Guid cardId,
        string status,
        bool starred,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var initialReviewCount = status == FlashcardMasteryStatus.New ? 0 : 1;

        var rows = await dbContext.UserFlashcardProgress
            .FromSqlInterpolated($@"
                INSERT INTO user_flashcard_progress (""Id"", ""UserId"", ""CardId"", ""Status"", ""Starred"", ""ReviewCount"", ""UpdatedAtUtc"")
                SELECT {id}, {userId}, card.""Id"", {status}, {starred}, {initialReviewCount}, {nowUtc}
                FROM flashcard_cards AS card
                WHERE card.""Id"" = {cardId}
                FOR KEY SHARE OF card
                ON CONFLICT (""UserId"", ""CardId"") DO UPDATE
                SET ""ReviewCount"" = CASE
                        WHEN EXCLUDED.""Status"" <> {FlashcardMasteryStatus.New}
                             AND (EXCLUDED.""Status"" <> user_flashcard_progress.""Status""
                                  OR EXCLUDED.""Starred"" = user_flashcard_progress.""Starred"")
                        THEN user_flashcard_progress.""ReviewCount"" + 1
                        ELSE user_flashcard_progress.""ReviewCount""
                    END,
                    ""Status"" = EXCLUDED.""Status"",
                    ""Starred"" = EXCLUDED.""Starred"",
                    ""UpdatedAtUtc"" = EXCLUDED.""UpdatedAtUtc""
                RETURNING ""Id"", ""UserId"", ""CardId"", ""Status"", ""Starred"", ""ReviewCount"", ""UpdatedAtUtc""
            ")
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return rows.SingleOrDefault();
    }

    public async Task<(UserFlashcardMatchRecord Record, bool IsNewRecord)> RecordMatchAtomicAsync(
        Guid userId,
        Guid deckId,
        int elapsedMs,
        int maxCombo,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var lockKey = $"flashcard-match:{userId:N}:{deckId:N}";
        var executionStrategy = dbContext.Database.CreateExecutionStrategy();
        return await executionStrategy.ExecuteAsync(async retryToken =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(retryToken);
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", retryToken);

            var previousBest = await dbContext.UserFlashcardMatchRecords
                .AsNoTracking()
                .Where(record => record.UserId == userId && record.DeckId == deckId)
                .Select(record => (int?)record.BestTimeMs)
                .FirstOrDefaultAsync(retryToken);

            var id = Guid.NewGuid();
            var rows = await dbContext.UserFlashcardMatchRecords
                .FromSqlInterpolated($@"
                INSERT INTO user_flashcard_match_records (""Id"", ""UserId"", ""DeckId"", ""BestTimeMs"", ""BestCombo"", ""PlayCount"", ""UpdatedAtUtc"")
                VALUES ({id}, {userId}, {deckId}, {elapsedMs}, {maxCombo}, 1, {nowUtc})
                ON CONFLICT (""UserId"", ""DeckId"") DO UPDATE
                SET ""BestTimeMs"" = LEAST(user_flashcard_match_records.""BestTimeMs"", EXCLUDED.""BestTimeMs""),
                    ""BestCombo"" = GREATEST(user_flashcard_match_records.""BestCombo"", EXCLUDED.""BestCombo""),
                    ""PlayCount"" = user_flashcard_match_records.""PlayCount"" + 1,
                    ""UpdatedAtUtc"" = EXCLUDED.""UpdatedAtUtc""
                RETURNING ""Id"", ""UserId"", ""DeckId"", ""BestTimeMs"", ""BestCombo"", ""PlayCount"", ""UpdatedAtUtc""
            ")
                .AsNoTracking()
                .ToListAsync(retryToken);

            await transaction.CommitAsync(retryToken);
            var saved = rows[0];
            var isNewRecord = previousBest is null || elapsedMs < previousBest.Value;
            return (saved, isNewRecord);
        }, cancellationToken);
    }

    public Task DeleteDeckProgressAsync(
        Guid userId,
        Guid deckId,
        CancellationToken cancellationToken)
    {
        return dbContext.UserFlashcardProgress
            .Where(progress =>
                progress.UserId == userId &&
                dbContext.FlashcardCards.Any(card => card.Id == progress.CardId && card.DeckId == deckId))
            .ExecuteDeleteAsync(cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) =>
        dbContext.SaveChangesAsync(cancellationToken);

    private static long ComputeDeckLockKey(Guid deckId)
    {
        Span<byte> bytes = stackalloc byte[16];
        deckId.TryWriteBytes(bytes);
        var low = BitConverter.ToInt64(bytes[..8]);
        var high = BitConverter.ToInt64(bytes[8..]);
        return low ^ high;
    }
}
