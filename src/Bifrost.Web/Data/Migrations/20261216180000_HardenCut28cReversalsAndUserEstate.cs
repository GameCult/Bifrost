using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bifrost.Web.Data.Migrations
{
    [DbContext(typeof(BifrostDbContext))]
    [Migration("20261216180000_HardenCut28cReversalsAndUserEstate")]
    public partial class HardenCut28cReversalsAndUserEstate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "DirectRefundedCoins",
                table: "ExternalPaymentReceipts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ExternalPaymentReceipts_DirectRefundedCoins_NonNegative",
                table: "ExternalPaymentReceipts",
                sql: "\"DirectRefundedCoins\" >= 0");

            migrationBuilder.CreateTable(
                name: "ExternalPaymentDisputes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalPaymentReceiptId = table.Column<Guid>(type: "uuid", nullable: false),
                    DisputeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AmountCoins = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalPaymentDisputes", x => x.Id);
                    table.CheckConstraint("CK_ExternalPaymentDisputes_AmountCoins_Positive", "\"AmountCoins\" > 0");
                    table.ForeignKey(
                        name: "FK_ExternalPaymentDisputes_ExternalPaymentReceipts_ExternalPaymentReceiptId",
                        column: x => x.ExternalPaymentReceiptId,
                        principalTable: "ExternalPaymentReceipts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_ExternalPaymentDisputes_ReceiptId_DisputeId",
                table: "ExternalPaymentDisputes",
                columns: new[] { "ExternalPaymentReceiptId", "DisputeId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_TierSnapshots_MembershipId_CurrentUser",
                table: "TierSnapshots",
                column: "MembershipId",
                unique: true,
                filter: "\"Kind\" = 'User' AND \"IsCurrent\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_TierSnapshots_MembershipId_CurrentUser",
                table: "TierSnapshots");

            migrationBuilder.DropTable(
                name: "ExternalPaymentDisputes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ExternalPaymentReceipts_DirectRefundedCoins_NonNegative",
                table: "ExternalPaymentReceipts");

            migrationBuilder.DropColumn(
                name: "DirectRefundedCoins",
                table: "ExternalPaymentReceipts");
        }
    }
}
