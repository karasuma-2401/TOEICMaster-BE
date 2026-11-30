using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TOEICMaster.Domain.Entities;

namespace TOEICMaster.Infrastructure.Persistence.Configurations;

public sealed class AiUsageLogConfiguration : IEntityTypeConfiguration<AiUsageLog>
{
    public void Configure(EntityTypeBuilder<AiUsageLog> builder)
    {
        builder.ToTable("ai_usage_logs", table =>
        {
            table.HasCheckConstraint("ck_ai_usage_logs_provider", "provider IN ('Gemini', 'AzureSpeech')");
            table.HasCheckConstraint("ck_ai_usage_logs_feature", "feature IN ('WritingEvaluation', 'SpeakingSpeech', 'SpeakingLanguage', 'Pronunciation')");
            table.HasCheckConstraint("ck_ai_usage_logs_status", "status IN ('Succeeded', 'Retried', 'Failed')");
        });
        builder.HasKey(log => log.Id);
        builder.Property(log => log.Id).HasColumnName("id");
        builder.Property(log => log.Provider).HasColumnName("provider").HasConversion<string>().HasMaxLength(16);
        builder.Property(log => log.Feature).HasColumnName("feature").HasConversion<string>().HasMaxLength(32);
        builder.Property(log => log.Model).HasColumnName("model").HasMaxLength(128);
        builder.Property(log => log.InputTokens).HasColumnName("input_tokens");
        builder.Property(log => log.OutputTokens).HasColumnName("output_tokens");
        builder.Property(log => log.TotalTokens).HasColumnName("total_tokens");
        builder.Property(log => log.AudioDurationSeconds).HasColumnName("audio_duration_seconds").HasPrecision(10, 3);
        builder.Property(log => log.EstimatedCostUsd).HasColumnName("estimated_cost_usd").HasPrecision(14, 8);
        builder.Property(log => log.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
        builder.Property(log => log.FailureCode).HasColumnName("failure_code").HasMaxLength(64);
        builder.Property(log => log.LatencyMs).HasColumnName("latency_ms");
        builder.Property(log => log.AttemptId).HasColumnName("attempt_id");
        builder.Property(log => log.UserId).HasColumnName("user_id");
        builder.Property(log => log.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.HasOne<User>().WithMany().HasForeignKey(log => log.UserId).OnDelete(DeleteBehavior.SetNull);
        builder.HasIndex(log => log.CreatedAtUtc);
        builder.HasIndex(log => new { log.Provider, log.CreatedAtUtc });
        builder.HasIndex(log => new { log.Feature, log.CreatedAtUtc });
        builder.HasIndex(log => new { log.Status, log.CreatedAtUtc });
        builder.HasIndex(log => new { log.UserId, log.CreatedAtUtc });
        builder.HasIndex(log => log.AttemptId).HasFilter("attempt_id IS NOT NULL");
    }
}
