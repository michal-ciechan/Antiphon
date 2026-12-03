using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #112: the mapping of a stored review run onto OTel GenAI spans (with OpenInference beside them), the
/// OTLP/JSON and JSONL writers, and the export service's format check and read scope over the in-memory store.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceExportTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddMinutes(30);

    [Test]
    public void Run_maps_to_a_nested_trace_with_usage_only_on_model_calls()
    {
        var (run, nodes) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);

        trace.TraceId.ShouldBe(run.Id.ToString("N"));
        trace.Spans.Count.ShouldBe(10); // run, iteration, six executions, two Prompt chain calls
        trace.Spans.Select(s => s.SpanId).Distinct().Count().ShouldBe(10);
        trace.Spans.ShouldAllBe(s => s.SpanId.Length == 16 && s.SpanId.All(c => Uri.IsHexDigit(c)));

        var root = trace.Spans[0];
        root.ParentSpanId.ShouldBeNull();
        root.Name.ShouldBe("review octo/repo#7");
        root.End.ShouldBe(Now, "an open run ends at export time");
        Attr(root, "antiphon.run.open").ShouldBe(true);
        Attr(root, "gen_ai.conversation.id").ShouldBe(run.Id.ToString());
        Has(root, "gen_ai.usage.input_tokens").ShouldBeFalse("roll-ups never use gen_ai.usage.*");
        root.Events.Select(e => e.Name).ShouldBe(["antiphon.gate.opened", "antiphon.gate.decided"]);

        var iteration = Named(trace, "iteration 1 (opened)");
        iteration.ParentSpanId.ShouldBe(root.SpanId);

        var fanOut = SpanOf(trace, nodes.FanOut);
        var reviewer = SpanOf(trace, nodes.Reviewer);
        fanOut.ParentSpanId.ShouldBe(iteration.SpanId);
        reviewer.ParentSpanId.ShouldBe(fanOut.SpanId, "a fan-out item nests under its fan-out");
        reviewer.Name.ShouldBe("invoke_agent security");
        Attr(reviewer, "gen_ai.operation.name").ShouldBe("invoke_agent");
        Attr(reviewer, "openinference.span.kind").ShouldBe("AGENT");
        Attr(reviewer, "gen_ai.request.model").ShouldBe("claude-opus");
        Attr(reviewer, "gen_ai.usage.input_tokens").ShouldBe(1000L);
        Attr(reviewer, "llm.token_count.total").ShouldBe(1200L);
        Attr(reviewer, "antiphon.cost_basis").ShouldBe("api-equivalent");
        reviewer.Events.Where(e => e.Name == "antiphon.agent_task")
            .Select(e => (string)e.Attributes.Single(a => a.Key == "antiphon.agent_task.id").Value)
            .ShouldBe([
                ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", nodes.Reviewer.Id, 1).ToString(),
                ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", nodes.Reviewer.Id, 2).ToString(),
            ]);

        var categorise = SpanOf(trace, nodes.Categorise);
        Attr(categorise, "gen_ai.operation.name").ShouldBe("chat");
        Attr(categorise, "antiphon.decision.change_kind").ShouldBe("feature");
        ((string[])Attr(categorise, "antiphon.decision.categories")).ShouldBe(["api"]);
        categorise.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);

        var intake = SpanOf(trace, nodes.Intake);
        Attr(intake, "openinference.span.kind").ShouldBe("CHAIN");
        Has(intake, "gen_ai.operation.name").ShouldBeFalse();

        var prompt = SpanOf(trace, nodes.Prompt);
        Has(prompt, "gen_ai.usage.input_tokens").ShouldBeFalse("the chain calls carry the Prompt node's usage");
        var calls = trace.Spans.Where(s => s.ParentSpanId == prompt.SpanId).ToList();
        calls.Select(c => c.Name).ShouldBe(["chat haiku", "chat sonnet"]);
        calls.ShouldAllBe(c => c.Kind == ReviewTraceMapper.KindClient);
        calls[0].StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        calls[0].StatusMessage.ShouldBe("timeout");
        calls[0].Start.ShouldBe(nodes.Prompt.StartedAt!.Value);
        calls[0].End.ShouldBe(calls[1].Start);
        (calls[1].End - calls[1].Start).ShouldBe(TimeSpan.FromSeconds(2));
        Attr(calls[1], "antiphon.timing").ShouldBe("derived");

        var verify = SpanOf(trace, nodes.Verify);
        verify.End.ShouldBe(Now);
        Attr(verify, "antiphon.in_progress").ShouldBe(true);
        verify.StatusCode.ShouldBe(ReviewTraceMapper.StatusUnset);

        // Every token is counted once: on the model-call leaves only.
        trace.Spans.Sum(s => Has(s, "gen_ai.usage.input_tokens") ? (long)Attr(s, "gen_ai.usage.input_tokens") : 0L)
            .ShouldBe(run.Nodes.Sum(n => n.InputTokens));

        // Span ids are stable across exports.
        ReviewTraceMapper.Map(run, Now.AddHours(1)).Spans.Select(s => s.SpanId).ShouldBe(trace.Spans.Select(s => s.SpanId));
    }

    [Test]
    public void Failed_node_carries_an_error_status_with_its_redacted_first_line()
    {
        var (run, nodes) = SampleRun();
        nodes.Intake.Status = ReviewNodeStatus.Failed;
        nodes.Intake.Summary = "token ghp_" + new string('a', 36) + " rejected\nsecond line";
        var span = SpanOf(ReviewTraceMapper.Map(run, Now), nodes.Intake);

        span.StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        span.StatusMessage.ShouldBe("token ghp_*** rejected");
        ((string)Attr(span, "antiphon.summary")).ShouldNotContain("aaaaaaaa");
    }

    [Test]
    public void Otlp_json_has_the_export_request_shape()
    {
        var (run, _) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);
        using var document = JsonDocument.Parse(ReviewTraceWriter.ToOtlpJson(trace));

        var resource = document.RootElement.GetProperty("resourceSpans")[0];
        resource.GetProperty("resource").GetProperty("attributes")[0].GetProperty("value").GetProperty("stringValue").GetString()
            .ShouldBe(ReviewTraceWriter.ServiceName);
        var scope = resource.GetProperty("scopeSpans")[0];
        scope.GetProperty("scope").GetProperty("name").GetString().ShouldBe(ReviewTraceWriter.ScopeName);
        var spans = scope.GetProperty("spans").EnumerateArray().ToList();
        spans.Count.ShouldBe(trace.Spans.Count);

        var root = spans[0];
        root.GetProperty("traceId").GetString().ShouldBe(run.Id.ToString("N"));
        root.TryGetProperty("parentSpanId", out _).ShouldBeFalse();
        root.GetProperty("kind").GetInt32().ShouldBe(1);
        root.GetProperty("startTimeUnixNano").GetString().ShouldBe(((T0 - DateTime.UnixEpoch).Ticks * 100).ToString());

        var reviewer = spans.Single(s => s.GetProperty("name").GetString() == "invoke_agent security");
        var tokens = reviewer.GetProperty("attributes").EnumerateArray()
            .Single(a => a.GetProperty("key").GetString() == "gen_ai.usage.input_tokens");
        tokens.GetProperty("value").GetProperty("intValue").GetString().ShouldBe("1000", "OTLP/JSON writes 64-bit integers as strings");
        reviewer.GetProperty("status").GetProperty("code").GetInt32().ShouldBe(1);
    }

    [Test]
    public void Jsonl_is_a_header_then_one_span_per_line()
    {
        var (run, _) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);
        var lines = ReviewTraceWriter.ToJsonLines(trace).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(trace.Spans.Count + 1);
        using (var header = JsonDocument.Parse(lines[0]))
        {
            header.RootElement.GetProperty("type").GetString().ShouldBe("trace");
            header.RootElement.GetProperty("schema").GetString().ShouldBe(ReviewTraceMapper.Schema);
            header.RootElement.GetProperty("runId").GetGuid().ShouldBe(run.Id);
        }
        foreach (var line in lines.Skip(1))
        {
            using var span = JsonDocument.Parse(line);
            span.RootElement.GetProperty("type").GetString().ShouldBe("span");
            span.RootElement.GetProperty("attributes").ValueKind.ShouldBe(JsonValueKind.Object);
        }
        using var reviewer = JsonDocument.Parse(lines.Single(l => l.Contains("\"invoke_agent security\"")));
        reviewer.RootElement.GetProperty("attributes").GetProperty("gen_ai.usage.output_tokens").GetInt64().ShouldBe(200);
    }

    [Test]
    public async Task Service_checks_the_format_and_the_viewer_scope()
    {
        var store = new InMemoryReviewStore();
        var (granted, _) = SampleRun(Granted);
        var (hidden, _) = SampleRun(Other);
        store.Runs.AddRange(granted, hidden);
        var service = new ReviewTraceExportService(store, Reads(store), Outsider, TimeProvider.System);

        var otlp = await service.ExportAsync(granted.Id, null, CancellationToken.None);
        otlp.ContentType.ShouldBe("application/json");
        otlp.Content.ShouldContain("\"resourceSpans\"");
        (await service.ExportAsync(granted.Id, " JSONL ", CancellationToken.None)).ContentType.ShouldBe("application/x-ndjson");
        await Should.ThrowAsync<ValidationException>(() => service.ExportAsync(granted.Id, "xml", CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => service.ExportAsync(hidden.Id, "otlp", CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => service.ExportAsync(Guid.NewGuid(), "otlp", CancellationToken.None));
    }

    private const string Granted = "https://github.example/api/v3/|1";
    private const string Other = "https://github.example/api/v3/|2";
    private static readonly ReviewViewer Outsider = new("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { Granted });

    private static ReviewReadScope Reads(IReviewStore store) => new(store,
        Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } }),
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

    private sealed record SampleNodes(
        ReviewNodeExecution Intake,
        ReviewNodeExecution Categorise,
        ReviewNodeExecution FanOut,
        ReviewNodeExecution Reviewer,
        ReviewNodeExecution Prompt,
        ReviewNodeExecution Verify);

    private static (ReviewRun Run, SampleNodes Nodes) SampleRun(string repositoryKey = Granted)
    {
        var runId = Guid.NewGuid();
        var intake = Node(runId, "intake", ReviewNodeKind.Code, 1, 0, 1);
        var categorise = Node(runId, "categorise", ReviewNodeKind.Decision, 2, 1, 2);
        categorise.Provider = "openai";
        categorise.Model = "gpt-mini";
        categorise.InputTokens = 300;
        categorise.OutputTokens = 40;
        categorise.CostUsd = 0.01m;
        categorise.CostBasis = "actual";
        categorise.OutputJson = """{"changeKind":"feature","categories":["api"]}""";
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 3, 2, 10);
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, 4, 2, 9, "security");
        reviewer.Provider = "claude";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1000;
        reviewer.OutputTokens = 200;
        reviewer.CostUsd = 0.5m;
        reviewer.CostBasis = "api-equivalent";
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 2));
        var prompt = Node(runId, "summarise", ReviewNodeKind.Prompt, 5, 10, 13);
        prompt.InputTokens = 500;
        prompt.OutputTokens = 50;
        prompt.OutputJson = ReviewWalk.ToJson(new PromptOutput(new Dictionary<string, string> { ["title"] = "ok" },
        [
            new PromptAttempt("haiku", "timeout", "haiku", 200, 0, 0m, "actual", 1000),
            new PromptAttempt("sonnet", "ok", "sonnet", 300, 50, 0.02m, "actual", 2000),
        ]));
        var verify = Node(runId, "verify", ReviewNodeKind.Completion, 6, 13, null);
        verify.Status = ReviewNodeStatus.Running;

        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = repositoryKey, PrNumber = 7,
            Title = "change", AuthorLogin = "octocat", BaseSha = "base", HeadSha = "head", CreatedAt = T0,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Verify,
            StartedAt = T0, UpdatedAt = T0.AddMinutes(13), CostUsd = 0.53m,
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [intake, categorise, fanOut, reviewer, prompt, verify],
            Gates =
            [
                new ReviewGate
                {
                    Id = Guid.NewGuid(), RunId = runId, Kind = ReviewGateKind.ReviewGate, Iteration = 1, OpenedAt = T0.AddMinutes(1),
                    DecidedAt = T0.AddMinutes(2), Decision = ReviewGateDecision.Approve, DecidedBy = "octocat",
                },
            ],
        };
        return (run, new SampleNodes(intake, categorise, fanOut, reviewer, prompt, verify));
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, int startMinute, int? endMinute,
        string? item = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, Summary = $"{nodeId} done",
        StartedAt = T0.AddMinutes(startMinute), CompletedAt = endMinute is { } end ? T0.AddMinutes(end) : null,
    };

    private static ReviewTraceSpan SpanOf(ReviewTrace trace, ReviewNodeExecution node) =>
        trace.Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.execution_id" && (string)a.Value == node.Id.ToString()));

    private static ReviewTraceSpan Named(ReviewTrace trace, string name) => trace.Spans.Single(s => s.Name == name);

    private static bool Has(ReviewTraceSpan span, string key) => span.Attributes.Any(a => a.Key == key);

    private static object Attr(ReviewTraceSpan span, string key) => span.Attributes.Single(a => a.Key == key).Value;
}
