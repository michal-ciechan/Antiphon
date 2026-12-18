using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static readonly DateTime StatsSlot = new(2025, 12, 15, 9, 0, 0, DateTimeKind.Utc);

    // Its own repository name: a seeded subject with a repository key makes every keyless run of that name in this shared host look like
    // a reused name, so while these seeds existed the deck tests' acme/widgets runs would be left out of their decks.
    private const string StatsRepo = "acme/stats-2556";

    private static ReviewRun StatsRun(int pr, string? layer, params string[] owners)
    {
        var started = StatsSlot.AddHours(-12);
        return new()
        {
            Id = Guid.NewGuid(), StartedAt = started, UpdatedAt = started, CostUsd = pr, Status = ReviewRunStatus.Closed,
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = StatsRepo, ProviderRepositoryKey = "github|2556",
                PrNumber = pr, AuthorLogin = "stats-ari", OwnerTeams = [.. owners], CreatedAt = started,
            },
            ConfigBundles = layer is null ? null : ReviewConfigBundleStamp.Of([], layer, [], []).ToJson(),
        };
    }

    private static async Task<ReviewStatsDto> StatsPageAsync(HttpClient client, string path, int days = 7) =>
        (await client.GetFromJsonAsync<ReviewStatsDto>($"/api/review-stats/{path}?since={ReviewStats.Iso(StatsSlot.AddDays(-days))}&until={ReviewStats.Iso(StatsSlot)}"))!;

    // The shared host keeps review data between tests. Only this test's seeds are tracked in its seeding scope.
    private static async Task RemoveStatsSeedsAsync(AppDbContext db)
    {
        db.ReviewPolicyLayers.RemoveRange(db.ReviewPolicyLayers.Local.ToList());
        db.ReviewRuns.RemoveRange(db.ReviewRuns.Local.ToList());
        db.ReviewSubjects.RemoveRange(db.ReviewSubjects.Local.ToList());
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task C2556_linked_pages_use_the_effective_daily_or_weekly_cap_and_layer_wait_threshold()
    {
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var policy = scope.ServiceProvider.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        db.ReviewRuns.Add(StatsRun(4, null, "acme/billed"));
        db.ReviewPolicyLayers.Add(new ReviewPolicyLayer
        {
            Scope = "team", Key = "acme/billed", UpdatedAt = StatsSlot,
            PolicyJson = """{"statsDigests":{"team":{"daily":{"costCapUsd":0},"waitingHours":3}}}""",
        });
        await db.SaveChangesAsync();
        policy.StatsDigests = new()
        {
            Team = new() { Daily = new() { CostCapUsd = 25 }, Weekly = new() { CostCapUsd = 10 } },
            Personal = new() { Daily = new() { CostCapUsd = 8 }, Weekly = new() { CostCapUsd = 0 } },
        };
        try
        {
            var day = await StatsPageAsync(client, "teams/acme/billed", 1);
            var week = await StatsPageAsync(client, "teams/acme/billed");
            var mine = await StatsPageAsync(client, "people/stats-ari", 1);
            var myWeek = await StatsPageAsync(client, "people/stats-ari");
            var other = await StatsPageAsync(client, "teams/acme/billed", 30);
            (day.Current.Cost.CapUsd, day.Current.Cost.CapShare, day.Current.Speed.WaitingHours, day.Previous.Cost.CapUsd)
                .ShouldBe(((decimal?)0, (double?)null, 3d, (decimal?)0));
            (week.Current.Cost.CapUsd, week.Current.Cost.CapShare, mine.Current.Cost.CapUsd, mine.Current.Cost.CapShare)
                .ShouldBe(((decimal?)10, (double?)0.4, (decimal?)8, (double?)0.5));
            myWeek.Current.Cost.CapUsd.ShouldBe(0m);
            other.Current.Cost.CapUsd.ShouldBeNull();
        }
        finally
        {
            policy.StatsDigests = null;
            await RemoveStatsSeedsAsync(db);
        }
    }

    [Test]
    public async Task C2556_daily_digests_reach_each_distinct_owner_and_resolved_layer_and_old_gate_team()
    {
        using var client = factory.CreateClient();
        await factory.Services.GetServices<IHostedService>().OfType<ReviewStatsDigestScheduler>().Single().StopAsync(CancellationToken.None);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var policy = scope.ServiceProvider.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var shared = StatsRun(1, "acme/layer", "acme/owners", "acme/second");
        var overlap = StatsRun(2, "acme/layer", "@Acme/Layer");
        var layerOnly = StatsRun(3, "acme/layer");
        var stored = StatsRun(4, null);
        stored.EffectivePolicy = """{"layers":[{"layer":"team","key":"acme/policy","applied":true}]}""";
        var old = StatsRun(5, "acme/fallback");
        old.StartedAt = StatsSlot.AddDays(-20);
        old.Gates = [new() { Kind = ReviewGateKind.ReviewGate, TeamKey = "acme/gates", OpenedAt = old.StartedAt },
            new() { Kind = ReviewGateKind.ApprovalGate, OpenedAt = old.StartedAt }];
        var dry = StatsRun(6, "acme/dry");
        dry.DryRun = true;
        db.ReviewRuns.AddRange(shared, overlap, layerOnly, stored, old, dry);
        await db.SaveChangesAsync();
        policy.StatsDigests = new()
        {
            Team = new() { Daily = new() { Times = ["09:00"], Days = "Daily" }, Weekly = new() { Enabled = false }, Channel = "slack:CDAILY" },
        };
        try
        {
            var mark = factory.Messaging.SentReplies.Count;
            var ticks = await StatsTickAsync(StatsSlot.AddMinutes(1));
            ticks.Where(t => t.Period == ReviewStats.Daily && t.Outcome == "sent").Select(t => t.Target).Order().ShouldBe(
                ["acme/fallback", "acme/gates", "acme/layer", "acme/owners", "acme/policy", "acme/second"]);
            var messages = factory.Messaging.SentReplies.Skip(mark).Where(m => m.ConversationId == "CDAILY").Select(m => m.Text).ToList();
            messages.Count.ShouldBe(6);
            messages.Single(m => m.Contains("for acme/layer,")).ShouldContain("3 PRs (+3) reviewed");
            messages.Single(m => m.Contains("for acme/gates,")).ShouldContain("1 PR waiting");
            var layer = await StatsPageAsync(client, "teams/acme/layer", 1);
            var owner = await StatsPageAsync(client, "teams/acme/owners", 1);
            var other = await StatsPageAsync(client, "teams/acme/second", 1);
            (layer.Current.Volume.PullRequests, layer.Current.Cost.CostUsd, owner.Current.Cost.CostUsd, other.Current.Cost.CostUsd)
                .ShouldBe((3, 6m, 1m, 1m));
            var costs = await GetJsonAsync(client, $"/api/review-costs/teams?teamBy=owner&since={ReviewStats.Iso(StatsSlot.AddDays(-1))}");
            var rows = costs.GetProperty("rows").EnumerateArray().ToList();
            rows.Single(r => r.GetProperty("key").GetString() == "@Acme/Layer").GetProperty("costUsd").GetDecimal().ShouldBe(2m);
            rows.ShouldNotContain(r => r.GetProperty("key").GetString() == "acme/second");
        }
        finally
        {
            policy.StatsDigests = null;
            await RemoveStatsSeedsAsync(db);
        }
    }

    [Test]
    public async Task C2556_bot_approval_requires_a_posted_or_confirmed_head_and_a_human_approval_wins()
    {
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        ReviewRun Approval(int pr, string summary, string? outcome = null)
        {
            var run = StatsRun(pr, null, "acme/votes");
            var output = """{"approvedSha":"aaaaaaa","by":"antiphon[bot]","notChecked":[]}""";
            if (outcome is not null)
                output = JsonSerializer.Serialize(new { approvedSha = "aaaaaaa", by = "antiphon[bot]", notChecked = Array.Empty<string>(), botApproval = outcome });
            run.Nodes = [new()
            {
                Kind = ReviewNodeKind.Code, NodeId = "bot-approve", Status = ReviewNodeStatus.Succeeded, Iteration = 1,
                Summary = summary, OutputJson = output, StartedAt = run.StartedAt, CompletedAt = run.StartedAt.AddHours(1),
            }];
            return run;
        }

        var posted = Approval(1, "Approved aaaaaaa; not checked: ci-green");
        var existing = Approval(2, "Approved: already approved at aaaaaaa by the bot; no second approval posted");
        var unsupported = Approval(3, "Approved aaaaaaa (the code host takes no approvals); not checked: ci-green");
        var human = Approval(4, "Approved aaaaaaa");
        human.Gates = [new() { Kind = ReviewGateKind.ApprovalGate, Decision = ReviewGateDecision.Approve, DecidedBy = "lee",
            OpenedAt = human.StartedAt, DecidedAt = human.StartedAt.AddHours(3) }];
        var failed = Approval(5, "Approved aaaaaaa", "posted");
        failed.Nodes.Single().Status = ReviewNodeStatus.Failed;
        db.ReviewRuns.AddRange(posted, existing, unsupported, human, failed, Approval(6, "Localized", "posted"),
            Approval(7, "Localized", "existing"), Approval(8, "Approved aaaaaaa", "unsupported"));
        await db.SaveChangesAsync();
        try
        {
            var data = await new ReviewStatsStore(db).LoadAsync(ReviewRunScope.Instance, [posted.Id, existing.Id, unsupported.Id, failed.Id],
                StatsSlot.AddDays(-1), StatsSlot, CancellationToken.None);
            data.Runs.Where(r => r.BotApprovedAt != null).Select(r => r.RunId).ShouldBe([posted.Id, existing.Id]);
            var volume = (await StatsPageAsync(client, "teams/acme/votes")).Current.Volume;
            (volume.Approved, volume.ApprovedByBot, volume.ApprovedByPeople, volume.BotApprovalShare).ShouldBe((5, 4, 1, 0.8));
        }
        finally
        {
            await RemoveStatsSeedsAsync(db);
        }
    }
}
