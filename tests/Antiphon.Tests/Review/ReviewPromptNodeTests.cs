using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public partial class ReviewPromptNodeTests
{
    private const string Template = "PROMPT_SENTINEL: summarise {{input.verify}} in one line.";

    [Test]
    public async Task Prompt_node_stores_only_the_parsed_output()
    {
        var sent = new List<CompletionRequest>();
        var (walk, node, execution) = Prompt((request, _) =>
        {
            sent.Add(request);
            return Answer("  {\"summary\":\"Line one\\r\\nLine two\"}  ", 0.01m);
        });

        var step = ReviewWorkflowSteps.Resolve(node);
        step.ShouldNotBeNull("the prompt kind must route to a registered step");
        var result = await step.Run(walk, node, execution, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var stored = ReviewWalk.ToJson(result.Output!);
        using var json = JsonDocument.Parse(stored);
        json.RootElement.GetProperty("values").GetProperty("summary").GetString().ShouldBe("Line one\nLine two");
        stored.ShouldNotContain("PROMPT_SENTINEL", customMessage: "the prompt must not be stored");
        stored.ShouldNotContain("keptCount", customMessage: "input data must not be stored");
        stored.ShouldNotContain("\\r\\n", customMessage: "only the normalized parsed text is stored, not the raw response");
        result.Summary.ShouldNotContain("Line one");
        result.Usage!.CostUsd.ShouldBe(0.01m);
        sent.ShouldHaveSingleItem().Inputs.ShouldHaveSingleItem().Name.ShouldBe("input.verify");
    }

    [Test]
    public async Task Malformed_prompt_answer_falls_through_and_records_spend()
    {
        var (walk, node, execution) = Prompt((_, options) => options.ProviderId == "primary"
            ? Answer("Here is the result: {\"summary\":\"Wrapped\"}", 0.01m)
            : Answer("{\"summary\":\"Second answer\"}", 0.02m));

        var step = ReviewWorkflowSteps.Resolve(node);
        step.ShouldNotBeNull("the prompt kind must route to a registered step");
        var result = await step.Run(walk, node, execution, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var stored = ReviewWalk.ToJson(result.Output!);
        using var json = JsonDocument.Parse(stored);
        json.RootElement.GetProperty("values").GetProperty("summary").GetString().ShouldBe("Second answer");
        json.RootElement.GetProperty("attempts").EnumerateArray()
            .Select(a => (a.GetProperty("provider").GetString(), a.GetProperty("outcome").GetString()))
            .ShouldBe([("primary", "SchemaFailure"), ("fallback", "ok")]);
        result.Usage!.CostUsd.ShouldBe(0.03m, "the schema-failed paid call stays in the node spend");
        result.Usage.InputTokens.ShouldBe(20);
        result.Usage.Provider.ShouldBe("fallback");
        stored.ShouldNotContain("Wrapped");
    }

    [Test]
    public void Validator_accepts_a_prompt_node_and_rejects_an_unknown_kind()
    {
        WorkflowDefinition.TryParseKind("prompt", out var kind).ShouldBeTrue("prompt must be a node kind");
        var workflow = WithPrompt(PromptNode(kind));

        var valid = ReviewWorkflowValidator.Validate(workflow);
        valid.Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();

        var unknown = ReviewWorkflowValidator.Validate(WithPrompt(PromptNode((ReviewNodeKind)(-1))));
        unknown.Diagnostics.ShouldContain(d => d.Code == ReviewWorkflowValidator.Codes.InvalidKind && d.NodeIds.Contains("compose"));

        var withRun = ReviewWorkflowValidator.Validate(WithPrompt(PromptNode(kind) with { Run = "Publish" }));
        withRun.Valid.ShouldBeFalse("a prompt is handled by its kind and cannot name a step");
    }

    // GH-63 remainder (1): a Prompt's accepted output is a typed input of a later Prompt.
    [Test]
    public async Task C2110_prompt_reads_a_prior_prompt_as_a_typed_input()
    {
        var sent = new List<CompletionRequest>();
        var draft = PromptNode(ReviewNodeKind.Prompt) with { Id = "draft" };
        var draftRow = new ReviewNodeExecution
        {
            NodeId = "draft", Sequence = 2, Iteration = 1, Kind = ReviewNodeKind.Prompt, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new PromptOutput(new Dictionary<string, string> { ["summary"] = "DRAFT_SENTINEL" }, [])),
        };
        var (walk, node, execution) = Prompt((request, _) =>
        {
            sent.Add(request);
            return Answer("{\"summary\":\"Polished\"}", 0.01m);
        }, p => p["inputs"] = new List<object?> { "draft" }, p => p["prompt"] = "Polish {{input.draft}}.", [draft], [draftRow]);

        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, execution, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var input = sent.ShouldHaveSingleItem().Inputs.ShouldHaveSingleItem();
        input.Name.ShouldBe("input.draft");
        input.Body.ShouldContain("DRAFT_SENTINEL", customMessage: "a succeeded Prompt's fields are a typed input, not [Unavailable]");
        ReviewWorkflowValidator.Validate(walk.Workflow).Diagnostics
            .Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();
    }

    // GH-63 remainder (2): context: [diff, findings] adds the pinned diff and kept findings above the bar; other keys are refused.
    [Test]
    public async Task C2110_prompt_context_adds_the_pinned_diff_and_eligible_findings()
    {
        var sent = new List<CompletionRequest>();
        var collateRow = new ReviewNodeExecution
        {
            NodeId = "collate", Sequence = 0, Iteration = 1, Kind = ReviewNodeKind.Join, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new CollateOutput(
                [Candidate("kept", ReviewSeverity.Major, 0.9, "KEPT_TITLE"), Candidate("dropped", ReviewSeverity.Major, 0.9, "DROPPED_TITLE"),
                    Candidate("low", ReviewSeverity.Minor, 0.1, "BELOW_BAR_TITLE")], [], [])),
        };
        var (walk, node, execution) = Prompt((request, _) =>
        {
            sent.Add(request);
            return Answer("{\"summary\":\"With context\"}", 0.01m);
        }, p => p["context"] = new List<object?> { "diff", "findings" },
            p => p["prompt"] = "Summarise {{context.diff}} and {{context.findings}} with {{input.verify}}.", [], [collateRow],
            verifyKept: ["kept", "low"], diff: "DIFF_SENTINEL");

        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, execution, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded, result.Summary);
        var inputs = sent.ShouldHaveSingleItem().Inputs.ToDictionary(i => i.Name, i => i.Body);
        inputs.ShouldContainKey("context.diff", "context: [diff, findings] adds named context blocks");
        inputs["context.diff"].ShouldContain("DIFF_SENTINEL");
        inputs["context.findings"].ShouldContain("KEPT_TITLE");
        inputs["context.findings"].ShouldNotContain("DROPPED_TITLE");
        inputs["context.findings"].ShouldNotContain("BELOW_BAR_TITLE");
        ReviewWorkflowValidator.Validate(walk.Workflow).Diagnostics
            .Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();

        var unknown = ReviewWorkflowValidator.Validate(WithPrompt(node with
        {
            Params = new Dictionary<string, object?>(node.Params) { ["context"] = new List<object?> { "secrets" } },
        }));
        unknown.Diagnostics.ShouldContain(d => d.Code == ReviewWorkflowValidator.Codes.InvalidParameter && d.Field == "context");
        var undeclared = ReviewWorkflowValidator.Validate(WithPrompt(node with
        {
            Params = new Dictionary<string, object?>(node.Params) { ["context"] = new List<object?> { "diff" } },
        }));
        undeclared.Diagnostics.ShouldContain(d => d.Field == "prompt", "{{context.findings}} needs findings in context");
    }

    // GH-63 remainder (3): an explicit timeout bounds the whole chain with the existing timed-out failure; the validator bounds it.
    [Test]
    public async Task C2110_prompt_timeout_bounds_the_chain_and_is_validated()
    {
        var (walk, node, execution) = Prompt(null, p => p["timeout"] = 1L, lease: 30,
            slow: async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return Answer("{\"summary\":\"never\"}", 0m);
            });

        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, execution, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Failed);
        result.Summary.ShouldContain("no answer within 1s");
        started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        ReviewWorkflowValidator.Validate(walk.Workflow).Diagnostics
            .Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).ShouldBeEmpty();
        foreach (var bad in new object?[] { 0L, 601L, 1.5d, "soon" })
        {
            var invalid = ReviewWorkflowValidator.Validate(WithPrompt(node with
            {
                Params = new Dictionary<string, object?>(node.Params) { ["timeout"] = bad },
            }));
            invalid.Diagnostics.ShouldContain(d => d.Code == ReviewWorkflowValidator.Codes.InvalidParameter && d.Field == "timeout",
                $"timeout {bad} must be refused");
        }
    }

    private static FindingCandidate Candidate(string cid, ReviewSeverity severity, double confidence, string title) =>
        new(cid, "g", "none", severity, confidence, $"src/{cid}.cs", 3, null, true, "anchor", title, "body", null, [], null);

    private static WorkflowNode PromptNode(ReviewNodeKind kind) => new("compose", kind, null, "Writes a short overview.",
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["inputs"] = new List<object?> { "verify" },
            ["chain"] = ReviewCompletionSettings.DefaultChain,
            ["onFailure"] = "continue",
            ["outputSchema"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["summary"] = "string" },
            ["prompt"] = Template,
        });

    private static WorkflowDefinition WithPrompt(WorkflowNode prompt, WorkflowDefinition? workflow = null, string after = "verify")
    {
        workflow ??= ReviewWorkflowYaml.LoadDefault();
        var edge = workflow.Edges.Single(e => e.From == after && e.To == "publish");
        var edges = workflow.Edges.ToList();
        var at = edges.IndexOf(edge);
        edges[at] = edge with { To = prompt.Id };
        edges.Insert(at + 1, edge with { From = prompt.Id });
        return workflow with { Nodes = [.. workflow.Nodes, prompt], Edges = edges };
    }

    private static (ReviewWalk Walk, WorkflowNode Node, ReviewNodeExecution Execution) Prompt(
        Func<CompletionRequest, CompletionOptions, CompletionResult>? complete,
        Action<Dictionary<string, object?>>? edit = null,
        Action<Dictionary<string, object?>>? edit2 = null,
        IReadOnlyList<WorkflowNode>? before = null,
        IReadOnlyList<ReviewNodeExecution>? rows = null,
        IReadOnlyList<string>? verifyKept = null,
        string? diff = null,
        int lease = 300,
        Func<CancellationToken, Task<CompletionResult>>? slow = null)
    {
        WorkflowDefinition.TryParseKind("prompt", out var kind).ShouldBeTrue("prompt must be a node kind");
        var node = PromptNode(kind);
        var parameters = new Dictionary<string, object?>(node.Params, StringComparer.Ordinal);
        edit?.Invoke(parameters);
        edit2?.Invoke(parameters);
        node = node with { Params = parameters };
        var settings = new ReviewCompletionSettings();
        settings.Providers["primary"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
        settings.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
        settings.Chains[ReviewCompletionSettings.DefaultChain] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        var host = new ScriptedCodeHost();
        host.Open(1, "Title", "author", "base-sha", "head-sha", [], diff ?? "");
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var services = new ServiceCollection()
            .AddSingleton(new CompletionChain([new ScriptedModel(complete, slow)], Options.Create(settings), NullLogger<CompletionChain>.Instance))
            .AddSingleton(Options.Create(new ReviewExecutorSettings { LeaseSeconds = lease }))
            .AddSingleton(Options.Create(new ReviewPolicySettings()))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
            .BuildServiceProvider();
        var verify = new ReviewNodeExecution
        {
            NodeId = "verify", Sequence = 1, Iteration = 1, Kind = ReviewNodeKind.Completion, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new VerifyOutput(verifyKept ?? ["kept"], [], true)),
        };
        var execution = new ReviewNodeExecution
        {
            NodeId = node.Id, Sequence = 3, Iteration = 1, Kind = kind, Status = ReviewNodeStatus.Running,
        };
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var after = "verify";
        foreach (var prior in before ?? [])
        {
            workflow = WithPrompt(prior, workflow, after);
            after = prior.Id;
        }
        var run = new ReviewRun
        {
            Nodes = [.. rows ?? [], verify, execution],
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1, BaseSha = "base-sha", HeadSha = "head-sha" },
        };
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration { Iteration = 1, BaseSha = "base-sha", HeadSha = "head-sha" },
            WithPrompt(node, workflow, after), TimeProvider.System);
        return (walk, node, execution);
    }

    private static CompletionResult Answer(string text, decimal cost) =>
        new(text, new DecisionUsage(10, 5), cost, "actual", new DecisionServedBy("served", "Http", "model-x"));

    private sealed class ScriptedModel(
        Func<CompletionRequest, CompletionOptions, CompletionResult>? complete,
        Func<CancellationToken, Task<CompletionResult>>? slow = null) : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == ReviewCompletionDialects.OpenAiChat;

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            slow is not null ? slow(ct) : Task.FromResult(complete!(request, options));
    }
}
