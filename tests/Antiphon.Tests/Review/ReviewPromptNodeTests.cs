using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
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
public class ReviewPromptNodeTests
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

    private static WorkflowNode PromptNode(ReviewNodeKind kind) => new("compose", kind, null, "Writes a short overview.",
        new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["inputs"] = new List<object?> { "verify" },
            ["chain"] = ReviewCompletionSettings.DefaultChain,
            ["onFailure"] = "continue",
            ["outputSchema"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["summary"] = "string" },
            ["prompt"] = Template,
        });

    private static WorkflowDefinition WithPrompt(WorkflowNode prompt)
    {
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var edge = workflow.Edges.Single(e => e.From == "verify" && e.To == "publish");
        var edges = workflow.Edges.ToList();
        var at = edges.IndexOf(edge);
        edges[at] = edge with { To = prompt.Id };
        edges.Insert(at + 1, edge with { From = prompt.Id });
        return workflow with { Nodes = [.. workflow.Nodes, prompt], Edges = edges };
    }

    private static (ReviewWalk Walk, WorkflowNode Node, ReviewNodeExecution Execution) Prompt(
        Func<CompletionRequest, CompletionOptions, CompletionResult> complete)
    {
        WorkflowDefinition.TryParseKind("prompt", out var kind).ShouldBeTrue("prompt must be a node kind");
        var node = PromptNode(kind);
        var settings = new ReviewCompletionSettings();
        settings.Providers["primary"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
        settings.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
        settings.Chains[ReviewCompletionSettings.DefaultChain] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        var services = new ServiceCollection()
            .AddSingleton(new CompletionChain([new ScriptedModel(complete)], Options.Create(settings), NullLogger<CompletionChain>.Instance))
            .AddSingleton(Options.Create(new ReviewExecutorSettings()))
            .BuildServiceProvider();
        var verify = new ReviewNodeExecution
        {
            NodeId = "verify", Sequence = 1, Iteration = 1, Kind = ReviewNodeKind.Completion, Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new VerifyOutput(["kept"], [], true)),
        };
        var execution = new ReviewNodeExecution
        {
            NodeId = node.Id, Sequence = 2, Iteration = 1, Kind = kind, Status = ReviewNodeStatus.Running,
        };
        var walk = new ReviewWalk(services, null!, new ReviewRun { Nodes = [verify, execution] }, new ReviewIteration { Iteration = 1 },
            WithPrompt(node), TimeProvider.System);
        return (walk, node, execution);
    }

    private static CompletionResult Answer(string text, decimal cost) =>
        new(text, new DecisionUsage(10, 5), cost, "actual", new DecisionServedBy("served", "Http", "model-x"));

    private sealed class ScriptedModel(Func<CompletionRequest, CompletionOptions, CompletionResult> complete) : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == ReviewCompletionDialects.OpenAiChat;

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            Task.FromResult(complete(request, options));
    }
}
