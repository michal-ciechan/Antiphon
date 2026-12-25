using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #181: after the migration the prompt change request table exists with its columns (the request, the agent's proposal, the patch,
/// the final prompt before and after, the guard, the pull request) and its indexes; a request round-trips through AppDbContext and is found
/// by its run and by its repo, newest first, and its preview context is stored as jsonb.
/// </summary>
[Category("Integration")]
public sealed class ReviewPromptChangeRequestSchemaTests
{
    [Test]
    public async Task Migrated_prompt_change_request_table_round_trips_a_proposal_and_its_pull_request()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207024951_AddReviewPromptChangeRequests");

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'ReviewPromptChangeRequests'
            """).ToListAsync();
        columns.ShouldContain("Request:character varying:NO");
        columns.ShouldContain("Status:character varying:NO");
        columns.ShouldContain("PatchText:text:YES");
        columns.ShouldContain("PromptDiff:text:YES");
        columns.ShouldContain("PreviewJson:jsonb:YES");
        columns.ShouldContain("Guard:character varying:YES");
        columns.ShouldContain("PullRequestNumber:integer:YES");
        columns.ShouldContain("CostUsd:numeric:NO");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'ReviewPromptChangeRequests'
            """).ToListAsync();
        indexes.ShouldContain("IX_ReviewPromptChangeRequests_Repo_CreatedAt");
        indexes.ShouldContain("IX_ReviewPromptChangeRequests_RunId");

        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var runId = Guid.NewGuid();
        var opened = new ReviewPromptChangeRequest
        {
            Id = Guid.NewGuid(), RunId = runId, Host = ReviewHost.GitHub, Repo = "acme/widgets", Target = "reviewer-brief", Anchor = "do-not-flag",
            PromptKey = "reviewer/correctness", Request = "ignore test-only secrets in fixtures", RequestedBy = "dana", Status = "opened",
            LayerKind = "repo", Layer = "repo@eeeeeeeeeeee", LayerRepo = "acme/widgets", FilePath = ".antiphon/review/prompts/request-1.patch.md",
            Why = "a rule about this repo", Summary = "fixtures", PatchText = "---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Fixtures.\n",
            BeforePrompt = "before", AfterPrompt = "after", PromptDiff = "+- Fixtures.", Model = "claude", CostUsd = 0.012345m,
            PreviewJson = """{"preview":{"repo":"acme/widgets","prNumber":7},"groups":null}""", PullRequestNumber = 42,
            PullRequestUrl = "https://github.com/acme/widgets/pull/42", Branch = "antiphon/prompt-change-1", ConfirmedBy = "dana", CreatedAt = now,
            UpdatedAt = now.AddMinutes(5), ConfirmedAt = now.AddMinutes(5),
        };
        var refused = new ReviewPromptChangeRequest
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", Target = "reviewer-brief", Anchor = "answer-format", Request = "answer in JSON",
            RequestedBy = "dana", Status = "refused", Guard = "lockAnchors answer-format (built in) (set by built-in)", CreatedAt = now.AddHours(1),
            UpdatedAt = now.AddHours(1),
        };
        db.ReviewPromptChangeRequests.AddRange(opened, refused);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var read = await db.ReviewPromptChangeRequests.SingleAsync(r => r.RunId == runId);
        (read.Status, read.PullRequestNumber, read.CostUsd, read.Host, read.PatchText).ShouldBe(("opened", 42, 0.012345m, ReviewHost.GitHub, opened.PatchText));
        (await db.ReviewPromptChangeRequests.Where(r => r.Repo == "acme/widgets").OrderByDescending(r => r.CreatedAt).Select(r => r.Status).ToListAsync())
            .ShouldBe(["refused", "opened"]);
        (await db.Database.SqlQuery<string>($"""
            SELECT "PreviewJson" -> 'preview' ->> 'repo' AS "Value" FROM "ReviewPromptChangeRequests" WHERE "Id" = {opened.Id}
            """).SingleAsync()).ShouldBe("acme/widgets");
    }
}
