using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #165: a variant's run overrides (check set, chains, reviewer routing) apply to one run alone, the N-way comparison
/// aggregates repeats as mean and range with a drill-down to each run's finding, and the trace diff aligns more than two runs.
/// </summary>
[Category("Unit")]
public class ReviewEvalVariantTests
{
    private static ReviewCheck Check(string id) =>
        new(id, $"Check {id}", "correctness", ReviewSeverity.Minor, [], "active", false, ReviewCheckTriggers.None, [],
            [new ReviewCheckSection("model", "Prompt", "x")], "", $"instance:{id}.md");

    [Test]
    public void Run_overrides_keep_only_their_check_ids_lay_reviewer_routes_over_the_instance_and_pick_each_familys_chain()
    {
        var overrides = new ReviewRunOverrides
        {
            CheckIds = ["seed-0001", "NOPE-1"], DecisionChain = "decisions-cheap", CompletionChain = "completions-deep",
            Reviewers = new ReviewRunReviewerOverrides
            {
                Categories = { ["security"] = new ReviewModelRouteSettings { Chain = "completions-deep" } },
                Paths = { ["**"] = new ReviewModelRouteSettings { Tier = "cheap" } },
            },
        };

        var set = overrides.Apply(new ReviewCheckSet([Check("SEED-0001"), Check("SEED-0002")], "2 instance", []));
        set.Checks.Select(c => c.Id).ShouldBe(["SEED-0001"]);
        set.Problems.ShouldHaveSingleItem().ShouldContain("NOPE-1");
        set.Sources.ShouldContain("run check set 1 of 2");

        var instance = new ReviewReviewerSettings
        {
            Categories = { ["security"] = new ReviewModelRouteSettings { Tier = "deep" }, ["data"] = new ReviewModelRouteSettings { Tier = "standard" } },
            ChainFallback = "standard",
        };
        var merged = overrides.ReviewersOver(instance);
        merged.Categories["security"].Chain.ShouldBe("completions-deep");
        merged.Categories["data"].Tier.ShouldBe("standard", "an instance route the run does not name stays");
        merged.Paths["**"].Tier.ShouldBe("cheap");
        merged.ChainFallback.ShouldBe("standard");
        instance.Categories["security"].Tier.ShouldBe("deep", "the instance settings are not changed");
        new ReviewRunOverrides().ReviewersOver(instance).ShouldBeSameAs(instance);

        var categorise = new WorkflowNode("categorise", ReviewNodeKind.Decision, "Categorise", null, new Dictionary<string, object?>());
        var verify = new WorkflowNode("verify", ReviewNodeKind.Completion, "VerifyFindings", null,
            new Dictionary<string, object?> { ["chain"] = "completions-cheap" });
        ReviewWorkflowSteps.ChainName(categorise, null).ShouldBe(ReviewWorkflowSteps.ChainName(categorise));
        ReviewWorkflowSteps.ChainName(categorise, overrides).ShouldBe("decisions-cheap");
        ReviewWorkflowSteps.ChainName(verify, null).ShouldBe("completions-cheap");
        ReviewWorkflowSteps.ChainName(verify, overrides).ShouldBe("completions-deep");
        ReviewWorkflowSteps.ChainName(verify, overrides with { CompletionChain = null }).ShouldBe("completions-cheap");

        var stored = ReviewRunOverrides.Read(overrides.ToJson()).ShouldNotBeNull();
        stored.CheckIds.ShouldBe(["seed-0001", "NOPE-1"]);
        stored.Reviewers!.Categories["security"].Chain.ShouldBe("completions-deep");
        ReviewRunOverrides.Read(null).ShouldBeNull();
        ReviewRunOverrides.Read("{}").ShouldBeNull("an empty layer is no layer");
        ReviewRunOverrides.Read("not json").ShouldBeNull();
    }

