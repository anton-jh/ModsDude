using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ModsDude.Server.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StoredTagsAndSignUpInvites : Migration
    {
        /// <summary>
        /// Gives every user and repo the tag FourDigitTag.Derive gives its id (SHA-256 of the id text,
        /// first four bytes big-endian, mod 10000), and the name key NameKey.For gives its name. In each
        /// group sharing a name key and tag, the earliest row keeps it and each later one takes the
        /// lowest free tag under its name key. The columns' empty defaults, needed only to add them, go.
        /// </summary>
        public const string FillSql = """
            UPDATE "Users" SET
                "NameKey" = upper(normalize("DisplayName", NFKC)),
                "Tag" = lpad(((
                    (get_byte(sha256(convert_to("Id", 'UTF8')), 0)::bigint << 24)
                    | (get_byte(sha256(convert_to("Id", 'UTF8')), 1)::bigint << 16)
                    | (get_byte(sha256(convert_to("Id", 'UTF8')), 2)::bigint << 8)
                    | get_byte(sha256(convert_to("Id", 'UTF8')), 3)::bigint) % 10000)::text, 4, '0');

            UPDATE "Repos" SET
                "NameKey" = upper(normalize("Name", NFKC)),
                "Tag" = lpad(((
                    (get_byte(sha256(convert_to("Id"::text, 'UTF8')), 0)::bigint << 24)
                    | (get_byte(sha256(convert_to("Id"::text, 'UTF8')), 1)::bigint << 16)
                    | (get_byte(sha256(convert_to("Id"::text, 'UTF8')), 2)::bigint << 8)
                    | get_byte(sha256(convert_to("Id"::text, 'UTF8')), 3)::bigint) % 10000)::text, 4, '0');

            DO $$
            DECLARE
                later record;
            BEGIN
                FOR later IN
                    SELECT "Id", "NameKey" FROM (
                        SELECT "Id", "NameKey", row_number() OVER (PARTITION BY "NameKey", "Tag" ORDER BY "Created", "Id") AS position
                        FROM "Users") ranked
                    WHERE position > 1
                    ORDER BY "NameKey", "Id"
                LOOP
                    UPDATE "Users" SET "Tag" = (
                        SELECT lpad(number::text, 4, '0') FROM generate_series(0, 9999) AS number
                        WHERE lpad(number::text, 4, '0') NOT IN (SELECT "Tag" FROM "Users" WHERE "NameKey" = later."NameKey")
                        ORDER BY number LIMIT 1)
                    WHERE "Id" = later."Id";
                END LOOP;

                FOR later IN
                    SELECT "Id", "NameKey" FROM (
                        SELECT "Id", "NameKey", row_number() OVER (PARTITION BY "NameKey", "Tag" ORDER BY "Created", "Id") AS position
                        FROM "Repos") ranked
                    WHERE position > 1
                    ORDER BY "NameKey", "Id"
                LOOP
                    UPDATE "Repos" SET "Tag" = (
                        SELECT lpad(number::text, 4, '0') FROM generate_series(0, 9999) AS number
                        WHERE lpad(number::text, 4, '0') NOT IN (SELECT "Tag" FROM "Repos" WHERE "NameKey" = later."NameKey")
                        ORDER BY number LIMIT 1)
                    WHERE "Id" = later."Id";
                END LOOP;
            END
            $$;

            ALTER TABLE "Users" ALTER COLUMN "NameKey" DROP DEFAULT, ALTER COLUMN "Tag" DROP DEFAULT;
            ALTER TABLE "Repos" ALTER COLUMN "NameKey" DROP DEFAULT, ALTER COLUMN "Tag" DROP DEFAULT;
            """;


        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NameKey",
                table: "Users",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Tag",
                table: "Users",
                type: "character varying(4)",
                maxLength: 4,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NameKey",
                table: "Repos",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Tag",
                table: "Repos",
                type: "character varying(4)",
                maxLength: 4,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<Guid>(
                name: "InviteId",
                table: "RepoMemberships",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql(FillSql);

            migrationBuilder.CreateIndex(
                name: "IX_Users_NameKey_Tag",
                table: "Users",
                columns: new[] { "NameKey", "Tag" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Repos_NameKey_Tag",
                table: "Repos",
                columns: new[] { "NameKey", "Tag" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RepoMemberships_InviteId",
                table: "RepoMemberships",
                column: "InviteId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_RepoInvites_UsesNotNegative",
                table: "RepoInvites",
                sql: "\"Uses\" >= 0");

            migrationBuilder.AddForeignKey(
                name: "FK_RepoMemberships_RepoInvites_InviteId",
                table: "RepoMemberships",
                column: "InviteId",
                principalTable: "RepoInvites",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RepoMemberships_RepoInvites_InviteId",
                table: "RepoMemberships");

            migrationBuilder.DropIndex(
                name: "IX_Users_NameKey_Tag",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "IX_Repos_NameKey_Tag",
                table: "Repos");

            migrationBuilder.DropIndex(
                name: "IX_RepoMemberships_InviteId",
                table: "RepoMemberships");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RepoInvites_UsesNotNegative",
                table: "RepoInvites");

            migrationBuilder.DropColumn(
                name: "NameKey",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "Tag",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "NameKey",
                table: "Repos");

            migrationBuilder.DropColumn(
                name: "Tag",
                table: "Repos");

            migrationBuilder.DropColumn(
                name: "InviteId",
                table: "RepoMemberships");
        }
    }
}
