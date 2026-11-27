using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bifrost.Web.Data.Migrations
{
    // Hand-written like AddAccountMergeNoticeAcks (no dotnet-ef on the authoring host), the snapshot edited to match.
    // MembershipInvitations (keyed to a GitHub login, matched only on a GitHub sign-in) is dropped: the live table held zero rows
    // when this was written (read 2026-11-27 on the production database), so nothing is carried over. Down recreates the empty table.
    [DbContext(typeof(BifrostDbContext))]
    [Migration("20261127120000_AddChatInvites")]
    public partial class AddChatInvites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "MembershipInvitations");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ChatInvitedAtUtc",
                table: "UserAccounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ChatInvites",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    IssuedByUserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    IssuedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RedeemedByUserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    RedeemedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatInvites", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatInvites_UserAccounts_IssuedByUserAccountId",
                        column: x => x.IssuedByUserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_ChatInvites_UserAccounts_RedeemedByUserAccountId",
                        column: x => x.RedeemedByUserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(name: "IX_ChatInvites_IssuedByUserAccountId", table: "ChatInvites", column: "IssuedByUserAccountId");
            migrationBuilder.CreateIndex(name: "IX_ChatInvites_RedeemedByUserAccountId", table: "ChatInvites", column: "RedeemedByUserAccountId");
            migrationBuilder.CreateIndex(name: "IX_ChatInvites_TokenHash", table: "ChatInvites", column: "TokenHash", unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ChatInvites");
            migrationBuilder.DropColumn(name: "ChatInvitedAtUtc", table: "UserAccounts");

            migrationBuilder.CreateTable(
                name: "MembershipInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GitHubLogin = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    NormalizedGitHubLogin = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    IssuedByUserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptedByUserAccountId = table.Column<Guid>(type: "uuid", nullable: true),
                    IssuedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AcceptedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Notes = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MembershipInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MembershipInvitations_UserAccounts_AcceptedByUserAccountId",
                        column: x => x.AcceptedByUserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_MembershipInvitations_UserAccounts_IssuedByUserAccountId",
                        column: x => x.IssuedByUserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(name: "IX_MembershipInvitations_AcceptedByUserAccountId", table: "MembershipInvitations", column: "AcceptedByUserAccountId");
            migrationBuilder.CreateIndex(name: "IX_MembershipInvitations_IssuedByUserAccountId", table: "MembershipInvitations", column: "IssuedByUserAccountId");
            migrationBuilder.CreateIndex(name: "IX_MembershipInvitations_NormalizedGitHubLogin", table: "MembershipInvitations", column: "NormalizedGitHubLogin", unique: true);
        }
    }
}
