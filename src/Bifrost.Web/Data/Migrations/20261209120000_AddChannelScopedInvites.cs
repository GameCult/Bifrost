using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bifrost.Web.Data.Migrations
{
    [DbContext(typeof(BifrostDbContext))]
    [Migration("20261209120000_AddChannelScopedInvites")]
    public partial class AddChannelScopedInvites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "ExpiresAtUtc",
                table: "ChatInvites",
                type: "timestamp with time zone",
                nullable: true,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone");

            migrationBuilder.AddColumn<string>(
                name: "RoomAlias",
                table: "ChatInvites",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxUses",
                table: "ChatInvites",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UseCount",
                table: "ChatInvites",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql(
                "UPDATE \"ChatInvites\" SET \"MaxUses\" = 1, \"UseCount\" = CASE WHEN \"RedeemedAtUtc\" IS NOT NULL THEN 1 ELSE 0 END;");

            migrationBuilder.CreateTable(
                name: "ChatRoomGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserAccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    RoomAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceInviteId = table.Column<Guid>(type: "uuid", nullable: true),
                    GrantedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatRoomGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatRoomGrants_UserAccounts_UserAccountId",
                        column: x => x.UserAccountId,
                        principalTable: "UserAccounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChatRoomGrants_ChatInvites_SourceInviteId",
                        column: x => x.SourceInviteId,
                        principalTable: "ChatInvites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChatRoomGrants_RoomAlias",
                table: "ChatRoomGrants",
                column: "RoomAlias");

            migrationBuilder.CreateIndex(
                name: "IX_ChatRoomGrants_SourceInviteId",
                table: "ChatRoomGrants",
                column: "SourceInviteId");

            migrationBuilder.CreateIndex(
                name: "UX_ChatRoomGrants_UserAccountId_RoomAlias_Live",
                table: "ChatRoomGrants",
                columns: new[] { "UserAccountId", "RoomAlias" },
                unique: true,
                filter: "\"RevokedAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChatRoomGrants");

            migrationBuilder.DropColumn(
                name: "MaxUses",
                table: "ChatInvites");

            migrationBuilder.DropColumn(
                name: "RoomAlias",
                table: "ChatInvites");

            migrationBuilder.DropColumn(
                name: "UseCount",
                table: "ChatInvites");

            migrationBuilder.Sql(
                "UPDATE \"ChatInvites\" SET \"ExpiresAtUtc\" = \"IssuedAtUtc\" + interval '14 days' WHERE \"ExpiresAtUtc\" IS NULL;");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "ExpiresAtUtc",
                table: "ChatInvites",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldNullable: true);
        }
    }
}
