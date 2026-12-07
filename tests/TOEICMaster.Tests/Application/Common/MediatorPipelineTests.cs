using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using TOEICMaster.Application;
using TOEICMaster.Application.Accounts;
using TOEICMaster.Application.AiUsage;
using TOEICMaster.Application.Common.Interfaces;
using TOEICMaster.Application.Common.Security;
using TOEICMaster.Application.Email;
using TOEICMaster.Application.Email.Commands.SendEmail;
using TOEICMaster.Application.ExamAttempts;
using TOEICMaster.Application.Exams;
using TOEICMaster.Application.ExerciseBank;
using TOEICMaster.Application.Flashcards;
using TOEICMaster.Application.Knowledge;
using TOEICMaster.Application.Knowledge.Admin;
using TOEICMaster.Application.Profile;
using TOEICMaster.Application.Speaking;
using TOEICMaster.Application.Speaking.Admin;
using TOEICMaster.Application.Speaking.Attempts;
using TOEICMaster.Application.Speaking.Evaluations;
using TOEICMaster.Application.System.Queries.GetSystemStatus;
using TOEICMaster.Application.Writing.Admin;
using TOEICMaster.Application.Writing.Attempts;
using TOEICMaster.Application.Writing.Evaluations;
using TOEICMaster.Domain.Entities;
using TOEICMaster.Tests.TestDoubles;

namespace TOEICMaster.Tests.Application.Common;

