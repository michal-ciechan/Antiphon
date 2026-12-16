using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #303: cap notices after the migration. A cap opens one notice per window (its review.cap.reached event once), later refusals
/// count on it, a restart (a new context) does not open it again, a warning and the next day are notices of their own; the PRs a
/// budget skipped come from its refused decisions; closing a reached notice sends review.cap.reset with them.
/// </summary>
[Category("Integration")]
public sealed class ReviewCapNoticeSchemaTests
{
    [Test]
    public async Task Migrated_cap_notices_open_once_per_window_count_refusals_and_reset_with_the_skipped_prs()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(isolated.ConnectionString);
        await using var db = new AppDbContext(options);
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261216164858_AddReviewCapNotices");
        var kafka = Options.Create(new ReviewKafkaEventSettings { Enabled = true });
        var store = new ReviewCapNoticeStore(db, kafka);
        var at = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        ReviewCapHit Hit(int pr, string window = "2026-12-16", string ev = ReviewCapNotice.Reached, string threshold = "") =>
            new("runs", "Team", "acme/platform", "acme/platform", ev, threshold, window, at.Date, at.Date.AddDays(1), 500m, 500m, at)
            {
                Repo = "acme/widgets", Pr = pr, Blocked = ev == ReviewCapNotice.Reached,
            };

        var first = (await store.OpenAsync(Hit(12), default)).ShouldNotBeNull();
        (await store.OpenAsync(Hit(13), default)).ShouldBeNull("one reached notice per scope and day");
        await using (var restarted = new AppDbContext(options))
            (await new ReviewCapNoticeStore(restarted, kafka).OpenAsync(Hit(14), default)).ShouldBeNull("a restart does not open it again");
        var open = (await store.OpenNoticesAsync(default)).ShouldHaveSingleItem();
        (open.Blocked, open.FirstRepo, open.FirstPr, open.Limit).ShouldBe((3, "acme/widgets", (int?)12, (decimal?)500m));
        (await store.OpenAsync(Hit(15, ev: ReviewCapNotice.Warning, threshold: "80%"), default)).ShouldNotBeNull("a warning is its own notice");
        (await store.OpenAsync(Hit(16, ev: ReviewCapNotice.Warning, threshold: "80%"), default)).ShouldBeNull();
        (await store.OpenAsync(Hit(16, window: "2026-12-17"), default)).ShouldNotBeNull("the next day is a new window");

        var events = await db.ReviewOutboxEvents.AsNoTracking().Where(e => e.Type.StartsWith("review.cap.")).OrderBy(e => e.Sequence).ToListAsync();
        events.Select(e => e.Type).Order().ShouldBe(["review.cap.reached", "review.cap.reached", "review.cap.warning"]);
        events.ShouldAllBe(e => e.PartitionKey == "cap:Team:acme/platform");
        using (var reached = JsonDocument.Parse(events.First(e => e.Type == "review.cap.reached" && e.Data.Contains(first.Id.ToString())).Data))
        {
            var root = reached.RootElement;
            (root.GetProperty("capKind").GetString(), root.GetProperty("limit").GetDecimal(), root.GetProperty("used").GetDecimal())
                .ShouldBe(("runs", 500m, 500m));
            root.GetProperty("resetsAt").GetDateTime().ShouldBe(new DateTime(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc));
            root.GetProperty("window").GetProperty("day").GetString().ShouldBe("2026-12-16");
            root.GetProperty("firstBlocked").GetProperty("pr").GetInt32().ShouldBe(12);
            root.GetProperty("threshold").ValueKind.ShouldBe(JsonValueKind.Null);
        }

        // The PRs the team budget refused that day (PR 12 on two heads is one PR; another scope's refusal is not this one's).
        async Task Refused(int pr, string head, string scope, int minutes)
        {
            var decision = JsonSerializer.Serialize(new { decidingScope = scope, decidingKey = "acme/platform", repo = "acme/widgets" });
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_trigger_override_decision (id, created_at, repository_id, pr, head_sha, result, audit_key, decision)
                VALUES ({Guid.NewGuid()}, {new DateTimeOffset(at.AddMinutes(minutes))}, 'repo-1', {pr}, {head}, 'Ignore', 'daily-budget:2026-12-16',
                    CAST({decision} AS jsonb))
                """);
        }
        await Refused(12, "head-a", "Team", 1);
        await Refused(12, "head-b", "Team", 2);
        await Refused(13, "head-a", "Team", 3);
        await Refused(14, "head-a", "Org", 4);
        var skipped = await store.SkippedAsync("Team", "acme/platform", new DateOnly(2026, 12, 16), default);
        skipped.Select(s => (s.Repo, s.Pr, s.HeadSha)).ShouldBe([("acme/widgets", 12, "head-b"), ("acme/widgets", 13, "head-a")]);

        await store.CloseAsync(first.Id, at.AddDays(1), new ReviewCapReset(skipped, at.AddDays(1)), default);
        var reset = await db.ReviewOutboxEvents.AsNoTracking().SingleAsync(e => e.Type == "review.cap.reset");
        using (var data = JsonDocument.Parse(reset.Data))
        {
            (data.RootElement.GetProperty("skipped").GetInt32(), data.RootElement.GetProperty("blocked").GetInt32()).ShouldBe((2, 3));
            data.RootElement.GetProperty("skippedPrs").EnumerateArray().Select(p => p.GetProperty("pr").GetInt32()).ShouldBe([12, 13]);
        }
        (await store.OpenNoticesAsync(default)).Select(n => n.Id).ShouldNotContain(first.Id);
        (await store.OpenAsync(Hit(17), default)).ShouldNotBeNull("a closed notice frees its window");

        await store.MarkNotifiedAsync(open.Id, at, default);
        (await store.FindAsync(open.Id, default))!.NotifiedAt.ShouldBe(at);
    }
}
