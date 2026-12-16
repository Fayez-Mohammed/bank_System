using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bank.DAL.Migrations
{
    /// <inheritdoc />
    public partial class CertificateBatchNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Take the same lock as CertificateSyncJob before snapshotting a possibly paged batch.
            migrationBuilder.Sql("SELECT pg_advisory_xact_lock(4847371096063299139)");

            migrationBuilder.CreateTable(
                name: "certificate_batch_notifications",
                columns: table => new
                {
                    batch_no = table.Column<int>(type: "integer", nullable: false),
                    finalized_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_certificate_batch_notifications", x => x.batch_no);
                });

            migrationBuilder.CreateTable(
                name: "certificate_batch_deliveries",
                columns: table => new
                {
                    batch_no = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    extracted = table.Column<int>(type: "integer", nullable: false),
                    failed = table.Column<int>(type: "integer", nullable: false),
                    needs_review = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_certificate_batch_deliveries", x => new { x.batch_no, x.user_id });
                    table.ForeignKey(
                        name: "FK_certificate_batch_deliveries_certificate_batch_notification~",
                        column: x => x.batch_no,
                        principalTable: "certificate_batch_notifications",
                        principalColumn: "batch_no",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_certificate_batch_deliveries_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_certificates_unfinished_batch",
                table: "certificates",
                column: "batch_no",
                filter: "status IN ('Pending', 'Processing')");

            migrationBuilder.CreateIndex(
                name: "IX_certificate_batch_deliveries_user_id",
                table: "certificate_batch_deliveries",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_certificate_batches_waiting",
                table: "certificate_batch_notifications",
                column: "batch_no",
                filter: "finalized_at IS NULL");

            // Suppress completed history permanently, but keep in-flight batches eligible.
            migrationBuilder.Sql("""
                INSERT INTO certificate_batch_notifications (batch_no, finalized_at)
                SELECT batch_no,
                       CASE WHEN bool_or(status IN ('Pending', 'Processing')) THEN NULL ELSE now() END
                FROM certificates
                WHERE batch_no > 0
                GROUP BY batch_no
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "certificate_batch_deliveries");

            migrationBuilder.DropTable(
                name: "certificate_batch_notifications");

            migrationBuilder.DropIndex(
                name: "ix_certificates_unfinished_batch",
                table: "certificates");
        }
    }
}