    [Test]
    public void A_variant_definition_round_trips_and_only_its_check_chain_and_routing_fields_become_run_overrides()
    {
        var request = new ReviewEvalVariantRequest
        {
            Name = "cheap", ModelCache = " bypass ", CliProfile = "codex", CredentialProfile = "", WorkflowRevisionId = Guid.Empty,
            PolicyOverrides = JsonNode.Parse("""{ "post": [{ "round": 1, "minConfidence": 0.4 }] }""")!.AsObject(),
        };
        var definition = request.ToDefinition();
        definition.ModelCache.ShouldBe("bypass");
        definition.CredentialProfile.ShouldBeNull();
        definition.RunOverrides().ShouldBeNull("cache, CLI, credential, policy and revision travel on the create-run request");

        var read = ReviewEvalVariantDefinition.Read(definition.ToJson());
        read.PolicyOverrides!["post"]![0]!["minConfidence"]!.GetValue<double>().ShouldBe(0.4);
        read.CliProfile.ShouldBe("codex");

        var withChecks = (request with { CheckIds = [" SEED-0001 "], DecisionChain = "decisions-cheap" }).ToDefinition();
        var overrides = withChecks.RunOverrides().ShouldNotBeNull();
        overrides.CheckIds.ShouldBe(["SEED-0001"]);
        overrides.DecisionChain.ShouldBe("decisions-cheap");

        var dto = ReviewEvalVariantDto.From(new ReviewEvalVariant
        {
            Id = Guid.NewGuid(), Name = "cheap", DefinitionJson = withChecks.ToJson(), Revision = 3, UpdatedBy = "alice",
        });
        (dto.Name, dto.Revision, dto.DecisionChain).ShouldBe(("cheap", 3, "decisions-cheap"));
    }

    private static ReviewEvalCaseScore Scored(string @case, double? recall, int noise, decimal cost, bool mustNotPostHeld, string? findingKey = "F1")
    {
        var runId = Guid.NewGuid();
        return new ReviewEvalCaseScore(@case, runId, "scored",
        [
            new ReviewEvalCheck("must find src/Lease.cs", recall is > 0, recall is > 0 ? "F1 major at src/Lease.cs:12" : "no finding in that file")
            {
                FindingKey = recall is > 0 ? findingKey : null,
            },
            new ReviewEvalCheck("must not post src/Lease.cs \"naming\"", mustNotPostHeld, mustNotPostHeld ? "not posted" : "F9 posted at src/Lease.cs:3")
            {
                FindingKey = mustNotPostHeld ? null : "F9",
            },
        ], recall, noise, cost);
    }

    [Test]
    public void The_comparison_puts_variants_by_case_with_repeats_as_mean_and_range_and_each_expectations_finding()
    {
        var cheap = new ReviewEvalComparisonInput("eval0000cheap", "cheap", false, null,
        [
            new("lease", 1, Scored("lease", 1.0, 0, 0.10m, true)),
            new("lease", 2, Scored("lease", 0.0, 2, 0.30m, false)),
            new("sync", 1, Scored("sync", 0.5, 1, 0.20m, true)),
            new("sync", 2, Scored("sync", 0.5, 1, 0.20m, true)),
        ]);
        var imported = new ReviewEvalComparisonInput("eval000import", null, true, "engine 9.1",
        [
            new("lease", 1, Scored("lease", 1.0, 1, 1.00m, true, "F4")),
            new("sync", 1, ReviewEvals.Score(new ReviewEvalCase { Name = "sync" }, null)),
        ]);

        var comparison = ReviewEvalComparisons.Build("core", ["lease", "sync"], [cheap, imported]);

        comparison.Columns.Select(c => c.Label).ShouldBe(["cheap", "import engine 9.1"]);
        var column = comparison.Columns[0];
        (column.Runs, column.Repeats, column.Passed, column.Scored).ShouldBe((4, 2, 3, 4));
        // Repeat 1: recall (1.0 + 0.5) / 2 = 0.75, cost 0.30; repeat 2: recall 0.25, cost 0.50, one must-not-post failure.
        (column.Recall.Mean, column.Recall.Min, column.Recall.Max, column.Recall.N).ShouldBe((0.5, 0.25, 0.75, 2));
        (column.MustNotPostFailures.Min, column.MustNotPostFailures.Max).ShouldBe((0.0, 1.0));
        (column.CostUsd.Mean, column.CostUsd.Min, column.CostUsd.Max).ShouldBe((0.4, 0.3, 0.5));

        var lease = comparison.Cases.Single(c => c.Case == "lease");
        var cell = lease.Cells[0];
        (cell.Recall.Mean, cell.Recall.Min, cell.Recall.Max).ShouldBe((0.5, 0.0, 1.0));
        (cell.Noise.Mean, cell.MustNotPostFailures.Mean, cell.Passed).ShouldBe((1.0, 0.5, 1));
        cell.Runs.Select(r => r.Repeat).ShouldBe([1, 2]);

        var mustFind = lease.Expectations.Single(e => e.Expectation == "must find src/Lease.cs");
        mustFind.Outcomes.Select(o => (o.EvalId, o.Passed, o.Total)).ShouldBe([("eval0000cheap", 1, 2), ("eval000import", 1, 1)]);
        mustFind.Outcomes[0].Hits.Select(h => (h.Repeat, h.FindingKey)).ShouldBe([(1, "F1"), (2, (string?)null)]);
        mustFind.Outcomes[1].Hits.Single().FindingKey.ShouldBe("F4");
        lease.Expectations.Single(e => e.Expectation.StartsWith("must not post", StringComparison.Ordinal))
            .Outcomes[0].Hits.Single(h => !h.Passed).FindingKey.ShouldBe("F9");

        var sync = comparison.Cases.Single(c => c.Case == "sync");
        sync.Cells[1].Runs.Single().State.ShouldBe("missing");
        sync.Cells[1].Recall.N.ShouldBe(0);
    }

