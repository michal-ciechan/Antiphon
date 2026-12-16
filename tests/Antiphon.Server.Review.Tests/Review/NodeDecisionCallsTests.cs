using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #128: a Decision or Completion execution stores every chain call behind its usage in <c>decisionCalls</c>, beside its
/// output and the GitHub #104 answer traces, bounded like the rest of a node's stored output; a Prompt execution keeps its own
/// attempts and other kinds store nothing extra.
/// </summary>
[Category("Unit")]
public class NodeDecisionCallsTests
{
    private static readonly DateTime Began = new(2026, 12, 3, 9, 30, 0, DateTimeKind.Utc);

    [Test]
    public void A_decision_execution_stores_each_call_beside_its_output_and_answer_traces()
    {
        var answers = new[]
        {
            new DecisionAnswerTrace("changeKind", "bugfix", 0.9, null, false, "openai", "gpt-mini", 0.8, true,
                [new DecisionEscalation("jev", "openai", 0.55, 0.8)]),
        };
        var calls = new[]
        {
            new DecisionCall("categorise", 0, "jev", "Http", "jev-1", "ok", ["changeKind", "reach"], 100, 10, 0.001m, "actual",
                TimeSpan.FromMilliseconds(250)) { StartedAt = Began, PublicDiagnostic = "provider said: secret-ish detail" },
            new DecisionCall("categorise", 1, "openai", "Http", "gpt-mini", "ok", ["changeKind"], 200, 20, 0.004m, "api-equivalent",
                TimeSpan.FromMilliseconds(900)) { StartedAt = Began.AddSeconds(1) },
        };
        var usage = NodeUsage.From(calls, 0.005m) with { AnswerTraces = answers };

        var json = NodeDecisionFields.StoredOutput(ReviewNodeKind.Decision, new { changeKind = "bugfix" }, usage).ShouldNotBeNull();

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("changeKind").GetString().ShouldBe("bugfix");
        root.GetProperty("decisionAnswers").GetArrayLength().ShouldBe(1);
        root.TryGetProperty("decisionCallsOmitted", out _).ShouldBeFalse("nothing was left out");
        var first = root.GetProperty("decisionCalls")[0];
        first.EnumerateObject().Select(p => p.Name).ShouldBe([
            "chain", "entry", "provider", "transport", "model", "outcome", "questions", "questionCount", "inputTokens", "outputTokens",
            "costUsd", "costBasis", "latencyMs", "startedAt",
        ]);
        first.GetProperty("latencyMs").GetInt64().ShouldBe(250);
        first.GetProperty("startedAt").GetDateTime().ShouldBe(Began);
        json.ShouldNotContain("secret-ish", Case.Sensitive, "a provider diagnostic is never stored");

        var execution = new ReviewNodeExecution { Kind = ReviewNodeKind.Decision, OutputJson = json };
        var (read, omitted) = NodeDecisionFields.ReadCalls(execution);
        omitted.ShouldBe(0);
        read.ShouldBe([
            new DecisionCallTrace("categorise", 0, "jev", "Http", "jev-1", "ok", read[0].Questions, 2, 100, 10, 0.001m, "actual", 250, Began),
            new DecisionCallTrace("categorise", 1, "openai", "Http", "gpt-mini", "ok", read[1].Questions, 1, 200, 20, 0.004m, "api-equivalent",
                900, Began.AddSeconds(1)),
        ]);
        read[0].Questions.ShouldBe(["changeKind", "reach"]);

        var dto = NodeDecisionFields.Read(execution).ShouldNotBeNull();
        dto.ChangeKind.ShouldBe("bugfix");
        dto.Answers.ShouldNotBeNull().Single().Escalated.ShouldBeTrue("the GitHub #104 traces still read");
        dto.Calls.ShouldNotBeNull().Count.ShouldBe(2);
        dto.CallsOmitted.ShouldBe(0);
    }

