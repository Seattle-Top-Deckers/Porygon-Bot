using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PorygonBot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RegistrationDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EventPageUrl",
                table: "GuildEventMessages",
                type: "TEXT",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RegistrationCapacity",
                table: "GuildEventMessages",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RegistrationStatus",
                table: "GuildEventMessages",
                type: "TEXT",
                maxLength: 16,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EventPageUrl",
                table: "GuildEventMessages");

            migrationBuilder.DropColumn(
                name: "RegistrationCapacity",
                table: "GuildEventMessages");

            migrationBuilder.DropColumn(
                name: "RegistrationStatus",
                table: "GuildEventMessages");
        }
    }
}
