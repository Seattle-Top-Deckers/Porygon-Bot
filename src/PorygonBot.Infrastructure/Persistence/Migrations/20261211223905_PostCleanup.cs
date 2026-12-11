using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PorygonBot.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PostCleanup : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeleteAttempts",
                table: "GuildEventMessages",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "GuildEventMessages",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeleteAttempts",
                table: "GuildEventMessages");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "GuildEventMessages");
        }
    }
}
