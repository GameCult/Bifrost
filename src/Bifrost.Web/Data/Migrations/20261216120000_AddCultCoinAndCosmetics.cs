using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bifrost.Web.Data.Migrations
{
    [DbContext(typeof(BifrostDbContext))]
    [Migration("20261216120000_AddCultCoinAndCosmetics")]
    public partial class AddCultCoinAndCosmetics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CultCoinWallets",
                columns: table => new
                {
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    BalanceCoins = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CultCoinWallets", x => x.UserAccountId);
                    table.CheckConstraint("CK_CultCoinWallets_BalanceCoins_NonNegative", "\"BalanceCoins\" >= 0");
                    table.ForeignKey(
                        name: "FK_CultCoinWallets_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CultCoinLedgerEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TransactionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    AccountKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeltaCoins = table.Column<long>(type: "bigint", nullable: false),
                    EntryKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ReferenceType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ReferenceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Note = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: false),
                    OccurredAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CultCoinLedgerEntries", x => x.Id);
                    table.CheckConstraint("CK_CultCoinLedgerEntries_DeltaCoins_NonZero", "\"DeltaCoins\" != 0");
                    table.ForeignKey(
                        name: "FK_CultCoinLedgerEntries_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ExternalPaymentReceipts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExternalPaymentId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceCurrency = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    SourceAmountMinor = table.Column<long>(type: "bigint", nullable: false),
                    GrossCoins = table.Column<long>(type: "bigint", nullable: false),
                    RefundedCoins = table.Column<long>(type: "bigint", nullable: false),
                    CheckoutSessionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DisputeId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    DisputeStatus = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    SettledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalPaymentReceipts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExternalPaymentReceipts_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CosmeticUnlocks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    SkuShortId = table.Column<int>(type: "integer", nullable: false),
                    PaidCoins = table.Column<long>(type: "bigint", nullable: false),
                    PurchaseSequence = table.Column<long>(type: "bigint", nullable: false),
                    PurchaseTransactionId = table.Column<Guid>(type: "uuid", nullable: false),
                    UnlockedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RevocationTransactionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedByReceiptId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CosmeticUnlocks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CosmeticUnlocks_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CosmeticUnlocks_ExternalPaymentReceipts_RevokedByReceiptId",
                        column: x => x.RevokedByReceiptId,
                        principalTable: "ExternalPaymentReceipts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "CosmeticDeviceBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    DevicePublicKeyBase64 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Label = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastRefreshedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CosmeticDeviceBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CosmeticDeviceBindings_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CosmeticDeviceClaims",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DevicePublicKeyBase64 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ApprovedByUserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ConsumedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DeniedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CosmeticDeviceClaims", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CosmeticDeviceClaims_UserAccounts_ApprovedByUserAccountId",
                        column: x => x.ApprovedByUserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CultCoinLedgerEntries_AccountKey_OccurredAtUtc",
                table: "CultCoinLedgerEntries",
                columns: new[] { "AccountKey", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_CultCoinLedgerEntries_TransactionId_Sequence",
                table: "CultCoinLedgerEntries",
                columns: new[] { "TransactionId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CultCoinLedgerEntries_UserAccountId",
                table: "CultCoinLedgerEntries",
                column: "UserAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_ExternalPaymentReceipts_Provider_ExternalPaymentId",
                table: "ExternalPaymentReceipts",
                columns: new[] { "Provider", "ExternalPaymentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExternalPaymentReceipts_UserAccountId",
                table: "ExternalPaymentReceipts",
                column: "UserAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CosmeticUnlocks_RevokedByReceiptId",
                table: "CosmeticUnlocks",
                column: "RevokedByReceiptId");

            migrationBuilder.CreateIndex(
                name: "UX_CosmeticUnlocks_UserAccountId_SkuShortId_Live",
                table: "CosmeticUnlocks",
                columns: new[] { "UserAccountId", "SkuShortId" },
                unique: true,
                filter: "\"RevokedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CosmeticDeviceBindings_UserAccountId",
                table: "CosmeticDeviceBindings",
                column: "UserAccountId");

            migrationBuilder.CreateIndex(
                name: "UX_CosmeticDeviceBindings_DevicePublicKey_Live",
                table: "CosmeticDeviceBindings",
                column: "DevicePublicKeyBase64",
                unique: true,
                filter: "\"RevokedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CosmeticDeviceClaims_ApprovedByUserAccountId",
                table: "CosmeticDeviceClaims",
                column: "ApprovedByUserAccountId");

            migrationBuilder.CreateIndex(
                name: "IX_CosmeticDeviceClaims_UserCode",
                table: "CosmeticDeviceClaims",
                column: "UserCode",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CosmeticDeviceClaims");

            migrationBuilder.DropTable(
                name: "CosmeticDeviceBindings");

            migrationBuilder.DropTable(
                name: "CosmeticUnlocks");

            migrationBuilder.DropTable(
                name: "ExternalPaymentReceipts");

            migrationBuilder.DropTable(
                name: "CultCoinLedgerEntries");

            migrationBuilder.DropTable(
                name: "CultCoinWallets");
        }
    }
}
