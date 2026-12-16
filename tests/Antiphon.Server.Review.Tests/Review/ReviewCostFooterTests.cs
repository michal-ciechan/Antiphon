using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Markdig;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #233: the ShowCost footer is one visible headline, then a collapsed <c>&lt;details&gt;</c> block with one bullet per round
/// (newest first, each reviewer group's prefix hit under its round) and a run-totals bullet. A long run leaves its oldest rounds out
/// first so the summary fits the code host's comment limit; the run page gets the same parts with every round. The one-round snapshot
/// is in <see cref="ReviewReviewerActivityTests"/>.
/// </summary>
[Category("Unit")]
public class ReviewCostFooterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string PublicBaseUrl = "https://antiphon.test";
    private const int GitHubCommentLimit = 65_536;

    /// <summary>
    /// The many-round snapshot. Round 1 reviewed security and design (design took 25 turns, so it is called out) and waited on the
    /// author; round 2 reviewed security again (an api-equivalent cost) and waited at a gate; round 3 took security from the model
    /// cache in iteration 3 and verified in iteration 4.
    /// </summary>
    [Test]
    public void A_many_round_footer_has_one_headline_then_a_collapsed_bullet_per_round_newest_first_and_the_run_totals()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = ManyRounds(policy, out var design);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);

        var footer = ReviewRunUsage.FooterFor(walk, policy, "publish").ShouldNotBeNull();

        footer.ShouldBe($"""
            Cost up to publish: &#36;1.10 (&#36;0.90 actual, &#36;0.20 estimated) · 3 rounds · 4 model calls · work 2m40s · waited 1h57m (author 58m50s, people 59m00s) · [run](<{url}>)

            <details><summary>Cost and cache details</summary>

            - Round 3 · &#36;0.10 · 1 model call · work 50s
            - Round 2 · &#36;0.20 · 1 model call · prefix hit: security 15.1k/15.1k · reviewers: 8 turns, 6 tool calls · work 50s · waited 59m00s on a person
            - Round 1 · &#36;0.80 · 2 model calls · prefix hit: security 0/15.1k, design 12.6k/15.1k · reviewers: 37 turns, 40 tool calls · work 1m00s · waited 58m50s on author
              - design took 25 turns and 30 tool calls · [transcript](<{url}/executions/{design.Id:D}/transcript>)
            - Run totals · &#36;0.90 actual · &#36;0.20 estimated · 4 model calls · models: claude&#45;x, verify&#45;x · reviewers: 3 calls, 45 turns, 46 tool calls (Read 30, Grep 16) · model time 2m10s · 3h00m since start

            </details>
            """.ReplaceLineEndings("\n"));
        footer.Split('\n')[0].Replace($" · [run](<{url}>)", "").Length.ShouldBeLessThan(160, "the visible line stays short");
        footer.ShouldNotContain("(iteration", Case.Sensitive, "every reviewer group entry sits under its round");

        var html = Markdown.ToHtml(footer);
        html.ShouldContain("<details><summary>Cost and cache details</summary>");
        var block = html[html.IndexOf("<details>", StringComparison.Ordinal)..html.IndexOf("</details>", StringComparison.Ordinal)];
        Regex.Matches(block, "<li>Round ").Count.ShouldBe(3, "the round bullets render as a list inside the collapsed block");
        block.ShouldContain("<li>Run totals · ");
        html.IndexOf("Cost up to publish", StringComparison.Ordinal).ShouldBeLessThan(html.IndexOf("<details>", StringComparison.Ordinal));

        var nl = Environment.NewLine;
        Render(walk).ShouldEndWith($"{nl}{nl}{footer.ReplaceLineEndings(nl)}{nl}", Case.Sensitive, "the default summary ends with it");
        ReviewDecideSteps.ApprovalBody(3, [], null, ReviewRunUsage.FooterFor(walk, policy, "approval"))
            .ShouldEndWith(footer.Replace("Cost up to publish", "Cost up to approval"), Case.Sensitive, "the approval has the same layout");
    }

    /// <summary>The run page gets the same headline, bullets and totals, with no run link, relative transcript links and no round left out.</summary>
    [Test]
    public void The_run_page_footer_has_the_same_parts_without_the_run_link()
    {
        var walk = ManyRounds(new ReviewPolicySettings(), out var design);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var posted = ReviewRunUsage.From(walk).FooterParts(ReviewCostDisplay.For(new ReviewPolicySettings()), "publish", 3, url, url, "\n",
            ReviewRunUsage.MaxFooterCharacters);

        var page = ReviewRunUsage.RunPageFooter(walk.Run, walk.Workflow, Now.UtcDateTime, new ReviewPolicySettings());

        page.Headline.ShouldBe("Cost: &#36;1.10 (&#36;0.90 actual, &#36;0.20 estimated) · 3 rounds · 4 model calls · work 2m40s · waited 1h57m (author 58m50s, people 59m00s)",
            "whatever ShowCost is (off here)");
        page.Rounds.Count.ShouldBe(3);
        page.Rounds[2].ShouldEndWith($"  - design took 25 turns and 30 tool calls · [transcript](</reviews/{walk.Run.Id:D}/executions/{design.Id:D}/transcript>)");
        page.Rounds.Take(2).ShouldBe(posted.Rounds.Take(2));
        page.Totals.ShouldBe(posted.Totals);
        page.EarlierRounds.ShouldBeNull();
    }

    /// <summary>
    /// A ten-round run with a few reviewer groups fits whole. With sixty groups a round its bullets pass the footer's cap, so the oldest
    /// rounds are left out for one "earlier rounds" bullet: the newest round and the totals stay, the footer stays under the cap and the
    /// whole summary under GitHub's comment limit. The run page keeps every round.
    /// </summary>
    [Test]
    public void A_ten_round_footer_fits_and_past_the_cap_leaves_out_the_oldest_rounds_first()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var few = TenRounds(policy, groups: 4);
        var whole = ReviewRunUsage.FooterFor(few, policy, "publish").ShouldNotBeNull();
        Enumerable.Range(1, 10).ShouldAllBe(round => whole.Contains($"\n- Round {round} · "));
        whole.ShouldNotContain("earlier round");
        Render(few).Length.ShouldBeLessThan(GitHubCommentLimit);

        var many = TenRounds(policy, groups: 60);
        var url = ReviewRunUrl.Create(PublicBaseUrl, many.Run.Id);
        var footer = ReviewRunUsage.FooterFor(many, policy, "publish").ShouldNotBeNull();

        footer.Length.ShouldBeLessThanOrEqualTo(ReviewRunUsage.MaxFooterCharacters);
        var kept = Enumerable.Range(1, 10).Where(round => footer.Contains($"\n- Round {round} · ")).ToList();
        kept.ShouldContain(10, "the newest round always stays");
        kept.ShouldNotContain(1, "the oldest round goes first");
        kept.ShouldBe(Enumerable.Range(11 - kept.Count, kept.Count).ToList(), "only the oldest rounds are left out");
        var earlier = 10 - kept.Count;
        footer.ShouldContain($"\n- {earlier} earlier rounds in the [run page](<{url}>)\n- Run totals · ");
        footer.ShouldEndWith(" since start\n\n</details>");
        footer.IndexOf("- Round 10 · ", StringComparison.Ordinal).ShouldBeLessThan(footer.IndexOf($"- Round {11 - kept.Count} · ", StringComparison.Ordinal));

        var body = Render(many);
        body.Length.ShouldBeLessThan(GitHubCommentLimit, "the summary comment fits the code host's limit");
        body.ShouldContain(footer.ReplaceLineEndings(Environment.NewLine));

        var page = ReviewRunUsage.RunPageFooter(many.Run, many.Workflow, Now.UtcDateTime, policy);
        (page.Rounds.Count, page.EarlierRounds).ShouldBe((10, null), "the run page leaves no round out");
    }

    /// <summary>The fix check is its own list above the footer, one line per finding.</summary>
    [Test]
    public void Fix_check_verdicts_are_a_list_of_their_own_one_line_per_finding_above_the_footer()
    {
        var report = new FixVerifyReport("diff", null, "1111111", "2222222",
        [
            new FixVerdict("F8", FixVerifyVerdicts.Unverified, 0.7, null, null, false, null, null, null, null) { Leaning = FixVerifyVerdicts.Fixed },
            new FixVerdict("F9", FixVerifyVerdicts.Fixed, 0.95, null, null, false, "3333333333", "src/A.cs:4", null, null),
            new FixVerdict("F10", FixVerifyVerdicts.Untouched, null, null, null, false, null, null, null, null),
        ]);

        var section = ReviewFixVerifySteps.SummarySection(report).ShouldNotBeNull();

        section.ShouldBe("**Fix check**\n- F8 not verified (leans fixed, p=0.70), still open\n- F9 fixed in `3333333` at `src/A.cs:4`");
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = ManyRounds(policy, out _);
        var node = walk.Workflow.Node("publish")!;
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, FilePath = "path", Title = "kept" };
        var nl = Environment.NewLine;
        var body = ReviewSummaryRenderer.Render(walk, node, null, null, [finding], [], 0, null, false, fixCheck: section).Body;
        body.ShouldContain($"{nl}{nl}**Fix check**{nl}- F8 not verified (leans fixed, p=0.70), still open{nl}- F9 fixed in `3333333` at `src/A.cs:4`{nl}{nl}Cost up to publish: ");
    }

    private static string Render(ReviewWalk walk)
    {
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, FilePath = "path", Title = "kept" };
        return ReviewSummaryRenderer.Render(walk, walk.Workflow.Node("publish")!, null, null, [finding], [], 0, null, false).Body;
    }

    private static DateTime At(int hour, int minute, int second) => new(2026, 12, 7, hour, minute, second, DateTimeKind.Utc);

    private static ReviewWalk ManyRounds(ReviewPolicySettings policy, out ReviewNodeExecution design)
    {
        var sequence = 0;
        var nodes = new List<ReviewNodeExecution>();
        ReviewNodeExecution Step(string nodeId, ReviewNodeKind kind, int iteration, DateTime start, DateTime end)
        {
            var execution = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), NodeId = nodeId, Kind = kind, Iteration = iteration, Sequence = ++sequence,
                Status = ReviewNodeStatus.Succeeded, StartedAt = start, CompletedAt = end,
            };
            nodes.Add(execution);
            return execution;
        }
        ReviewNodeExecution Reviewer(string group, int iteration, DateTime start, DateTime end, decimal cost, string basis,
            ReviewPrefixCacheUse? prefix, ReviewerActivity? activity)
        {
            var reviewer = Step("reviewer", ReviewNodeKind.Agent, iteration, start, end);
            (reviewer.ItemKey, reviewer.Model, reviewer.CostUsd, reviewer.CostBasis, reviewer.InputTokens) = (group, "claude-x", cost, basis, 40_000);
            if (prefix is not null || activity is not null)
                reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { PrefixCache = prefix, Activity = activity });
            return reviewer;
        }
        static ReviewerActivity Activity(int turns, int read, int grep) =>
            new(turns, read + grep, new Dictionary<string, int> { ["Read"] = read, ["Grep"] = grep });

        Reviewer("security", 1, At(9, 0, 10), At(9, 1, 10), 0.50m, "actual", new(0, 31_800, 4, 15_100, 0), Activity(12, 6, 4));
        design = Reviewer("design", 1, At(9, 0, 10), At(9, 0, 50), 0.30m, "actual", new(15_100, 2_000, 4, 15_100, 12_600), Activity(25, 20, 10));
        Step("await-fixes", ReviewNodeKind.Wait, 1, At(9, 1, 10), At(10, 0, 0));
        Reviewer("security", 2, At(10, 0, 10), At(10, 1, 0), 0.20m, "api-equivalent", new(15_100, 0, 4, 15_100, 15_100), Activity(8, 4, 2));
        Step("human-approve", ReviewNodeKind.Gate, 2, At(10, 1, 0), At(11, 0, 0));
        Reviewer("security", 3, At(11, 0, 10), At(11, 0, 40), 0m, "actual", null, null).CacheStatus = "hit";
        var verify = Step("verify", ReviewNodeKind.Completion, 4, At(11, 30, 0), At(11, 30, 20));
        (verify.Model, verify.CostUsd, verify.CostBasis) = ("verify-x", 0.10m, "actual");

        var current = new ReviewIteration { Iteration = 4, Round = 3, StartedAt = At(11, 30, 0) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 3, StartedAt = At(9, 0, 0),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix" },
            Iterations =
            [
                new() { Iteration = 1, Round = 1, StartedAt = At(9, 0, 0) }, new() { Iteration = 2, Round = 2, StartedAt = At(10, 0, 0) },
                new() { Iteration = 3, Round = 3, StartedAt = At(11, 0, 0) }, current,
            ],
            Nodes = nodes,
        };
        return Walk(policy, run, current);
    }

    /// <summary>Ten rounds of one iteration each, every round reviewing <paramref name="groups"/> groups with a prefix hit and activity.</summary>
    private static ReviewWalk TenRounds(ReviewPolicySettings policy, int groups)
    {
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 10, StartedAt = At(1, 0, 0),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix" },
        };
        var sequence = 0;
        for (var round = 1; round <= 10; round++)
        {
            run.Iterations.Add(new ReviewIteration { Iteration = round, Round = round, StartedAt = At(round, 0, 0) });
            for (var group = 0; group < groups; group++)
            {
                run.Nodes.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), NodeId = "reviewer", Kind = ReviewNodeKind.Agent, ItemKey = $"checkgroup{group:00}", Iteration = round,
                    Sequence = ++sequence, Status = ReviewNodeStatus.Succeeded, StartedAt = At(round, 1, 0), CompletedAt = At(round, 2, 0),
                    Model = "claude-x", CostUsd = 0.05m, CostBasis = "actual",
                    OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, [])
                    {
                        PrefixCache = new(14_500, 1_000, 4, 14_500, 14_500),
                        Activity = new(5, 4, new Dictionary<string, int> { ["Read"] = 4 }),
                    }),
                });
            }
        }
        return Walk(policy, run, run.Iterations.Last());
    }

    private static ReviewWalk Walk(ReviewPolicySettings policy, ReviewRun run, ReviewIteration current)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = PublicBaseUrl }))
            .BuildServiceProvider();
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }
}
