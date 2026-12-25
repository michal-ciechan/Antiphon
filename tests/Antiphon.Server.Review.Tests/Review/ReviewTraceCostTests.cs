using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #166: the run trace's cost roll-up (the root equals the run's cost; a parent sums its children's
/// <c>gen_ai.usage.cost</c> or <c>antiphon.cost_usd</c> without counting a nested sub-agent twice), the root's models by
/// cost (the same with sessions on or off), each transcript turn's price-table estimate, and a model-cache hit's saving and origin.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceCostTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddMinutes(30);

    [Test]
    public void Root_cost_equals_the_sum_of_the_leaf_costs_without_counting_a_nested_sub_agent_twice()
    {
        // The #166 run: two reviewers that carry their cost only as antiphon.cost_usd (one with a nested claude-code
        // sub-agent that carries gen_ai.usage.cost, and transcript turns with no cost), and verify calls with gen_ai.usage.cost.
        List<ReviewTraceSpan> spans =
        [
            Span("root", null, "review octo/repo"),
            Span("iteration", "root", "iteration 1 (opened)"),
            Span("fanout", "iteration", "review"),
            Span("security", "fanout", "invoke_agent security", ("gen_ai.operation.name", "invoke_agent"), ("antiphon.cost_usd", 0.342d)),
            Span("claude-code", "security", "invoke_agent claude-code", ("gen_ai.operation.name", "invoke_agent"), ("gen_ai.usage.cost", 0.342d)),
            Span("turn-1", "claude-code", "chat claude-opus-4", ("gen_ai.operation.name", "chat"), ("gen_ai.usage.input_tokens", 2L),
                ("gen_ai.usage.output_tokens", 8L), ("gen_ai.usage.cache_read.input_tokens", 2424L)),
            Span("style", "fanout", "invoke_agent style", ("gen_ai.operation.name", "invoke_agent"), ("antiphon.cost_usd", 0.824d)),
            Span("turn-2", "style", "chat claude-sonnet", ("gen_ai.operation.name", "chat"), ("gen_ai.usage.input_tokens", 40L)),
            Span("verify", "iteration", "verify"),
            Span("verify-1", "verify", "chat gpt-5", ("gen_ai.operation.name", "chat"), ("gen_ai.usage.cost", 0.4d)),
            Span("verify-2", "verify", "chat gpt-5", ("gen_ai.operation.name", "chat"), ("gen_ai.usage.cost", 0.29d)),
        ];

        var rolled = ReviewTraceCosts.RollUp(spans, "root");

        // The leaves are the spans whose cost is their own and that no costed ancestor already covers.
        var byId = spans.ToDictionary(s => s.SpanId);
        var leaves = spans.Where(s => ReviewTraceCosts.OwnCost(s) is not null && !Ancestors(s, byId).Any(a => ReviewTraceCosts.OwnCost(a) is not null))
            .ToList();
        leaves.Select(s => s.SpanId).ShouldBe(["security", "style", "verify-1", "verify-2"], ignoreOrder: true);
        var leafSum = leaves.Sum(s => (decimal)ReviewTraceCosts.OwnCost(s)!.Value);
        leafSum.ShouldBe(1.856m);

        Cost(rolled, "root").ShouldBe((double)leafSum, "the root is the run's cost: both reviewers and verify");
        Cost(rolled, "iteration").ShouldBe(1.856d);
        Cost(rolled, "fanout").ShouldBe(1.166d, "the fan-out sums its reviewers' antiphon.cost_usd");
        Cost(rolled, "verify").ShouldBe(0.69d, "the verify node sums its calls' gen_ai.usage.cost");
        Cost(rolled, "security").ShouldBe(0.342d, "a reviewer keeps its own cost; its nested sub-agent is not added again");
        One(rolled, "claude-code").Attributes.ShouldContain(a => a.Key == "gen_ai.usage.cost", "a leaf keeps its own cost key");
        One(rolled, "claude-code").Attributes.ShouldNotContain(a => a.Key == "antiphon.cost_usd");
        One(rolled, "turn-1").Attributes.ShouldNotContain(a => a.Key == "antiphon.cost_usd", "nothing below a costed span is rolled up");

        // Rolling up twice changes nothing.
        ReviewTraceCosts.RollUp(rolled, "root").Select(s => Cost(s)).ShouldBe(rolled.Select(s => Cost(s)));
    }

    [Test]
    public void A_root_with_nothing_costed_below_still_carries_a_zero_cost()
    {
        var rolled = ReviewTraceCosts.RollUp([Span("root", null, "review"), Span("intake", "root", "intake")], "root");

        Cost(rolled, "root").ShouldBe(0d);
        One(rolled, "intake").Attributes.ShouldNotContain(a => a.Key == "antiphon.cost_usd");
    }

    [Test]
    public void Mapped_root_cost_and_models_are_the_runs_with_sessions_on_or_off()
    {
        var (run, security, _) = SampleRun();
        var session = Session(security,
        [
            Entry(1, TranscriptKinds.UserPrompt, 0, text: "review this"),
            Entry(2, TranscriptKinds.AssistantText, 2, api: "msg_1", text: "Reading.", usage: (2, 8, 2424, 10874), model: "claude-opus-4"),
            Entry(3, TranscriptKinds.TurnEnd, 3, api: "msg_1", stop: "end_turn", usage: (2, 8, 2424, 10874), model: "claude-opus-4"),
        ]);
        var expected = (double)run.Nodes.Sum(n => n.CostUsd);
        run.CostUsd = 0.69m; // as on the #166 run, the stored run cost holds only the verify calls

        var off = ReviewTraceMapper.Map(run, Now);
        var on = ReviewTraceMapper.Map(run, Now, sessions: [session]);
        var finished = TranscriptTraceFinisher.FinishRunTrace(on.Spans, TranscriptTraceOptions.For(false));

        foreach (var spans in new[] { off.Spans, on.Spans, (IReadOnlyList<ReviewTraceSpan>)finished })
        {
            Cost(spans[0]).ShouldBe(expected, "the root equals the sum of the run's execution costs");
            ((string[])Attr(spans[0], ReviewTraceCosts.ModelsKey)).ShouldBe(["claude-sonnet", "gpt-5", "claude-opus"],
                "the models are listed costliest first, whether sessions are on or off");
        }
        on.Spans.ShouldContain(s => s.Name == "chat claude-opus-4", "the session's turns are in the sessions trace");
    }

    [Test]
    public void Transcript_turns_are_priced_from_the_price_table_else_marked_unpriced()
    {
        var prices = new Dictionary<string, ReviewProviderPriceSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = new()
            {
                Prices = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude-opus-4"] = new ReviewModelPrice { Input = 5m, Output = 25m, CacheRead = 0.5m, CacheWrite = 6.25m },
                },
            },
        };
        List<ReviewTraceSpan> spans =
        [
            Span("reviewer", null, "invoke_agent security", ("gen_ai.operation.name", "invoke_agent"), ("antiphon.provider.alias", "claude-cli"),
                ("gen_ai.request.model", "claude-opus"), ("antiphon.cost_usd", 0.342d)),
            Span("turn-1", "reviewer", "chat claude-opus-4", ("gen_ai.operation.name", "chat"), ("gen_ai.response.model", "claude-opus-4"),
                ("gen_ai.usage.input_tokens", 2L), ("gen_ai.usage.output_tokens", 8L), ("gen_ai.usage.cache_read.input_tokens", 2424L),
                ("gen_ai.usage.cache_creation.input_tokens", 10874L)),
            Span("turn-2", "reviewer", "chat claude-haiku", ("gen_ai.operation.name", "chat"), ("gen_ai.response.model", "claude-haiku"),
                ("gen_ai.usage.input_tokens", 10L), ("gen_ai.usage.output_tokens", 1L)),
            Span("verify-1", null, "chat gpt-5", ("gen_ai.operation.name", "chat"), ("gen_ai.usage.input_tokens", 100L), ("gen_ai.usage.cost", 0.4d)),
        ];

        var priced = ReviewTraceCosts.PriceTurns(spans, prices);

        var turn = One(priced, "turn-1");
        // (2 x 5 + 8 x 25 + 2424 x 0.5 + 10874 x 6.25) / 1M
        ((double)Attr(turn, ReviewTraceCosts.TurnCostKey)).ShouldBe(0.0693845d, 1e-12);
        Attr(turn, ReviewTraceCosts.TurnCostSourceKey).ShouldBe(ReviewModelPricing.PriceTable);
        Attr(turn, ReviewTraceCosts.TurnPriceKey).ShouldBe("claude-cli:claude-opus-4", "the provider is the reviewer's alias");
        turn.Attributes.ShouldNotContain(a => a.Key == "gen_ai.usage.cost" || a.Key == "antiphon.cost_usd",
            "an estimate never uses the cost keys a backend or the roll-up sums");
        Attr(One(priced, "turn-2"), ReviewTraceCosts.TurnCostSourceKey).ShouldBe(ReviewModelPricing.Unpriced);
        One(priced, "turn-2").Attributes.ShouldNotContain(a => a.Key == ReviewTraceCosts.TurnCostKey);
        One(priced, "verify-1").ShouldBe(spans[3], "a call with its own cost keeps it");
        One(priced, "reviewer").ShouldBe(spans[0]);

        Attr(One(ReviewTraceCosts.PriceTurns(spans, null), "turn-1"), ReviewTraceCosts.TurnCostSourceKey)
            .ShouldBe(ReviewModelPricing.Unpriced, "with no price table a turn says it has no price");
    }

    [Test]
    public void A_cache_hit_call_carries_the_saving_and_the_run_its_answer_came_from()
    {
        var (run, _, select) = SampleRun();
        select.CacheStatus = ReviewModelCacheOutcome.Hit;
        select.CacheKey = "key-1";
        select.CacheSavedUsd = 0.21m;
        select.OutputJson = NodeDecisionFields.Write(new { selected = 1 }, [],
        [
            new DecisionCall("select", 0, "openai", "Http", "gpt-5", "ok", ["checks"], 0, 0, 0m, "actual", TimeSpan.FromMilliseconds(1)),
        ]);

        var trace = ReviewTraceMapper.Map(run, Now);
        var call = trace.Spans.Single(s => s.SpanId == ReviewTraceIds.Call(run.Id, select.Id, 0));
        Attr(call, ReviewTraceCosts.CacheStatusKey).ShouldBe(ReviewModelCacheOutcome.Hit);
        Attr(call, "antiphon.cache.saved_usd").ShouldBe(0.21d);
        Attr(call, ReviewTraceCosts.CacheKeyKey).ShouldBe("key-1");
        ReviewTraceCosts.CacheHitKeys(trace.Spans).ShouldBe(["key-1"]);

        var origin = Guid.NewGuid();
        var made = ReviewTraceCosts.WithCacheOrigins(trace.Spans, new Dictionary<string, ReviewModelCacheOriginDto>
        {
            ["key-1"] = new(T0.AddDays(-1), 3, origin, Guid.NewGuid(), "select", null, 1, null),
        });
        var stamped = made.Single(s => s.SpanId == call.SpanId);
        Attr(stamped, ReviewTraceCosts.CacheOriginRunKey).ShouldBe(origin.ToString());
        Attr(stamped, ReviewTraceCosts.CacheOriginNodeKey).ShouldBe("select");
        Attr(stamped, ReviewTraceCosts.CacheCachedAtKey).ShouldBe(T0.AddDays(-1).ToString("O"));

        var hidden = ReviewTraceCosts.WithCacheOrigins(trace.Spans, new Dictionary<string, ReviewModelCacheOriginDto>
        {
            ["key-1"] = new(T0.AddDays(-1), 3, null, null, null, null, null, null),
        }).Single(s => s.SpanId == call.SpanId);
        hidden.Attributes.ShouldNotContain(a => a.Key == ReviewTraceCosts.CacheOriginRunKey, "a run the viewer cannot read is not named");
        hidden.Attributes.ShouldContain(a => a.Key == ReviewTraceCosts.CacheCachedAtKey);
    }

    private static (ReviewRun Run, ReviewNodeExecution Security, ReviewNodeExecution Select) SampleRun()
    {
        var runId = Guid.NewGuid();
        var select = Node(runId, "select", ReviewNodeKind.Decision, 1, null);
        select.Provider = "openai";
        select.Model = "gpt-5";
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 2, null);
        var security = Reviewer(runId, 3, "security", "claude-opus", 0.342m);
        var style = Reviewer(runId, 4, "style", "claude-sonnet", 0.824m);
        var verify = Node(runId, "verify", ReviewNodeKind.Completion, 5, null);
        verify.Provider = "openai";
        verify.Model = "gpt-5";
        verify.InputTokens = 900;
        verify.OutputTokens = 90;
        verify.CostUsd = 0.69m;
        verify.CostBasis = "actual";
        verify.OutputJson = NodeDecisionFields.Write(new { kept = 1 }, [],
        [
            new DecisionCall("verify", 0, "openai", "Http", "gpt-5", "ok", ["verdict"], 500, 50, 0.4m, "actual", TimeSpan.FromSeconds(2)),
            new DecisionCall("verify", 0, "openai", "Http", "gpt-5", "ok", ["verdict"], 400, 40, 0.29m, "actual", TimeSpan.FromSeconds(2)),
        ]);
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = "https://github.example/api/v3/|1",
            Title = "change", AuthorLogin = "octocat", BaseSha = "base", HeadSha = "head", CreatedAt = T0,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done, DryRun = true,
            StartedAt = T0, UpdatedAt = T0.AddMinutes(25),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [select, fanOut, security, style, verify],
        };
        return (run, security, select);
    }

    private static ReviewNodeExecution Reviewer(Guid runId, int sequence, string item, string model, decimal cost)
    {
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, sequence, item);
        reviewer.Provider = "delegate-claudecode";
        reviewer.Model = model;
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1000;
        reviewer.OutputTokens = 200;
        reviewer.CostUsd = cost;
        reviewer.CostBasis = "api-equivalent";
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 1));
        return reviewer;
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, string? item) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, Summary = $"{nodeId} done", StartedAt = T0, CompletedAt = T0.AddMinutes(25),
    };

    private static ReviewerSessionTranscript Session(ReviewNodeExecution reviewer, IReadOnlyList<TranscriptEntry> entries)
    {
        var sessionId = Guid.NewGuid();
        return new ReviewerSessionTranscript(reviewer.Id, ReviewPackTaskIdentity.ForAttempt(reviewer.RunId, 1, reviewer.ItemKey!, reviewer.Id, 1),
            1, sessionId, AgentKind.ClaudeCode, true, T0.AddMinutes(20), entries.Select(ReviewerTranscriptRow.From).ToList(), RowsTruncated: false);
    }

    private static TranscriptEntry Entry(long sequence, string kind, int minute, string? api = null, string? text = null,
        (int? Input, int? Output, int? CacheRead, int? CacheCreation)? usage = null, string? model = null, string? stop = null) => new()
    {
        Id = Guid.NewGuid(), Sequence = sequence, Kind = kind, Timestamp = T0.AddMinutes(minute), CreatedAt = T0.AddMinutes(minute),
        ApiCallId = api, Text = text, Model = model, StopReason = stop, InputTokens = usage?.Input, OutputTokens = usage?.Output,
        CacheReadTokens = usage?.CacheRead, CacheCreationTokens = usage?.CacheCreation,
    };

    private static ReviewTraceSpan Span(string id, string? parent, string name, params (string Key, object Value)[] attributes) =>
        new(id, parent, name, ReviewTraceMapper.KindInternal, T0, T0.AddMinutes(1), ReviewTraceMapper.StatusOk, null,
            attributes.Select(a => new KeyValuePair<string, object>(a.Key, a.Value)).ToList(), []);

    private static IEnumerable<ReviewTraceSpan> Ancestors(ReviewTraceSpan span, IReadOnlyDictionary<string, ReviewTraceSpan> byId)
    {
        for (var at = span; at.ParentSpanId is { } parent && byId.TryGetValue(parent, out var next); at = next)
            yield return next;
    }

    private static ReviewTraceSpan One(IEnumerable<ReviewTraceSpan> spans, string id) => spans.Single(s => s.SpanId == id);

    private static double? Cost(IEnumerable<ReviewTraceSpan> spans, string id) => Cost(One(spans, id));

    private static double? Cost(ReviewTraceSpan span) => span.Attributes.Where(a => a.Key == "antiphon.cost_usd").Select(a => (double?)a.Value).SingleOrDefault();

    private static object Attr(ReviewTraceSpan span, string key) => span.Attributes.Single(a => a.Key == key).Value;
}
