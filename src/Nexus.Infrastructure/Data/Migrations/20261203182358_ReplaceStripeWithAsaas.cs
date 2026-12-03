using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nexus.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceStripeWithAsaas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StripeWebhookEvents");

            migrationBuilder.DropIndex(
                name: "IX_WorkspaceSubscriptions_StripeSubscriptionId",
                table: "WorkspaceSubscriptions");

            // Stripe (#50) never went live, so these columns are empty everywhere; renaming
            // keeps the meaning of each one anyway (customer -> customer, subscription -> subscription).
            migrationBuilder.RenameColumn(
                name: "StripeCustomerId",
                table: "WorkspaceSubscriptions",
                newName: "AsaasCustomerId");

            migrationBuilder.RenameColumn(
                name: "StripeSubscriptionId",
                table: "WorkspaceSubscriptions",
                newName: "AsaasSubscriptionId");

            migrationBuilder.RenameColumn(
                name: "StripeEventAtUtc",
                table: "WorkspaceSubscriptions",
                newName: "AsaasEventAtUtc");

            migrationBuilder.AddColumn<string>(
                name: "PaidPaymentId",
                table: "WorkspaceSubscriptions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BillingDocument",
                table: "WorkspaceSubscriptions",
                type: "character varying(14)",
                maxLength: 14,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BillingName",
                table: "WorkspaceSubscriptions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AsaasWebhookEvents",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AsaasWebhookEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BusinessOrders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Company = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Document = table.Column<string>(type: "character varying(14)", maxLength: 14, nullable: false),
                    ContactName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ContactEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    MaxActiveUsers = table.Column<int>(type: "integer", nullable: true),
                    AmountBrl = table.Column<decimal>(type: "numeric(12,2)", precision: 12, scale: 2, nullable: false),
                    StartsAt = table.Column<DateOnly>(type: "date", nullable: false),
                    LicenseId = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    AsaasCustomerId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    AsaasSubscriptionId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    InvoiceUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    LicenseKey = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    LicenseExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LicenseIssuedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PaidPaymentId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PaidAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AsaasEventAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BusinessOrders", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSubscriptions_AsaasSubscriptionId",
                table: "WorkspaceSubscriptions",
                column: "AsaasSubscriptionId",
                unique: true,
                filter: "\"AsaasSubscriptionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AsaasWebhookEvents_ProcessedAtUtc",
                table: "AsaasWebhookEvents",
                column: "ProcessedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOrders_AsaasSubscriptionId",
                table: "BusinessOrders",
                column: "AsaasSubscriptionId",
                unique: true,
                filter: "\"AsaasSubscriptionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOrders_CreatedAtUtc",
                table: "BusinessOrders",
                column: "CreatedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_BusinessOrders_LicenseId",
                table: "BusinessOrders",
                column: "LicenseId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AsaasWebhookEvents");

            migrationBuilder.DropTable(
                name: "BusinessOrders");

            migrationBuilder.DropIndex(
                name: "IX_WorkspaceSubscriptions_AsaasSubscriptionId",
                table: "WorkspaceSubscriptions");

            migrationBuilder.DropColumn(
                name: "PaidPaymentId",
                table: "WorkspaceSubscriptions");

            migrationBuilder.DropColumn(
                name: "BillingDocument",
                table: "WorkspaceSubscriptions");

            migrationBuilder.DropColumn(
                name: "BillingName",
                table: "WorkspaceSubscriptions");

            migrationBuilder.RenameColumn(
                name: "AsaasCustomerId",
                table: "WorkspaceSubscriptions",
                newName: "StripeCustomerId");

            migrationBuilder.RenameColumn(
                name: "AsaasSubscriptionId",
                table: "WorkspaceSubscriptions",
                newName: "StripeSubscriptionId");

            migrationBuilder.RenameColumn(
                name: "AsaasEventAtUtc",
                table: "WorkspaceSubscriptions",
                newName: "StripeEventAtUtc");

            migrationBuilder.CreateTable(
                name: "StripeWebhookEvents",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StripeWebhookEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSubscriptions_StripeSubscriptionId",
                table: "WorkspaceSubscriptions",
                column: "StripeSubscriptionId",
                unique: true,
                filter: "\"StripeSubscriptionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_StripeWebhookEvents_ProcessedAtUtc",
                table: "StripeWebhookEvents",
                column: "ProcessedAtUtc");
        }
    }
}
