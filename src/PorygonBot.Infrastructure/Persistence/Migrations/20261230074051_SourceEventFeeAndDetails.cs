using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PorygonBot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SourceEventFeeAndDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Details",
                table: "GuildEventMessages",
                type: "TEXT",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EntryFee",
                table: "GuildEventMessages",
                type: "TEXT",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Details",
                table: "GuildEventMessages");

            migrationBuilder.DropColumn(
                name: "EntryFee",
                table: "GuildEventMessages");
        }
    }
}