    [Test]
    public void An_eval_case_runs_labels_reach_its_trace_root_span_and_its_events_and_other_runs_are_unchanged()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done, StartedAt = now, UpdatedAt = now,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7 },
            EvalId = "abc123def456", EvalSuite = "core", EvalCase = "lease", EvalVariant = "cheap", EvalRepeat = 2,
        };
        var root = ReviewTraceMapper.Map(run, now).Spans[0].Attributes.ToDictionary(a => a.Key, a => a.Value);
        (root["antiphon.eval.id"], root["antiphon.eval.suite"], root["antiphon.eval.case"], root["antiphon.eval.variant"], root["antiphon.eval.repeat"])
            .ShouldBe(("abc123def456", "core", "lease", "cheap", (object)2L));
        ReviewTraceMapper.Map(new ReviewRun { Id = Guid.NewGuid(), StartedAt = now, UpdatedAt = now, Subject = run.Subject }, now).Spans[0].Attributes
            .ShouldNotContain(a => a.Key.StartsWith("antiphon.eval.", StringComparison.Ordinal));

        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
        var plain = new ReviewRun { Id = Guid.NewGuid(), Status = ReviewRunStatus.Queued, Stage = ReviewStage.Intake };
        db.ReviewRuns.AddRange(run, plain);
        new ReviewOutboxCapture().Capture(db);
        var created = db.ReviewOutboxEvents.Local.Where(e => e.Type == "review.run.created").ToDictionary(e => e.RunId, e => e.Data);
        using (var labelled = System.Text.Json.JsonDocument.Parse(created[run.Id]))
        {
            var eval = labelled.RootElement.GetProperty("eval");
            (eval.GetProperty("id").GetString(), eval.GetProperty("suite").GetString(), eval.GetProperty("case").GetString(),
                eval.GetProperty("variant").GetString(), eval.GetProperty("repeat").GetInt32()).ShouldBe(("abc123def456", "core", "lease", "cheap", 2));
        }
        using var other = System.Text.Json.JsonDocument.Parse(created[plain.Id]);
        other.RootElement.TryGetProperty("eval", out _).ShouldBeFalse("a run no eval started keeps its event shape");
    }

    private static ReviewRun TraceRun(params (string Node, string? Item, string Model, long Input)[] nodes)
    {
        var run = new ReviewRun { Id = Guid.NewGuid() };
        var sequence = 0;
        foreach (var (node, item, model, input) in nodes)
            run.Nodes.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = run.Id, NodeId = node, ItemKey = item, Iteration = 1, Sequence = ++sequence,
                Kind = item is null ? ReviewNodeKind.Decision : ReviewNodeKind.Agent, Status = ReviewNodeStatus.Succeeded, Model = model,
                InputTokens = input, CostUsd = input / 1000m,
            });
        return run;
    }

    [Test]
    public void The_trace_diff_aligns_more_than_two_runs_and_names_what_differs_and_which_run_lacks_a_node()
    {
        var a = TraceRun(("categorise", null, "haiku", 100), ("review", "security", "opus", 1000));
        var b = TraceRun(("categorise", null, "haiku", 100), ("review", "security", "sonnet", 800));
        var c = TraceRun(("categorise", null, "haiku", 100));

        var diff = ReviewTraceDiffMapper.DiffMany([a, b, c, null]);

        diff.RunIds.ShouldBe([a.Id, b.Id, c.Id, null]);
        diff.Nodes.Select(n => (n.NodeId, n.ItemKey)).ShouldBe([("categorise", (string?)null), ("review", "security")]);
        diff.Nodes[0].Changed.ShouldBeEmpty();
        diff.Nodes[0].Sides.Select(s => s?.Model).ShouldBe(["haiku", "haiku", "haiku", null]);
        diff.Nodes[1].Changed.ShouldBe(["missing", "model", "inputTokens", "costUsd"]);
        diff.Nodes[1].Sides[2].ShouldBeNull();
        (diff.Same, diff.Changed).ShouldBe((1, 1));
        diff.InputTokens.ShouldBe([1100L, 900L, 100L, 0L]);
    }
}
