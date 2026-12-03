using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bifrost.Web.Data.Migrations
{
    [DbContext(typeof(BifrostDbContext))]
    [Migration("20261203120000_DropAccountMergeTables")]
    public partial class DropAccountMergeTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DO $$
DECLARE
    has_rows boolean;
BEGIN
    IF to_regclass('public.""AccountMerges""') IS NOT NULL THEN
        EXECUTE 'SELECT EXISTS (SELECT 1 FROM ""AccountMerges"")' INTO has_rows;
        IF has_rows THEN
            RAISE EXCEPTION 'DropAccountMergeTables refused: AccountMerges is non-empty';
        END IF;
        DROP TRIGGER IF EXISTS ""AccountMerges_refuse_chain"" ON ""AccountMerges"";
    END IF;
END
$$;
DROP TABLE IF EXISTS ""AccountMergeNoticeAcks"", ""AccountMergeEntries"", ""AccountMerges"";
DROP FUNCTION IF EXISTS ""AccountMerges_refuse_chain""();");

            migrationBuilder.DropColumn(
                name: "VoidedByMergeId",
                table: "Votes");

            migrationBuilder.DropColumn(
                name: "VoidedUtc",
                table: "Votes");

            migrationBuilder.DropColumn(
                name: "VoidedByMergeId",
                table: "ConceptAppraisals");

            migrationBuilder.DropColumn(
                name: "VoidedUtc",
                table: "ConceptAppraisals");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("AccountMerge teardown is one-way (heimdall-body:ruling:manual-merges-teardown-saga).");
        }
    }
}
