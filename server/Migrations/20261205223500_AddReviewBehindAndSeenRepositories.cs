using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    public partial class AddReviewBehindAndSeenRepositories : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "behind_head_sha",
                table: "ReviewRuns",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "behind_since",
                table: "ReviewRuns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                CREATE TABLE review_repository_event_bucket (
                    repository_id text NOT NULL REFERENCES review_repository(repository_id) ON DELETE CASCADE,
                    bucket timestamptz NOT NULL,
                    pr_events int NOT NULL,
                    PRIMARY KEY (repository_id, bucket)
                );
                CREATE INDEX ix_review_repository_event_bucket_bucket ON review_repository_event_bucket (bucket);
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM review_repository_event_bucket)
                        OR EXISTS (SELECT 1 FROM "ReviewRuns" WHERE behind_head_sha IS NOT NULL OR behind_since IS NOT NULL)
                    THEN
                        RAISE EXCEPTION 'Downgrading would discard review trigger activity and behind state';
                    END IF;
                END $$;
                DROP TABLE review_repository_event_bucket;
                """);
            migrationBuilder.DropColumn(name: "behind_head_sha", table: "ReviewRuns");
            migrationBuilder.DropColumn(name: "behind_since", table: "ReviewRuns");
        }
    }
}
