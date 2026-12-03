using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #130: the pure alignment of two stored runs' node executions by (iteration, node id, item key), the per-field
/// change list and deltas, the one-sided rows, and the Prompt chain-call usage the trace (#112) carries.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceDiffMapperTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public void Identical_runs_align_every_key_as_same()
    {
        var run = Run(Node("intake", ReviewNodeKind.Code, 1, seconds: 2), Node("categorise", ReviewNodeKind.Decision, 2, seconds: 5, model: "gpt-mini"));
        var baseline = Run(Node("intake", ReviewNodeKind.Code, 1, seconds: 2), Node("categorise", ReviewNodeKind.Decision, 2, seconds: 5, model: "gpt-mini"));

        var diff = ReviewTraceDiffMapper.Diff(run, baseline);

        diff.RunId.ShouldBe(run.Id);
        diff.BaselineRunId.ShouldBe(baseline.Id);
        diff.Nodes.Select(n => n.NodeId).ShouldBe(["intake", "categorise"]);
        diff.Nodes.ShouldAllBe(n => n.Change == ReviewTraceDiffChange.Same && n.Changed.Count == 0);
        diff.Same.ShouldBe(2);
        diff.Changed.ShouldBe(0);
        diff.CostUsdDelta.ShouldBe(0m);
        diff.Nodes[1].InputTokensDelta.ShouldBe(0L);
    }

    [Test]
    public void Aligned_pair_reports_changed_fields_and_run_minus_baseline_deltas()
    {
        var after = Node("reviewer", ReviewNodeKind.Agent, 4, seconds: 60, item: "security", model: "claude-opus", input: 1500, output: 300, cost: 0.75m);
        after.Outcome = "findings";
        var before = Node("reviewer", ReviewNodeKind.Agent, 4, seconds: 20, item: "security", model: "claude-sonnet", input: 1000, output: 300, cost: 0.5m);
        before.Outcome = "clean";
        var run = Run(after);
        var baseline = Run(before);

        var row = ReviewTraceDiffMapper.Diff(run, baseline).Nodes.Single();

        row.Change.ShouldBe(ReviewTraceDiffChange.Changed);
        row.ItemKey.ShouldBe("security");
        row.Changed.ShouldBe(["outcome", "model", "inputTokens", "costUsd", "durationMs"]);
        row.InputTokensDelta.ShouldBe(500L);
        row.OutputTokensDelta.ShouldBe(0L);
        row.CostUsdDelta.ShouldBe(0.25m);
        row.DurationMsDelta.ShouldBe(40_000L);
        row.Run!.SpanId.ShouldBe(ReviewTraceMapper.SpanId(run.Id, $"node:{after.Id:D}"), "the side links to its span in the run's trace");
        row.Baseline!.ExecutionId.ShouldBe(before.Id);
    }

    [Test]
    public void Keys_in_one_run_only_are_marked_and_carry_no_deltas()
    {
        var run = Run(Node("intake", ReviewNodeKind.Code, 1, seconds: 1), Node("reviewer", ReviewNodeKind.Agent, 2, seconds: 9, item: "perf", cost: 0.3m));
        var baseline = Run(Node("intake", ReviewNodeKind.Code, 1, seconds: 1), Node("reviewer", ReviewNodeKind.Agent, 2, seconds: 9, item: "security", cost: 0.2m));

        var diff = ReviewTraceDiffMapper.Diff(run, baseline);

        var perf = diff.Nodes.Single(n => n.ItemKey == "perf");
        perf.Change.ShouldBe(ReviewTraceDiffChange.RunOnly);
        perf.Baseline.ShouldBeNull();
        perf.CostUsdDelta.ShouldBeNull();
        var security = diff.Nodes.Single(n => n.ItemKey == "security");
        security.Change.ShouldBe(ReviewTraceDiffChange.BaselineOnly);
        security.Run.ShouldBeNull();
        diff.RunOnly.ShouldBe(1);
        diff.BaselineOnly.ShouldBe(1);
        diff.Same.ShouldBe(1);
        diff.CostUsdDelta.ShouldBe(0.1m, "totals still count one-sided rows");
    }

    [Test]
    public void Iteration_is_part_of_the_key_and_orders_the_rows()
    {
        var run = Run(Node("verify", ReviewNodeKind.Completion, 1, seconds: 3, iteration: 2), Node("verify", ReviewNodeKind.Completion, 5, seconds: 3));
        var baseline = Run(Node("verify", ReviewNodeKind.Completion, 1, seconds: 3));

        var diff = ReviewTraceDiffMapper.Diff(run, baseline);

        diff.Nodes.Select(n => (n.Iteration, n.Change)).ShouldBe([(1, ReviewTraceDiffChange.Same), (2, ReviewTraceDiffChange.RunOnly)]);
    }

    [Test]
    public void Latest_unsuperseded_execution_represents_a_key_and_counts_all()
    {
        var first = Node("summarise", ReviewNodeKind.Code, 1, seconds: 1);
        first.Outcome = "old";
        var superseded = Node("summarise", ReviewNodeKind.Code, 3, seconds: 1);
        superseded.Status = ReviewNodeStatus.Superseded;
        var kept = Node("summarise", ReviewNodeKind.Code, 2, seconds: 1);
        kept.Outcome = "new";
        var run = Run(first, superseded, kept);
        var baseline = Run(Node("summarise", ReviewNodeKind.Code, 1, seconds: 1));

        var row = ReviewTraceDiffMapper.Diff(run, baseline).Nodes.Single();

        row.Run!.ExecutionId.ShouldBe(kept.Id);
        row.Run.Executions.ShouldBe(3);
        row.Changed.ShouldBe(["outcome", "executions"]);
    }

    [Test]
    public void Prompt_usage_comes_from_its_chain_calls()
    {
        var prompt = Node("summarise", ReviewNodeKind.Prompt, 1, seconds: 3);
        prompt.OutputJson = ReviewWalk.ToJson(new PromptOutput(new Dictionary<string, string> { ["title"] = "ok" },
        [
            new PromptAttempt("haiku", "timeout", "haiku", 200, 0, 0m, "actual", 1000),
            new PromptAttempt("sonnet", "ok", "sonnet-4", 300, 50, 0.02m, "actual", 2000),
        ]));
        var plain = Node("summarise", ReviewNodeKind.Prompt, 1, seconds: 3, model: "haiku", input: 200, output: 40, cost: 0.01m);

        var row = ReviewTraceDiffMapper.Diff(Run(prompt), Run(plain)).Nodes.Single();

        row.Run!.Provider.ShouldBe("sonnet");
        row.Run.Model.ShouldBe("sonnet-4");
        row.Run.InputTokens.ShouldBe(500L);
        row.Run.OutputTokens.ShouldBe(50L);
        row.Run.CostUsd.ShouldBe(0.02m);
        row.Changed.ShouldContain("model");
        row.CostUsdDelta.ShouldBe(0.01m);
    }

    [Test]
    public void Duration_wobble_is_not_a_change()
    {
        ReviewTraceDiffMapper.DurationChanged(10_000, 10_500).ShouldBeFalse("under 20 percent");
        ReviewTraceDiffMapper.DurationChanged(100, 900).ShouldBeFalse("under the one-second floor");
        ReviewTraceDiffMapper.DurationChanged(10_000, 20_000).ShouldBeTrue();
        ReviewTraceDiffMapper.DurationChanged(null, 5_000).ShouldBeTrue("one side never finished");
        ReviewTraceDiffMapper.DurationChanged(null, null).ShouldBeFalse();
    }

    private static ReviewRun Run(params ReviewNodeExecution[] nodes)
    {
        var id = Guid.NewGuid();
        foreach (var node in nodes)
            node.RunId = id;
        return new ReviewRun { Id = id, Status = ReviewRunStatus.Merged, StartedAt = T0, UpdatedAt = T0.AddMinutes(10), Nodes = [.. nodes] };
    }

    private static ReviewNodeExecution Node(string nodeId, ReviewNodeKind kind, int sequence, int seconds, string? item = null,
        string? model = null, long input = 0, long output = 0, decimal cost = 0m, int iteration = 1) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Sequence = sequence, Kind = kind, Status = ReviewNodeStatus.Succeeded,
        ItemKey = item, Provider = model is null ? null : "provider", Model = model, InputTokens = input, OutputTokens = output, CostUsd = cost,
        StartedAt = T0, CompletedAt = T0.AddSeconds(seconds),
    };
}
