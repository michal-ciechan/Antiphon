using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #254: a reply read as deferred defers its finding (a trusted person's non-blocker), a quote reply keeps its answer with the
/// finding it quotes, an accepted reply follows <c>Disputes:AcceptedReply</c>, a trusted accepted or deferred reply the finding stays
/// open after quiets the fix check, and a PR comment answer goes through the author's accepted-risk policy like a thread reply.
/// In-memory findings and a fake decision model; no database, no code host.
/// </summary>
[Category("Unit")]
public sealed class ReviewReplyDeferralTests
{
    private const string Chain = "decisions-default";
    private static readonly DateTime Created = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Created.AddHours(2);

    // The comment from the issue: a GitHub quote reply that answers F4 and mentions F3 and F5 in passing.
    private const string QuoteReply = """
        > **F4** minor · `src/Service.cs:480`: String outcomes from two constant classes are grouped by inline membership lists in several places

        Agreed. Deferred, together with F3: [TICKET-12](https://tracker.example/TICKET-12).

        The outcome table belongs with the split; the follow-up adds one outcome record.

        Meanwhile, the F5 fix adds no new outcome.
        """;

    [Test]
    public void A_quote_reply_is_one_statement_bound_to_the_quoted_finding_only()
    {
        var statements = ReviewConversationReplies.Statements(QuoteReply);

        var statement = statements.ShouldHaveSingleItem("a quote keeps the paragraphs after it until the next quote or key line");
        statement.ShouldStartWith("> **F4** minor");
        statement.ShouldContain("Agreed. Deferred, together with F3");
        statement.ShouldContain("Meanwhile, the F5 fix");
        var (f3, f4, f5) = (Finding("F3"), Finding("F4"), Finding("F5"));
        var binding = ReviewConversationReplies.Bind(statement, [f3, f4, f5]).ShouldNotBeNull();
        binding.Findings.ShouldBe([f4], "a key the answer mentions in passing does not move it to that finding");
        binding.Text.ShouldBe(statement);
        ReviewConversationReplies.AnswerOf(statement).ShouldStartWith("Agreed. Deferred");

        ReviewConversationReplies.Bind("> **F4** quoted with nothing said", [f4]).ShouldBeNull("a bare quote answers nothing");
        ReviewConversationReplies.Statements("> **F4** first\n\nDeferred.\n\n> **F5** second\n\nFixed in abc1234.")
            .ShouldBe(["> **F4** first\n\nDeferred.", "> **F5** second\n\nFixed in abc1234."], "the next quote starts the next statement");
        ReviewConversationReplies.Statements("F2: covered\nF8: also covered").ShouldBe(["F2: covered", "F8: also covered"], "key lines still split");
    }

    [Test]
    public async Task A_deferred_pr_comment_answer_defers_the_non_blocker_with_its_ticket_link()
    {
        var (f3, f4, f5) = (Finding("F3"), Finding("F4"), Finding("F5"));
        var model = Model("deferred", 0.88);

        var events = await ApplyCommentAsync([f3, f4, f5], QuoteReply, model);

        var evt = events.ShouldHaveSingleItem("only the quoted finding gets the answer");
        evt.FindingId.ShouldBe(f4.Id);
        (evt.Action, evt.ReasonCategory, evt.Intent).ShouldBe((ReviewFindingAction.Defer, (ReviewReasonCategory?)ReviewReasonCategory.FixLater,
            (ReviewReplyIntent?)ReviewReplyIntent.Deferred));
        evt.Text.ShouldContain("[TICKET-12](https://tracker.example/TICKET-12)", Case.Sensitive, "the ticket link stays on the event");
        evt.Text.ShouldContain("> **F4** minor", Case.Sensitive, "the event keeps the whole statement");
        f4.Status.ShouldBe(ReviewFindingStatus.Deferred);
        (f3.Status, f5.Status).ShouldBe((ReviewFindingStatus.Open, ReviewFindingStatus.Open));
        f4.Flags.ShouldNotContain(ReviewReplyEffects.AcknowledgedFlag, "a deferred finding is not open: the fix check skips it anyway");
        var state = model.Requests.ShouldHaveSingleItem().State.ReplaceLineEndings("\n");
        state.ShouldContain("Reply:\nAgreed. Deferred", Case.Sensitive, "the classifier reads the answer, not the quoted header");
        state.ShouldNotContain("> **F4**");
        model.Requests[0].Questions[0].Options.Select(o => o.Value).ShouldContain("deferred");
    }

    [Test]
    public async Task A_deferred_answer_on_a_blocker_keeps_it_open_and_marks_it_acknowledged()
    {
        var blocker = Finding("F4", ReviewSeverity.Blocker);

        var evt = (await ApplyCommentAsync([blocker], "F4: Deferred to TICKET-12, after the release.", Model("deferred", 0.9))).ShouldHaveSingleItem();

        (evt.Action, evt.Intent, evt.ReasonCategory).ShouldBe((ReviewFindingAction.Reply, (ReviewReplyIntent?)ReviewReplyIntent.Deferred, (ReviewReasonCategory?)null),
            "a blocker keeps the NotABlocker rule");
        blocker.Status.ShouldBe(ReviewFindingStatus.Open);
        blocker.Flags.ShouldContain(ReviewReplyEffects.AcknowledgedFlag);
        ReviewReplyEffects.Acknowledgement(blocker).ShouldBe(evt);
    }

