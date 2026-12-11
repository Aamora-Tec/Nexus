using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nexus.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkItemTrash : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAtUtc",
                table: "WorkItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeletedByName",
                table: "WorkItems",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeletedByUserId",
                table: "WorkItems",
                type: "character varying(450)",
                maxLength: 450,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ActorApiKeyId",
                table: "AuditLogEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkItems_DeletedAtUtc",
                table: "WorkItems",
                column: "DeletedAtUtc",
                filter: "\"DeletedAtUtc\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkItems_DeletedAtUtc",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "DeletedAtUtc",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "DeletedByName",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "DeletedByUserId",
                table: "WorkItems");

            migrationBuilder.DropColumn(
                name: "ActorApiKeyId",
                table: "AuditLogEntries");
        }
    }
}
