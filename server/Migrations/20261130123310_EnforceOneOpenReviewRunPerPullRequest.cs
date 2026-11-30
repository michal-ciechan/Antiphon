using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class EnforceOneOpenReviewRunPerPullRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // GH-56 S2: one open (not Closed) run per GitHub repository identity and PR number. Backfill,
            // closures and the index run in one transaction with a bounded lock wait. Closed runs keep
            // their history and get a review-run-close audit node, as an explicit close does.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");

            migrationBuilder.AddColumn<int>(
                name: "GitHubPrNumber",
                table: "ReviewRuns",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GitHubRepositoryKey",
                table: "ReviewRuns",
                type: "text",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE "ReviewRuns" AS r
                SET "GitHubRepositoryKey" = s."ProviderRepositoryKey", "GitHubPrNumber" = s."PrNumber"
                FROM "ReviewSubjects" AS s
                WHERE s."Id" = r."SubjectId" AND s."Host" = 'GitHub'
                    AND s."ProviderRepositoryKey" IS NOT NULL AND s."PrNumber" IS NOT NULL;

                -- Duplicate open runs of one pull request: keep the newest, close the rest.
                CREATE TEMP TABLE "_ReviewRunClosures" ON COMMIT DROP AS
                SELECT "Id", "Status", "KeepId",
                    'superseded by duplicate-intake cleanup'::text AS "Reason"
                FROM (
                    SELECT "Id", "Status", first_value("Id") OVER pr AS "KeepId"
                    FROM "ReviewRuns"
                    WHERE "Status" <> 'Closed' AND "GitHubRepositoryKey" IS NOT NULL
                    WINDOW pr AS (PARTITION BY "GitHubRepositoryKey", "GitHubPrNumber" ORDER BY "StartedAt" DESC, "Id" DESC)
                ) AS ranked
                WHERE "Id" <> "KeepId";

                -- D-8: open GitHub runs that intake walked without capturing a repository identity can
                -- no longer write (GH-56 S1), so they are closed. Demo rows (no pinned head) stay.
                INSERT INTO "_ReviewRunClosures" ("Id", "Status", "KeepId", "Reason")
                SELECT r."Id", r."Status", NULL, 'closed by migration: no repository identity was captured at intake'
                FROM "ReviewRuns" AS r
                JOIN "ReviewSubjects" AS s ON s."Id" = r."SubjectId"
                WHERE s."Host" = 'GitHub' AND s."ProviderRepositoryKey" IS NULL
                    AND r."Status" NOT IN ('Closed', 'Merged')
                    AND EXISTS (SELECT FROM "ReviewIterations" i WHERE i."RunId" = r."Id" AND i."HeadSha" IS NOT NULL);

                UPDATE "ReviewRuns" AS r
                SET "Status" = 'Closed', "Stage" = 'Done', "WaitingOn" = NULL, "UpdatedAt" = transaction_timestamp()
                FROM "_ReviewRunClosures" AS c WHERE r."Id" = c."Id";

                UPDATE "ReviewGates" AS g
                SET "Status" = 'Done', "DecidedAt" = transaction_timestamp(),
                    "Reasons" = array_append(g."Reasons", 'closed: ' || c."Reason")
                FROM "_ReviewRunClosures" AS c
                WHERE g."RunId" = c."Id" AND g."Status" <> 'Done';

                UPDATE "ReviewNodeExecutions" AS n
                SET "Status" = 'Skipped', "CompletedAt" = transaction_timestamp(),
                    "Outcome" = CASE WHEN n."Kind" = 'Agent' AND n."ItemKey" IS NOT NULL THEN 'superseded' ELSE n."Outcome" END,
                    "Summary" = concat_ws(E'\n', nullif(n."Summary", ''), 'closed: ' || c."Reason")
                FROM "_ReviewRunClosures" AS c
                WHERE n."RunId" = c."Id" AND n."Status" IN ('Pending', 'Running', 'Waiting');

                INSERT INTO "ReviewNodeExecutions"
                    ("Id", "RunId", "NodeId", "Iteration", "Sequence", "Kind", "Status", "Outcome",
                     "InputTokens", "OutputTokens", "CostUsd", "StartedAt", "CompletedAt", "Summary", "OutputJson")
                SELECT gen_random_uuid(), c."Id", 'review-run-close', 0,
                    coalesce((SELECT max(n."Sequence") FROM "ReviewNodeExecutions" n WHERE n."RunId" = c."Id"), 0) + 1,
                    'Completion', 'Succeeded', 'close', 0, 0, 0, transaction_timestamp(), transaction_timestamp(), c."Reason",
                    jsonb_strip_nulls(jsonb_build_object('actor', 'system:migration', 'reason', c."Reason",
                        'previousStatus', c."Status", 'closedAt', transaction_timestamp(), 'supersededByRunId', c."KeepId"))
                FROM "_ReviewRunClosures" AS c;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_OpenPullRequest",
                table: "ReviewRuns",
                columns: new[] { "GitHubRepositoryKey", "GitHubPrNumber" },
                unique: true,
                filter: "\"Status\" <> 'Closed' AND \"GitHubRepositoryKey\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Closed duplicate and legacy review runs cannot be reopened by a downgrade.");
        }
    }
}