    [Test]
    public async Task An_accepted_answer_is_quiet_by_default_and_accept_settles_a_non_blocker()
    {
        var quiet = Finding("F4");
        await ApplyCommentAsync([quiet], "F4: Agreed, that is a fair point.", Model("accepted", 0.9));
        quiet.Status.ShouldBe(ReviewFindingStatus.Open, "agreed but not fixed: still right, still open");
        quiet.Flags.ShouldContain(ReviewReplyEffects.AcknowledgedFlag);

        var settled = Finding("F4");
        await ApplyCommentAsync([settled], "F4: Agreed, that is a fair point.", Model("accepted", 0.9),
            new ReviewDisputeSettings { AcceptedReply = "Accept" });
        settled.Status.ShouldBe(ReviewFindingStatus.Accepted);
        settled.Flags.ShouldNotContain(ReviewReplyEffects.AcknowledgedFlag);
        settled.Events.ShouldContain(e => e.ActorLogin == ReviewWalk.BotLogin && e.Text!.Contains("AcceptedReply: accept"));

        var blocker = Finding("F4", ReviewSeverity.Blocker);
        await ApplyCommentAsync([blocker], "F4: Agreed, that is a fair point.", Model("accepted", 0.9),
            new ReviewDisputeSettings { AcceptedReply = "accept" });
        (blocker.Status, blocker.Flags.Contains(ReviewReplyEffects.AcknowledgedFlag)).ShouldBe((ReviewFindingStatus.Open, true));
    }

    [Test]
    public async Task The_authors_by_design_pr_comment_answer_goes_through_the_author_policy()
    {
        var finding = Finding("F4");

        await ApplyCommentAsync([finding], "F4: by design", model: null, new ReviewDisputeSettings { AuthorAcceptsRisk = "accept" });

        finding.Status.ShouldBe(ReviewFindingStatus.Accepted, "the PR comment path applies AuthorAcceptsRisk as the thread path does");
        finding.Events.ShouldContain(e => e.Text!.Contains(ReviewDisputes.Marker(ReviewDisputes.AuthorAccepted)));
    }

    [Test]
    [Arguments("dana", "COLLABORATOR", ReviewFindingStatus.Deferred)]
    [Arguments("author", null, ReviewFindingStatus.Deferred)]
    [Arguments("passer-by", "CONTRIBUTOR", ReviewFindingStatus.Open)]
    [Arguments("passer-by", null, ReviewFindingStatus.Open)]
    public async Task A_deferred_thread_reply_defers_only_for_the_author_or_a_trusted_association(string login, string? association,
        ReviewFindingStatus expected)
    {
        var run = Run();
        var finding = Finding("F4", runId: run.Id);
        finding.ExternalCommentId = "c1";
        var thread = new CodeHostReviewThread("T1", false, false, finding.FilePath, finding.LineStart,
        [
            new CodeHostThreadComment("c1", "antiphon", "**F4** title", Created.AddMinutes(1), null),
            new CodeHostThreadComment("901", login, "Agreed; deferred to TICKET-12.", Created.AddMinutes(5), null, association),
        ]);
        var findings = new List<ReviewFinding> { finding };
        var classified = await ReviewReplyIntents.ClassifyAsync(ReviewThreadSync.PendingReplies(findings, [thread]), new ReviewReplyIntentSettings(),
            ChainOf(Model("deferred", 0.9)), null, CancellationToken.None);
        var events = new List<ReviewFindingEvent>();

        ReviewThreadSync.Apply(run, findings, [thread], Now, _ => { }, e => { events.Add(e); if (!finding.Events.Contains(e)) finding.Events.Add(e); },
            classified: classified);

        finding.Status.ShouldBe(expected);
        var evt = events.ShouldHaveSingleItem();
        evt.Action.ShouldBe(expected == ReviewFindingStatus.Deferred ? ReviewFindingAction.Defer : ReviewFindingAction.Reply);
        finding.Flags.Contains(ReviewReplyEffects.AcknowledgedFlag).ShouldBeFalse("deferred and closed, or not a trusted person's word");
    }

    [Test]
    public void A_later_trusted_reply_that_says_something_else_clears_the_acknowledgement()
    {
        var run = Run();
        var finding = Finding("F4", ReviewSeverity.Blocker, run.Id);
        var accepted = Reply(finding, ReviewReplyIntent.Accepted, Created.AddMinutes(5));
        ReviewReplyEffects.Apply(run, finding, accepted, trusted: true, null, Now, _ => { });
        finding.Flags.ShouldContain(ReviewReplyEffects.AcknowledgedFlag);

        var stranger = Reply(finding, ReviewReplyIntent.Question, Created.AddMinutes(6));
        ReviewReplyEffects.Apply(run, finding, stranger, trusted: false, null, Now, _ => { });
        finding.Flags.ShouldContain(ReviewReplyEffects.AcknowledgedFlag, "an untrusted reply changes nothing");

        var question = Reply(finding, ReviewReplyIntent.Question, Created.AddMinutes(7));
        ReviewReplyEffects.Apply(run, finding, question, trusted: true, null, Now, _ => { });
        finding.Flags.ShouldNotContain(ReviewReplyEffects.AcknowledgedFlag);
        ReviewReplyEffects.Acknowledgement(finding).ShouldBeNull();
    }