public sealed class MediatorPipelineTests
{
    private static ServiceProvider CreateServices(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplication();
        services.AddSingleton<IAdminUserReader, EmptyAdminUserReader>();
        services.AddSingleton<IAdminAiCostReader, UnusedAdminAiCostReader>();
        services.AddSingleton<IAdminUserRepository, EmptyAdminUserRepository>();
        services.AddSingleton<IProfileRepository, EmptyProfileRepository>();
        services.AddSingleton<IAvatarStore, EmptyAvatarStore>();
        services.AddSingleton<IWritingAdminRepository, EmptyWritingAdminRepository>();
        services.AddSingleton<IWritingAttemptRepository, EmptyWritingAttemptRepository>();
        services.AddSingleton<IWritingEvaluationRepository, EmptyWritingEvaluationRepository>();
        services.AddSingleton<IWritingEvaluationSettings, StaticWritingEvaluationSettings>();
        services.AddSingleton<IWritingImageStore, EmptyWritingImageStore>();
        services.AddSingleton<IWritingExerciseImportParser, EmptyWritingExerciseImportParser>();
        services.AddSingleton<IWritingTestImportParser, EmptyWritingTestImportParser>();
        var speaking = new InMemorySpeaking();
        services.AddSingleton<ISpeakingAdminRepository>(speaking);
        services.AddSingleton<ISpeakingAttemptRepository>(speaking);
        services.AddSingleton<ISpeakingMediaStore>(speaking);
        services.AddSingleton<ISpeakingEvaluationRepository>(new InMemorySpeakingEvaluations(speaking));
        services.AddSingleton<ISpeakingEvaluationSettings, StaticSpeakingEvaluationSettings>();
        services.AddSingleton<IExamRepository, EmptyExamRepository>();
        services.AddSingleton<IExamMediaStore, EmptyExamMediaStore>();
        services.AddSingleton<IExamAttemptRepository, InMemoryExamAttempts>();
        services.AddSingleton<ILrExerciseBankRepository, EmptyLrExerciseBankRepository>();
        services.AddSingleton<ILrPracticeAttemptRepository, EmptyLrPracticeAttemptRepository>();
        services.AddSingleton<IFlashcardRepository, EmptyFlashcardRepository>();
        services.AddSingleton<ILrExerciseBankImportParser, EmptyLrExerciseBankImportParser>();
        services.AddSingleton<IKnowledgeAdminRepository, InMemoryKnowledgeAdminRepository>();
        services.AddSingleton<IKnowledgeReader, EmptyKnowledgeReader>();
        services.AddSingleton<IKnowledgeMediaStore, InMemoryKnowledgeMediaStore>();
        services.AddSingleton<TOEICMaster.Application.Pronunciation.IPronunciationAssessor, SilentPronunciationAssessor>();
        services.AddSingleton<RecordingMailSender>();
        services.AddSingleton<IMailSender>(provider => provider.GetRequiredService<RecordingMailSender>());
        services.AddSingleton<IUserRegistrationRepository, FakeUserRegistrationRepository>();
        services.AddSingleton<IAuthenticationRepository, FakeAuthenticationRepository>();
        services.AddSingleton<IExternalLoginRepository, FakeExternalLoginRepository>();
        services.AddSingleton<IPasswordResetRepository, FakePasswordResetRepository>();
        services.AddSingleton<IPasswordHasher, FakePasswordHasher>();
        services.AddSingleton<IAuthenticationTokenService, FakeAuthenticationTokenService>();
        services.AddSingleton<IGoogleIdentityVerifier, FakeGoogleIdentityVerifier>();
        services.AddSingleton<IEmailVerificationCodeService, FakeEmailVerificationCodeService>();
        services.AddSingleton<IPasswordResetTokenService, FakePasswordResetTokenService>();
        services.AddSingleton(TimeProvider.System);
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private sealed class UnusedAdminAiCostReader : IAdminAiCostReader
    {
        public Task<AdminAiCostSummaryDto> GetSummaryAsync(AdminAiCostRange range, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdminAiCostDailyTrendDto> GetDailyTrendAsync(AdminAiCostRange range, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AdminAiUsageLogPageDto> GetLogsAsync(AdminAiCostRange range, GetAdminAiUsageLogsQuery query,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Writing_history_passes_the_real_validation_pipeline_for_user_and_guest()
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var userHistory = await sender.Send(new GetWritingAttemptHistoryQuery(WritingAttemptOwner.ForUser(Guid.NewGuid())));
        var guestHistory = await sender.Send(new GetWritingAttemptHistoryQuery(
            WritingAttemptOwner.ForAnonymousSession(Guid.NewGuid().ToString())));
        Assert.Empty(userHistory.Items);
        Assert.Empty(guestHistory.Items);
        await Assert.ThrowsAsync<ValidationException>(() => sender.Send(new GetWritingAttemptHistoryQuery(
            new WritingAttemptOwner(null, null))));
    }

    [Fact]
    public async Task Valid_command_reaches_the_mail_adapter_and_preserves_cancellation_token()
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var command = new SendEmailCommand("learner@toeicmaster.test", "Practice reminder", "Time to practice.");
        await scope.ServiceProvider.GetRequiredService<ISender>().Send(command, cancellation.Token);

        var mail = provider.GetRequiredService<RecordingMailSender>();
        Assert.Equal(new MailMessage(command.To, command.Subject, command.TextBody), Assert.Single(mail.Messages));
        Assert.Equal(cancellation.Token, mail.LastCancellationToken);
    }

    [Fact]
    public async Task Public_saved_queries_validate_pagination_before_calling_the_reader()
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        foreach (var query in new[] {
            new GetSavedKnowledgeArticlesQuery(Guid.NewGuid(), 0, 12),
            new GetSavedKnowledgeArticlesQuery(Guid.NewGuid(), 1, 101),
            new GetSavedKnowledgeArticlesQuery(Guid.NewGuid(), int.MaxValue, 100)
        })
            await Assert.ThrowsAsync<ValidationException>(() => sender.Send(query));
        var page = await sender.Send(new GetSavedKnowledgeArticlesQuery(Guid.NewGuid()));
        Assert.Empty(page.Items);
    }

    [Theory]
    [InlineData("invalid", "Practice reminder", "Time to practice.", "To")]
    [InlineData("learner@toeicmaster.test", " ", "Time to practice.", "Subject")]
    [InlineData("learner@toeicmaster.test", "Practice reminder", "", "TextBody")]
    public async Task Invalid_command_is_rejected_before_any_side_effect(string to, string subject, string body, string property)
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var exception = await Assert.ThrowsAsync<ValidationException>(() => sender.Send(new SendEmailCommand(to, subject, body)));

        Assert.Contains(exception.Errors, failure => failure.PropertyName == property);
        Assert.Empty(provider.GetRequiredService<RecordingMailSender>().Messages);
    }

    [Fact]
    public async Task Asynchronous_validator_is_awaited_and_can_block_the_handler()
    {
        using var provider = CreateServices(services => services.AddScoped<IValidator<SendEmailCommand>, AsyncMailValidator>());
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var command = new SendEmailCommand("learner@toeicmaster.test", "Practice reminder", "Time to practice.");
        var exception = await Assert.ThrowsAsync<ValidationException>(() => sender.Send(command));

        Assert.Contains(exception.Errors, failure => failure.ErrorMessage == "Recipient blocked by async validation.");
        Assert.Empty(provider.GetRequiredService<RecordingMailSender>().Messages);
    }

    [Fact]
    public async Task Multiple_validators_report_each_failure_once()
    {
        using var provider = CreateServices(services =>
        {
            services.AddScoped<IValidator<SendEmailCommand>, AsyncMailValidator>();
            services.AddScoped<IValidator<SendEmailCommand>, AsyncMailValidator>();
        });
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var command = new SendEmailCommand("learner@toeicmaster.test", "Practice reminder", "Time to practice.");
        var exception = await Assert.ThrowsAsync<ValidationException>(() => sender.Send(command));
        Assert.Equal(2, exception.Errors.Count());
        Assert.Empty(provider.GetRequiredService<RecordingMailSender>().Messages);
    }

    [Fact]
    public async Task Cancelled_command_does_not_send_mail()
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var command = new SendEmailCommand("learner@toeicmaster.test", "Practice reminder", "Time to practice.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.Send(command, new CancellationToken(true)));
        Assert.Empty(provider.GetRequiredService<RecordingMailSender>().Messages);
    }

    [Fact]
    public async Task Cancellation_also_applies_to_queries_without_validators()
    {
        using var provider = CreateServices();
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.Send(new GetSystemStatusQuery(), new CancellationToken(true)));
    }

