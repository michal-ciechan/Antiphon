using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #164: per-call caps on reviewer calls (<c>Review:Reviewers:Limits</c>): the caps resolve most specific first, Claude Code
/// gets <c>--max-turns</c> / <c>--max-budget-usd</c> and its capped result is a clean stop, other caps stop the call on the stream's
/// running totals or the clock, and a capped call completes with its partial output and the cap, which the footer and evals show.
/// The CLI is a fake: no process starts.
/// </summary>
[Category("Unit")]
public class ReviewCallCapTests
{
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";

    [Test]
    public void The_caps_resolve_most_specific_first_with_ceilings_that_never_touch_a_normal_call_by_default()
    {
        new ReviewReviewerLimitSettings().For("deep", "claude-opus-5-5", null, "style@deep")
            .ShouldBe(new ReviewCallLimits(100, null, null, 30), "100 turns and 30 minutes, no token or cost cap");

        var limits = new ReviewReviewerLimitSettings
        {
            MaxInputTokens = 5_000_000,
            Tiers = { ["deep"] = new() { MaxTurns = 150 } },
            Models = { ["grok-4"] = new() { MaxTurns = 40, MaxCostUsd = 2m } },
            Chains = { ["completions-cheap"] = new() { MaxMinutes = 5 } },
            Groups = { ["security"] = new() { MaxTurns = 0 }, ["style@deep"] = new() { MaxInputTokens = 1_000_000 } },
        };

        limits.For("deep", "claude-opus-5-5", null, "naming@deep").ShouldBe(new ReviewCallLimits(150, 5_000_000, null, 30));
        limits.For("deep", "grok-4", null, "naming@deep").ShouldBe(new ReviewCallLimits(40, 5_000_000, 2m, 30), "the model beats the tier");
        limits.For("deep", "grok-4", null, "security@deep").ShouldBe(new ReviewCallLimits(null, 5_000_000, 2m, 30),
            "the group's name before @ matches, and 0 turns the cap off");
        limits.For("deep", "grok-4", null, "style@deep").MaxInputTokens.ShouldBe(1_000_000, "the full group key matches");
        limits.For(null, null, "completions-cheap", "naming").ShouldBe(new ReviewCallLimits(100, 5_000_000, null, 5));

        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings(), new ReviewAgentSettings()).ShouldBeEmpty();
        ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
            {
                Limits = { MaxMinutes = -1, Tiers = { ["deep"] = new() { MaxTurns = -5 } } },
            }, new ReviewAgentSettings())
            .ShouldBe([
                "Review:Reviewers:Limits: a cap must not be negative; 0 turns it off.",
                "Review:Reviewers:Limits:Tiers:deep: a cap must not be negative; 0 turns it off.",
            ]);
    }

    [Test]
    public void Claude_code_gets_its_own_cap_flags_and_its_capped_result_is_a_clean_stop_with_the_partial_text()
    {
        var request = new ClaudeCliRequest("p", "opus", CliReviewAgentRunner.ReviewerTools, ".", TimeSpan.FromMinutes(1))
        {
            MaxTurns = 100, MaxBudgetUsd = 2.5m,
        };
        CliProfileAdapters.ClaudeCode.Arguments(request).TakeLast(4).ShouldBe(["--max-turns", "100", "--max-budget-usd", "2.5"]);
        CliProfileAdapters.Codex.Arguments(request with { Profile = "codex" }).ShouldNotContain("--max-turns", "codex has no turn flag");

        var stdout = string.Join("\n",
            """{"type":"system","subtype":"init"}""",
            """{"type":"assistant","message":{"id":"m1","model":"claude-x","content":[{"type":"text","text":"Looking at the diff."}]}}""",
            """{"type":"assistant","message":{"id":"m2","model":"claude-x","content":[{"type":"tool_use","name":"Read"}]}}""",
            """{"type":"assistant","message":{"id":"m3","model":"claude-x","content":[{"type":"text","text":"@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n"}]}}""",
            """{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":101,"usage":{"input_tokens":10,"cache_read_input_tokens":2000,"output_tokens":50},"total_cost_usd":0.4,"modelUsage":{"claude-x":{"inputTokens":10,"outputTokens":50,"cacheReadInputTokens":2000,"cacheCreationInputTokens":0,"costUSD":0.4}}}""");

        var result = ClaudeCliProcess.Parse(1, stdout, "");

        result.CapReason.ShouldBe("MaxTurns");
        result.Turns.ShouldBe(101);
        result.Text.ShouldBe("Looking at the diff.\n\n" + Findings);
        result.InputTokens.ShouldBe(2010);
        result.CostUsd.ShouldBe(0.4m);
        ClaudeCliProcess.Parse(1, stdout.Replace("error_max_turns", "error_max_budget_usd"), "").CapReason.ShouldBe("MaxCostUsd");
        Should.Throw<ClaudeCliException>(() => ClaudeCliProcess.Parse(1, stdout.Replace("error_max_turns", "error_during_execution"), ""),
            "any other error result still fails");
    }

    [Test]
    public async Task A_call_the_CLI_capped_completes_with_its_partial_answer_usage_and_cap()
    {
        var root = NewRoot();
        var cli = new FakeCli(request => Task.FromResult(new ClaudeCliResult(Findings, "claude-opus-5-5", 5_000, 100, 0.5m)
        {
            CapReason = "MaxTurns", Turns = 101,
            Models = [new ClaudeCliModelUsage("claude-opus-5-5", 0, 100, 4_000, 1_000, 0.5m)],
        }));
        await using var runner = Runner(cli, root, null);
        try
        {
            var done = await RunToEndAsync(runner, Group("security"));

            cli.Requests.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                r => r.MaxTurns.ShouldBe(100, "the default ceiling"), r => r.MaxBudgetUsd.ShouldBeNull(), r => r.Stop.CanBeCanceled.ShouldBeTrue());
            done.Text.ShouldBe(Findings);
            done.Usage!.InputTokens.ShouldBe(5_000);
            done.Usage.CacheReadTokens.ShouldBe(4_000);
            var cap = done.Cap.ShouldNotBeNull();
            cap.Limit.ShouldBe("MaxTurns");
            cap.Reason.ShouldBe("MaxTurns 100 reached");
            cap.Turns.ShouldBe(101);
            cap.InputTokens.ShouldBe(5_000);
            cap.CostUsd.ShouldBe(0.5m);
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task A_call_past_its_input_token_cap_is_stopped_on_the_streams_totals_and_keeps_what_it_wrote()
    {
        var root = NewRoot();
        var cli = new FakeCli(async request =>
        {
            await request.CaptureEventLineAsync!("""{"type":"system","subtype":"init"}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m1","model":"claude-opus-5-5","content":[{"type":"text","text":"@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n"}],"usage":{"input_tokens":100,"cache_read_input_tokens":500,"output_tokens":20}}}""");
            await request.CaptureEventLineAsync("""{"type":"assistant","message":{"id":"m2","model":"claude-opus-5-5","content":[{"type":"tool_use","name":"Grep"}],"usage":{"input_tokens":100,"cache_read_input_tokens":500,"output_tokens":20}}}""");
            return await StoppedAsync(request);
        });
        await using var runner = Runner(cli, root, new ReviewReviewerSettings { Limits = { MaxInputTokens = 1_000 } });
        try
        {
            var done = await RunToEndAsync(runner, Group("security"));

            var cap = done.Cap.ShouldNotBeNull();
            cap.Limit.ShouldBe("MaxInputTokens");
            cap.Reason.ShouldBe("MaxInputTokens 1,000 reached");
            cap.Turns.ShouldBe(2);
            cap.InputTokens.ShouldBe(1_200);
            done.Text.ShouldBe(Findings, "the text the model wrote before the stop");
            done.Usage!.InputTokens.ShouldBe(1_200);
            done.Usage.CacheReadTokens.ShouldBe(1_000);
            done.Usage.OutputTokens.ShouldBe(40);
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task Codex_is_stopped_on_its_tool_calls_and_any_call_on_the_clock()
    {
        var root = NewRoot();
        var codex = new FakeCli(async request =>
        {
            foreach (var i in Enumerable.Range(0, 3))
                await request.CaptureEventLineAsync!("{\"type\":\"item.started\",\"item\":{\"id\":\"i" + i + "\",\"type\":\"command_execution\"}}");
            return await StoppedAsync(request);
        });
        await using (var runner = Runner(codex, root, new ReviewReviewerSettings { Limits = { MaxTurns = 2 } }))
        {
            var done = await RunToEndAsync(runner, Group("security") with { CliProfile = "codex" });

            done.Cap.ShouldNotBeNull().ShouldSatisfyAllConditions(c => c.Limit.ShouldBe("MaxTurns"), c => c.Turns.ShouldBe(3));
            done.Text.ShouldBe("", "nothing written: the step keeps no findings, but the call is not a failure");
        }

        var slow = new FakeCli(StoppedAsync);
        await using (var runner = Runner(slow, root, new ReviewReviewerSettings { Limits = { MaxMinutes = 0.002 } }))
        {
            var done = await RunToEndAsync(runner, Group("style"));

            done.Cap.ShouldNotBeNull().ShouldSatisfyAllConditions(c => c.Limit.ShouldBe("MaxMinutes"), c => c.Reason.ShouldBe("MaxMinutes 0 reached"));
        }

        Delete(root);
    }

    [Test]
    public async Task A_chain_routed_reviewer_still_answering_at_its_minutes_cap_completes_capped_with_no_findings()
    {
        var settings = new ReviewCompletionSettings();
        settings.Providers["slow"] = new ReviewCompletionProvider { Dialect = "hanging", Model = "slow-model", TimeoutSeconds = 60 };
        settings.Chains["completions-cheap"] = [new ReviewDecisionChainEntry { Provider = "slow" }];
        var chain = new CompletionChain([new HangingModel()], Options.Create(settings), NullLogger<CompletionChain>.Instance);
        var runner = new ChainReviewAgentRunner(new FakeRunner(), chain, new ReviewAgentSettings(),
            new ReviewReviewerLimitSettings { Chains = { ["completions-cheap"] = new() { MaxMinutes = 0.002 } } });

        var outcome = await runner.RunTracedAsync(Group("style") with { Chain = "completions-cheap" }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        outcome.Result.Status.ShouldBe(ReviewAgentStatus.Completed);
        outcome.Result.Text.ShouldBe("");
        outcome.Result.Cap.ShouldNotBeNull().Limit.ShouldBe("MaxMinutes");
    }

    [Test]
    public void The_footer_the_node_and_the_eval_report_show_each_capped_call_with_its_totals()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var iteration = new ReviewIteration { Iteration = 1, Round = 1, StartedAt = now.AddSeconds(-30) };
        var cap = new ReviewCallCap("MaxTurns", "MaxTurns 100 reached") { Turns = 101, InputTokens = 2_100_000, CostUsd = 1.2m, Minutes = 8.8 };
        var capped = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = "security", Iteration = 1, Sequence = 2, Status = ReviewNodeStatus.Succeeded,
            Outcome = ReviewNodeExecution.CappedOutcome, Model = "grok-4", InputTokens = 2_100_000, OutputTokens = 9_000, CostUsd = 1.2m,
            CostBasis = "actual", OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], null, []) { Cap = cap }),
        };
        var normal = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "reviewer", ItemKey = "style", Iteration = 1, Sequence = 1, Status = ReviewNodeStatus.Succeeded,
            Model = "claude-opus-5-5", InputTokens = 90_000, OutputTokens = 2_000, CostUsd = 0.3m, CostBasis = "actual",
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1, StartedAt = now.AddSeconds(-60), Iterations = [iteration] };
        run.Nodes.Add(normal);
        run.Nodes.Add(capped);
        var display = ReviewCostDisplay.For(new ReviewPolicySettings { ShowCost = "footer" });

        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null)
            .ShouldContain(" · 1 capped call: security MaxTurns 100 reached (101 turns, 2,100,000 input tokens, $1.20, 8.8 min) · ");
        ReviewService.ToDto(capped).Cap.ShouldBe(cap);
        ReviewService.ToDto(normal).Cap.ShouldBeNull();
        run.Nodes.Remove(capped);
        ReviewRunUsage.From(run, iteration, now).Footer(display, "publish", 1, null).ShouldNotContain("capped", Case.Sensitive,
            "no capped call keeps the footer as it was");

        var cases = new[]
        {
            new ReviewEvalCaseScore("a", Guid.NewGuid(), "scored", [], 1, 0, 1m) { Capped = ["security: " + cap.Describe(), "style: x"] },
            new ReviewEvalCaseScore("b", Guid.NewGuid(), "scored", [], 1, 0, 1m),
        };
        ReviewEvals.Summarise("e1", "suite", cases).CappedCalls.ShouldBe(2);
    }

    private static async Task<ClaudeCliResult> StoppedAsync(ClaudeCliRequest request)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, request.Stop).WaitAsync(TimeSpan.FromSeconds(20));
        }
        catch (OperationCanceledException)
        {
        }

        request.Stop.IsCancellationRequested.ShouldBeTrue("the cap stopped the call");
        throw new ClaudeCliException("stopped at a per-call cap", ClaudeCliFailureKind.Capped);
    }

    private static CliReviewAgentRunner Runner(IClaudeCli cli, string root, ReviewReviewerSettings? reviewers) =>
        new(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings { Cli = { CostBasis = "actual" } }), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, reviewers: reviewers is null ? null : Options.Create(reviewers));

    private static async Task<ReviewAgentResult> RunToEndAsync(CliReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return done;
    }

    private static ReviewAgentRequest Group(string group) => new(
        Guid.NewGuid(), 1, 1, group, $"## Checks\n### SEED-0001\nLook for {group} problems.\n", $"{group}-hash", ["SEED-0001"], "acme/widgets", 7,
        new string('b', 40), 1, Tier: "deep");

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-cli-tests", Guid.NewGuid().ToString("N"));

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class FakeCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> answer) : IClaudeCli
    {
        public List<ClaudeCliRequest> Requests { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return answer(request);
        }
    }

    private sealed class FakeRunner : IReviewAgentRunner
    {
        public Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("no fallback tier: the inner runner is never asked");
    }

    private sealed class HangingModel : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == "hanging";

        public async Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no repo row, no checkout");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
