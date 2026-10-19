using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeepleBoard.Infra.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPublicRankingConsent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PublicConsentAt",
                table: "FriendRankingPreferences",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PublicConsentVersion",
                table: "FriendRankingPreferences",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Matches_GameId_MatchDate",
                table: "Matches",
                columns: new[] { "GameId", "MatchDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FriendRankingPreferences_Visibility_UserId",
                table: "FriendRankingPreferences",
                columns: new[] { "Visibility", "UserId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Matches_GameId_MatchDate",
                table: "Matches");

            migrationBuilder.DropIndex(
                name: "IX_FriendRankingPreferences_Visibility_UserId",
                table: "FriendRankingPreferences");

            migrationBuilder.DropColumn(
                name: "PublicConsentAt",
                table: "FriendRankingPreferences");

            migrationBuilder.DropColumn(
                name: "PublicConsentVersion",
                table: "FriendRankingPreferences");

        }
    }
}
