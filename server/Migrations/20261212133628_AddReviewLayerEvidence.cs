using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewLayerEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReviewLayerEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposalKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SourceName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ConfigSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FromSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ToSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OriginalGate = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Suite = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Draft = table.Column<string>(type: "text", nullable: false),
                    PullRequestNumber = table.Column<int>(type: "integer", nullable: true),
                    RepositoryKey = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    BaselineEvalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CandidateEvalId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CommentBody = table.Column<string>(type: "character varying(32000)", maxLength: 32000, nullable: true),
                    CommentId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    MergeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastPolledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewLayerEvidence", x => x.Id);
                    table.CheckConstraint("CK_ReviewLayerEvidence_DraftSize", "octet_length(\"Draft\") <= 1048576");
                    table.CheckConstraint("CK_ReviewLayerEvidence_State", "\"State\" BETWEEN 0 AND 8");
                    table.CheckConstraint("CK_ReviewLayerEvidence_Version", "\"Version\" >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLayerEvidence_LastPolledAt_Version_Id",
                table: "ReviewLayerEvidence",
                columns: new[] { "LastPolledAt", "Version", "Id" },
                filter: "\"State\" < 7");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLayerEvidence_ProposalKey",
                table: "ReviewLayerEvidence",
                column: "ProposalKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewLayerEvidence_SourceName_State",
                table: "ReviewLayerEvidence",
                columns: new[] { "SourceName", "State" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "ReviewLayerEvidence" IN ACCESS EXCLUSIVE MODE;
                DO $review_layer_evidence$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "ReviewLayerEvidence") THEN
                        RAISE EXCEPTION 'ReviewLayerEvidence still contains evidence' USING ERRCODE = '55000';
                    END IF;
                END
                $review_layer_evidence$;
                """);
            migrationBuilder.DropTable(
                name: "ReviewLayerEvidence");
        }
    }
}
