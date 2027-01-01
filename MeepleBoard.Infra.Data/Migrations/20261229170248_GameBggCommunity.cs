using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MeepleBoard.Infra.Data.Migrations
{
    /// <inheritdoc />
    public partial class GameBggCommunity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BggBestPlayers",
                table: "Games",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BggLinksJson",
                table: "Games",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BggOtherPollsJson",
                table: "Games",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BggPlayerPollVotes",
                table: "Games",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BggPlayerVotesJson",
                table: "Games",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BggRecommendedPlayers",
                table: "Games",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BggBestPlayers",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BggLinksJson",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BggOtherPollsJson",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BggPlayerPollVotes",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BggPlayerVotesJson",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "BggRecommendedPlayers",
                table: "Games");
        }
    }
}