    [Test]
    public void Deferred_is_a_classifier_outcome_that_maps_to_defer()
    {
        ReviewReplyIntents.ParseOutcome("deferred").ShouldBe(ReviewReplyIntent.Deferred);
        ReviewReplyIntents.ParseOutcome("accepted").ShouldBe(ReviewReplyIntent.Accepted);
        ReviewReplyIntents.ParseOutcome("other").ShouldBe(ReviewReplyIntent.Other);
        ReviewReplyIntents.Outcomes.Select(o => ReviewReplyIntents.ParseOutcome(o.Value)!.Value).ShouldBe(
            Enum.GetValues<ReviewReplyIntent>().Except([ReviewReplyIntent.FixedOrWillFix, ReviewReplyIntent.FixClaimed]), ignoreOrder: true,
            "one choice per outcome; GitHub #382: the old merged one and the unbacked claim are never answers");
        ReviewReplyIntents.ActionOf(ReviewReplyIntent.Deferred).ShouldBe(ReviewFindingAction.Defer);
        ReviewReplyIntents.ActionOf(ReviewReplyIntent.Accepted).ShouldBe(ReviewFindingAction.Reply);
        new ReviewDisputeSettings().AcceptedMode().ShouldBe(ReviewDisputeSettings.Quiet);
        new ReviewDisputeSettings { AcceptedReply = "nonsense" }.AcceptedMode().ShouldBe(ReviewDisputeSettings.Quiet);
        new ReviewDisputeSettings().With(new ReviewRepoDisputeSettings { AcceptedReply = "accept" }).AcceptedMode().ShouldBe(ReviewDisputeSettings.Accept);
    }

    private static ReviewFindingEvent Reply(ReviewFinding finding, ReviewReplyIntent intent, DateTime at)
    {
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = ReviewReplyIntents.ActionOf(intent),
            ActorLogin = "dana",
            Text = "reply",
            Intent = intent,
            CreatedAt = at,
        };
        finding.Events.Add(evt);
        return evt;
    }

    private static async Task<List<ReviewFindingEvent>> ApplyCommentAsync(IReadOnlyList<ReviewFinding> findings, string body, FakeModel? model,
        ReviewDisputeSettings? disputes = null)
    {
        var run = Run();
        foreach (var finding in findings)
            finding.RunId = run.Id;
        var events = new List<ReviewFindingEvent>();
        await ReviewConversationReplies.ApplyAsync(run, findings, [new CodeHostConversationComment("c1", 12, "author", "NONE", body, Created.AddMinutes(10))],
            [], null, "author", true, new ReviewReplyIntentSettings { Enabled = model is not null }, ChainOf(model), null, Now, evt =>
            {
                events.Add(evt);
                var finding = findings.First(f => f.Id == evt.FindingId);
                if (!finding.Events.Contains(evt))
                    finding.Events.Add(evt);
            }, null, CancellationToken.None, disputes);
        return events.Where(e => e.ActorLogin != ReviewWalk.BotLogin).ToList();
    }

    private static ReviewRun Run() => new()
    {
        Id = Guid.NewGuid(),
        Status = ReviewRunStatus.AwaitingFixes,
        Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 12, AuthorLogin = "author" },
    };

    private static ReviewFinding Finding(string key, ReviewSeverity severity = ReviewSeverity.Minor, Guid? runId = null) => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId ?? Guid.Empty,
        Key = key,
        Title = $"Title of {key}, long enough to be a title",
        FilePath = "src/Service.cs",
        LineStart = 480,
        Anchor = "a",
        Body = "b",
        Severity = severity,
        Status = ReviewFindingStatus.Open,
        CreatedAt = Created,
        UpdatedAt = Created,
    };

    private static FakeModel Model(string outcome, double confidence) => new()
    {
        Answer = (name, kind) => name == ReviewReplyIntents.IntentName(0) ? new DecisionAnswer(name, kind, outcome, confidence, null, false) : null,
    };

    private static DecisionChain? ChainOf(FakeModel? model)
    {
        if (model is null)
            return null;
        var settings = new ReviewDecisionSettings
        {
            Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
            Chains = { [Chain] = [new() { Provider = "cheap" }] },
        };
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    /// <summary>Answers from <see cref="Answer"/>; a missing answer is a refusal.</summary>
    private sealed class FakeModel : IDecisionModel
    {
        public Func<string, DecisionQuestionKind, DecisionAnswer?> Answer { get; init; } = (_, _) => null;
        public List<DecisionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            var answers = request.Questions.Select(q => Answer(q.Name, q.Kind)).Where(a => a is not null)
                .ToDictionary(a => a!.Name, a => a!, StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }
}