    private sealed class AsyncMailValidator : AbstractValidator<SendEmailCommand>
    {
        public AsyncMailValidator()
        {
            RuleFor(command => command.To).MustAsync(async (_, cancellationToken) =>
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }).WithMessage("Recipient blocked by async validation.");
        }
    }

    private sealed class EmptyProfileRepository : IProfileRepository
    {
        public Task<User?> FindAsync(Guid userId, CancellationToken cancellationToken) => Task.FromResult<User?>(null);
        public Task<bool> UpdateDisplayNameAsync(Guid userId, string displayName,
            CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> UpdateProfileAsync(Guid userId, string displayName, string? phone, DateOnly? dateOfBirth,
            int? targetScore, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> UpdateDetailsAsync(Guid userId, string displayName, string? phone, int? targetScore,
            CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> UpdateAvatarAsync(Guid userId, string objectKey, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<string?> ClearAvatarAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);
        public Task<bool> ChangePasswordAsync(Guid userId, string currentHash, string newHash,
            DateTimeOffset changedAtUtc, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class EmptyAvatarStore : IAvatarStore
    {
        public Task UploadAsync(string objectKey, byte[] content, string contentType,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<AvatarContent> DownloadAsync(string objectKey, CancellationToken cancellationToken) =>
            Task.FromResult(new AvatarContent([], "image/png"));
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyExamRepository : IExamRepository
    {
        public Task<bool> ExamCodeExistsAsync(string code, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<Exam?> FindExamAsync(Guid examId, CancellationToken cancellationToken) => Task.FromResult<Exam?>(null);
        public Task<ExamPageDto> GetExamPageAsync(ExamRevisionStatus? status, int pageNumber, int pageSize,
            CancellationToken cancellationToken) => Task.FromResult(new ExamPageDto([], pageNumber, pageSize, 0));
        public Task<ScoreProfile?> FindScoreProfileAsync(Guid scoreProfileId, CancellationToken cancellationToken) =>
            Task.FromResult<ScoreProfile?>(null);
        public Task<bool> ImageAssetsExistAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken cancellationToken) =>
            Task.FromResult(assetIds.Count == 0);
        public Task AddScoreProfileAsync(ScoreProfile scoreProfile, CancellationToken cancellationToken) =>
            Task.CompletedTask;
        public Task AddExamMediaAssetAsync(ExamMediaAsset asset, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task AddExamAsync(Exam exam, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveChangesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyExamMediaStore : IExamMediaStore
    {
        public Task UploadAsync(string objectKey, byte[] content, string contentType,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyLrExerciseBankRepository : ILrExerciseBankRepository
    {
        public Task<LrExerciseBankItem?> GetByIdAsync(Guid itemId, CancellationToken cancellationToken) =>
            Task.FromResult<LrExerciseBankItem?>(null);
        public Task<LrExerciseItemPageDto> GetPageAsync(LrExerciseItemFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(new LrExerciseItemPageDto([], filter.PageNumber, filter.PageSize, 0));

        public Task<(IReadOnlyList<LrExerciseBankItem> Items, int TotalCount)> GetPublishedPageAsync(
            int part, int pageNumber, int pageSize, CancellationToken cancellationToken) =>
            Task.FromResult(((IReadOnlyList<LrExerciseBankItem>)[], 0));

        public Task<LrExerciseBankItem?> GetPublishedByIdAsync(Guid itemId, CancellationToken cancellationToken) =>
            Task.FromResult<LrExerciseBankItem?>(null);

        public Task<LrExerciseBankSummaryDto> GetSummaryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new LrExerciseBankSummaryDto(0, null, []));

        public Task<bool> ItemCodeExistsAsync(string code, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task AddItemsAsync(IReadOnlyCollection<LrExerciseBankItem> items, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SaveChangesAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class EmptyLrExerciseBankImportParser : ILrExerciseBankImportParser
    {
        public IReadOnlyList<LrExerciseItemInput> Parse(int part, string fileName, byte[] content) => [];
    }

    private sealed class EmptyLrPracticeAttemptRepository : ILrPracticeAttemptRepository
    {
        public Task AddAsync(LrPracticeAttempt attempt, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<LrPracticeAttempt>> GetByUserAndItemAsync(Guid userId, Guid itemId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LrPracticeAttempt>>([]);
        public Task<IReadOnlyList<LrPracticeItemStatisticsDto>> GetStatisticsByUserAndPartAsync(
            Guid userId,
            int part,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LrPracticeItemStatisticsDto>>([]);
        public Task SaveChangesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyFlashcardRepository : IFlashcardRepository
    {
        public Task<IReadOnlyList<FlashcardDeck>> GetVisibleDecksAsync(Guid? userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FlashcardDeck>>([]);
        public Task<FlashcardDeck?> GetVisibleDeckBySlugAsync(string slug, Guid? userId, CancellationToken cancellationToken) =>
            Task.FromResult<FlashcardDeck?>(null);
        public Task<bool> DeckVisibleToUserAsync(Guid userId, Guid deckId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<bool> CardExistsVisibleToUserAsync(Guid cardId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<IReadOnlyList<UserFlashcardProgress>> GetUserProgressAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UserFlashcardProgress>>([]);
        public Task<IReadOnlyList<UserFlashcardMatchRecord>> GetUserMatchRecordsAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UserFlashcardMatchRecord>>([]);
        public Task AddDeckAsync(FlashcardDeck deck, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> DeleteOwnedDeckAsync(Guid userId, Guid deckId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<FlashcardDeckAddCardResult?> AddCardToOwnedDeckAsync(
            Guid userId, Guid deckId, FlashcardCardInput input, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult<FlashcardDeckAddCardResult?>(null);
        public Task<FlashcardDeck?> EditOwnedDeckAsync(
            Guid userId, Guid deckId, string title, string? description, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FlashcardCard?> EditOwnedCardAsync(
            Guid userId, Guid deckId, Guid cardId, FlashcardCardInput input, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> DeleteOwnedCardAsync(
            Guid userId, Guid deckId, Guid cardId, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<UserFlashcardProgress?> UpsertProgressAtomicAsync(
            Guid userId, Guid cardId, string status, bool starred, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult<UserFlashcardProgress?>(UserFlashcardProgress.Create(userId, cardId, status, starred, nowUtc));
        public Task<(UserFlashcardMatchRecord Record, bool IsNewRecord)> RecordMatchAtomicAsync(
            Guid userId, Guid deckId, int elapsedMs, int maxCombo, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult((UserFlashcardMatchRecord.Create(userId, deckId, elapsedMs, maxCombo, nowUtc), true));
        public Task DeleteDeckProgressAsync(Guid userId, Guid deckId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SaveChangesAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyAdminUserRepository : IAdminUserRepository
    {
        public Task<TOEICMaster.Application.Accounts.Queries.GetAdminUsers.AdminUserDto?> GetByIdAsync(Guid userId,
            CancellationToken cancellationToken) =>
            Task.FromResult<TOEICMaster.Application.Accounts.Queries.GetAdminUsers.AdminUserDto?>(null);

        public Task<bool> TryCreateAsync(User user, EmailVerificationChallenge? challenge,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TOEICMaster.Application.Accounts.Queries.GetAdminUsers.AdminUserDto> UpdateRoleAsync(
            Guid actorUserId, Guid targetUserId, UserRole role, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            throw new AdminUserNotFoundException();

        public Task<string?> DeleteAsync(Guid actorUserId, Guid targetUserId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(null);

        public Task LockAsync(Guid actorUserId, Guid targetUserId, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UnlockAsync(Guid targetUserId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AdminPasswordResetTarget?> GetPasswordResetTargetAsync(Guid targetUserId,
            CancellationToken cancellationToken) => Task.FromResult<AdminPasswordResetTarget?>(null);
    }
}
