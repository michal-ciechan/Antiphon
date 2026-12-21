using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewOutOfScopeDisputeTests
{
    private const string Repo = "acme/widgets", Real = "Processor/Controllers/ControlController.cs", Proxy = "tests/Proxy.cs", A = "src/A.cs";
    private const string Claim = "not from this PR", Due = "Not due to this PR.", Ordinary = "This was already present upstream.";
    private const string Chain = "decisions-default", PublishId = "custom-publish";
    private static readonly DateTime T = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string B = new('a', 40), H = new('b', 40), S = new('c', 40), L = new('d', 40);

    [Test]
    public async Task C2650_ProxyClaim()
    {
        using var x = new Fixture(Proxy);
        x.Policy.Disputes.AuthorAcceptsRisk = ReviewDisputeSettings.Accept;
        var f = x.Finding(6, proxy: true);
        f.Flags = ["security"];
        f.BypassesRoundBar = true;
        f.VerifierWorth = 0.08;
        x.Thread(f, Claim);
        int Majors() => x.Run.Findings.Count(row => row.Severity == ReviewSeverity.Major && ReviewRoundsPolicy.OpenStatuses.Contains(row.Status));
        Majors().ShouldBe(1);
        ReviewRoundsPolicy.IsBlocking(f, 2, x.Policy).ShouldBeTrue();

        var result = await x.SyncAsync();

        x.Intents.Count().ShouldBe(0, "intent-calls");
        var dispute = x.Added.First();
        (dispute.Action, dispute.Intent).ShouldBe((ReviewFindingAction.Dispute, ReviewReplyIntent.Other), "reading");
        f.Status.ShouldBe(ReviewFindingStatus.Dismissed, "proxy-verdict");
        result.Replies.ShouldBe(1);
        dispute.IntentSource.ShouldBe("regex-scope");
        dispute.ImportedCommentId.ShouldBe("r6");
        x.Model.Requests.ShouldBeEmpty();
        Majors().ShouldBe(0);
        ReviewRoundsPolicy.IsBlocking(f, 2, x.Policy).ShouldBeFalse();
        ReviewRoundsPolicy.IsBlocking(f, 3, x.Policy).ShouldBeFalse();
        var dismissal = Dismissal(f);
        (dismissal.ActorLogin, dismissal.CreatedAt).ShouldBe((ReviewWalk.BotLogin, T.AddSeconds(1)));
        dismissal.Text!.ShouldContain($"{Real}:134");
        dismissal.Text!.ShouldContain("outside");
        dismissal.Text!.ShouldNotContain("finding is wrong");
        dismissal.Text!.ShouldContain(ReviewDisputes.Marker(ReviewDisputes.Conceded));
        ReviewFindingSync.Resolves(dismissal, false).ShouldBeTrue();
        (dismissal.SyncState, f.SyncState).ShouldBe((ReviewSyncState.Pending, ReviewSyncState.Pending));
        x.Gates.ShouldBeEmpty();
        var signal = x.Concession(f);
        signal.FindingEventId.ShouldBe(dispute.Id, "signal-link");
        (signal.Outcome, signal.Classifier).ShouldBe((ReviewReplyIntent.Other, "pr-diff"));
        signal.Confidence.ShouldBeNull();
        signal.Provider.ShouldBeNull();
        signal.Model.ShouldBeNull();
        signal.Chain.ShouldBeNull();
        x.Signals.Select(s => s.Kind).ShouldBe([ReviewReplyIntents.SignalKind, ReviewDisputes.SignalKind]);
        foreach (var item in x.Signals)
        {
            item.FindingEventId.ShouldBe(dispute.Id);
            item.RunId.ShouldBe(x.Run.Id);
            item.FindingId.ShouldBe(f.Id);
            item.SourceCommentId.ShouldBe("r6");
        }
        var ids = x.Signals.Select(s => s.Id).ToArray();
        x.Reads(1, 1, 0);
        (await x.DrainAsync()).ShouldBe(0);
        x.Save();
        (await x.SyncAsync()).Replies.ShouldBe(0);
        x.Added.Select(e => e.Id).ShouldBe([dispute.Id, dismissal.Id]);
        x.Signals.Select(s => s.Id).ShouldBe(ids);
        dismissal.SyncState.ShouldBe(ReviewSyncState.Pending);
        x.Reads(1, 1, 0);
        x.Model.Requests.ShouldBeEmpty();
        await x.DeliverAsync(f, dismissal, interrupted: true);
    }

    [Test]
    public async Task C2650_PinnedLine()
    {
        using var x = new Fixture();
        var f = x.Finding(6, A);
        x.Thread(f, Due);
        x.Run.Iterations.Insert(0, new() { RunId = x.Run.Id, Iteration = 1, HeadSha = S });
        x.Pr.HeadSha = L;
        x.Pr.Diff = Patch(A, 133);
        x.Pr.Ranges[(S, H)] = (x.Pr.Files, x.Pr.Diff);

        await x.SyncAsync();

        f.Status.ShouldBe(ReviewFindingStatus.Dismissed, "pinned-verdict");
        x.Reads(1, 1, 0);
        x.Model.Requests.ShouldBeEmpty();
        x.Save();
        await x.DeliverAsync(f, Dismissal(f), interrupted: false);
    }

    [Test]
    public async Task C2650_ContextHold()
    {
        using var x = new Fixture();
        var f = x.Finding(6, A, 9);
        f.LineEnd = 10;
        f.VerifierWorth = 0.61;
        x.Thread(f, Due);
        var prefix = "worth reason ".PadRight(300, 'x');
        x.Publish(("F6", 0.91, "stale"));
        x.Publish(("F6", 0.08, prefix + "excluded"), ("F9", 0.72, "foreign"));

        await x.SyncAsync();

        x.Model.Requests.Count.ShouldBe(1, "context-batch");
        var request = x.Model.Requests.Single();
        Triple(request);
        var state = Section(request, "F6");
        state.ShouldContain("Worth: 0.08", customMessage: "newest-worth");
        state.ShouldContain(prefix);
        foreach (var other in new[] { "excluded", "foreign", "stale", "0.91", "0.61" })
            state.ShouldNotContain(other);
        state.ShouldContain("PR diff: inside");
        state.ShouldContain($"{A}:9");
        x.Reads(1, 0, 1);
        f.Status.ShouldBe(ReviewFindingStatus.Open);
        ReviewDisputes.Holds(f).ShouldBe(1);
        x.Added.Single(ReviewDisputes.IsSettlement).Text!.ShouldContain("the flagged code still does what this finding says");
        x.NoConcessions();
        x.Gates.ShouldBeEmpty();
    }

    [Test]
    public async Task C2650_BoundBatch()
    {
        using var x = new Fixture();
        var f6 = x.Finding(6);
        f6.ExternalCommentId = f6.ExternalThreadId = null;
        var f9 = x.Finding(9, "src/Nine.cs", 77);
        x.Host.Comment(1, "61", "dana", "MEMBER", $"F6: {Claim}", T);
        x.Host.Comment(1, "91", "dana", "MEMBER", $"F9: {Ordinary}", T.AddSeconds(1));
        x.Publish(("F6", 0.08, "F6-only"), ("F9", 0.72, "F9-only"));
        x.Concede(0.95);

        await x.SyncAsync();

        var intent = x.Intents.ShouldHaveSingleItem();
        intent.State.ShouldNotContain("F6", customMessage: "bound-intent");
        var decision = x.Verdicts.ShouldHaveSingleItem();
        Triple(decision);
        intent.Questions.Select(q => q.Name).ShouldBe(["reply_1_intent", "reply_1_standing", "reply_1_scope"]);
        intent.State.ShouldContain("F9");
        intent.State.ShouldContain(Ordinary);
        decision.State.ShouldNotContain("F6");
        var state = Section(decision, "F9");
        state.ShouldContain("src/Nine.cs:77");
        state.ShouldContain("PR diff: outside");
        state.ShouldContain("Worth: 0.72");
        state.ShouldContain("F9-only");
        decision.Questions[0].Options.Select(o => o.Value).ShouldBe(["concede", "hold", "escalate"]);
        decision.Questions[1].Options.Select(o => o.Value).ShouldContain("out_of_scope");
        x.Model.Requests.Count.ShouldBe(2);
        x.Reads(1, 1, 1);
        var reply = ReviewDisputes.LatestDispute(f6).ShouldNotBeNull();
        reply.ImportedCommentId.ShouldBe("pr-comment:61:F6");
        reply.Text!.ShouldEndWith("(pr comment 61 F6)");
        (reply.Intent, reply.IntentSource).ShouldBe((ReviewReplyIntent.Other, "regex-scope"));
        Dismissal(f6).SyncState.ShouldBe(ReviewSyncState.NotApplicable, "rootless-state");
        f6.SyncState.ShouldNotBe(ReviewSyncState.Pending);
        x.Concession(f6).Classifier.ShouldBe("pr-diff");
        var dismissal = Dismissal(f9, "model-scope");
        dismissal.Text!.ShouldContain("outside");
        dismissal.Text!.ShouldContain("src/Nine.cs:77");
        var signal = x.Concession(f9);
        signal.FindingEventId.ShouldBe(ReviewDisputes.LatestDispute(f9)!.Id);
        (signal.Outcome, signal.Classifier, signal.Confidence).ShouldBe((ReviewReplyIntent.Other, "adjudicator", 0.95));
        (signal.Chain, signal.Provider, signal.Model).ShouldBe((Chain, "cheap", ScriptedDecisions.Model));
        x.Gates.ShouldBeEmpty();
        x.Save();
        (await x.DrainAsync()).ShouldBe(1);
        x.Pr.Replies.ShouldHaveSingleItem().CommentId.ShouldBe("c9");

        using var guards = new Fixture();
        var low = guards.Disputed(6, Ordinary);
        var blocker = guards.Disputed(7, Ordinary);
        blocker.Severity = ReviewSeverity.Blocker;
        var security = guards.Disputed(8, Ordinary);
        security.Flags = ["security"];
        guards.Concede(0.79, 0.95, 0.95);
        await guards.SyncAsync();
        low.Status.ShouldBe(ReviewFindingStatus.Disputed, "low-status");
        blocker.Status.ShouldBe(ReviewFindingStatus.Disputed, "model-blocker");
        security.Status.ShouldBe(ReviewFindingStatus.Disputed, "model-security");
        guards.Waiting().ShouldBe(["F6", "F7", "F8"]);
        var reasons = guards.Reasons();
        reasons[0].Text.ShouldContain("below the");
        reasons[1].Text.ShouldContain("blocker");
        reasons[2].Text.ShouldContain("security");
        guards.NoConcessions();
        guards.Model.Requests.ShouldHaveSingleItem().Questions.Count.ShouldBe(9);
        guards.Reads(1, 1, 1);
    }

    [Test]
    public async Task C2650_Resolver()
    {
        using var x = new Fixture(Proxy);
        x.Policy.Disputes.Enabled = false;
        var disputed = x.Finding(6, proxy: true);
        x.Escalated(disputed);
        var held = x.Finding(7, proxy: true);
        History(held, ReviewDisputes.Marker(ReviewDisputes.Held), -1, settlement: true);
        var willFix = x.Finding(8, proxy: true);
        willFix.LineStart = null;
        willFix.Status = ReviewFindingStatus.WillFix;
        x.Thread(disputed, resolved: true, resolver: "lee");
        x.Thread(held, resolved: true);
        x.Thread(willFix, resolved: true, resolver: "dana");

        var result = await x.SyncAsync();

        disputed.Status.ShouldBe(ReviewFindingStatus.Dismissed, "resolver-status");
        var detail = x.Reasons().Single(r => r.FindingKey == "F6");
        detail.SettledBy.ShouldBe("lee", "gate-actor");
        (detail.Settled, detail.SettledAt).ShouldBe(("dismissed", T));
        var gate = x.Gates.Single();
        gate.Status.ShouldBe(ReviewQueueItemStatus.Done);
        gate.Reasons.Count(r => r == ReviewDisputes.SupersededReason).ShouldBe(1);
        (result.Resolved, result.Replies).ShouldBe((3, 0));
        x.Added.Count.ShouldBe(3);
        foreach (var (finding, who) in new[] { (disputed, "lee"), (held, ReviewWalk.BotLogin), (willFix, "dana") })
        {
            var evt = Dismissal(finding);
            evt.ShouldBeSameAs(x.Added.Single(e => e.FindingId == finding.Id));
            (evt.ActorLogin, evt.CreatedAt, evt.SyncState).ShouldBe((who, T, ReviewSyncState.NotApplicable));
            evt.ObservedResolvedThreadId.ShouldBe(finding.ExternalThreadId);
            finding.ObservedResolvedThreadId.ShouldBe(finding.ExternalThreadId);
            evt.Text!.ShouldEndWith(ReviewThreadSync.StateMarker(finding.ExternalThreadId!, "resolved"));
            evt.Text.ToLowerInvariant().ShouldNotContain("accept");
            ReviewDisputes.IsSettlement(evt).ShouldBeFalse();
            finding.SyncState.ShouldNotBe(ReviewSyncState.Pending);
        }
        var json = gate.ReasonDetailsJson;
        var ids = x.Added.Select(e => e.Id).ToArray();
        x.Reads(1, 1, 0);
        x.Save();
        (await x.DrainAsync()).ShouldBe(0);
        (await x.SyncAsync()).Resolved.ShouldBe(0, "repeat-resolved");
        x.Added.Select(e => e.Id).ShouldBe(ids);
        gate.ReasonDetailsJson.ShouldBe(json);
        x.Reads(1, 1, 0);
        x.Model.Requests.ShouldBeEmpty();
        x.Signals.ShouldBeEmpty();
    }

    [Test]
    public async Task C2650_LatestClaim()
    {
        using var x = new Fixture(chain: false);
        var f6 = x.Disputed(6, "not introduced by this pull request!\n\n(code host comment r6)");
        History(f6, ReviewDisputes.Marker(ReviewDisputes.Held), -3, settlement: true);
        var f7 = x.Disputed(7, Ordinary);
        History(f7, Claim, -3);
        var f8 = x.Finding(8);
        x.Escalated(f8);
        var f9 = x.Disputed(9, "NOT FROM THIS PR.\n\n(pr review 99 F9)");

        await x.SyncAsync();

        f8.Status.ShouldBe(ReviewFindingStatus.Disputed, "settled-status");
        f7.Status.ShouldBe(ReviewFindingStatus.Disputed, "latest-status");
        f6.Status.ShouldBe(ReviewFindingStatus.Dismissed, "held-status");
        Dismissal(f6);
        Dismissal(f9);
        x.Waiting().Order().ShouldBe(["F7", "F8"]);
        x.Reasons().Single(r => r.FindingKey == "F7").Text.ShouldContain("no dispute adjudicator");
        x.Added.Single(e => e.FindingId == f7.Id).Text!.ShouldContain(ReviewDisputes.Marker(ReviewDisputes.Escalated));
        x.Added.ShouldNotContain(e => e.FindingId == f8.Id);
        x.Signals.Count.ShouldBe(2);
        x.Reads(1, 1, 0);
        x.Model.Requests.ShouldBeEmpty();

        using var off = new Fixture();
        off.Policy.Disputes.Enabled = false;
        var pending = off.Disputed(6, Claim);
        await off.SyncAsync();
        pending.Status.ShouldBe(ReviewFindingStatus.Disputed, "disabled-status");
        ReviewDisputes.IsPending(pending).ShouldBeTrue();
        off.Added.ShouldBeEmpty();
        off.Reads(0, 0, 0);
        off.Model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task C2650_TiedDisputes()
    {
        using var x = new Fixture();
        var scopeFirst = x.Disputed(6, Claim);
        History(scopeFirst, Ordinary, -2);
        var scopeLast = x.Disputed(7, Ordinary);
        History(scopeLast, Claim, -2);

        await x.SyncAsync();

        var request = x.Verdicts.ShouldHaveSingleItem();
        request.Questions.Count.ShouldBe(6, "both orders require adjudication");
        request.State.ShouldNotContain("(an earlier dispute)");
        foreach (var f in new[] { scopeFirst, scopeLast })
        {
            f.Status.ShouldBe(ReviewFindingStatus.Open);
            ReviewDisputes.Holds(f).ShouldBe(1);
        }
        x.NoConcessions();
    }

    [Test]
    [Arguments(10, 10)]
    [Arguments(20, 21)]
    public async Task C2650_UncertainScopeContradictoryHunks(int oldStart, int newStart)
    {
        using var x = new Fixture();
        var f = x.Disputed(6, Claim);
        f.FilePath = A;
        var file = x.Pr.Files.Single() with { Additions = 2, Deletions = 2 };
        x.Inventory(file);
        x.Pr.Heads[H] = ([file], Patch(A) + $"@@ -{oldStart},2 +{newStart},2 @@\n context\n-old\n+same\n");
        x.Concede(0.95);

        await x.SyncAsync();

        x.Model.Requests.Count.ShouldBe(1, "inconsistent coordinates require adjudication");
        Section(x.Verdicts.Single(), "F6").ShouldContain("PR diff: unknown");
        f.Status.ShouldBe(ReviewFindingStatus.Disputed);
        x.Waiting().ShouldBe(["F6"]);
        x.NoConcessions();
    }

    [Test]
    public async Task C2650_UncertainScope()
    {
        foreach (var scenario in new[] { "cut", "missing", "truncated", "stats", "reversed", "deleted", "rename",
                     "blank", "base", "head", "diff", "failed", "inside" })
        {
            using var x = new Fixture();
            var f = x.Disputed(6, Claim);
            f.FilePath = A;
            var file = x.Pr.Files.Single();
            var failure = new CodeHostException(CodeHostFailureKind.Unavailable, "unavailable");
            switch (scenario)
            {
                case "cut": f.FilePath = Real; x.Inventory(file, complete: false); break;
                case "missing": x.Pr.Heads[H] = ([file], ""); break;
                case "truncated": x.Pr.Heads[H] = ([file], Patch(A).Split("+same")[0]); break;
                case "stats": x.Inventory(file with { Additions = 2 }); break;
                case "reversed": f.LineEnd = f.LineStart - 1; break;
                case "deleted":
                    x.Inventory(file with { Status = CodeHostFileStatus.Deleted, Additions = 0 });
                    x.Pr.Heads[H] = ([file], $"diff --git a/{A} b/{A}\n--- a/{A}\n+++ /dev/null\n@@ -10 +0,0 @@\n-old\n");
                    break;
                case "rename":
                    f.FilePath = Real;
                    x.Inventory(file with { Status = CodeHostFileStatus.Renamed, PreviousPath = Real });
                    break;
                case "blank": f.FilePath = " "; break;
                case "base": x.Run.Subject.BaseSha = ""; break;
                case "head": x.Run.Subject.HeadSha = ""; break;
                case "diff": x.DiffFailure = failure; break;
                case "failed": x.CompareFailure = failure; break;
                case "inside": f.LineStart = 11; break;
            }
            var inside = scenario == "inside";
            ReviewFinding? peer = null;
            if (inside || scenario == "failed")
            {
                peer = x.Finding(7, A, inside ? 10 : 135);
                x.Thread(peer, resolved: true);
            }
            if (scenario == "missing")
            {
                f.VerifierWorth = 0.08;
                x.Publish();
            }
            else if (scenario == "truncated")
                x.Publish().OutputJson = "{";
            else
                x.Publish(("F6", 0.08, "known reason"));
            x.Concede(0.95);

            await x.SyncAsync();

            x.Model.Requests.Count.ShouldBe(1, $"{scenario}-batch");
            var state = Section(x.Verdicts.ShouldHaveSingleItem(), "F6");
            state.ShouldContain(inside ? "PR diff: inside" : "PR diff: unknown", customMessage: $"{scenario}-membership");
            f.Status.ShouldBe(ReviewFindingStatus.Disputed, "unknown-status");
            x.Waiting().ShouldBe(["F6"]);
            f.Events.Last().Text!.ShouldContain(ReviewDisputes.Marker(ReviewDisputes.Escalated));
            x.NoConcessions();
            state.ShouldContain(scenario == "truncated" ? "Worth: unknown" : "Worth: 0.08");
            state.ShouldContain(scenario is "missing" or "truncated" ? "Worth reason: unknown" : "known reason");
            int reads = scenario is "base" or "head" or "blank" ? 0 : 1;
            x.Reads(reads, inside || scenario is "diff" or "reversed" ? 0 : reads, 1);
            if (peer is not null)
            {
                peer.Status.ShouldBe(ReviewFindingStatus.Accepted, "unknown-resolution");
                peer.Events.ShouldHaveSingleItem().Action.ShouldBe(ReviewFindingAction.Reply);
                x.Save();
                x.Host.Threads[1] = [x.Host.Threads[1].Single() with { IsResolved = false }];
                await x.SyncAsync();
                peer.Status.ShouldBe(ReviewFindingStatus.Open);
                x.Reads(1, inside ? 0 : 1, 1);
                x.Model.Requests.Count.ShouldBe(1);
            }
        }

        using var cancelled = new Fixture();
        using var source = new CancellationTokenSource();
        cancelled.Disputed(6, Claim);
        cancelled.OnDiff = source.Cancel;
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled.SyncAsync(source.Token));
        cancelled.Model.Requests.ShouldBeEmpty();
        cancelled.Added.ShouldBeEmpty();

        using var fault = new Fixture();
        fault.Disputed(6, Ordinary);
        fault.StoreFailure = new IOException("publish store");
        (await Should.ThrowAsync<IOException>(() => fault.SyncAsync())).ShouldBeSameAs(fault.StoreFailure);
        fault.Model.Requests.ShouldBeEmpty();
        fault.Added.ShouldBeEmpty();
    }

    [Test]
    [Arguments(ReviewDisputeSettings.Accept)]
    [Arguments(ReviewDisputeSettings.Hold)]
    public async Task C2650_ConcurrentAuthorPolicy(string policy)
    {
        using var x = new Fixture();
        x.Policy.Disputes.AuthorAcceptsRisk = policy;
        var f = x.Finding(6);
        x.Thread(f, "By design", resolved: true, resolver: "lee");

        var result = await x.SyncAsync();

        f.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        f.Events.ShouldNotContain(e => e.SyncState == ReviewSyncState.Pending);
        f.SyncState.ShouldNotBe(ReviewSyncState.Pending);
        (result.Resolved, result.Replies).ShouldBe((1, 1));
        f.Events.Select(e => e.Action).ShouldBe([ReviewFindingAction.Dispute, ReviewFindingAction.Dismiss]);
        var reply = f.Events[0];
        (reply.ActorLogin, reply.ImportedCommentId, reply.Intent).ShouldBe(("dana", "r6", ReviewReplyIntent.ByDesign));
        reply.IntentSource.ShouldBe(ReviewReplyIntents.RegexClassifier);
        x.Signals.ShouldHaveSingleItem().FindingEventId.ShouldBe(reply.Id);
        var dismissal = Dismissal(f);
        dismissal.ActorLogin.ShouldBe("lee");
        ReviewThreadSync.IsStateEvent(dismissal).ShouldBeTrue();
        x.Model.Requests.ShouldBeEmpty();
        x.Gates.ShouldBeEmpty();
        x.Save();
        (await x.DrainAsync()).ShouldBe(0);
        x.Pr.Replies.ShouldBeEmpty();
    }

    [Test]
    public async Task C2650_ConcurrentResolution()
    {
        using var x = new Fixture();
        var f = x.Finding(6);
        var resolved = x.Finding(7);
        var claimed = x.Finding(8);
        resolved.Severity = claimed.Severity = ReviewSeverity.Blocker;
        var external = x.Finding(9);
        external.Flags = [ReviewThreadSync.ExternalFlag];
        x.Thread(f, Claim, resolved: true, resolver: "lee");
        x.Thread(resolved, resolved: true);
        x.Thread(claimed, Claim);
        x.Thread(external, resolved: true);

        var result = await x.SyncAsync();

        f.Status.ShouldBe(ReviewFindingStatus.Dismissed, "concurrent-status");
        f.Events.Count(e => e.SyncState == ReviewSyncState.Pending).ShouldBe(0, "state-pending");
        ReviewRoundsPolicy.OpenStatuses.Contains(resolved.Status).ShouldBeTrue("resolved-blocker");
        resolved.Status.ShouldBe(ReviewFindingStatus.Open);
        resolved.Events.ShouldHaveSingleItem().Text!.ShouldContain("a blocker stays open");
        claimed.Status.ShouldBe(ReviewFindingStatus.Disputed, "claim-blocker");
        claimed.Events.Last().Text!.ShouldContain(ReviewDisputes.Marker(ReviewDisputes.Escalated));
        external.Status.ShouldBe(ReviewFindingStatus.Accepted);
        x.Waiting().ShouldBe(["F8"]);
        (result.Resolved, result.Replies, result.Imported).ShouldBe((2, 2, 0));
        f.Events.Select(e => e.Action).ShouldBe([ReviewFindingAction.Dispute, ReviewFindingAction.Dismiss]);
        f.Events[0].Intent.ShouldBe(ReviewReplyIntent.Other);
        f.Events[0].IntentSource.ShouldBe("regex-scope");
        var evt = Dismissal(f);
        evt.ActorLogin.ShouldBe("lee");
        ReviewThreadSync.IsStateEvent(evt).ShouldBeTrue();
        ReviewDisputes.IsSettlement(evt).ShouldBeFalse();
        f.SyncState.ShouldNotBe(ReviewSyncState.Pending);
        var ids = x.Added.Select(e => e.Id).ToArray();
        x.Save();
        (await x.DrainAsync()).ShouldBe(1);
        x.Pr.Replies.ShouldHaveSingleItem().CommentId.ShouldBe("c8");
        var replay = await x.SyncAsync();
        (replay.Resolved, replay.Replies, replay.Imported).ShouldBe((0, 0, 0));
        x.Added.Select(e => e.Id).ShouldBe(ids);
        x.Waiting().ShouldBe(["F8"]);
        x.Signals.Count.ShouldBe(2);
        x.Signals.ShouldAllBe(s => s.Kind == ReviewReplyIntents.SignalKind);
        x.Model.Requests.ShouldBeEmpty();
        x.Reads(1, 1, 0);

        using var mixed = new Fixture();
        string[] bodies = ["> not from this PR", "not from this PR?", "not fixed", "not in this PR yet",
            "not from this PR, but I will fix it", "I never said not from this PR"];
        for (int i = 0; i < bodies.Length; i++)
        {
            var row = mixed.Finding(6 + i);
            row.VerifierWorth = 0.08;
            mixed.Thread(row, bodies[i]);
        }
        await mixed.SyncAsync();
        mixed.Run.Findings[4].Events.First().IntentSource.ShouldNotBe("regex-scope", "mixed-reading");
        foreach (var row in mixed.Run.Findings)
        {
            row.Events.First().IntentSource.ShouldBe("model");
            row.Status.ShouldBe(ReviewFindingStatus.Open);
            ReviewDisputes.Holds(row).ShouldBe(1);
        }
        mixed.NoConcessions();
        mixed.Model.Requests.Count.ShouldBe(2);
        mixed.Intents.Single().Questions.Count.ShouldBe(18);
        mixed.Verdicts.Single().Questions.Count.ShouldBe(18);
        mixed.Reads(1, 1, 1);

        using var ignored = new Fixture();
        ignored.Finding(6);
        ignored.Host.Comment(1, "1", "dana", "MEMBER", "/antiphon accept F6 not from this PR", T);
        ignored.Host.Comment(1, "2", "dana", "MEMBER", "> F6: not from this PR", T);
        ignored.Host.Comment(1, "3", "dana", "MEMBER", Claim, T);
        ignored.Host.Comment(1, "4", "stranger", "NONE", "F6: not from this PR", T);
        await ignored.SyncAsync();
        ignored.Added.ShouldBeEmpty();
        ignored.Model.Requests.ShouldBeEmpty();
        ignored.Reads(0, 0, 0);
    }

    private static string Patch(string path, int line = 10) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{line},2 +{line},2 @@\n context\n-old\n+same\n";

    private static void History(ReviewFinding f, string text, int seconds, bool settlement = false) =>
        f.Events.Add(new()
        {
            Id = Guid.NewGuid(), FindingId = f.Id, Text = text, CreatedAt = T.AddSeconds(seconds),
            ActorLogin = settlement ? ReviewWalk.BotLogin : "dana",
            Action = settlement ? ReviewFindingAction.Reply : ReviewFindingAction.Dispute,
        });

    private static ReviewFindingEvent Dismissal(ReviewFinding f, string message = "instance")
    {
        f.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        var evt = f.Events.Where(e => e.Action == ReviewFindingAction.Dismiss).ShouldHaveSingleItem();
        evt.ReasonCategory.ShouldBe(ReviewReasonCategory.OutOfScope);
        evt.Scope.ShouldBe(ReviewDismissScope.Instance, message);
        return evt;
    }

    private static void Triple(DecisionRequest request)
    {
        var names = request.Questions.Select(q => q.Name).ToList();
        names.Where(name => name.EndsWith("_verdict")).ShouldBe(["dispute_1_verdict"], "dense-verdicts");
        names.ShouldBe(["dispute_1_verdict", "dispute_1_category", "dispute_1_hold"]);
    }

    private static string Section(DecisionRequest request, string key)
    {
        var parts = request.State.ReplaceLineEndings("\n").Split("\n## Finding ");
        parts.Length.ShouldBe(2);
        parts[1].ShouldStartWith($"1: {key} ");
        return parts[1];
    }

    private sealed class Fixture : IDisposable, ITransactionScope
    {
        public ScriptedCodeHost Host { get; } = new() { PostingLogin = _ => ReviewWalk.BotLogin };
        public ScriptedPr Pr { get; }
        public ReviewRun Run { get; } = new()
        {
            Id = Guid.NewGuid(), WorkflowRevisionId = Guid.NewGuid(), Status = ReviewRunStatus.AwaitingFixes, Round = 2,
            Subject = new() { Repo = Repo, Host = ReviewHost.GitHub, PrNumber = 1, AuthorLogin = "dana", BaseSha = B, HeadSha = H },
        };
        public ReviewPolicySettings Policy { get; } = new() { Reactions = new() { Enabled = false } };
        public ScriptedDecisions Model { get; } = new();
        public IEnumerable<DecisionRequest> Intents => Model.Requests.Where(r => r.Questions.Any(q => q.Name == "reply_1_intent"));
        public IEnumerable<DecisionRequest> Verdicts => Model.Requests.Where(r => r.Questions.Any(q => q.Name == "dispute_1_verdict"));
        public List<ReviewFindingEvent> Added { get; } = [];
        public List<ReviewGate> Gates { get; } = [];
        public List<ReviewLearnSignal> Signals { get; } = [];
        public CodeHostException? DiffFailure, CompareFailure;
        public Action? OnDiff;
        public IOException? StoreFailure;
        private readonly FakeTimeProvider _time = new(T);
        private readonly ServiceProvider _services;
        private readonly List<ReviewNodeExecution> _publishes = [];
        private readonly List<(CodeHostTarget Target, CodeHostRange Range)> _diffs = [];
        private readonly List<(string From, string To)> _compares = [];
        private readonly List<(Guid Run, string[] Nodes)> _lookups = [];

        public Fixture(string changedPath = A, bool chain = true)
        {
            var file = new CodeHostChangedFile(changedPath, CodeHostFileStatus.Modified, 1, 1);
            Pr = Host.Open(1, "widgets", "dana", B, H, [file], Patch(changedPath));
            Pr.Heads[H] = (Pr.Files, Pr.Diff);
            Inventory(file);
            Host.TargetDiffFailure = (target, range) => { _diffs.Add((target, range)); OnDiff?.Invoke(); return DiffFailure; };
            Host.PrComparisonFailure = (from, to) => { _compares.Add((from, to)); return CompareFailure; };
            Run.Iterations.Add(new() { RunId = Run.Id, Iteration = 2, BaseSha = B, HeadSha = H });
            var store = new InMemoryReviewStore();
            var graph = new WorkflowGraphDto("test", Run.WorkflowRevisionId, null, [],
                [new(PublishId, ReviewNodeKind.Code, "Publish", null, null)], []);
            store.Revisions.Add(new()
            {
                Id = Run.WorkflowRevisionId!.Value, GraphJson = JsonSerializer.Serialize(graph, ReviewWorkflowService.GraphJsonOptions),
            });
            var services = new ServiceCollection().AddLogging()
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).AddSingleton<TimeProvider>(_time)
                .Configure<ReviewCodeHostSettings>(o => o.ApplyDefaults()).AddSingleton(Options.Create(Policy))
                .AddSingleton<ICodeHost>(Host).AddSingleton<IReviewStore>(store).AddSingleton<IEventBus, MockEventBus>()
                .AddSingleton(ReviewTestPort.For<IReviewTaskGateway>()).AddSingleton(ReviewTestPort.For<IReviewServiceStore>(Call))
                .AddSingleton(ReviewTestPort.For<IUnitOfWork>(Call)).AddSingleton(ReviewTestPort.For<IReviewFindingSyncStore>(Call))
                .AddSingleton(sp => new ReviewPublications(ReviewTestPort.For<IReviewPollingStore>(), sp.GetRequiredService<IReviewFindingSyncStore>(),
                    sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<CodeHostRouter>(), _time, NullLogger<ReviewPublications>.Instance))
                .AddSingleton<CodeHostRouter>().AddSingleton<ReviewReadScope>().AddSingleton<ReviewIntake>()
                .AddSingleton<ReviewWorkflowService>().AddSingleton<ReviewExecutorSignal>().AddSingleton<ReviewCredentialKeys>()
                .AddSingleton<ReviewCredentialResolver>().AddSingleton(new ReviewViewer("ops", null, [])).AddSingleton<ReviewService>();
            if (chain)
            {
                var settings = new ReviewDecisionSettings
                {
                    Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
                    Chains = { [Chain] = [new() { Provider = "cheap" }] },
                };
                services.AddSingleton(new DecisionChain([Model], Options.Create(settings), _time, NullLogger<DecisionChain>.Instance));
            }
            _services = services.BuildServiceProvider();
            for (int i = 0; i < 6; i++)
            {
                Model.Pick(ReviewReplyIntents.IntentName(i), "false_positive", DecisionQuestionKind.Choice)
                    .Yes(ReviewReplyIntents.StandingName(i), 0)
                    .Pick(ReviewReplyIntents.ScopeName(i), "pr", DecisionQuestionKind.Choice)
                    .Pick(ReviewDisputes.VerdictName(i), "hold", DecisionQuestionKind.Choice, 0.85)
                    .Pick(ReviewDisputes.CategoryName(i), "false_positive", DecisionQuestionKind.Choice)
                    .Pick(ReviewDisputes.HoldName(i), "defect_present", DecisionQuestionKind.Choice);
            }
        }

        public void Inventory(CodeHostChangedFile file, bool complete = true) =>
            Host.PrComparisons[(Repo, B, H)] = new(B, H, B, 1, 0, [file]) { FilesComplete = complete };

        public void Concede(params double[] confidence)
        {
            for (int i = 0; i < confidence.Length; i++)
                Model.Pick(ReviewDisputes.VerdictName(i), "concede", DecisionQuestionKind.Choice, confidence[i])
                    .Pick(ReviewDisputes.CategoryName(i), "out_of_scope", DecisionQuestionKind.Choice);
        }

        public ReviewFinding Finding(int number, string path = Real, int line = 134, bool proxy = false)
        {
            var finding = new ReviewFinding
            {
                Id = Guid.NewGuid(), RunId = Run.Id, Key = $"F{number}", CreatedAt = T.AddSeconds(number - 30),
                FilePath = path, LineStart = line, Title = $"Issue {number}", Anchor = "same", Body = "Flagged code",
                Posted = true, Status = ReviewFindingStatus.Open, Severity = ReviewSeverity.Major,
                ExternalCommentId = $"c{number}", ExternalThreadId = $"T{number}",
                HostAnchorJson = proxy ? ReviewProxyAnchor.Write(new(Proxy, 11, "any-file")) : null,
            };
            Run.Findings.Add(finding);
            return finding;
        }

        public void Thread(ReviewFinding f, string? body = null, bool resolved = false, string? resolver = null)
        {
            var anchor = ReviewProxyAnchor.Read(f.HostAnchorJson);
            var login = ReviewThreadSync.IsExternal(f) ? "other" : ReviewWalk.BotLogin;
            List<CodeHostThreadComment> comments = [new(f.ExternalCommentId!, login, f.Title, f.CreatedAt, null)];
            if (body is not null)
                comments.Add(new($"r{f.Key[1..]}", "dana", body, T.AddSeconds(1), null, "MEMBER"));
            Host.Threads[1] = [.. Host.Threads.GetValueOrDefault(1) ?? [],
                new(f.ExternalThreadId!, resolved, false, anchor?.Path ?? f.FilePath, anchor?.Line ?? f.LineStart, comments) { ResolvedBy = resolver }];
        }

        public ReviewFinding Disputed(int number, string text)
        {
            var f = Finding(number, line: 128 + number);
            f.Status = ReviewFindingStatus.Disputed;
            History(f, text, -2);
            return f;
        }

        public void Escalated(ReviewFinding f)
        {
            f.Status = ReviewFindingStatus.Disputed;
            History(f, Claim, -2);
            History(f, ReviewDisputes.Marker(ReviewDisputes.Escalated), -1, settlement: true);
            var reason = new ReviewGateReason(ReviewGateReasons.DisputedFinding, "needs a person", FindingKey: f.Key);
            Gates.Add(new()
            {
                Id = Guid.NewGuid(), RunId = Run.Id, Kind = ReviewGateKind.DisputedFindings, Status = ReviewQueueItemStatus.Unassigned,
                Reasons = [reason.Text], ReasonDetailsJson = ReviewGateReasons.Serialize([reason]),
            });
        }

        public ReviewNodeExecution Publish(params (string Key, double Worth, string Reason)[] items)
        {
            var output = new PublishOutput([], [], [], null, null)
            {
                VerificationByFinding = items.Length == 0 ? null
                    : items.ToDictionary(i => i.Key, i => new ReviewVerification(null, i.Worth, null, i.Reason)),
            };
            var node = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = Run.Id, NodeId = PublishId, Iteration = 2, Sequence = _publishes.Count + 1,
                Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(output),
            };
            _publishes.Add(node);
            return node;
        }

        public async Task<ReviewThreadSyncResult> SyncAsync(CancellationToken ct = default) =>
            (await _services.GetRequiredService<ReviewService>().SyncThreadsAsync(Run, _time.GetUtcNow().UtcDateTime, ct)).ShouldNotBeNull();

        public IReadOnlyList<string> Waiting() => ReviewDisputes.GateFindingKeys(Gates.Single(), unsettledOnly: true);
        public IReadOnlyList<ReviewGateReason> Reasons() => ReviewGateReasons.Read(Gates.Single().ReasonDetailsJson, Gates.Single().Reasons);
        public ReviewLearnSignal Concession(ReviewFinding f) => Signals.Single(s => s.FindingId == f.Id && s.Kind == ReviewDisputes.SignalKind);

        public void NoConcessions()
        {
            Signals.ShouldNotContain(s => s.Kind == ReviewDisputes.SignalKind);
            Added.ShouldNotContain(e => e.Action == ReviewFindingAction.Dismiss);
        }

        public void Reads(int diffs, int compares, int publishes)
        {
            _diffs.Count.ShouldBe(diffs);
            foreach (var (target, range) in _diffs)
            {
                target.PinnedRange.ShouldBeTrue();
                range.ShouldBe(new CodeHostRange(B, H));
            }
            _compares.Count.ShouldBe(compares);
            foreach (var pair in _compares)
                pair.ShouldBe((B, H));
            _lookups.Count.ShouldBe(publishes);
            foreach (var lookup in _lookups)
            {
                lookup.Run.ShouldBe(Run.Id);
                lookup.Nodes.ShouldBe([PublishId]);
            }
        }

        private object? Call(string method, object?[] args)
        {
            switch (method)
            {
                case "get_OverlayStore": return ReviewTestPort.For<IReviewWorkflowOverlayStore>();
                case "FindingsWithEventsTrackedAsync" when Run.Id.Equals(args[0]): return Task.FromResult(Run.Findings);
                case "OpenDisputedFindingsGateTrackedAsync" when Run.Id.Equals(args[0]):
                    return Task.FromResult(Gates.SingleOrDefault(g => g.Status != ReviewQueueItemStatus.Done));
                case "AddFindingEvent":
                    var evt = (ReviewFindingEvent)args[0]!;
                    Added.Add(evt);
                    var events = Run.Findings.Single(f => f.Id == evt.FindingId).Events;
                    if (!events.Contains(evt))
                        events.Add(evt);
                    return null;
                case "AddLearnSignal": Signals.Add((ReviewLearnSignal)args[0]!); return null;
                case "Add": Gates.Add((ReviewGate)args[0]!); return null;
                case "PublishExecutionsAsync":
                    if (StoreFailure is not null)
                        throw StoreFailure;
                    var nodes = (IReadOnlyCollection<string>)args[1]!;
                    _lookups.Add(((Guid)args[0]!, nodes.ToArray()));
                    return Task.FromResult(_publishes.Where(n => n.RunId.Equals(args[0]) && nodes.Contains(n.NodeId)
                            && n.ItemKey is null && n.Status == ReviewNodeStatus.Succeeded)
                        .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).ToList());
                case "PendingFindingIdsAsync":
                    return Task.FromResult(Run.Findings.Where(f => f.Events.Any(e => _saved.Contains(e.Id) && e.SyncState == ReviewSyncState.Pending))
                        .Select(f => f.Id).ToList());
                case "TrackedFindingsAsync": return Task.FromResult(Run.Findings.Where(f => ((List<Guid>)args[0]!).Contains(f.Id)).ToList());
                case "RunsAsync": return Task.FromResult(new Dictionary<Guid, ReviewFindingSyncRun> { [Run.Id] = new(Run.Id, Run.Subject, null, H) });
                case "RecordThreadReplyAttemptAsync":
                    var key = ((string)args[0]!, (string)args[1]!);
                    _attempts[key] = _attempts.GetValueOrDefault(key) + 1;
                    return Task.FromResult(!_sent.Contains(key));
                case "BeginAsync": return Task.FromResult<ITransactionScope>(this);
                case "ClaimThreadReplyAsync":
                    _claim = ((string)args[0]!, (string)args[1]!);
                    return Task.FromResult<int?>(_sent.Contains(_claim.Value) ? null : _attempts[_claim.Value]);
                case "SaveAsync": Save(); return Task.CompletedTask;
                default: throw new NotSupportedException(method);
            }
        }

        // Attempts survive a rollback. Only a committed transaction owns the reply.
        private readonly HashSet<Guid> _saved = [];
        private readonly Dictionary<(string, string), int> _attempts = [];
        private readonly HashSet<(string, string)> _sent = [];
        private (string, string)? _claim;
        public bool Owned => true;
        public Task CommitAsync(CancellationToken ct) { _sent.Add(_claim!.Value); return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct) { _claim = null; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { _claim = null; return ValueTask.CompletedTask; }
        public void Dispose() => _services.Dispose();

        public void Save()
        {
            foreach (var evt in Added)
            {
                _saved.Add(evt.Id);
                evt.ImportedCommentId = evt.ObservedResolvedThreadId = null;
            }
            _time.Advance(TimeSpan.FromSeconds(2));
        }

        public Task<int> DrainAsync() => new ReviewFindingSync(_services.GetRequiredService<IReviewFindingSyncStore>(),
            _services.GetRequiredService<IUnitOfWork>(), _services.GetRequiredService<CodeHostRouter>(), new MockEventBus(), _time,
            Options.Create(new ReviewSettings()), NullLogger<ReviewFindingSync>.Instance, Options.Create(Policy)).SyncAsync(default);

        public async Task DeliverAsync(ReviewFinding f, ReviewFindingEvent evt, bool interrupted)
        {
            var key = ($"run:{Run.Id:N}", $"thread-reply:{evt.Id:N}");
            if (interrupted)
            {
                var lost = new IOException("lost response");
                Pr.AfterReplyAccepted = (parent, body) =>
                {
                    var thread = Host.Threads[1].Single(t => t.Comments[0].CommentId == parent);
                    Host.Threads[1] = [thread with { Comments = [.. thread.Comments, new("sent", ReviewWalk.BotLogin, body, T.AddSeconds(2), null)] }];
                    throw lost;
                };
                (await Should.ThrowAsync<IOException>(DrainAsync)).ShouldBeSameAs(lost);
                Pr.AfterReplyAccepted = null;
                _attempts[key].ShouldBe(1);
                _sent.ShouldBeEmpty();
                Pr.Resolved.ShouldBeEmpty();
                evt.SyncState.ShouldBe(ReviewSyncState.Pending);
            }

            (await DrainAsync()).ShouldBe(1);
            Pr.Replies.Count.ShouldBe(1, "received-count");
            var (id, reply) = Pr.Replies.Single();
            id.ShouldBe("c6");
            reply.ShouldContain("OutOfScope");
            reply.ShouldContain($"{f.FilePath}:{f.LineStart}");
            reply.ShouldContain(ReviewDisputes.Marker(ReviewDisputes.Conceded));
            reply.ShouldContain($"<!-- antiphon-thread-reply:{evt.Id:N} -->");
            Pr.Resolved.ShouldBe(["T6"]);
            _attempts[key].ShouldBe(interrupted ? 2 : 1);
            _sent.ShouldContain(key);
            (evt.SyncState, f.SyncState).ShouldBe((ReviewSyncState.Synced, ReviewSyncState.Synced));
            (await DrainAsync()).ShouldBe(0);
        }
    }
}
