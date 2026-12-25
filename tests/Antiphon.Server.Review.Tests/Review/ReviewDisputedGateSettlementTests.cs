using System.Net;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #336: a disputed findings gate follows its findings (a finding settled anywhere is marked settled, by whom, and the gate
/// closes as superseded when none is left), thread sync writes an event when a thread's state moves a finding, and a reply that
/// quotes the review body or sums up every fix binds item by item to the findings it names. In memory; no database, no network.
/// </summary>
[Category("Unit")]
public sealed class ReviewDisputedGateSettlementTests
{
    private static readonly DateTime Created = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Created.AddHours(3);

    [Test]
    public void A_listed_finding_settled_elsewhere_is_marked_settled_by_whom_and_the_gate_closes_when_it_was_the_last()
    {
        var (f5, f10) = (Disputed("F5"), Disputed("F10"));
        var gate = Gate(f5, f10);
        f5.Status = ReviewFindingStatus.Dismissed;
        f5.Events.Add(Event(f5, ReviewFindingAction.Dismiss, "mcoder", "Accepted risk", Created.AddHours(1)));

        ReviewDisputes.Reconcile(gate, [f5, f10], Now).ShouldBeTrue();

        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned, "F10 is still disputed");
        var details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons);
        var settled = details.Single(r => r.FindingKey == "F5");
        (settled.Settled, settled.SettledBy, settled.SettledAt).ShouldBe(("dismissed", "mcoder", (DateTime?)Created.AddHours(1)));
        details.Single(r => r.FindingKey == "F10").Settled.ShouldBeNull();
        ReviewDisputes.Reconcile(gate, [f5, f10], Now).ShouldBeFalse("nothing new to mark");

        f10.Status = ReviewFindingStatus.Accepted;
        f10.Events.Add(Event(f10, ReviewFindingAction.Reply, "lee",
            $"The thread was resolved on GitHub by lee, so the finding is accepted. {ReviewThreadSync.StateMarker("T10", "resolved")}", Created.AddHours(2)));
        f10.Events.Add(Event(f10, ReviewFindingAction.Reply, "dana", "Thanks!", Created.AddHours(2.5)));

        ReviewDisputes.Reconcile(gate, [f5, f10], Now).ShouldBeTrue();

        gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        gate.DecidedAt.ShouldBe(Now);
        gate.Reasons[^1].ShouldBe(ReviewDisputes.SupersededReason);
        details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons);
        details[^1].ShouldBe(new ReviewGateReason(ReviewGateReasons.Text, ReviewDisputes.SupersededReason), "the panel reads the details");
        var accepted = details.Single(r => r.FindingKey == "F10");
        (accepted.Settled, accepted.SettledBy).ShouldBe(("accepted", "lee"), "the event that settled it, not a later thank-you");
    }

    [Test]
    public void A_gate_decision_marks_only_the_finding_it_decides_and_reconcile_while_deciding_does_not_close_the_gate()
    {
        var (f5, f10) = (Disputed("F5"), Disputed("F10"));
        var gate = Gate(f5, f10);

        ReviewDisputes.MarkDecided(gate, "F10", ReviewDisputes.Kept, "lee", Now);
        ReviewDisputes.Reconcile(gate, [f5, f10], Now, close: false);

        gate.Status.ShouldBe(ReviewQueueItemStatus.Unassigned);
        gate.Reasons.ShouldNotContain(ReviewDisputes.SupersededReason);
        var details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons);
        (details.Single(r => r.FindingKey == "F10").Settled, details.Single(r => r.FindingKey == "F10").SettledBy).ShouldBe(("kept", "lee"));
        details.Single(r => r.FindingKey == "F5").Settled.ShouldBeNull();
    }

    [Test]
    public void A_resolved_thread_moves_a_disputed_finding_to_accepted_with_an_event_naming_who_resolved_it_and_a_reopen_says_so_too()
    {
        var run = Run();
        var finding = Disputed("F10", run.Id);
        finding.ExternalCommentId = "c10";
        var events = new List<ReviewFindingEvent>();

        ReviewThreadSync.Apply(run, [finding], [Thread("T10", resolved: true, resolvedBy: "lee")], Now, _ => { }, events.Add);

        finding.Status.ShouldBe(ReviewFindingStatus.Accepted);
        var evt = events.ShouldHaveSingleItem();
        (evt.Action, evt.ActorLogin, evt.SyncState).ShouldBe((ReviewFindingAction.Reply, "lee", ReviewSyncState.NotApplicable));
        evt.Text.ShouldBe("The thread was resolved on GitHub by lee, so the finding is accepted and its dispute settled. (code host thread T10 resolved)");
        ReviewThreadSync.IsStateEvent(evt).ShouldBeTrue();
        finding.Events.ShouldContain(evt);
        ReviewDisputes.Settler(finding).ShouldBe(evt);

        ReviewThreadSync.Apply(run, [finding], [Thread("T10", resolved: true, resolvedBy: "lee")], Now.AddMinutes(1), _ => { }, events.Add);
        events.Count.ShouldBe(1, "no change, no event");

        ReviewThreadSync.Apply(run, [finding], [Thread("T10", resolved: false)], Now.AddMinutes(2), _ => { }, events.Add);
        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        (events[^1].ActorLogin, events[^1].Text).ShouldBe((ReviewWalk.BotLogin,
            "The thread was reopened on GitHub, so the finding is open again. (code host thread T10 reopened)"));
    }

    [Test]
    public void A_thread_resolved_by_an_unknown_person_is_said_without_a_name_and_an_imported_thread_writes_no_event()
    {
        var run = Run();
        var open = Finding("F1", run.Id);
        open.ExternalCommentId = "c1";
        var events = new List<ReviewFindingEvent>();
        var imported = new List<ReviewFinding>();
        var foreign = new CodeHostReviewThread("T2", true, false, "src/Other.cs", 4,
            [new CodeHostThreadComment("x1", "someone", "Please rename this.", Created, null)]) { ResolvedBy = "someone" };

        ReviewThreadSync.Apply(run, [open], [Thread("T1", resolved: true, comment: "c1"), foreign], Now, imported.Add, events.Add);

        open.Status.ShouldBe(ReviewFindingStatus.Accepted);
        var evt = events.ShouldHaveSingleItem("the thread imported already resolved is not a change");
        (evt.FindingId, evt.ActorLogin, evt.ActorDisplayName).ShouldBe((open.Id, ReviewWalk.BotLogin, "Antiphon"));
        evt.Text.ShouldBe("The thread was resolved on GitHub, so the finding is accepted. (code host thread T1 resolved)");
        imported.ShouldHaveSingleItem().Status.ShouldBe(ReviewFindingStatus.Accepted);
    }

    [Test]
    public void Items_of_a_reply_bind_to_the_finding_each_names_and_a_finding_quote_still_binds_its_finding()
    {
        var (f2, f3, f4, f5, f7) = (Finding("F2"), Finding("F3"), Finding("F4"), Finding("F5"), Finding("F7"));
        IReadOnlyList<ReviewFinding> all = [f2, f3, f4, f5, f7];

        var summary = ReviewConversationReplies.BindItems("cache race fixed in abc1234; F4 removed the duplicate block; F7: by design, the client is reusable.", all);
        summary.Select(b => (string.Join(",", b.Findings.Select(f => f.Key)), b.Text)).ShouldBe([
            ("F4", "F4 removed the duplicate block;"),
            ("F7", "F7: by design, the client is reusable."),
        ]);

        ReviewConversationReplies.BindItems("F2 and F3 are both fixed in abc1234.", all).ShouldHaveSingleItem().Findings.ShouldBe([f2, f3],
            "one item naming two findings stays one binding");
        var kept = ReviewConversationReplies.BindItems("F3: I disagree; the retry is intentional.", all).ShouldHaveSingleItem();
        (kept.Findings.ShouldHaveSingleItem(), kept.Text).ShouldBe((f3, "F3: I disagree; the retry is intentional."), "one finding keeps its whole answer");

        var listed = ReviewConversationReplies.BindItems("- **F4**: removed\n- **F7**: by design, see F4 for the other half", all);
        listed.Select(b => b.Findings.ShouldHaveSingleItem().Key).ShouldBe(["F4", "F7"], "an item opening with a key is that finding's");

        var quote = ReviewConversationReplies.BindItems("> **F4** minor · `src/Service.cs:480`: grouped lists\n\nAgreed. Deferred, together with F3.", all)
            .ShouldHaveSingleItem();
        quote.Findings.ShouldBe([f4], "GitHub #254: a quote of one finding still binds the answer to it");
    }

    [Test]
    public void A_quote_of_the_review_body_is_context_so_a_general_answer_binds_to_nothing()
    {
        var (f4, f5) = (Finding("F4"), Finding("F5"));

        ReviewConversationReplies.BindItems(BodyQuote + "\n\nThanks, everything is addressed in abc1234.", [f4, f5]).ShouldBeEmpty(
            "the body lists F5, but the answer names no finding");
        var named = ReviewConversationReplies.BindItems(BodyQuote + "\n\nF4: removed the duplicate block.", [f4, f5]).ShouldHaveSingleItem();
        (named.Findings.ShouldHaveSingleItem(), named.Text).ShouldBe((f4, "F4: removed the duplicate block."));
    }

    [Test]
    public async Task A_summary_reply_on_the_review_body_disputes_no_body_listed_finding_it_does_not_mention()
    {
        var run = Run();
        var (f4, f5, f7) = (Finding("F4", run.Id), Finding("F5", run.Id), Finding("F7", run.Id));
        var events = new List<ReviewFindingEvent>();
        var body = BodyQuote + "\n\ncache race fixed in abc1234; F4 removed the duplicate block; F7 is by design, the client is reusable.";

        await ReviewConversationReplies.ApplyAsync(run, [f4, f5, f7], [],
            [new CodeHostSubmittedReview("r9", 12, "author", "NONE", body, "COMMENTED", Created.AddMinutes(30))],
            null, "author", true, new ReviewReplyIntentSettings { Enabled = false }, null, null, Now, evt =>
            {
                events.Add(evt);
                var finding = new[] { f4, f5, f7 }.First(f => f.Id == evt.FindingId);
                if (!finding.Events.Contains(evt))
                    finding.Events.Add(evt);
            }, null, CancellationToken.None);

        events.ShouldNotContain(e => e.FindingId == f5.Id, "F5 is only listed in the quoted body");
        f5.Status.ShouldBe(ReviewFindingStatus.Open);
        f7.Status.ShouldBe(ReviewFindingStatus.Disputed, "the item that names F7 disputes it");
        events.Single(e => e.FindingId == f7.Id && e.ActorLogin == "author").Text!.ShouldStartWith("F7 is by design");
        events.Single(e => e.FindingId == f4.Id).Text!.ShouldStartWith("F4 removed the duplicate block;");
        f4.Status.ShouldBe(ReviewFindingStatus.Open);
    }

    [Test]
    public async Task The_thread_listing_says_who_resolved_a_resolved_thread()
    {
        var queries = new List<string>();
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        var host = new GitHubCodeHost(new HttpClient(new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/graphql")
            {
                queries.Add(await request.Content!.ReadAsStringAsync());
                return Json("""
                    { "data": { "node": { "reviewThreads": { "pageInfo": { "hasNextPage": false, "endCursor": null }, "nodes": [
                      { "id": "PRRT_1", "isResolved": true, "isOutdated": false, "path": "src/Lease.cs", "line": 13, "resolvedBy": { "login": "lee" },
                        "comments": { "nodes": [ { "databaseId": 5001, "body": "F1", "createdAt": "2026-12-17T10:00:00Z", "author": { "login": "antiphon-bot" } } ] } },
                      { "id": "PRRT_2", "isResolved": true, "isOutdated": false, "path": "src/Lease.cs", "line": 20, "resolvedBy": null,
                        "comments": { "nodes": [ { "databaseId": 5002, "body": "F2", "createdAt": "2026-12-17T10:00:00Z", "author": { "login": "antiphon-bot" } } ] } },
                      { "id": "PRRT_3", "isResolved": false, "isOutdated": false, "path": "src/Lease.cs", "line": 30, "resolvedBy": { "login": "lee" },
                        "comments": { "nodes": [ { "databaseId": 5003, "body": "F3", "createdAt": "2026-12-17T10:00:00Z", "author": { "login": "antiphon-bot" } } ] } }
                    ] } } } }
                    """);
            }

            return request.RequestUri.PathAndQuery == "/api/v3/repositories/501/pulls/42"
                ? Json("""{ "number": 42, "node_id": "PR_kwDO42" }""")
                : throw new InvalidOperationException($"Unexpected request {request.RequestUri}");
        })), Options.Create(settings), new CodeHostResponseCache());

        var threads = await host.ListReviewThreadsAsync(new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/widgets", 42,
            Repository: new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501)), CancellationToken.None);

        threads.Select(t => t.ResolvedBy).ShouldBe(["lee", null, null], "an open thread has no resolver");
        queries.ShouldHaveSingleItem().ShouldContain("resolvedBy { login }");
    }

    [Test]
    public async Task C2599_general_lead_in_cannot_dispute_the_only_named_item()
    {
        var run = Run();
        var (f4, f5) = (Finding("F4", run.Id), Finding("F5", run.Id));
        var events = new List<ReviewFindingEvent>();
        var signals = new List<ReviewLearnSignal>();
        var review = new CodeHostSubmittedReview("r9", 12, "author", "NONE",
            BodyQuote + "\n\nThe cache policy is by design. F4 fixed in abc1234.", "COMMENTED", Created.AddMinutes(30));
        Task ApplyAsync() => ReviewConversationReplies.ApplyAsync(run, [f4, f5], [], [review],
            null, "author", true, new ReviewReplyIntentSettings { Enabled = false }, null, null, Now,
            events.Add, signals.Add, CancellationToken.None);

        await ApplyAsync();

        var reply = f4.Events.ShouldHaveSingleItem();
        reply.Action.ShouldBe(ReviewFindingAction.Reply, "GitHub #382: a claim nothing backs yet");
        reply.Intent.ShouldBe(ReviewReplyIntent.FixClaimed);
        f4.Status.ShouldBe(ReviewFindingStatus.WillFix);
        reply.Text.ShouldBe("F4 fixed in abc1234.\n\n(pr review r9 F4)");
        events.ShouldHaveSingleItem().Id.ShouldBe(reply.Id);
        var signal = signals.ShouldHaveSingleItem();
        signal.FindingId.ShouldBe(f4.Id);
        signal.FindingEventId.ShouldBe(reply.Id);
        signal.Outcome.ShouldBe(ReviewReplyIntent.FixClaimed);
        f5.Status.ShouldBe(ReviewFindingStatus.Open);
        f5.Events.ShouldBeEmpty();

        await ApplyAsync();

        events.ShouldHaveSingleItem().Id.ShouldBe(reply.Id);
        signals.ShouldHaveSingleItem().Id.ShouldBe(signal.Id);
        f4.Events.ShouldHaveSingleItem().Id.ShouldBe(reply.Id);
        f5.Events.ShouldBeEmpty();
    }

    [Test]
    public void C2599_each_item_uses_its_own_key_title_or_location()
    {
        var (f4, f5, f7) = (Finding("F4"), Finding("F5"), Finding("F7"));
        f4.Title = "Avoid a redundant check";
        f5.Title = "Remove the duplicate import";
        f7.Title = "Handle cancellation in the worker";
        (f5.FilePath, f7.FilePath, f7.LineStart) = ("src/Imports.cs", "src/Job.cs", 42);
        IReadOnlyList<ReviewStatementBinding> Bind(string text) => ReviewConversationReplies.BindItems(text, [f4, f5, f7]);

        var items = Bind("- **F4**: removed; Remove the duplicate import is intentional.\nsrc/Job.cs:42 fixed.");
        items.Count.ShouldBe(3);
        items.Select(b => (b.Findings.ShouldHaveSingleItem().Key, b.Text, b.Ambiguous)).ShouldBe([
            ("F4", "- **F4**: removed;", false),
            ("F5", "Remove the duplicate import is intentional.", false),
            ("F7", "src/Job.cs:42 fixed.", false),
        ]);
        Bind("F4 and F5 are fixed.").ShouldHaveSingleItem().Findings.ShouldBe([f4, f5]);
        Bind("- **F7**: by design, see F4").ShouldHaveSingleItem().Findings.ShouldBe([f7]);
        const string successive = "F4: fixed. F4: verified. Tests pass.";
        var joined = Bind(successive).ShouldHaveSingleItem();
        joined.Findings.ShouldBe([f4]);
        joined.Text.ShouldBe(successive);

        f7.Title = f5.Title;
        var mixed = Bind("Remove the duplicate import is intentional. F4 fixed.");
        mixed.Count.ShouldBe(2);
        mixed[0].Ambiguous.ShouldBeTrue();
        mixed[0].Findings.ShouldBe([f5, f7]);
        mixed[0].Text.ShouldBe("Remove the duplicate import is intentional.");
        mixed[1].Ambiguous.ShouldBeFalse();
        mixed[1].Findings.ShouldBe([f4]);
        mixed[1].Text.ShouldBe("F4 fixed.");
    }

    [Test]
    public void C2599_only_a_unique_whole_file_names_a_finding()
    {
        var (f4, f5, f7) = (Finding("F4"), Finding("F5"), Finding("F7"));
        (f5.FilePath, f5.LineStart) = ("src/Imports.cs", 3);
        (f4.LineStart, f7.LineStart) = (10, 20);
        ReviewFinding[] all = [f4, f5, f7];
        IReadOnlyList<ReviewStatementBinding> Bind(string text) => ReviewConversationReplies.BindItems(text, all);

        const string answer = "Removed `src/Imports.cs`.";
        var item = Bind(answer).ShouldHaveSingleItem();
        item.Ambiguous.ShouldBeFalse();
        item.Findings.ShouldBe([f5]);
        item.Text.ShouldBe(answer);
        foreach (var text in new[] { "src/Service.cs", "Imports.cs", "lib/src/Imports.cs", "src/Imports.cs.bak",
                     "src/Imports.cs:30", "> src/Imports.cs\n\nThanks." })
            Bind(text).ShouldBeEmpty(text);
        ReviewConversationReplies.Bind(answer, all).ShouldBeNull();
        Bind("src/Service.cs:20 fixed.").ShouldHaveSingleItem().Findings.ShouldBe([f7]);
        Bind("F4: removed src/Imports.cs").ShouldHaveSingleItem().Findings.ShouldBe([f4]);
    }

    [Test]
    public async Task C2599_a_bullet_cross_reference_cannot_claim_the_next_answer()
    {
        var run = Run();
        var (f4, f7) = (Finding("F4", run.Id), Finding("F7", run.Id));

        await ApplyReviewAsync(run, "- F7 — by design, see F4.\n- F4 — fixed in abc1234.", f4, f7);

        var dispute = f7.Events.ShouldHaveSingleItem();
        dispute.Text.ShouldBe("- F7 — by design, see F4.\n\n(pr review r9 F7)");
        dispute.Action.ShouldBe(ReviewFindingAction.Dispute);
        f7.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var fix = f4.Events.ShouldHaveSingleItem();
        fix.Text.ShouldBe("- F4 — fixed in abc1234.\n\n(pr review r9 F4)");
        fix.Intent.ShouldBe(ReviewReplyIntent.FixClaimed);
        f4.Status.ShouldBe(ReviewFindingStatus.WillFix);
    }

    [Test]
    public async Task C2599_emphasised_keys_share_a_joint_answer()
    {
        var run = Run();
        var (f4, f7) = (Finding("F4", run.Id), Finding("F7", run.Id));
        const string answer = "**F4** and **F7** are fixed.";

        await ApplyReviewAsync(run, answer, f4, f7);

        foreach (var finding in new[] { f4, f7 })
        {
            finding.Status.ShouldBe(ReviewFindingStatus.WillFix, finding.Key);
            var fix = finding.Events.ShouldHaveSingleItem();
            fix.Text.ShouldBe($"{answer}\n\n(pr review r9 {finding.Key})");
            fix.Intent.ShouldBe(ReviewReplyIntent.FixClaimed);
        }
    }

    [Test]
    [Arguments("src/Imports.cs~")]
    [Arguments("@src/Imports.cs")]
    [Arguments("2. src/Imports.cs")]
    public async Task C2599_a_longer_filename_cannot_dispute_the_unique_file(string filename)
    {
        var run = Run();
        var f5 = Finding("F5", run.Id);
        (f5.FilePath, f5.LineStart) = ("src/Imports.cs", 3);

        await ApplyReviewAsync(run, $"Removed `{filename}` by design.", f5);

        f5.Status.ShouldBe(ReviewFindingStatus.Open);
        f5.Events.ShouldBeEmpty();
    }

    private static Task ApplyReviewAsync(ReviewRun run, string body, params ReviewFinding[] findings) =>
        ReviewConversationReplies.ApplyAsync(run, findings, [],
            [new CodeHostSubmittedReview("r9", 12, "author", "NONE", body, "COMMENTED", Created.AddMinutes(30))],
            null, "author", true, new ReviewReplyIntentSettings { Enabled = false }, null, null, Now,
            _ => { }, null, CancellationToken.None);

    private const string BodyQuote = """
        > **Antiphon review**, round 1 (iteration 1)
        >
        > Answer a finding with no inline thread in a PR comment as `F5: <answer>`.
        > Listed here only:
        > - F5 nit · `src/Imports.cs:3`: unrelated import tidy-ups
        """;

    private static ReviewRun Run() => new()
    {
        Id = Guid.NewGuid(),
        Status = ReviewRunStatus.AwaitingFixes,
        Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 12, AuthorLogin = "author" },
    };

    private static ReviewFinding Finding(string key, Guid? runId = null) => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId ?? Guid.Empty,
        Key = key,
        Title = $"Title of {key}, long enough to be a title",
        FilePath = "src/Service.cs",
        LineStart = 480 + key.Length,
        Anchor = "a",
        Body = "b",
        Severity = ReviewSeverity.Minor,
        Status = ReviewFindingStatus.Open,
        CreatedAt = Created,
        UpdatedAt = Created,
    };

    private static ReviewFinding Disputed(string key, Guid? runId = null)
    {
        var finding = Finding(key, runId);
        finding.Status = ReviewFindingStatus.Disputed;
        finding.Events.Add(Event(finding, ReviewFindingAction.Dispute, "dana", "This is by design.", Created.AddMinutes(30)));
        return finding;
    }

    private static ReviewFindingEvent Event(ReviewFinding finding, ReviewFindingAction action, string actor, string text, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        FindingId = finding.Id,
        Action = action,
        ActorLogin = actor,
        Text = text,
        CreatedAt = at,
    };

    private static ReviewGate Gate(params ReviewFinding[] findings)
    {
        var details = findings.Select(f => new ReviewGateReason(ReviewGateReasons.DisputedFinding, $"{f.Key} (minor): disputed by dana", null, f.Title,
            "Minor", f.Key)).ToList();
        return new ReviewGate
        {
            Id = Guid.NewGuid(),
            Kind = ReviewGateKind.DisputedFindings,
            Status = ReviewQueueItemStatus.Unassigned,
            OpenedAt = Created.AddHours(1),
            Reasons = details.Select(d => d.Text).ToList(),
            ReasonDetailsJson = ReviewGateReasons.Serialize(details),
        };
    }

    private static CodeHostReviewThread Thread(string id, bool resolved, string? resolvedBy = null, string? comment = null) =>
        new(id, resolved, false, "src/Service.cs", 480,
            [new CodeHostThreadComment(comment ?? $"c{id[1..]}", "antiphon-bot", "**F** finding", Created, null)]) { ResolvedBy = resolvedBy };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await respond(request);
            response.RequestMessage ??= request;
            return response;
        }
    }
}