    [Test]
    public void The_stored_list_is_capped_and_its_text_truncated()
    {
        var questions = Enumerable.Range(0, NodeDecisionFields.MaxStoredQuestions + 4).Select(i => $"q{i}").ToList();
        var longName = new string('p', NodeDecisionFields.MaxStoredText + 50);
        var calls = Enumerable.Range(0, NodeDecisionFields.MaxStoredCalls + 6)
            .Select(i => new DecisionCall("verify", i, longName, "Seat", null, "timeout", questions, 0, 0, 0m, "actual", TimeSpan.Zero))
            .ToList();
        var usage = NodeUsage.From(calls, 0m);

        var json = NodeDecisionFields.StoredOutput(ReviewNodeKind.Completion, new { kept = 1 }, usage).ShouldNotBeNull();

        var (read, omitted) = NodeDecisionFields.ReadCalls(new ReviewNodeExecution { Kind = ReviewNodeKind.Completion, OutputJson = json });
        read.Count.ShouldBe(NodeDecisionFields.MaxStoredCalls);
        read.Select(c => c.Entry).ShouldBe(Enumerable.Range(0, NodeDecisionFields.MaxStoredCalls), "the first calls, in the order made");
        omitted.ShouldBe(6);
        read[0].Provider.Length.ShouldBe(NodeDecisionFields.MaxStoredText);
        read[0].Questions.Count.ShouldBe(NodeDecisionFields.MaxStoredQuestions);
        read[0].QuestionCount.ShouldBe(NodeDecisionFields.MaxStoredQuestions + 4);
        read[0].Model.ShouldBeNull();

        // A surrogate pair straddling the cut is dropped whole rather than split.
        var emoji = new string('a', NodeDecisionFields.MaxStoredText - 1) + "\U0001F600";
        NodeDecisionFields.Bound([new DecisionCall("c", 0, emoji, "Http", null, "ok", [], 0, 0, 0m, "actual", TimeSpan.Zero)])
            .Single().Provider.ShouldBe(new string('a', NodeDecisionFields.MaxStoredText - 1));
    }

    [Test]
    public void Only_decision_and_completion_executions_with_output_store_calls()
    {
        var calls = new[] { new DecisionCall("chain", 0, "p", "Http", "m", "ok", ["q"], 1, 1, 0.01m, "actual", TimeSpan.FromSeconds(1)) };
        var usage = NodeUsage.From(calls, 0.01m);

        NodeDecisionFields.StoredOutput(ReviewNodeKind.Prompt, new { title = "x" }, usage).ShouldBe("""{"title":"x"}""",
            "a Prompt execution keeps its own attempts in its output");
        NodeDecisionFields.StoredOutput(ReviewNodeKind.Code, new { fixedCount = 1 }, usage).ShouldBe("""{"fixedCount":1}""");
        NodeDecisionFields.StoredOutput(ReviewNodeKind.Decision, null, usage).ShouldBeNull("no output, no answers: nothing is stored");
        NodeDecisionFields.StoredOutput(ReviewNodeKind.Decision, new { changeKind = "docs" }, null).ShouldBe("""{"changeKind":"docs"}""");
        NodeDecisionFields.StoredOutput(ReviewNodeKind.Completion, new[] { 1, 2 }, usage).ShouldBe("[1,2]",
            "an output that is not an object is stored as it is");

        var older = new ReviewNodeExecution { Kind = ReviewNodeKind.Decision, OutputJson = """{"changeKind":"docs"}""" };
        NodeDecisionFields.ReadCalls(older).Calls.ShouldBeEmpty("a row stored before GitHub #128 has no calls");
        NodeDecisionFields.Read(older).ShouldNotBeNull().Calls.ShouldBeNull();
        NodeDecisionFields.ReadCalls(new ReviewNodeExecution { Kind = ReviewNodeKind.Decision, OutputJson = "{broken" }).Calls.ShouldBeEmpty();
    }

    [Test]
    public void Usage_added_across_chain_runs_keeps_every_call_in_order()
    {
        var first = NodeUsage.From([new DecisionCall("a", 0, "p", "Http", "m", "ok", ["q1"], 1, 1, 0.01m, "actual", TimeSpan.Zero)], 0.01m);
        var second = NodeUsage.From([new DecisionCall("b", 0, "p", "Http", "m", "ok", ["q2"], 2, 2, 0.02m, "actual", TimeSpan.Zero)], 0.02m);

        NodeUsage.Add(first, second)!.Calls.Select(c => c.Chain).ShouldBe(["a", "b"]);
    }
}
