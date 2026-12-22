using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #201: CLI reviewer turns and tool calls in the ShowCost footer: counted on the reviewer's stream, kept on its output, summed
/// in the footer with the largest call and by tool, and a call over <c>CostTurnsWarnAt</c> (or capped) called out on its own line with
/// its file reads, the reads of files not in the pack (the context ledger) and a link to its transcript. The same numbers are on the
/// run API (node and run DTOs) and the node events. The CLI is a fake: no process starts.
/// </summary>
[Category("Unit")]
public class ReviewReviewerActivityTests
{
    private const string PublicBaseUrl = "https://antiphon.test";
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_cli_reviewer_counts_its_turns_and_tool_calls_by_tool_on_its_stream()
    {
        var live = new ReviewCliLiveUsage();
        live.Capture("""{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"t1","name":"Read"}]}}""");
        live.Capture("""{"type":"assistant","message":{"id":"m1","content":[{"type":"tool_use","id":"t1","name":"Read"}]}}""");
        live.Capture("""{"type":"assistant","message":{"id":"m2","content":[{"type":"tool_use","id":"t2","name":"Grep"},{"type":"tool_use","id":"t3","name":"Read"}]}}""");
        live.Capture("""{"type":"item.started","item":{"id":"i1","type":"command_execution"}}""");
        (live.Turns, live.ToolCalls).ShouldBe((3, 4), "a repeated block id counts once; a Codex tool item is a turn and a tool call");
        Pairs(live.Tools).ShouldBe(["Grep=1", "Read=2", "command_execution=1"]);

        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));
        var cli = new FakeCli(async request =>
        {
            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m1","model":"claude-x","content":[{"type":"tool_use","id":"t1","name":"Read"}]}}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m2","model":"claude-x","content":[{"type":"tool_use","id":"t2","name":"Grep"}]}}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m3","model":"claude-x","content":[{"type":"tool_use","id":"t3","name":"Read"}]}}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m4","model":"claude-x","content":[{"type":"text","text":"done"}]}}""");
            return new ClaudeCliResult(Findings, "claude-x", 5_000, 100, 0.5m);
        });
        await using var runner = new CliReviewAgentRunner(cli, new NoCheckout(),
            Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }), TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root);
        try
        {
            var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "correctness", "## Checks\n### SEED-0001\nLook.\n", "hash", ["SEED-0001"],
                "acme/widgets", 7, new string('b', 40), 1, Tier: "deep");
            var started = await runner.RunAsync(request, CancellationToken.None);
            await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);

            done.Usage.ShouldNotBeNull().ShouldSatisfyAllConditions(
                u => u.Turns.ShouldBe(4),
                u => u.ToolCalls.ShouldBe(3),
                u => Pairs(u.Tools).ShouldBe(["Grep=1", "Read=2"]));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        var both = ReviewerActivity.Add(ReviewerActivity.Add(null, Usage(4, 3, ("Read", 2), ("Grep", 1))), Usage(2, 1, ("Read", 1)));
        both.ShouldNotBeNull().ShouldSatisfyAllConditions(a => a.Turns.ShouldBe(6), a => a.ToolCalls.ShouldBe(4),
            a => Pairs(a.Tools).ShouldBe(["Grep=1", "Read=3"]));
        ReviewerActivity.Add(both, Usage(null, null)).ShouldBe(both, "an attempt that counted nothing (a delegated reviewer) adds nothing");
        ReviewerActivity.Add(null, Usage(null, null)).ShouldBeNull();
    }

    [Test]
    public void The_footer_sums_the_reviewer_calls_and_calls_out_a_big_or_capped_call_with_its_reads_and_transcript()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer" };
        var walk = Walk(policy, out var correctness, out var security);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);

        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();

        // GitHub #233, the one-round snapshot: the headline, then the round bullet with its called-out calls as sub-bullets and the totals.
        footer.ShouldBe($"""
            Cost up to approval: &#36;0.30 · 1 round · 3 model calls · work 0s · [run](<{url}>)

            <details><summary>Cost and cache details</summary>

            - Round 1 · &#36;0.30 · 3 model calls · reviewers: 134 turns, 132 tool calls · 1 capped call: security MaxTurns 100 reached (101 turns, 2,100,000 input tokens, $1.20, 8.8 min) · work 0s
              - correctness took 27 turns and 27 tool calls, 22 file reads (14 of files not in the pack) · [transcript](<{url}/executions/{correctness.Id:D}/transcript>)
              - security took 101 turns and 100 tool calls, 60 file reads (3 of files not in the pack); capped: MaxTurns 100 reached · [transcript](<{url}/executions/{security.Id:D}/transcript>)
            - Run totals · &#36;0.30 actual · &#36;0.00 estimated · 3 model calls · models: claude&#45;x · reviewers: 3 calls, 134 turns, 132 tool calls (Read 85, Grep 46, Glob 1) · 5m00s since start

            </details>
            """.ReplaceLineEndings("\n"));

        var nl = Environment.NewLine;
        Render(walk, null).ShouldContain(footer.Replace("up to approval", "up to publish").ReplaceLineEndings(nl));
        ReviewDecideSteps.ApprovalBody(1, [], null, ReviewRunUsage.FooterFor(walk, policy, "approval"))
            .ShouldEndWith(footer, Case.Sensitive);

        var noReads = Walk(policy, out _, out _, reads: false);
        ReviewRunUsage.FooterFor(noReads, policy, "approval").ShouldNotBeNull().Split('\n')[5]
            .ShouldBe($"  - correctness took 27 turns and 27 tool calls · [transcript](<{ReviewRunUrl.Create(PublicBaseUrl, noReads.Run.Id)}/executions/{noReads.Run.Nodes.Single(n => n.ItemKey == "correctness").Id:D}/transcript>)",
                "without retained transcripts the context ledger knows no reads");
    }

    [Test]
    public void TurnsWarnAt_sets_which_calls_are_called_out_per_instance_repo_and_run()
    {
        Callouts(new() { ShowCost = "footer", CostTurnsWarnAt = 0 }).ShouldBe(["security"], "0 calls out capped calls only");
        Callouts(new() { ShowCost = "footer", CostTurnsWarnAt = 5 }).ShouldBe(["correctness", "style", "security"]);
        Callouts(new()
        {
            ShowCost = "footer", CostTurnsWarnAt = 5,
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { CostTurnsWarnAt = 30 } },
        }).ShouldBe(["security"], "the repo entry wins");

        var layered = ReviewPolicyLayering.Resolve(new() { ShowCost = "footer" }, "acme/widgets",
            [new ReviewPolicyLayerInput("run", "overrides", JsonNode.Parse("""{ "costTurnsWarnAt": 6 }""")!.AsObject(), Detail: "run")]);
        var run = ReviewPolicyLayering.ToSettings(layered.Policy);
        run.CostTurnsWarnAt.ShouldBe(6);
        Callouts(run).ShouldBe(["correctness", "style", "security"], "a run override sets it too");
        ReviewPolicyLayering.Tree(new ReviewPolicySettings()).ContainsKey("costTurnsWarnAt")
            .ShouldBeFalse("unset, it is left out of the policy tree, so no policy hash moves");

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
            {
                CostTurnsWarnAt = -1,
                Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/x"] = new() { CostTurnsWarnAt = -2 } },
            })
            .ShouldBe([
                "Review:Policy:CostTurnsWarnAt must not be negative; 0 calls out capped calls only.",
                "Review:Policy:Repos:acme/x:CostTurnsWarnAt must not be negative; 0 calls out capped calls only.",
            ]);
    }

    [Test]
    public void The_reviewers_slots_render_the_same_numbers_in_a_summary_template()
    {
        const string template = "{{findings}}\n\nReviewers: {{reviewers.activity}} ({{reviewers.calls}} calls, {{reviewers.turns}} turns, {{reviewers.toolCalls}} tool calls)\n\n{{reviewers.callouts}}\n";
        ReviewSummaryTemplate.TryParse(template, null, out _).ShouldBeTrue();
        ReviewSummaryTemplate.TryParse("{{findings}}\nSee {{reviewers.callouts}}", null, out _).ShouldBeFalse("the callouts are a section slot");

        var walk = Walk(new() { ShowCost = "summary" }, out _, out _);
        var body = Render(walk, template);

        body.ShouldContain("Reviewers: 3 calls, 134 turns (max 101: security), 132 tool calls (Read 85, Grep 46, Glob 1) (3 calls, 134 turns, 132 tool calls)");
        body.ShouldContain("**Reviewer calls to look at, up to publish**\n- correctness took 27 turns and 27 tool calls, 22 file reads (14 of files not in the pack) · [transcript](<");
        Render(Walk(new(), out _, out _), template).ShouldContain("Reviewers:  ( calls,  turns,  tool calls)", Case.Sensitive,
            "usage slots render empty while ShowCost is off");
    }

    [Test]
    public void The_run_api_and_the_node_events_carry_the_same_numbers()
    {
        var walk = Walk(new() { ShowCost = "footer" }, out var correctness, out var security);

        var activity = ReviewService.ToDto(correctness).Activity.ShouldNotBeNull();
        (activity.Turns, activity.ToolCalls).ShouldBe((27, 27));
        Pairs(activity.Tools).ShouldBe(["Glob=1", "Grep=4", "Read=22"]);
        ReviewService.ToDto(walk.Run.Nodes.Single(n => n.NodeId == "collate")).Activity.ShouldBeNull();

        var dto = ReviewReviewerActivityDto.From(ReviewReviewerActivity.From(walk.Run), 20, walk.Run.Id).ShouldNotBeNull();
        (dto.Calls, dto.Turns, dto.ToolCalls, dto.TurnsWarnAt).ShouldBe((3, 134, 132, 20));
        dto.Tools.Keys.ToList().ShouldBe(["Read", "Grep", "Glob"], "most used first");
        dto.Reviewers.Select(r => (r.Group, r.Flagged, r.FileReads, r.ReadsOutsidePack)).ShouldBe([
            ("correctness", true, (int?)22, (int?)14), ("style", false, null, null), ("security", true, 60, 3)]);
        dto.Reviewers[2].Cap.ShouldNotBeNull().Limit.ShouldBe("MaxTurns");
        dto.Reviewers[0].TranscriptUrl.ShouldBe($"/reviews/{walk.Run.Id:D}/executions/{correctness.Id:D}/transcript");
        ReviewReviewerActivityDto.From(ReviewReviewerActivity.None, 20, walk.Run.Id).ShouldBeNull();

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
        ReviewOutboxCapture.CaptureNode(db, security, includeDecisionAnswers: true);
        ReviewOutboxCapture.CaptureNode(db, walk.Run.Nodes.Single(n => n.NodeId == "collate"), includeDecisionAnswers: true);
        var events = db.ReviewOutboxEvents.Local.Select(e => JsonDocument.Parse(e.Data).RootElement).ToList();
        events[0].GetProperty("activity").GetProperty("turns").GetInt32().ShouldBe(101);
        events[0].GetProperty("activity").GetProperty("tools").GetProperty("Read").GetInt32().ShouldBe(60);
        events[1].GetProperty("activity").ValueKind.ShouldBe(JsonValueKind.Null);
        events[1].GetProperty("reviewerReads")[0].GetProperty("outsidePack").GetInt32().ShouldBe(14);

        ReviewContextReadRecorder.Summarise([
            new ReviewContextRead { GroupKey = "deep", Path = "a.cs", Reads = 3, InPack = true },
            new ReviewContextRead { GroupKey = "deep", Path = "b.cs", Reads = 2, InPack = false },
            new ReviewContextRead { GroupKey = "deep", Path = "c.cs", Reads = 0, Greps = 4, InPack = false },
        ]).ShouldBe([new ReviewGroupReads("deep", 5, 2, 1)]);
        ReviewContextReadRecorder.Summarise([]).ShouldBeNull("nothing recorded leaves the collate output unchanged");
    }

    private static IReadOnlyList<string> Callouts(ReviewPolicySettings policy)
    {
        var walk = Walk(policy, out _, out _);
        var display = ReviewCostDisplay.For(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy);
        return ReviewRunUsage.From(walk).Callouts(display).Select(c => c.Split(' ')[0]).ToList();
    }

    private static ReviewAgentUsage Usage(int? turns, int? toolCalls, params (string Name, int Count)[] tools) =>
        new("claude-cli", "claude-x", ReviewTransport.OneShot, 1, 1, 0m, "actual")
        {
            Turns = turns, ToolCalls = toolCalls, Tools = tools.Length == 0 ? null : tools.ToDictionary(t => t.Name, t => t.Count),
        };

    /// <summary>
    /// A round-1 run: three CLI reviewers (correctness 27 turns, style 6, security capped at 101), and collate's context-ledger reads
    /// for correctness and security (none when <paramref name="reads"/> is false).
    /// </summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy, out ReviewNodeExecution correctness, out ReviewNodeExecution security,
        bool reads = true)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = PublicBaseUrl }))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var cap = new ReviewCallCap("MaxTurns", "MaxTurns 100 reached") { Turns = 101, InputTokens = 2_100_000, CostUsd = 1.2m, Minutes = 8.8 };
        correctness = Reviewer("correctness", 2, new ReviewerActivity(27, 27, new Dictionary<string, int> { ["Read"] = 22, ["Grep"] = 4, ["Glob"] = 1 }));
        var style = Reviewer("style", 3, new ReviewerActivity(6, 5, new Dictionary<string, int> { ["Read"] = 3, ["Grep"] = 2 }));
        security = Reviewer("security", 4, new ReviewerActivity(101, 100, new Dictionary<string, int> { ["Read"] = 60, ["Grep"] = 40 }), cap);
        var collate = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "collate", Iteration = 1, Sequence = 5, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new CollateOutput([], [], [])
            {
                ReviewerReads = reads ? [new ReviewGroupReads("correctness", 22, 14, 5), new ReviewGroupReads("security", 60, 3, 2)] : null,
            }),
        };
        var current = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddMinutes(-5) };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddMinutes(-5),
            Subject = new ReviewSubject { Repo = "acme/widgets", Title = "Lease fix" },
            Iterations = [current],
            Nodes = [correctness, style, security, collate],
        };
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));

        static ReviewNodeExecution Reviewer(string group, int sequence, ReviewerActivity activity, ReviewCallCap? cap = null) => new()
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", Kind = ReviewNodeKind.Agent, ItemKey = group, Iteration = 1, Sequence = sequence,
            Status = ReviewNodeStatus.Succeeded, Outcome = cap is null ? null : ReviewNodeExecution.CappedOutcome, Model = "claude-x",
            InputTokens = 1_000, OutputTokens = 100, CostUsd = 0.1m, CostBasis = "actual",
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { Activity = activity, Cap = cap }),
        };
    }

    private static string Render(ReviewWalk walk, string? template)
    {
        var node = walk.Workflow.Node("publish")!;
        if (template is not null)
            node = node with { Params = new Dictionary<string, object?> { ["summaryTemplate"] = template } };
        var finding = new ReviewFinding { Key = "F1", Severity = ReviewSeverity.Major, FilePath = "path", Title = "kept" };
        return ReviewSummaryRenderer.Render(walk, node, null, null, [finding], [], 0, null, false).Body;
    }

    private static List<string> Pairs(IReadOnlyDictionary<string, int>? tools) =>
        (tools ?? new Dictionary<string, int>()).OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}").ToList();

    private sealed class FakeCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct) => answer(request);
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
