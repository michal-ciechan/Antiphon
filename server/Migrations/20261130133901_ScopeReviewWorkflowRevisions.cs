using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class ScopeReviewWorkflowRevisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // GH-62 S2: saved workflow revisions carry a scope, repository identity, note and author.
            // Existing rows are the embedded default (Scope NULL), so the hash stays unique among them
            // only (D-6): a saved revision may repeat content and keeps its own id and authorship.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");

            migrationBuilder.AddColumn<string>(
                name: "AuthorLogin",
                table: "ReviewWorkflowRevisions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Note",
                table: "ReviewWorkflowRevisions",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RepositoryKey",
                table: "ReviewWorkflowRevisions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scope",
                table: "ReviewWorkflowRevisions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.DropIndex(
                name: "IX_ReviewWorkflowRevisions_Hash",
                table: "ReviewWorkflowRevisions");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewWorkflowRevisions_Hash",
                table: "ReviewWorkflowRevisions",
                column: "Hash",
                unique: true,
                filter: "\"Scope\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewWorkflowRevisions_Scope_RepositoryKey_CreatedAt",
                table: "ReviewWorkflowRevisions",
                columns: new[] { "Scope", "RepositoryKey", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Saved workflow revisions keep their scope, note and author: a downgrade would erase that history.");
        }
    }
}
