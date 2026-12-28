using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeepleBoard.Infra.Data.Migrations
{
    /// <inheritdoc />
    public partial class CatalogImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdminAuditEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Action = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    TargetType = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    TargetId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Outcome = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    Details = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminAuditEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CatalogImportFiles",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Content = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogImportFiles", x => x.RunId);
                });

            migrationBuilder.CreateTable(
                name: "CatalogImportRows",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    BggId = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    NormalizedName = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    YearPublished = table.Column<int>(type: "int", nullable: true),
                    IsExpansion = table.Column<bool>(type: "bit", nullable: false),
                    AverageRating = table.Column<double>(type: "float(8)", precision: 8, scale: 5, nullable: true),
                    RatingsCount = table.Column<int>(type: "int", nullable: true),
                    BggRank = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogImportRows", x => new { x.RunId, x.BggId });
                });

            migrationBuilder.CreateTable(
                name: "CatalogImportRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    FileSize = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    ActiveSlot = table.Column<byte>(type: "tinyint", nullable: true),
                    TotalLines = table.Column<int>(type: "int", nullable: false),
                    ValidRows = table.Column<int>(type: "int", nullable: false),
                    InvalidRows = table.Column<int>(type: "int", nullable: false),
                    StagedLines = table.Column<int>(type: "int", nullable: false),
                    NewGames = table.Column<int>(type: "int", nullable: false),
                    UpdatedGames = table.Column<int>(type: "int", nullable: false),
                    KeptGames = table.Column<int>(type: "int", nullable: false),
                    CatalogRows = table.Column<int>(type: "int", nullable: false),
                    TokenRows = table.Column<int>(type: "int", nullable: false),
                    ErrorCode = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true),
                    WorkerToken = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    HeartbeatAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StagedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ReadyAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PublishedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RolledBackAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogImportRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CatalogPublication",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    LiveRunId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PreviousRunId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    PreviousAvailable = table.Column<bool>(type: "bit", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogPublication", x => x.Id);
                });

            migrationBuilder.InsertData(
                table: "CatalogPublication",
                columns: new[] { "Id", "LiveRunId", "PreviousAvailable", "PreviousRunId", "PublishedAt", "UpdatedAt" },
                values: new object[] { 1, null, false, null, null, new DateTime(2026, 12, 27, 0, 0, 0, 0, DateTimeKind.Utc) });

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEntries_OccurredAt",
                table: "AdminAuditEntries",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_AdminAuditEntries_TargetType_TargetId",
                table: "AdminAuditEntries",
                columns: new[] { "TargetType", "TargetId" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogImportRuns_ActiveSlot",
                table: "CatalogImportRuns",
                column: "ActiveSlot",
                unique: true,
                filter: "[ActiveSlot] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogImportRuns_CreatedAt",
                table: "CatalogImportRuns",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogImportRuns_Sha256",
                table: "CatalogImportRuns",
                column: "Sha256");

            // Admin audit is append-only: no endpoint changes it, and the database refuses UPDATE and DELETE.
            // EXEC: in the idempotent script (used for QA) this sits inside IF ... BEGIN, where CREATE TRIGGER cannot start a batch.
            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER dbo.TR_AdminAuditEntries_AppendOnly ON dbo.AdminAuditEntries
                INSTEAD OF UPDATE, DELETE
                AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 51000, ''Audit entries are immutable.'', 1;
                END');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AdminAuditEntries_AppendOnly;");
            foreach (var table in new[] { "GameSearchCatalog_Next", "GameSearchToken_Next", "GameSearchCatalog_Old", "GameSearchToken_Old", "GameSearchCatalog_Swap", "GameSearchToken_Swap" })
                migrationBuilder.Sql($"DROP TABLE IF EXISTS dbo.[{table}];");

            migrationBuilder.DropTable(
                name: "AdminAuditEntries");

            migrationBuilder.DropTable(
                name: "CatalogImportFiles");

            migrationBuilder.DropTable(
                name: "CatalogImportRows");

            migrationBuilder.DropTable(
                name: "CatalogImportRuns");

            migrationBuilder.DropTable(
                name: "CatalogPublication");
        }
    }
}
