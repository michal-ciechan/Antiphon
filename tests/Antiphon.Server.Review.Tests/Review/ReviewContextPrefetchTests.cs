using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #275: the per-group prefetch. A group's evidence comes from groups with the same key (before a route, replica or split suffix);
/// the rules prefetch a file the group opened in an earlier iteration of the run or in MinPullRequests pull requests, never one it was
/// prefetched twice and never used; each group fills its own budget and count; Auto placement moves a file picked for most groups to the
/// shared section once. The recorder stores what each group did with its files, the map lowers a file groups ignore, and the run API
/// lists the prefetched files per group.
/// </summary>
[Category("Unit")]
public class ReviewContextPrefetchTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Current = Guid.NewGuid(), RunA = Guid.NewGuid(), RunB = Guid.NewGuid(), RunC = Guid.NewGuid();
    private static readonly ReviewContextMapSettings Map = new() { HalfLifeDays = 14, MinPullRequests = 2 };

    private static ReviewContextMapRead Read(Guid run, int pr, string group, string path, int daysAgo, int iteration = 1) =>
        new(run, iteration, group, "acme/widgets", pr, path, 1, 0, false, null, Now.AddDays(-daysAgo));

    private static ReviewContextMapPrefetch Outcome(Guid run, string group, string path, bool used, int daysAgo = 1) =>
        new(run, 1, group, "acme/widgets", 30, path, used, Now.AddDays(-daysAgo));

    private static ReviewContextPrefetchOptions Options(ReviewContextPrefetchPlacement placement = ReviewContextPrefetchPlacement.Auto,
        int budget = 12_000, int maxItems = 8) =>
        new(ReviewContextPrefetchMode.Rules, budget, 2, placement, 0.6, maxItems, 30, null);

    [Test]
    public void Group_keys_match_before_route_replica_and_split_suffixes()
    {
        ReviewContextPrefetchPlanner.BaseKey("security").ShouldBe("security");
        ReviewContextPrefetchPlanner.BaseKey("security@deep").ShouldBe("security");
        ReviewContextPrefetchPlanner.BaseKey("security-2").ShouldBe("security");
        ReviewContextPrefetchPlanner.BaseKey("security-replica-3").ShouldBe("security");
        ReviewContextPrefetchPlanner.BaseKey("high-risk").ShouldBe("high-risk", "a word after the last dash is part of the key");
    }

    [Test]
    public void Evidence_counts_distinct_pull_requests_per_group_this_runs_earlier_iterations_and_ignored_prefetches()
    {
        var reads = new[]
        {
            Read(RunA, 10, "security@deep", "src/Auth/Tokens.cs", 0),
            Read(RunB, 10, "security", "src/Auth/Tokens.cs", 0),
            Read(RunC, 11, "security-2", "src/Auth/Tokens.cs", 14),
            Read(RunA, 10, "deep", "src/Cache/Hydrator.cs", 0),
            Read(Current, 40, "deep", "src/Clock.cs", 0, iteration: 1),
            Read(Current, 40, "deep", "src/Later.cs", 0, iteration: 2),
        };
        var outcomes = new[]
        {
            Outcome(RunA, "deep", "src/Ignored.cs", false), Outcome(RunB, "deep", "src/Ignored.cs", false),
            Outcome(RunA, "security", "src/Auth/Tokens.cs", true),
        };

        var evidence = ReviewContextPrefetchPlanner.EvidenceOf(reads, outcomes, ["security", "deep"], Map, Current, 2, Now);

        var tokens = evidence["security"]["src/Auth/Tokens.cs"];
        (tokens.PullRequests, tokens.Runs, tokens.Prefetched, tokens.Used).ShouldBe((2, 3, 1, 1), "PR 10 twice counts once; the route and split groups are security's");
        tokens.Score.ShouldBe(1.5, 0.001, "PR 10 today (1) plus PR 11 a half-life ago (0.5)");
        evidence["security"].ShouldNotContainKey("src/Cache/Hydrator.cs", "another group's reads are not this group's evidence");
        evidence["deep"]["src/Clock.cs"].EarlierIteration.ShouldBe(1);
        evidence["deep"].ShouldNotContainKey("src/Later.cs", "this iteration's (and later) reads are not evidence");
        var ignored = evidence["deep"]["src/Ignored.cs"];
        (ignored.PullRequests, ignored.Prefetched, ignored.Ignored).ShouldBe((0, 2, 2), "a file prefetched and never opened is still evidence");

        ReviewContextPrefetchPlanner.ByRules(tokens, 2, out var why).ShouldBeTrue();
        why.ShouldContain("2 pull requests");
        ReviewContextPrefetchPlanner.ByRules(evidence["deep"]["src/Clock.cs"], 2, out why).ShouldBeTrue();
        why.ShouldBe("opened by this group in iteration 1 of this run");
        ReviewContextPrefetchPlanner.ByRules(ignored with { PullRequests = 5 }, 2, out why).ShouldBeFalse("prefetched twice and never used");
        why.ShouldContain("never used");
        ReviewContextPrefetchPlanner.ByRules(new ReviewContextPrefetchPlanner.Evidence("x.cs", 1, 1, 1, null, 0, 0), 2, out why).ShouldBeFalse();
        why.ShouldContain("1 of the 2 pull requests");
    }

    private static ReviewContextPrefetchPlanner.Proposal Proposal(string path, int chars, string by = ReviewContextPrefetchItem.ByRule,
        ReviewContextPlanDecision decision = ReviewContextPlanDecision.Full) =>
        new(path, ReviewFileClass.Production, decision, chars, null, by, $"evidence for {path}", new("x", 1, 2, 2, null, 0, 0));

    [Test]
    public void Each_group_fills_its_own_budget_and_count_and_auto_shares_a_file_picked_for_most_groups()
    {
        string[] groups = ["deep", "security", "style"];
        var proposals = new Dictionary<string, List<ReviewContextPrefetchPlanner.Proposal>>
        {
            ["deep"] = [Proposal("src/Common.cs", 4000), Proposal("src/Deep.cs", 4000), Proposal("src/Big.cs", 60_000)],
            ["security"] = [Proposal("src/Common.cs", 4000), Proposal("src/Auth.cs", 2000),
                Proposal("src/Named.cs", 2000, ReviewContextPrefetchItem.ByModel, ReviewContextPlanDecision.Summary)],
            ["style"] = [],
        };

        var (filled, shared) = ReviewContextPrefetchPlanner.Fill(groups, proposals, Options());

        shared.Select(s => s.Path).ShouldBe(["src/Common.cs"], "picked for 2 of 3 groups (60% of 3 rounds up to 2)");
        shared[0].Reason.ShouldContain("picked for 2 of 3 groups, shared");
        var deep = filled.Single(g => g.Group == "deep");
        deep.Items.Select(i => i.Path).ShouldBe(["src/Deep.cs"]);
        deep.SharedPaths.ShouldBe(["src/Common.cs"]);
        deep.Tokens.ShouldBe((4000 + "src/Common.cs".Length + 51) / 4 + (4000 + "src/Deep.cs".Length + 51) / 4,
            "a shared file still counts against the group that picked it");
        deep.Listed.Single().Path.ShouldBe("src/Big.cs");
        deep.Listed.Single().Reason.ShouldContain("over the group's prefetch budget (GroupTokenBudget 12000");
        var security = filled.Single(g => g.Group == "security");
        security.Items.Select(i => i.Path).ShouldBe(["src/Auth.cs"]);
        security.Listed.Single().Path.ShouldBe("src/Named.cs", "the model's summary is listed by name");
        filled.Single(g => g.Group == "style").Items.ShouldBeEmpty();

        var (grouped, none) = ReviewContextPrefetchPlanner.Fill(groups, proposals, Options(ReviewContextPrefetchPlacement.Group));
        none.ShouldBeEmpty();
        grouped.Single(g => g.Group == "deep").Items.Select(i => i.Path).ShouldBe(["src/Common.cs", "src/Deep.cs"]);

        var (_, all) = ReviewContextPrefetchPlanner.Fill(groups, proposals, Options(ReviewContextPrefetchPlacement.Shared));
        all.Select(s => s.Path).ShouldBe(["src/Auth.cs", "src/Common.cs", "src/Deep.cs"], "shared placement moves every picked file, in path order");

        var (counted, _) = ReviewContextPrefetchPlanner.Fill(groups, proposals, Options(ReviewContextPrefetchPlacement.Group, maxItems: 1));
        counted.Single(g => g.Group == "deep").Listed.Select(i => i.Path).ShouldBe(["src/Deep.cs", "src/Big.cs"]);
        counted.Single(g => g.Group == "deep").Listed[0].Reason.ShouldContain("MaxItemsPerGroup 1");

        var (single, singleShared) = ReviewContextPrefetchPlanner.Fill(["deep"], proposals, Options());
        singleShared.ShouldBeEmpty("one group keeps its files in its tail");
        single[0].Items.Count.ShouldBe(2);
    }

    [Test]
    [Arguments(ReviewContextPrefetchPlacement.Auto)]
    [Arguments(ReviewContextPrefetchPlacement.Shared)]
    public void Shared_files_must_fit_even_groups_that_did_not_pick_them(ReviewContextPrefetchPlacement placement)
    {
        var common = Proposal("src/Common.cs", 2400);
        var proposals = new Dictionary<string, List<ReviewContextPrefetchPlanner.Proposal>>
        {
            ["deep"] = [common], ["security"] = [common], ["style"] = [Proposal("src/Style.cs", 3000)],
        };

        var (groups, shared) = ReviewContextPrefetchPlanner.Fill(["deep", "security", "style"], proposals, Options(placement, budget: 1000));
        shared.ShouldBeEmpty();
        groups.Select(g => g.Items.Single().Path).ShouldBe(["src/Common.cs", "src/Common.cs", "src/Style.cs"]);

        proposals["style"] = [];
        (groups, shared) = ReviewContextPrefetchPlanner.Fill(["deep", "security", "style"], proposals, Options(placement, budget: 1000));
        shared.ShouldHaveSingleItem().Path.ShouldBe("src/Common.cs");
        var style = groups.Single(g => g.Group == "style");
        style.Tokens.ShouldBe(ReviewContextPrefetchPlanner.Tokens(common));
        style.SharedPaths.ShouldBeEmpty("only the groups that picked the file get credit for the pick");
    }

    [Test]
    public void Expected_and_measured_costs_follow_the_same_original_replica_and_shadow_packs()
    {
        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = Output() };
        ReviewGroup[] groups =
        [
            new("security", [], false, "deep", 100),
            new("alternate", [], false, "deep", 100) { OriginalGroupKey = "security" },
            new("shadow-style", [], false, "deep", 100) { Shadow = true },
            new("deep", [], false, "deep", 100),
        ];
        var packs = new PacksOutput("prefix", [new("security", "a", 2000), new("alternate", "b", 2000), new("shadow-style", "c", 2000)], 0, 0);
        var reviewers = groups.Select(g => new ReviewNodeExecution
        {
            ItemKey = g.Key,
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = new(0, 1200, 0, 1500, 0) }),
        }).ToArray();

        var metrics = ReviewContextMetrics.From(1, plan, groups, packs, reviewers, ReviewContextReadCapture.None);
        metrics.Groups.ShouldBe(3);
        metrics.PrefetchTokens.ShouldBe(2500L, "two 500-token tails and three 500-token shared copies");
        metrics.PrefetchCacheWriteTokens.ShouldBe(3600L);
        metrics.EstimatedPrefetchCacheWriteTokens.ShouldBe(2500L);
    }

    [Test]
    [Arguments(-1L)]
    [Arguments(long.MaxValue)]
    public void Invalid_or_overflowing_stored_write_counts_are_unavailable(long write)
    {
        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = Output() };
        static ReviewNodeExecution Reviewer(string group, long writes) => new()
        {
            ItemKey = group, PromptCacheWriteTokens = writes,
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = new(0, writes, 0, 1000, 0) }),
        };
        var metrics = ReviewContextMetrics.From(1, plan, [], null, [Reviewer("security", write), Reviewer("deep", 10)], ReviewContextReadCapture.None);
        metrics.PrefetchCacheWriteTokens.ShouldBeNull();
        metrics.EstimatedPrefetchCacheWriteTokens.ShouldBeNull();
        metrics.CacheWriteTokens.ShouldBeGreaterThanOrEqualTo(0L);
        metrics.Text().ShouldContain("cache writes unavailable");
    }

    private static ReviewContextPrefetchOutput Output()
    {
        var item = new ReviewContextPrefetchItem("src/Auth.cs", ReviewFileClass.Production, ReviewContextPlanDecision.Full, 500,
            ReviewContextPrefetchItem.ByRule, "opened by this group in 3 pull requests");
        var common = item with { Path = "src/Common.cs", Reason = "picked for 2 of 2 groups, shared" };
        return new ReviewContextPrefetchOutput("rules", "auto", 12_000, 2)
        {
            Groups =
            [
                new ReviewContextPrefetchGroup("security", 1000, [item]) { SharedPaths = ["src/Common.cs"] },
                new ReviewContextPrefetchGroup("deep", 500, []) { SharedPaths = ["src/Common.cs"] },
            ],
            Shared = [common],
        };
    }

    [Test]
    public void Collate_records_what_each_group_did_with_its_prefetched_files()
    {
        var plan = Output();
        plan.HeldFor("security-replica-2").ShouldBe(["src/Common.cs", "src/Auth.cs"], ignoreOrder: true);
        plan.HeldFor("deep").ShouldBe(["src/Common.cs"]);
        plan.ExpectedExtraTokens.ShouldBe(500 + 500 * 2);
        plan.Describe().ShouldBe("Prefetch (rules, auto): 2 files for 2 of 2 groups (1 in the shared section), +1.5k tokens");
        var reads = new List<ReviewContextRead>
        {
            new() { GroupKey = "security", Path = "src/Common.cs", Reads = 1, InPack = true },
            new() { GroupKey = "deep", Path = "src/Other.cs", Reads = 1 },
        };
        var cited = new Dictionary<string, HashSet<string>> { ["security"] = ["src/Auth.cs"], ["deep"] = [] };

        var rows = ReviewContextReadRecorder.Prefetches(Current, 2, "acme/widgets", Now, plan, ["deep", "security"], reads, cited);

        rows.Select(r => (r.GroupKey, r.Path, r.Placement, r.Opened, r.Cited, r.Used)).ShouldBe(
        [
            ("deep", "src/Common.cs", ReviewContextPrefetch.SharedPlacement, false, false, false),
            ("security", "src/Auth.cs", ReviewContextPrefetch.GroupPlacement, false, true, true),
            ("security", "src/Common.cs", ReviewContextPrefetch.SharedPlacement, true, false, true),
        ]);
        rows.ShouldAllBe(r => r.RunId == Current && r.Iteration == 2 && r.By == "rule" && r.Decision == "full" && r.Reason.Length > 0);
        ReviewContextReadRecorder.Prefetches(Current, 2, "acme/widgets", Now, null, ["deep"], reads, cited).ShouldBeEmpty();

        // The run API lists them per group, with a group that made no lookup.
        var api = ReviewContextLookupQuery.Build(Current, [], rows);
        api.Summary.Prefetched.ShouldBe(3);
        api.Summary.PrefetchUsed.ShouldBe(2);
        var iteration = api.Iterations.Single();
        iteration.Iteration.ShouldBe(2);
        iteration.Groups.Select(g => (g.Group, g.Prefetched.Count)).ShouldBe([("deep", 1), ("security", 2)]);
        iteration.Groups[0].Prefetched[0].Used.ShouldBeFalse();
    }

    [Test]
    public void Prefetch_cost_uses_measured_first_turn_writes_and_accounts_for_shared_hits_even_without_transcripts()
    {
        var plan = new ReviewContextPlanOutput("off", 0, 0, []) { Prefetch = Output() };
        ReviewGroup[] groups = [new("security@deep", [], false, "deep", 100), new("deep", [], false, "deep", 100)];
        static ReviewNodeExecution Reviewer(string group, int sequence, long write, long hit) => new()
        {
            ItemKey = group, Sequence = sequence, PromptCacheWriteTokens = write + 5000,
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = new(hit, write, 0, 2000, hit) }),
        };
        ReviewNodeExecution[] reviewers = [Reviewer("security@deep", 1, 77, 0), Reviewer("security@deep", 2, 1300, 2000), Reviewer("deep", 3, 300, 1600)];
        var metrics = ReviewContextMetrics.From(1, plan, groups, null, reviewers, ReviewContextReadCapture.None);
        (metrics.PrefetchTokens, metrics.CacheWriteTokens).ShouldBe((1500L, 16677L));
        var run = new ReviewRun { Nodes = [new() { Iteration = 1, OutputJson = ReviewWalk.ToJson(new CollateOutput([], [], []) { ContextMetrics = metrics }) }] };
        var recorded = ReviewContextMetrics.Of(run).ShouldHaveSingleItem();
        var json = JsonSerializer.SerializeToElement(recorded, ReviewWalk.Json);
        json.TryGetProperty("prefetchCacheWriteTokens", out var measured).ShouldBeTrue("include measured writes on the receiving packs");
        measured.GetInt64().ShouldBe(1600L, "latest first turns only");
        json.GetProperty("estimatedPrefetchCacheWriteTokens").GetInt64().ShouldBe(800L,
            "500 tail tokens on a full prefix hit, plus 300 written on a 400-token prefix miss");
        recorded.Text().ShouldContain("+1.5k tokens");
        recorded.Text().ShouldContain("1.6k");
        recorded.Text().ShouldContain("800");
        recorded.Text().ShouldContain("reads not recorded");
        recorded.Text().ShouldNotContain("0 used");
    }

    [Test]
    public void Tail_cost_excludes_other_groups_and_distinguishes_zero_writes_from_missing_usage()
    {
        var prefetch = Output();
        var plan = new ReviewContextPlanOutput("off", 0, 0, [])
        {
            Prefetch = prefetch with { Shared = [], Groups = [new("security", 500, prefetch.Groups[0].Items), new("deep", 0, [])] },
        };
        ReviewGroup[] groups = [new("security", [], false, "deep", 100), new("deep", [], false, "deep", 100)];
        var first = new ReviewNodeExecution { ItemKey = "security", PromptCacheWriteTokens = 2000 };
        var other = new ReviewNodeExecution { ItemKey = "deep", OutputJson = ReviewWalk.ToJson(new { prefixCache = new ReviewPrefixCacheUse(0, 900, 0, 800, 0) }) };
        ReviewContextMetrics Metrics() => ReviewContextMetrics.From(1, plan, groups, null, [first, other], new([], ["security"]));

        Metrics().Text().ShouldContain("cache writes unavailable");
        first.OutputJson = ReviewWalk.ToJson(new { prefixCache = new ReviewPrefixCacheUse(900, 0, 500, 800, 800) });
        var measured = JsonSerializer.SerializeToElement(Metrics(), ReviewWalk.Json);
        measured.GetProperty("prefetchCacheWriteTokens").GetInt64().ShouldBe(0);
        measured.GetProperty("estimatedPrefetchCacheWriteTokens").GetInt64().ShouldBe(0);
        first.OutputJson = ReviewWalk.ToJson(new { prefixCache = new ReviewPrefixCacheUse(900, 85, 500, 800, 800) });
        measured = JsonSerializer.SerializeToElement(Metrics(), ReviewWalk.Json);
        measured.GetProperty("prefetchCacheWriteTokens").GetInt64().ShouldBe(85);
        measured.GetProperty("estimatedPrefetchCacheWriteTokens").GetInt64().ShouldBe(85);
    }

    [Test]
    public void The_map_lowers_a_file_its_groups_were_prefetched_and_ignored()
    {
        var reads = new[] { Read(RunA, 10, "deep", "src/Kept.cs", 0), Read(RunB, 11, "deep", "src/Kept.cs", 0),
            Read(RunA, 10, "deep", "src/Dropped.cs", 0), Read(RunB, 11, "deep", "src/Dropped.cs", 0) };
        var outcomes = new[] { Outcome(RunC, "deep", "src/Dropped.cs", false, 0), Outcome(RunC, "deep", "src/Kept.cs", true, 0) };

        var items = ReviewContextMap.Items(reads, [], [], Map, Now, outcomes).Where(i => i.Kind == ReviewContextMap.File).ToList();

        items.Select(i => i.Key).ShouldBe(["src/Kept.cs", "src/Dropped.cs"]);
        var dropped = items[1];
        (dropped.Prefetched, dropped.PrefetchUsed).ShouldBe((1, 0));
        dropped.Score.ShouldBe(1.0, 0.001, "two pull requests today (2) over one plus one ignored prefetch today (2)");
        (items[0].Score, items[0].Prefetched, items[0].PrefetchUsed).ShouldBe((2.0, 1, 1));
    }

    [Test]
    public void Settings_and_variant_values_are_checked_and_a_variant_wins_over_the_instance()
    {
        var settings = new ReviewContextPlanSettings
        {
            Prefetch = new ReviewContextPrefetchSettings { Mode = ReviewContextPrefetchMode.Rules, GroupTokenBudget = 5000, Chain = " fast " },
        };
        var effective = ReviewContextPrefetchOptions.Effective(new ReviewRunOverrides
        {
            ContextPrefetchMode = "model", ContextPrefetchGroupTokens = 9000, ContextPrefetchPlacement = "shared", ContextPrefetchMinPullRequests = 3,
        }, settings);
        effective.ShouldBe(new ReviewContextPrefetchOptions(ReviewContextPrefetchMode.Model, 9000, 3, ReviewContextPrefetchPlacement.Shared, 0.6, 8, 30,
            "fast"));
        ReviewContextPrefetchOptions.Effective(null, settings).Mode.ShouldBe(ReviewContextPrefetchMode.Rules);
        new ReviewRunOverrides { ContextPrefetchMode = "rules" }.IsEmpty.ShouldBeFalse();

        new ReviewContextPrefetchSettings().Problems("Review:ContextPlan:Prefetch").ShouldBeEmpty();
        new ReviewContextPrefetchSettings { GroupTokenBudget = 10, SharedGroupShare = 0, ModelCandidates = 61, MinPullRequests = 0 }
            .Problems("Review:ContextPlan:Prefetch").ShouldBe(
            [
                "Review:ContextPlan:Prefetch:GroupTokenBudget must be between 1000 and 200000.",
                "Review:ContextPlan:Prefetch:MinPullRequests must be between 1 and 100.",
                "Review:ContextPlan:Prefetch:SharedGroupShare must be more than 0 and at most 1.",
                "Review:ContextPlan:Prefetch:ModelCandidates must be between 0 and 60.",
            ]);
        new ReviewContextPlanSettingsValidator().Validate(null, new ReviewContextPlanSettings
        {
            Prefetch = new ReviewContextPrefetchSettings { MaxItemsPerGroup = 0 },
        }).Failures!.ShouldContain("Review:ContextPlan:Prefetch:MaxItemsPerGroup must be between 1 and 50.");
    }
}
