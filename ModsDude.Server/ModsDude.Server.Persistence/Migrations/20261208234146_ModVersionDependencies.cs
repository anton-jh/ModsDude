using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ModsDude.Server.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ModVersionDependencies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "AttributesRevision",
                table: "ModVersions",
                newName: "MetadataRevision");

            migrationBuilder.CreateTable(
                name: "ModDependency",
                columns: table => new
                {
                    ModId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ModVersionRepoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ModVersionModId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ModVersionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ModDependency", x => new { x.ModVersionRepoId, x.ModVersionModId, x.ModVersionId, x.ModId });
                    table.ForeignKey(
                        name: "FK_ModDependency_ModVersions_ModVersionRepoId_ModVersionModId_~",
                        columns: x => new { x.ModVersionRepoId, x.ModVersionModId, x.ModVersionId },
                        principalTable: "ModVersions",
                        principalColumns: new[] { "RepoId", "ModId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ModDependency");

            migrationBuilder.RenameColumn(
                name: "MetadataRevision",
                table: "ModVersions",
                newName: "AttributesRevision");
        }
    }
}
