using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Kinetic3D.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddKaloPay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KaloPayCheckoutUrl",
                table: "Orders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KaloPayCode",
                table: "Orders",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KaloPayPaymentId",
                table: "Orders",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CreditTopups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    PackageId = table.Column<string>(type: "text", nullable: false),
                    Credits = table.Column<int>(type: "integer", nullable: false),
                    AmountVnd = table.Column<decimal>(type: "numeric", nullable: false),
                    TopupCode = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    KaloPayPaymentId = table.Column<string>(type: "text", nullable: true),
                    KaloPayCode = table.Column<string>(type: "text", nullable: true),
                    KaloPayCheckoutUrl = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PaidAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CreditTopups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PaymentWebhookEvents",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "text", nullable: false),
                    Type = table.Column<string>(type: "text", nullable: false),
                    PaymentId = table.Column<string>(type: "text", nullable: true),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentWebhookEvents", x => x.EventId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CreditTopups_TopupCode",
                table: "CreditTopups",
                column: "TopupCode",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CreditTopups");

            migrationBuilder.DropTable(
                name: "PaymentWebhookEvents");

            migrationBuilder.DropColumn(
                name: "KaloPayCheckoutUrl",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "KaloPayCode",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "KaloPayPaymentId",
                table: "Orders");
        }
    }
}
