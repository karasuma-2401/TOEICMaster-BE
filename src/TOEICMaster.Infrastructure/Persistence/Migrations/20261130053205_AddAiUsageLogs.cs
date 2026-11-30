using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TOEICMaster.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class AddAiUsageLogs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ai_usage_logs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                provider = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                feature = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                input_tokens = table.Column<int>(type: "integer", nullable: true),
                output_tokens = table.Column<int>(type: "integer", nullable: true),
                total_tokens = table.Column<int>(type: "integer", nullable: true),
                audio_duration_seconds = table.Column<decimal>(type: "numeric(10,3)", precision: 10, scale: 3, nullable: true),
                estimated_cost_usd = table.Column<decimal>(type: "numeric(14,8)", precision: 14, scale: 8, nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                failure_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                latency_ms = table.Column<int>(type: "integer", nullable: false),
                attempt_id = table.Column<Guid>(type: "uuid", nullable: true),
                user_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ai_usage_logs", x => x.id);
                table.CheckConstraint("ck_ai_usage_logs_feature", "feature IN ('WritingEvaluation', 'SpeakingSpeech', 'SpeakingLanguage', 'Pronunciation')");
                table.CheckConstraint("ck_ai_usage_logs_provider", "provider IN ('Gemini', 'AzureSpeech')");
                table.CheckConstraint("ck_ai_usage_logs_status", "status IN ('Succeeded', 'Retried', 'Failed')");
                table.ForeignKey(
                    name: "FK_ai_usage_logs_users_user_id",
                    column: x => x.user_id,
                    principalTable: "users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_attempt_id",
            table: "ai_usage_logs",
            column: "attempt_id",
            filter: "attempt_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_created_at_utc",
            table: "ai_usage_logs",
            column: "created_at_utc");

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_feature_created_at_utc",
            table: "ai_usage_logs",
            columns: new[] { "feature", "created_at_utc" });

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_provider_created_at_utc",
            table: "ai_usage_logs",
            columns: new[] { "provider", "created_at_utc" });

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_status_created_at_utc",
            table: "ai_usage_logs",
            columns: new[] { "status", "created_at_utc" });

        migrationBuilder.CreateIndex(
            name: "IX_ai_usage_logs_user_id_created_at_utc",
            table: "ai_usage_logs",
            columns: new[] { "user_id", "created_at_utc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ai_usage_logs");
    }
}
