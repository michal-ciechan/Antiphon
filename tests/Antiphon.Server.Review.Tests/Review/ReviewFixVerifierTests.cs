using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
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
/// GitHub #115: the author's own change since a reviewed head (a merged-in base left out, a rebase matched by patch id, a range
/// diff as the fallback), and the fix check's verdicts, thresholds and escalation, over a scripted code host and decision model.
/// No database.
/// </summary>
[Category("Unit")]
public class ReviewFixVerifierTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string A = new('a', 40);
    private static readonly string L = new('b', 40);
    private static readonly string B1 = new('d', 40);
    private static readonly string M = new('1', 40);
    private static readonly string F = new('2', 40);
    private static readonly CodeHostTarget Target = new("github", ReviewHost.GitHub, "acme/widgets", PrNumber: 7);

    private const string LeaseFix = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -11,3 +11,3 @@ public sealed class Lease
             {
        -        try { await _db.SaveChangesAsync(ct); }
        +        try { await _db.SaveChangesAsync(ct); await _flush; }
                 finally { _lock.Release(); }
        @@ -20,2 +20,2 @@ public sealed class Lease
        -        _released = true;
        +        _released = Volatile.Read(ref _flag);
        diff --git a/src/Gone.cs b/src/Gone.cs
        deleted file mode 100644
        --- a/src/Gone.cs
        +++ /dev/null
        @@ -1,1 +0,0 @@
        -public class Gone { }
        """;

    [Test]
    public async Task A_merge_of_the_base_keeps_only_what_the_base_did_not_change_and_its_commits_are_left_out()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(B1, A), Commit(M, L, B1), Commit(F, M)]);
        pr.Ranges[(L, M)] = ([], Diff("docs/CHANGELOG.md", "+- base") + Diff("src/Resolve.cs", "+resolved"));
        pr.Ranges[(L, B1)] = ([new("docs/CHANGELOG.md", CodeHostFileStatus.Modified, 1, 0)], Diff("docs/CHANGELOG.md", "+- base"));
        pr.Ranges[(M, F)] = ([], LeaseFix);

        var change = await ReviewAuthorChange.ComputeAsync(host, Target, B1, A, L, F, 30, [], CancellationToken.None);

        change.Method.ShouldBe("interdiff");
        change.Commits.Select(c => c.Sha).ShouldBe([M, F], "B1 came in with the merge");
        change.Commits[0].Merge.ShouldBeTrue();
        change.Commits[0].Sections.Keys.ShouldBe(["src/Resolve.cs"], "the base side changed the changelog, not the conflict resolution");
        change.Note!.ShouldContain("1 commits the merges brought in were left out");
        change.After(M).Select(c => c.Sha).ShouldBe([F], "a finding raised at the merge sees only what came after it");
    }

    [Test]
    public async Task After_a_rebase_only_commits_with_a_new_patch_id_count()
    {
        var (host, pr) = Host();
        string p1 = new('5', 40), q1 = new('6', 40), q2 = new('7', 40);
        // The old branch A <- P1 <- L, rebased onto B1 as Q1 <- Q2, then one more fix F on top.
        pr.Commits.AddRange([Commit(A), Commit(p1, A), Commit(L, p1), Commit(B1, A), Commit(q1, B1), Commit(q2, q1), Commit(F, q2)]);
        pr.Ranges[(A, p1)] = ([], Diff("src/A.cs", "+one", start: 3));
        pr.Ranges[(p1, L)] = ([], Diff("src/B.cs", "+two", start: 5));
        pr.Ranges[(B1, q1)] = ([], Diff("src/A.cs", "+one", start: 9));
        pr.Ranges[(q1, q2)] = ([], Diff("src/B.cs", "+  two", start: 12));
        pr.Ranges[(q2, F)] = ([], Diff("src/B.cs", "+three", start: 13));

        var change = await ReviewAuthorChange.ComputeAsync(host, Target, B1, A, L, F, 30, [], CancellationToken.None);

        change.Method.ShouldBe("patch-id");
        change.Commits.Select(c => c.Sha).ShouldBe([F], "the rebased copies keep their patch ids (line numbers and spacing aside)");
        change.Note!.ShouldContain("2 of 3 commits matched earlier ones by patch id");
    }

    [Test]
    public async Task Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used()
    {
        var (host, pr) = Host();
        pr.Ranges[(L, F)] = ([], Diff("src/A.cs", "+a") + Diff("docs/CHANGELOG.md", "+- base"));

        var change = await ReviewAuthorChange.ComputeAsync(host, Target, B1, A, L, F, 30, ["src/A.cs"], CancellationToken.None);

        change.Method.ShouldBe("range");
        change.Commits.ShouldHaveSingleItem().Sections.Keys.ShouldBe(["src/A.cs"]);
    }

    [Test]
    public async Task Confident_verdicts_fix_keep_open_or_outdate_findings_and_leave_untouched_ones_alone()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions()
            .Answer("cheap", "fix_f1", "fixed", 0.95).Answer("cheap", "fix_cite_f1", "src/Lease.cs:12", 0.9)
            .Answer("cheap", "fix_f2", "partly", 0.9)
            .Answer("cheap", "fix_f5", "not-fixed", 0.9);
        var f1 = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1");
        var f2 = Finding("F2", "src/Lease.cs", "_released = true;", 20, null);
        var f3 = Finding("F3", "src/Other.cs", "var x = 1;", 4, "c3");
        var f4 = Finding("F4", "src/Gone.cs", "public class Gone { }", 1, "c4");
        var f5 = Finding("F5", "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); await _flush; }", 12, "c5");
        var events = new List<ReviewFindingEvent>();
        var files = new Dictionary<string, string?>
        {
            ["src/Lease.cs"] = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"// {i}"))
                + "\n    {\n        try { await _db.SaveChangesAsync(ct); await _flush; }\n        finally { _lock.Release(); }\n",
            ["src/Gone.cs"] = null,
            ["src/Other.cs"] = "var x = 1;\n",
        };

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f1, f2, f3, f4, f5], p => Task.FromResult(files[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        (f1.Status, verdicts["F1"].Verdict, verdicts["F1"].Commit, verdicts["F1"].Citation).ShouldBe((ReviewFindingStatus.Fixed, "fixed", F, "src/Lease.cs:12"));
        verdicts["F1"].Evidence!.Anchor.ShouldBe(new FixAnchorLocation("same-line", 13), "the fix left the flagged line in place");
        verdicts["F1"].Evidence!.Hunks.First().Tag.ShouldBe("anchor");
        var fixedEvent = events.Single(e => e.FindingId == f1.Id);
        (fixedEvent.Action, fixedEvent.SyncState).ShouldBe((ReviewFindingAction.Fixed, ReviewSyncState.Pending), "finding sync replies and resolves");
        fixedEvent.Text!.ShouldContain("In `2222222` at `src/Lease.cs:12`");

        f2.Status.ShouldBe(ReviewFindingStatus.Open, "partly stays open");
        var partly = events.Single(e => e.FindingId == f2.Id);
        (partly.Action, partly.SyncState).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.NotApplicable), "a summary-only finding has no thread");
        partly.Text!.ShouldContain("still open: Title of F2");

        (f3.Status, verdicts["F3"].Verdict).ShouldBe((ReviewFindingStatus.Open, "untouched"));
        (f4.Status, verdicts["F4"].Verdict).ShouldBe((ReviewFindingStatus.Outdated, "outdated"));
        (f5.Status, verdicts["F5"].Verdict).ShouldBe((ReviewFindingStatus.Open, "not-fixed"));
        events.Single(e => e.FindingId == f5.Id).Text!.ShouldStartWith("Still present at `2222222`");
        events.ShouldNotContain(e => e.FindingId == f3.Id);
        model.Requests.ShouldHaveSingleItem().Provider.ShouldBe("cheap", "every verdict cleared the threshold: no escalation");
        model.Requests[0].Request.Questions.Select(q => q.Name).ShouldNotContain("fix_f3", "an untouched finding costs no question");
    }

    [Test]
    public async Task C228_a_disputed_finding_still_present_gets_a_note_not_a_still_present_reply()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f5", "not-fixed", 0.91);
        var f5 = Finding("F5", "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); await _flush; }", 12, "c5");
        f5.Status = ReviewFindingStatus.Disputed;
        var events = new List<ReviewFindingEvent>();
        var files = new Dictionary<string, string?>
        {
            ["src/Lease.cs"] = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"// {i}"))
                + "\n    {\n        try { await _db.SaveChangesAsync(ct); await _flush; }\n        finally { _lock.Release(); }\n",
        };

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f5], p => Task.FromResult(files[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.Single(v => v.Key == "F5").Verdict.ShouldBe("not-fixed");
        f5.Status.ShouldBe(ReviewFindingStatus.Disputed, "the dispute settles it, not the fix check");
        var note = events.ShouldHaveSingleItem();
        note.SyncState.ShouldBe(ReviewSyncState.NotApplicable, "no 'still present' reply on a disputed finding's thread");
        note.Text!.ShouldContain("the finding is disputed, so the dispute settles it");
        note.Text.ShouldNotContain("after the author's change");
    }

    [Test]
    [Arguments(ReviewReplyIntent.Accepted, "agreed with it")]
    [Arguments(ReviewReplyIntent.Deferred, "deferred it")]
    public async Task C254_an_acknowledged_finding_still_present_gets_a_note_not_a_still_present_reply(ReviewReplyIntent intent, string said)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f5", "not-fixed", 0.94);
        var f5 = Finding("F5", "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); await _flush; }", 12, "c5");
        // A trusted person's accepted (quiet policy) or deferred (a blocker) reply that the finding stayed open after.
        f5.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = f5.Id, Action = ReviewFindingAction.Reply, ActorLogin = "dana", Text = "Agreed.", Intent = intent,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
        });
        f5.Flags = [ReviewReplyEffects.AcknowledgedFlag];
        var events = new List<ReviewFindingEvent>();
        var files = new Dictionary<string, string?>
        {
            ["src/Lease.cs"] = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"// {i}"))
                + "\n    {\n        try { await _db.SaveChangesAsync(ct); await _flush; }\n        finally { _lock.Release(); }\n",
        };

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f5], p => Task.FromResult(files[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.Single(v => v.Key == "F5").Verdict.ShouldBe("not-fixed");
        f5.Status.ShouldBe(ReviewFindingStatus.Open, "the fix check was right about the code; the finding stays open");
        var note = events.ShouldHaveSingleItem();
        note.SyncState.ShouldBe(ReviewSyncState.NotApplicable, "no 'still present' reply to someone who already answered");
        note.Text!.ShouldContain($"not replied on the thread: dana {said}");
        note.Text.ShouldNotContain("after the author's change");

        var unmarked = Finding("F5", "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); await _flush; }", 12, "c5");
        var replied = new List<ReviewFindingEvent>();
        await Verifier(model).VerifyAsync(host, Target, Scope(), [unmarked], p => Task.FromResult(files[p]), (_, e) => replied.Add(e), null,
            CancellationToken.None);
        replied.ShouldHaveSingleItem().Text!.ShouldContain("after the author's change", Case.Sensitive, "without the mark the reply is as before");
    }

    [Test]
    [Arguments("ok", ReviewFindingStatus.Fixed)]
    [Arguments("not-enabled", ReviewFindingStatus.Open)]
    public async Task Extension_verdict_is_audited_and_refusals_fall_back_to_the_model(string status, ReviewFindingStatus expected)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var finding = Finding("F1", "src/Lease.cs", "_released = true;", 20, null);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "not-fixed", 0.95);
        var verifier = Verifier(model, extension: (f, evidence, _) =>
        {
            ReviewFixVerifier.ExtensionArguments(f, evidence)["path"].GetString().ShouldBe("src/Lease.cs");
            return Task.FromResult(new Antiphon.Server.Application.Review.Execution.ReviewExtensionOutput(
                "resolver", "hash", 1, status, JsonSerializer.SerializeToElement("fixed")));
        });
        var result = await verifier.VerifyAsync(host, Target, Scope(), [finding],
            _ => Task.FromResult<string?>("replacement"), (_, _) => { }, null, CancellationToken.None);

        finding.Status.ShouldBe(expected);
        result.Report.ExtensionCalls!.ShouldHaveSingleItem().Status.ShouldBe(status);
        model.Requests.Count.ShouldBe(status == "ok" ? 0 : 1);
    }

    [Test]
    public async Task A_verdict_below_the_threshold_is_escalated_and_one_still_below_it_stays_open_unverified()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions()
            .Answer("cheap", "fix_f1", "fixed", 0.6).Answer("strong", "fix_f1", "fixed", 0.92)
            .Answer("cheap", "fix_f2", "partly", 0.5).Answer("strong", "fix_f2", "not-fixed", 0.55);
        var f1 = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1");
        var f2 = Finding("F2", "src/Lease.cs", "_released = true;", 20, "c2");
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f1, f2], NoFiles, (_, e) => events.Add(e), null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        (f1.Status, verdicts["F1"].Escalated, verdicts["F1"].Model).ShouldBe((ReviewFindingStatus.Fixed, true, "strong-model"));
        verdicts["F1"].Confidence.ShouldBe(0.92);
        (f2.Status, verdicts["F2"].Verdict, verdicts["F2"].Leaning).ShouldBe((ReviewFindingStatus.Open, "unverified", "not-fixed"));
        verdicts["F2"].Note!.ShouldContain("below 0.80");
        // GitHub #66: above the reply floor (0.3), the unverified answer is replied on the thread by its leaning; the finding stays open.
        var reply = events.Single(e => e.FindingId == f2.Id);
        (reply.Action, reply.SyncState).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.Pending), "ReplyOnUnverified is on by default");
        reply.Text!.ShouldStartWith("Probably not fixed (p=0.55, below the 0.80 bar): still present at `2222222`");
        model.Requests.Select(r => r.Provider).ShouldBe(["cheap", "strong"]);
        model.Requests[1].Request.Questions.Select(q => q.Name).Where(n => n.StartsWith("fix_f", StringComparison.Ordinal)).ShouldBe(["fix_f1", "fix_f2"]);
    }

    [Test]
    public async Task Without_an_escalation_chain_a_low_verdict_is_unverified_and_no_answer_leaves_no_note()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "fixed", 0.6);
        var f1 = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1");
        var f2 = Finding("F2", "src/Lease.cs", "_released = true;", 20, "c2");
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model, escalation: "decisions-missing").VerifyAsync(host, Target, Scope(), [f1, f2], NoFiles,
            (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.Select(v => v.Verdict).ShouldBe(["unverified", "unverified"]);
        result.Report.Verdicts[0].Note!.ShouldContain("decisions-missing");
        f1.Status.ShouldBe(ReviewFindingStatus.Open);
        events.ShouldHaveSingleItem().FindingId.ShouldBe(f1.Id, "F2 got no answer at all: recorded on the node only");
    }

    [Test]
    public void The_outstanding_record_is_optional_and_parsed_per_finding()
    {
        const string withRecord = """
            @abf 1 review-findings/1.0
            === checks
            SEED-0001 pass
            === outstanding
            F1 fixed the flush now runs first
            F2 still-present
            F1 still-present the release still races
            === end
            """;
        var parsed = AbfParser.ParseReviewFindings(withRecord);
        parsed.HasErrors.ShouldBeFalse(string.Join(", ", parsed.Document.Diagnostics.Select(d => d.Code)));
        parsed.Value!.Outstanding.Select(o => (o.Finding, o.Status, o.Detail)).ShouldBe(
            [("F2", "still-present", null), ("F1", "still-present", "the release still races")], ignoreOrder: true);

        var without = AbfParser.ParseReviewFindings("@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n");
        without.HasErrors.ShouldBeFalse();
        without.Value!.Outstanding.ShouldBeEmpty();
    }

    [Test]
    public void A_persons_fixed_is_a_claim_until_a_bot_fixed_confirms_it()
    {
        var finding = Claimed(Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1"));
        ReviewRoundsPolicy.IsClaimedFixed(finding).ShouldBeTrue();
        ReviewRoundsPolicy.ClaimedBy(finding).ShouldBe("Dana");

        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Fixed,
            ActorLogin = Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin, Text = "In `2222222`.", CreatedAt = Now,
        });
        ReviewRoundsPolicy.IsClaimedFixed(finding).ShouldBeFalse("a bot Fixed after the claim confirmed it");

        var imported = Finding("F2", "src/Lease.cs", "_released = true;", 20, "c2");
        imported.Status = ReviewFindingStatus.Fixed;
        imported.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = imported.Id, Action = ReviewFindingAction.Fixed, ActorLogin = "dana",
            Text = "Done.\n\n" + ReviewThreadSync.Marker("901"), CreatedAt = Now,
        });
        ReviewRoundsPolicy.IsClaimedFixed(imported).ShouldBeFalse("a thread reply imported from the code host is not a response");

        var external = Claimed(Finding("F3", "src/Lease.cs", "(code host thread T9)", 4, "c3"));
        external.Flags = [ReviewThreadSync.ExternalFlag];
        ReviewRoundsPolicy.IsClaimedFixed(external).ShouldBeFalse("another reviewer's thread is left to the thread verdicts");
    }

    [Test]
    public async Task A_persons_fixed_is_rechecked_and_a_confirmed_fix_adds_the_bot_fixed_event_that_resolves_the_thread()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "fixed", 0.95).Answer("cheap", "fix_cite_f1", "src/Lease.cs:12", 0.9);
        var f1 = Claimed(Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1"));
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, ScopeWithDiff("src/Lease.cs"), [f1], p => Task.FromResult(LeaseAtHead[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("fixed");
        f1.Status.ShouldBe(ReviewFindingStatus.Fixed);
        var confirmed = events.ShouldHaveSingleItem();
        (confirmed.Action, confirmed.ActorLogin, confirmed.SyncState)
            .ShouldBe((ReviewFindingAction.Fixed, Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin, ReviewSyncState.Pending),
                "finding sync posts a bot Fixed and resolves the thread");
        confirmed.Text!.ShouldContain("In `2222222` at `src/Lease.cs:12`");
        ReviewRoundsPolicy.IsClaimedFixed(f1).ShouldBeFalse("confirmed: the next check leaves it alone");
        model.Requests.ShouldHaveSingleItem().Request.Questions.Select(q => q.Name).ShouldContain("fix_f1", "the flagged line is still there: the model judges it");
    }

    [Test]
    [Arguments("not-fixed", "Reopened: Dana marked this fixed, but it is still present at `2222222`")]
    [Arguments("partly", "Reopened: Dana marked this fixed, but it is only partly fixed in")]
    public async Task A_rejected_recheck_of_a_persons_fixed_reopens_the_finding_with_a_reply(string verdict, string reply)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", verdict, 0.9);
        var f1 = Claimed(Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1"));
        var events = new List<ReviewFindingEvent>();

        await Verifier(model).VerifyAsync(host, Target, ScopeWithDiff("src/Lease.cs"), [f1], p => Task.FromResult(LeaseAtHead[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        f1.Status.ShouldBe(ReviewFindingStatus.Open, "the person's Fixed was rejected");
        var reopened = events.ShouldHaveSingleItem();
        (reopened.Action, reopened.SyncState).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.Pending), "the reply goes to the thread, which stays open");
        reopened.Text!.ShouldStartWith(reply);
    }

    [Test]
    public async Task A_persons_fixed_whose_file_left_the_diff_is_confirmed_with_no_model_call_and_an_open_finding_is_not()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions();
        // The author reverted argocd/values.yaml: it is no longer in the PR's diff, though the line is still in the file.
        var claimed = Claimed(Finding("F1", "argocd/values.yaml", "replicas: 3", 1, "c1"));
        var open = Finding("F2", "argocd/values.yaml", "replicas: 3", 1, "c2");
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, ScopeWithDiff("src/Lease.cs", "src/Gone.cs"), [claimed, open],
            p => Task.FromResult(LeaseAtHead[p]), (_, e) => events.Add(e), null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        (verdicts["F1"].Verdict, verdicts["F1"].Provider).ShouldBe(("fixed", ReviewFixVerifier.RuleProvider));
        verdicts["F1"].Note.ShouldBe("argocd/values.yaml is no longer in the PR's diff at `2222222`");
        var confirmed = events.Single(e => e.FindingId == claimed.Id);
        (confirmed.Action, confirmed.SyncState).ShouldBe((ReviewFindingAction.Fixed, ReviewSyncState.Pending));
        confirmed.Text!.ShouldStartWith("Dana marked this fixed, and argocd/values.yaml is no longer in the PR's diff");
        confirmed.Text!.ShouldEndWith("(Antiphon's fix check, no model call).");
        (open.Status, verdicts["F2"].Verdict).ShouldBe((ReviewFindingStatus.Open, "untouched"), "the shortcut is for a person's Fixed only");
        events.ShouldNotContain(e => e.FindingId == open.Id);
        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task A_persons_fixed_whose_flagged_line_is_gone_at_the_head_is_confirmed_with_no_model_call()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions();
        var f1 = Claimed(Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1"));
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, ScopeWithDiff("src/Lease.cs"), [f1], p => Task.FromResult(LeaseAtHead[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        var verdict = result.Report.Verdicts.ShouldHaveSingleItem();
        (verdict.Verdict, verdict.Provider, verdict.Evidence!.Anchor.State).ShouldBe(("fixed", ReviewFixVerifier.RuleProvider, "gone"));
        events.ShouldHaveSingleItem().Text!.ShouldContain("the flagged line is no longer in src/Lease.cs at `2222222`");
        model.Requests.ShouldBeEmpty();
    }

    private const string PolicyPath = ".antiphon/review/policy.yaml";

    /// <summary>GitHub #266: the carve-out block a finding was raised on, as its stored hunk at the reviewed head.</summary>
    private const string CarveOutHunk = """
        @@ -0,0 +1,10 @@
        +  - name: tooling-carveout
        +    tier: standard
        +    match:
        +      - tools/foo/settings.ps1
        +      - tools/foo/secrets.ps1
        """;

    private static string PolicyChange(string replacement) => $"""
        diff --git a/{PolicyPath} b/{PolicyPath}
        --- a/{PolicyPath}
        +++ b/{PolicyPath}
        @@ -1,10 +1,5 @@
         rules:
           - name: tooling
        -    tier: low
        +    tier: tooling
             match:
               - tools/**
        -  - name: tooling-carveout
        -    tier: standard
        -    match:
        -      - tools/foo/settings.ps1
        -      - tools/foo/secrets.ps1{replacement}
        """;

    private static ReviewFinding CarveOutFinding()
    {
        var finding = Finding("F1", PolicyPath, "- tools/foo/settings.ps1", 9, "c1");
        finding.Hunk = CarveOutHunk;
        return finding;
    }

    [Test]
    public async Task C266_a_finding_whose_code_the_author_deleted_is_outdated_with_no_model_call()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], PolicyChange(""));
        var model = new ProviderDecisions();
        var finding = CarveOutFinding();
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [finding],
            _ => Task.FromResult<string?>("rules:\n  - name: tooling\n    tier: tooling\n    match:\n      - tools/**\n"), (_, e) => events.Add(e), null,
            CancellationToken.None);

        var verdict = result.Report.Verdicts.ShouldHaveSingleItem();
        (verdict.Verdict, verdict.Provider, verdict.Evidence!.Anchor.State).ShouldBe(("outdated", ReviewFixVerifier.RuleProvider, "gone"));
        finding.Status.ShouldBe(ReviewFindingStatus.Outdated);
        events.ShouldHaveSingleItem().Text.ShouldBe("Outdated at `2222222`: the author's change deletes the code it is about (all 5 lines of its "
            + "original hunk), with nothing like it added back.");
        model.Requests.ShouldBeEmpty();
    }

    /// <summary>GitHub #326: the deleted lines are added again in another file (the code moved), so it is not outdated: the model judges it.</summary>
    [Test]
    public async Task C326_code_the_author_moved_to_another_file_is_not_outdated_and_the_model_sees_where_it_went()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], PolicyChange("") + "\n" + Diff("policy/carveouts.yaml", "+  - name: tooling-carveout\n+    tier: standard\n+    match:\n"
            + "+      - tools/foo/settings.ps1\n+      - tools/foo/secrets.ps1"));
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "not-fixed", 0.9);
        var finding = CarveOutFinding();

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [finding],
            _ => Task.FromResult<string?>("rules:\n  - name: tooling\n    tier: tooling\n    match:\n      - tools/**\n"), (_, _) => { }, null,
            CancellationToken.None);

        var verdict = result.Report.Verdicts.ShouldHaveSingleItem();
        verdict.Verdict.ShouldBe(FixVerifyVerdicts.NotFixed, "the code moved, so the model is asked");
        verdict.Evidence!.MovedTo.ShouldBe("policy/carveouts.yaml:5");
        model.Requests.ShouldHaveSingleItem().Request.State.ShouldContain("the author's change adds it at policy/carveouts.yaml:5");
    }

    /// <summary>GitHub #326: a finding whose hunks did not fit is escalated with the larger escalation budget, not the same state.</summary>
    [Test]
    public async Task C326_the_escalation_is_asked_with_the_hunks_the_cheap_budget_left_out()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        var hunks = string.Concat(Enumerable.Range(0, 8).Select(i => $"@@ -{100 + i * 50},1 +{100 + i * 50},2 @@\n context\n"
            + string.Concat(Enumerable.Range(0, 12).Select(n => $"+        var marker{i}_{n} = Compute({i}, {n}); // a longer line to fill the hunk up\n"))));
        pr.Ranges[(L, F)] = ([], $"diff --git a/src/Lease.cs b/src/Lease.cs\n--- a/src/Lease.cs\n+++ b/src/Lease.cs\n{hunks}");
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "fixed", 0.6).Answer("strong", "fix_f1", "fixed", 0.9);
        var finding = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1");

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [finding], NoFiles, (_, _) => { }, null, CancellationToken.None);

        var verdict = result.Report.Verdicts.ShouldHaveSingleItem();
        (verdict.Verdict, verdict.Escalated, verdict.Evidence!.Budget).ShouldBe((FixVerifyVerdicts.Fixed, true, 12000));
        verdict.Evidence.Dropped.ShouldBeNull("the escalation's budget held every hunk");
        model.Requests.Select(r => r.Provider).ShouldBe(["cheap", "strong"]);
        model.Requests[0].Request.State.ShouldNotContain("marker7_0", Case.Sensitive);
        model.Requests[0].Request.State.ShouldContain("(more of the change was left out: ");
        model.Requests[1].Request.State.ShouldContain("marker7_0", Case.Sensitive);
    }

    [Test]
    public void C266_a_rewrite_kept_lines_or_a_change_that_adds_as_much_as_it_removes_is_left_to_the_model()
    {
        var finding = CarveOutFinding();
        List<AuthorCommitChange> Change(string replacement) =>
            [new(F, "Rework", false, new Dictionary<string, string> { [PolicyPath] = PolicyChange(replacement) })];

        ReviewFixVerifier.RemovedCode(finding, Change("")).ShouldNotBeNull();
        // A near copy of a deleted line (settings.ps1 -> settings.psm1): reworded, not removed.
        ReviewFixVerifier.RemovedCode(finding, Change("\n+  - name: carveout\n+    tier: standard_high\n+    files:\n+      - tools/foo/settings.psm1"))
            .ShouldBeNull();
        // A deleted line added back unchanged elsewhere.
        ReviewFixVerifier.RemovedCode(finding, Change("\n+    tier: standard")).ShouldBeNull();
        // As many significant lines added as removed in the hunks that delete it.
        ReviewFixVerifier.RemovedCode(finding, Change(string.Concat(Enumerable.Range(1, 6).Select(i => $"\n+  # unrelated note number {i}")))).ShouldBeNull();
        // A finding with no stored hunk, or one with a single significant line, has nothing to measure.
        ReviewFixVerifier.RemovedCode(Finding("F2", PolicyPath, "- tools/foo/settings.ps1", 9, null), Change("")).ShouldBeNull();
        var single = CarveOutFinding();
        single.Hunk = "@@ -0,0 +1,2 @@\n+  }\n+      - tools/foo/settings.ps1";
        ReviewFixVerifier.RemovedCode(single, Change("")).ShouldBeNull();
    }

    [Test]
    public void C266_a_long_hunk_keeps_the_part_around_the_finding_and_says_it_was_cut()
    {
        var rows = new List<string>();
        for (var i = 1; i <= 40; i++)
            rows.Add($" # context line number {i} of the policy file, kept as is");
        rows.AddRange(["-  - name: tooling-carveout", "-    tier: standard", "-      - tools/foo/settings.ps1"]);
        for (var i = 41; i <= 80; i++)
            rows.Add($" # context line number {i} of the policy file, kept as is");
        var hunk = new AuthorHunk(PolicyPath, 2, 83, 2, 80, "@@ -2,83 +2,80 @@\n" + string.Join('\n', rows));

        var (text, clipped) = ReviewFixVerifier.Excerpt(hunk, 42, 44, ReviewAuthorChange.Squash("- tools/foo/settings.ps1"),
            ReviewFixVerifier.FlaggedLines(CarveOutFinding()), 1500);

        clipped.ShouldBeTrue();
        text.Length.ShouldBeLessThanOrEqualTo(1500);
        text.ShouldStartWith("@@ -2,83 +2,80 @@\n... (");
        text.ShouldContain("-  - name: tooling-carveout\n-    tier: standard\n-      - tools/foo/settings.ps1");
        text.ShouldEndWith(" lines of this hunk left out) ...");
        text.ShouldNotContain("number 1 of");
        ReviewFixVerifier.Excerpt(hunk with { Text = "@@ -1,1 +1,1 @@\n-a\n+b" }, 1, 1, "", new HashSet<string>(), 1500).Clipped.ShouldBeFalse();
    }

    [Test]
    public async Task C266_the_prompt_says_a_cut_hunk_was_cut_and_carries_the_body_ending_and_the_suggestion()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        var context = string.Concat(Enumerable.Range(1, 40).Select(i => $"\n # context line number {i} of the policy file, kept as is"));
        pr.Ranges[(L, F)] = ([], $"diff --git a/{PolicyPath} b/{PolicyPath}\n--- a/{PolicyPath}\n+++ b/{PolicyPath}\n@@ -1,81 +1,81 @@{context}"
            + $"\n-    tier: standard\n+    tier: low{context}\n");
        var model = new ProviderDecisions();
        var finding = Finding("F1", PolicyPath, "tier: standard", 41, "c1");
        finding.Body = new string('b', 1500) + " RECOMMENDATION: list the secrets file too.";
        finding.Suggestion = "      - tools/foo/secrets.ps1";

        await Verifier(model, escalation: "decisions-missing").VerifyAsync(host, Target, Scope(), [finding], NoFiles, (_, _) => { }, null, CancellationToken.None);

        var state = model.Requests[0].Request.State.ReplaceLineEndings("\n");
        state.ShouldContain("lines of this hunk left out) ...");
        state.ShouldContain("(more of the change was left out)");
        state.ShouldContain("RECOMMENDATION: list the secrets file too.");
        state.ShouldContain("characters left out ...]");
        state.ShouldContain("Suggested fix when raised:\n```\n      - tools/foo/secrets.ps1\n```");
    }

    [Test]
    public async Task C266_an_outdated_lean_on_a_gone_line_names_the_cited_line_and_does_not_say_the_code_moved_there()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions()
            .Answer("cheap", "fix_f1", "outdated", 0.4).Answer("strong", "fix_f1", "outdated", 0.55).Answer("strong", "fix_cite_f1", "src/Lease.cs:20", 0.9);
        var f1 = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f1], p => Task.FromResult(LeaseAtHead[p]), (_, e) => events.Add(e), null,
            CancellationToken.None);

        var verdict = result.Report.Verdicts.ShouldHaveSingleItem();
        (verdict.Verdict, verdict.Leaning, verdict.Evidence!.Anchor.State).ShouldBe(("unverified", "outdated", "gone"));
        events.ShouldHaveSingleItem().Text.ShouldBe("Possibly outdated, not confirmed (p=0.55, below the 0.80 bar): the code it is about may be gone at "
            + "`2222222` (the line it cited: `src/Lease.cs:20`); the finding stays open (Antiphon's fix check, strong-model).");
        verdict.Detail.ShouldBe("possibly outdated, the code it is about may be gone at `2222222` (the line it cited: `src/Lease.cs:20`)");
    }

    /// <summary>
    /// GitHub #266 point 5: with <c>FixVerify:OutdatedLeanAdvice</c> on, an outdated lean below the bar on a gone line leaves the
    /// finding open but flagged advice, so it no longer blocks; off (the default) keeps it blocking; a blocker is never flagged; and a
    /// later check that leans another way clears the flag.
    /// </summary>
    [Test]
    public async Task C266_an_outdated_lean_on_a_gone_line_is_non_blocking_advice_when_opted_in()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var policy = new ReviewPolicySettings();
        ProviderDecisions Lean(string verdict) => new ProviderDecisions()
            .Answer("cheap", "fix_f1", verdict, 0.4).Answer("strong", "fix_f1", verdict, 0.55).Answer("strong", "fix_cite_f1", "src/Lease.cs:20", 0.9);
        async Task<(ReviewFinding Finding, List<ReviewFindingEvent> Events)> Check(ReviewFinding finding, string verdict, bool optIn)
        {
            var events = new List<ReviewFindingEvent>();
            await Verifier(Lean(verdict), outdatedLeanAdvice: optIn).VerifyAsync(host, Target, Scope(), [finding], p => Task.FromResult(LeaseAtHead[p]),
                (_, e) => events.Add(e), null, CancellationToken.None);
            return (finding, events);
        }

        var off = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        ReviewRoundsPolicy.IsBlocking(off, 2, policy).ShouldBeTrue("an open major above the bar blocks before the check");
        await Check(off, "outdated", optIn: false);
        (off.Status, ReviewRoundsPolicy.IsOutdatedLean(off), ReviewRoundsPolicy.IsBlocking(off, 2, policy))
            .ShouldBe((ReviewFindingStatus.Open, false, true), "off by default: an unconfirmed outdated lean still blocks");

        var (on, onEvents) = await Check(Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1"), "outdated", optIn: true);
        (on.Status, ReviewRoundsPolicy.IsOutdatedLean(on), ReviewRoundsPolicy.IsBlocking(on, 2, policy))
            .ShouldBe((ReviewFindingStatus.Open, true, false), "opted in: open, flagged, and no longer blocking");
        onEvents.ShouldHaveSingleItem().Text.ShouldBe("Possibly outdated, not confirmed (p=0.55, below the 0.80 bar): the code it is about may be gone at "
            + "`2222222` (the line it cited: `src/Lease.cs:20`); the finding stays open as advice and no longer blocks (Antiphon's fix check, strong-model).");

        var blocker = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        blocker.Severity = ReviewSeverity.Blocker;
        var (_, blockerEvents) = await Check(blocker, "outdated", optIn: true);
        (ReviewRoundsPolicy.IsOutdatedLean(blocker), ReviewRoundsPolicy.IsBlocking(blocker, 2, policy)).ShouldBe((false, true), "a blocker is never advice");
        blockerEvents.ShouldHaveSingleItem().Text.ShouldContain("; the finding stays open (Antiphon's fix check");

        await Check(on, "not-fixed", optIn: true);
        (ReviewRoundsPolicy.IsOutdatedLean(on), ReviewRoundsPolicy.IsBlocking(on, 2, policy))
            .ShouldBe((false, true), "a later check that leans not fixed takes the advice back");
    }

    /// <summary>
    /// GitHub #266 point 5, the negative cases with <c>FixVerify:OutdatedLeanAdvice</c> on: an outdated lean on a line that moved but is
    /// still there, a lean below <c>ReplyMinConfidence</c>, a bypass finding and a person's unconfirmed Fixed are never flagged; and a check
    /// where the author changed nothing, or the model gave no answer, keeps a flag already set.
    /// </summary>
    [Test]
    public async Task C266_outdated_lean_advice_is_not_set_on_a_moved_line_a_low_lean_a_bypass_or_a_claim_and_an_unanswered_check_keeps_it()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var policy = new ReviewPolicySettings();
        var files = new Dictionary<string, string?>(LeaseAtHead) { ["src/Other.cs"] = "var x = 1;\n" };
        ProviderDecisions Lean(string verdict) => new ProviderDecisions()
            .Answer("cheap", "fix_f1", verdict, 0.4).Answer("strong", "fix_f1", verdict, 0.55).Answer("strong", "fix_cite_f1", "src/Lease.cs:20", 0.9);
        async Task<FixVerdict> Check(ReviewFinding finding, ProviderDecisions model, double replyMinConfidence = 0.3)
        {
            var result = await Verifier(model, replyMinConfidence: replyMinConfidence, outdatedLeanAdvice: true).VerifyAsync(host, Target, Scope(),
                [finding], p => Task.FromResult(files[p]), (_, _) => { }, null, CancellationToken.None);
            return result.Report.Verdicts.ShouldHaveSingleItem();
        }

        // gone: the flagged line moved from 9 to 13 but is still in the file.
        var moved = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 9, "c1");
        var movedVerdict = await Check(moved, Lean("outdated"));
        (movedVerdict.Verdict, movedVerdict.Leaning, movedVerdict.Evidence!.Anchor.State).ShouldBe(("unverified", "outdated", "moved"));
        (ReviewRoundsPolicy.IsOutdatedLean(moved), ReviewRoundsPolicy.IsBlocking(moved, 2, policy))
            .ShouldBe((false, true), "a moved line that is still there is not gone: the lean stays blocking");

        // ReplyMinConfidence: the 0.55 lean is below a 0.6 floor.
        var low = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        var lowVerdict = await Check(low, Lean("outdated"), replyMinConfidence: 0.6);
        (lowVerdict.Verdict, lowVerdict.Leaning, lowVerdict.Confidence, lowVerdict.Evidence!.Anchor.State).ShouldBe(("unverified", "outdated", (double?)0.55, "gone"));
        (ReviewRoundsPolicy.IsOutdatedLean(low), ReviewRoundsPolicy.IsBlocking(low, 2, policy))
            .ShouldBe((false, true), "a lean below ReplyMinConfidence is not advice");

        // BypassesRoundBar: a bypass finding is never advice.
        var bypass = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        bypass.BypassesRoundBar = true;
        var bypassVerdict = await Check(bypass, Lean("outdated"));
        (bypassVerdict.Verdict, bypassVerdict.Leaning, bypassVerdict.Evidence!.Anchor.State).ShouldBe(("unverified", "outdated", "gone"));
        (ReviewRoundsPolicy.IsOutdatedLean(bypass), ReviewRoundsPolicy.IsBlocking(bypass, 2, policy)).ShouldBe((false, true), "a bypass finding is never advice");

        // claim: a person's unconfirmed Fixed on a gone line is confirmed by rule (GitHub #146), never flagged.
        var claimed = Claimed(Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1"));
        var claimVerdict = await Check(claimed, Lean("outdated"));
        (claimVerdict.Verdict, claimed.Status, ReviewRoundsPolicy.IsOutdatedLean(claimed)).ShouldBe(("fixed", ReviewFindingStatus.Fixed, false),
            "a person's claim is never outdated-lean advice");

        // A check where the author changed nothing (untouched, no confidence) keeps the flag.
        var untouched = Finding("F1", "src/Other.cs", "var x = 1;", 1, "c1");
        untouched.Flags = [ReviewRoundsPolicy.OutdatedLeanFlag];
        (await Check(untouched, Lean("not-fixed"))).Verdict.ShouldBe("untouched");
        (ReviewRoundsPolicy.IsOutdatedLean(untouched), ReviewRoundsPolicy.IsBlocking(untouched, 2, policy))
            .ShouldBe((true, false), "an untouched check keeps the advice");

        // A check the model gave no answer for (unverified, no confidence) keeps the flag.
        var flagged = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        await Check(flagged, Lean("outdated"));
        ReviewRoundsPolicy.IsOutdatedLean(flagged).ShouldBeTrue("the opted-in outdated lean on a gone line set the flag");
        var unanswered = await Check(flagged, new ProviderDecisions());
        (unanswered.Verdict, unanswered.Confidence).ShouldBe(("unverified", (double?)null));
        (ReviewRoundsPolicy.IsOutdatedLean(flagged), ReviewRoundsPolicy.IsBlocking(flagged, 2, policy))
            .ShouldBe((true, false), "a check with no answer keeps the advice");
    }

    [Test]
    public async Task With_trust_author_on_a_persons_fixed_is_not_rechecked()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "not-fixed", 0.95);
        var f1 = Claimed(Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1"));
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model, trustAuthor: true).VerifyAsync(host, Target, ScopeWithDiff("src/Lease.cs"), [f1],
            p => Task.FromResult(LeaseAtHead[p]), (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.ShouldBeEmpty();
        f1.Status.ShouldBe(ReviewFindingStatus.Fixed, "the author is trusted: the Fixed is final");
        events.ShouldBeEmpty();
        model.Requests.ShouldBeEmpty();
    }

    /// <summary>
    /// GitHub #66 (the self-hosted re-review): F1's flagged line was rewritten and the check leaned fixed at p=0.60, below 0.80, after
    /// escalation; F2 is a summary-only finding judged not fixed, its line moved; F3 leaned not fixed below the reply floor.
    /// </summary>
    [Test]
    public async Task Unverified_answers_above_the_reply_floor_are_replied_by_their_leaning_with_the_new_location_and_a_summary_only_verdict_reaches_the_round_summary()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions()
            .Answer("cheap", "fix_f1", "fixed", 0.5).Answer("strong", "fix_f1", "fixed", 0.6).Answer("strong", "fix_cite_f1", "src/Lease.cs:20", 0.9)
            .Answer("cheap", "fix_f2", "not-fixed", 0.87)
            .Answer("cheap", "fix_f3", "not-fixed", 0.2).Answer("strong", "fix_f3", "not-fixed", 0.25);
        var f1 = Finding("F1", "src/Lease.cs", "_released = true;", 20, "c1");
        var f2 = Finding("F2", "src/Lease.cs", "finally { _lock.Release(); }", 9, null);
        var f3 = Finding("F3", "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); await _flush; }", 12, "c3");
        var events = new List<ReviewFindingEvent>();
        const string root = "https://github.com/acme/widgets";

        var result = await Verifier(model, blobRoot: root).VerifyAsync(host, Target, Scope(), [f1, f2, f3], p => Task.FromResult(LeaseAtHead[p]),
            (_, e) => events.Add(e), null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        (verdicts["F1"].Verdict, verdicts["F1"].Leaning, verdicts["F1"].Evidence!.Anchor.State).ShouldBe(("unverified", "fixed", "gone"));
        f1.Status.ShouldBe(ReviewFindingStatus.Open, "a reply below the bar changes nothing on the finding");
        var reply = events.Single(e => e.FindingId == f1.Id);
        (reply.Action, reply.SyncState).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.Pending), "posted on the thread");
        var link = $"[`src/Lease.cs:20`]({root}/blob/{F}/src/Lease.cs#L20)";
        reply.Text.ShouldBe("Looks addressed, not confirmed (p=0.60, below the 0.80 bar): changed in `2222222` at `src/Lease.cs:20`; the finding stays "
            + "open, and a person may resolve this thread (Antiphon's fix check, strong-model). This thread's line is no longer in the file; "
            + $"the line the check cited is {link}.");
        verdicts["F1"].Detail.ShouldBe($"looks addressed, changed in `2222222` at {link}");

        // The summary-only F2 has no thread: its event is a note, and its verdict line is carried into the round summary.
        (verdicts["F2"].Verdict, verdicts["F2"].Evidence!.Anchor).ShouldBe(("not-fixed", new FixAnchorLocation("moved", 13)));
        events.Single(e => e.FindingId == f2.Id).SyncState.ShouldBe(ReviewSyncState.NotApplicable);
        var moved = $"[`src/Lease.cs:13`]({root}/blob/{F}/src/Lease.cs#L13)";
        verdicts["F2"].Detail.ShouldBe($"still present at `2222222` at {moved}");
        var carried = ReviewCarriedFindings.Of([f1, f2, f3], 2, new ReviewPolicySettings(), result.Report);
        carried.Single(c => c.Key == "F1").Detail.ShouldBeNull("F1 has a thread: the reply went there");
        ReviewCarriedFindings.Line(carried.Single(c => c.Key == "F2")).ShouldBe($"F2 major, not fixed (p=0.87): still present at `2222222` at {moved}");
        ReviewCarriedFindings.SummarySection(carried)!.ShouldContain("F1 major, fix not verified (p=0.60); F2 major, not fixed (p=0.87): still present");
        Antiphon.Server.Application.Review.Execution.ReviewFixVerifySteps.SummarySection(result.Report)!
            .ShouldContain("F1 not verified (leans fixed, p=0.60), still open");

        // Below ReplyMinConfidence: a note on the finding only, as before.
        (verdicts["F3"].Leaning, verdicts["F3"].Detail).ShouldBe(("not-fixed", null));
        var note = events.Single(e => e.FindingId == f3.Id);
        (note.SyncState, note.Text!.StartsWith("Fix not verified", StringComparison.Ordinal)).ShouldBe((ReviewSyncState.NotApplicable, true));
    }

    [Test]
    [Arguments(false, 0.3)]
    [Arguments(true, 0.7)]
    public async Task ReplyOnUnverified_off_or_a_higher_floor_keeps_the_unverified_note_off_the_thread(bool replyOnUnverified, double floor)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], LeaseFix);
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", "fixed", 0.5).Answer("strong", "fix_f1", "fixed", 0.6);
        var f1 = Finding("F1", "src/Lease.cs", "finally { _lock.Release(); }", 13, "c1");
        var events = new List<ReviewFindingEvent>();

        var result = await Verifier(model, replyOnUnverified: replyOnUnverified, replyMinConfidence: floor).VerifyAsync(host, Target, Scope(), [f1], NoFiles,
            (_, e) => events.Add(e), null, CancellationToken.None);

        result.Report.Verdicts.ShouldHaveSingleItem().Detail.ShouldBeNull();
        var note = events.ShouldHaveSingleItem();
        (note.SyncState, note.Text!.StartsWith("Fix not verified", StringComparison.Ordinal)).ShouldBe((ReviewSyncState.NotApplicable, true));
    }

    [Test]
    public void The_reply_settings_default_on_and_layer_at_every_policy_layer_with_their_source()
    {
        var defaults = new ReviewFixVerifySettings();
        (defaults.ReplyOnUnverified, defaults.ReplyMinConfidence).ShouldBe((true, 0.3));
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            FixVerify = new() { ReplyMinConfidence = 1.5 },
            Repos = { ["acme/*"] = new() { FixVerify = new() { ReplyMinConfidence = -0.1 } } },
        }).ShouldBe(["Review:Policy:FixVerify:ReplyMinConfidence must be between 0 and 1.", "Review:Policy:Repos:acme/*:FixVerify:ReplyMinConfidence must be between 0 and 1."]);

        // Review:Policy:Repos:<repo>:FixVerify sets only what it names; the instance block is not changed.
        var instance = new ReviewPolicySettings { FixVerify = new() { Threshold = 0.85 }, Repos = { ["acme/widgets"] = new() { FixVerify = new() { ReplyMinConfidence = 0.5 } } } };
        var repo = instance.ForRepo("acme/widgets").Policy.FixVerify;
        (repo.ReplyMinConfidence, repo.ReplyOnUnverified, repo.Threshold).ShouldBe((0.5, true, 0.85));
        instance.FixVerify.ReplyMinConfidence.ShouldBe(0.3);
        var fromEntry = ReviewPolicyLayering.Resolve(instance, "acme/widgets", []);
        fromEntry.Values.Single(v => v.Path == "fixVerify.replyMinConfidence").ShouldSatisfyAllConditions(
            v => v.Source.ShouldBe("instance"), v => v.Detail.ShouldBe("Review:Policy:Repos:acme/widgets"));

        // The team layer, the repo's policy.yaml and a run's policyOverrides, each shown with the layer that set it.
        var yaml = new YamlDotNet.RepresentationModel.YamlStream();
        yaml.Load(new StringReader("fixVerify:\n  replyMinConfidence: 0.45\n"));
        var resolved = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
        [
            new("team", "core", System.Text.Json.Nodes.JsonNode.Parse("""{ "fixVerify": { "replyMinConfidence": 0.4, "replyOnUnverified": false } }""")!.AsObject()),
            new("repo", "acme/widgets", ReviewPolicyLayering.FromYaml(yaml.Documents[0].RootNode)!.AsObject()),
            new("run", "overrides", System.Text.Json.Nodes.JsonNode.Parse("""{ "fixVerify": { "replyOnUnverified": true } }""")!.AsObject(), Strict: true),
        ]);
        var effective = ReviewPolicyLayering.ToSettings(resolved.Policy).FixVerify;
        (effective.ReplyMinConfidence, effective.ReplyOnUnverified).ShouldBe((0.45, true));
        resolved.Values.Single(v => v.Path == "fixVerify.replyMinConfidence").Source.ShouldBe("repo");
        resolved.Values.Single(v => v.Path == "fixVerify.replyOnUnverified").Source.ShouldBe("run");
        Should.Throw<Antiphon.Server.Application.Exceptions.BadRequestException>(() => ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
                [new("run", "overrides", System.Text.Json.Nodes.JsonNode.Parse("""{ "fixVerify": { "replyMinConfidence": 2 } }""")!.AsObject(), Strict: true)]))
            .Message.ShouldContain("FixVerify:ReplyMinConfidence must be between 0 and 1.");
    }

    [Test]
    public async Task A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        var diff = string.Concat(
            Diff("tests/AccrualParityTests.cs", "+Assert.True(Producer.IsAccrual == Consumer.IsAccrual);"),
            Diff("tests/Sym01Tests.cs", "+IsAccrual"),
            Diff("tests/Sym02Tests.cs", "+IsAccrual"),
            Diff("tests/Sym03Tests.cs", "+IsAccrual"),
            Diff("tests/Sym04Tests.cs", "+IsAccrual"),
            Diff("tests/Sym05Tests.cs", "+IsAccrual"),
            Diff("tests/Sym06Tests.cs", "+IsAccrual"),
            Diff("tests/Sym07Tests.cs", "+IsAccrual"),
            Diff("tests/Sym08Tests.cs", "+IsAccrual"),
            Diff("tests/AccrualKindTests.cs", "+var n = 1;"),
            Diff("tests/NamedInBody.cs", "+var n = 1;"),
            Diff("tests/UnrelatedTests.cs", "+Assert.True(true);"),
            Diff("tests/CommonWordTests.cs", "+var classification = 1;"),
            Diff("tests/ShortIdTests.cs", "+var Abc = x;"),
            Diff("tests/IsAccrualExtraTests.cs", "+var isaccrual = NotIsAccrual;"),
            "diff --git a/tests/ContextMentionTests.cs b/tests/ContextMentionTests.cs\n--- a/tests/ContextMentionTests.cs\n+++ b/tests/ContextMentionTests.cs\n@@ -1,2 +1,2 @@\n IsAccrual\n-IsAccrual\n+var ok = 1;\n",
            Diff("tests/__snapshots__/Accrual.snap", "+IsAccrual"));
        pr.Ranges[(L, F)] = ([], diff);
        var model = new ProviderDecisions().Answer("cheap", "fix_f2", "fixed", 0.95);
        var f2 = Finding("F2", "src/AccrualKind.cs", "public static bool IsAccrual(this Kind kind) =>", 3, null);
        f2.Title = "Accrual classification is now in two hand-kept lists, the producer's `IsAccrual` and the consumer's `IsAccrual`";
        f2.Body = "Keep one definition, or add a test that checks the two lists match for every enum member. `x` Abc tests/NamedInBody.cs";

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [f2], _ => Task.FromResult<string?>(AccrualHead), (_, _) => { }, null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        verdicts["F2"].Evidence!.Hunks.ShouldContain(h => h.Path == "tests/AccrualParityTests.cs" && h.Tag == "related", "parityHunkRelated");
        verdicts["F2"].Verdict.ShouldBe(FixVerifyVerdicts.Fixed, "modelAsked");
        model.Requests.SelectMany(r => r.Request.Questions).ShouldContain(q => q.Name == "fix_f2", "modelAsked");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/UnrelatedTests.cs", "unrelatedStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/CommonWordTests.cs", "commonWordStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/ShortIdTests.cs", "shortIdentifierStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/IsAccrualExtraTests.cs", "boundaryStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/ContextMentionTests.cs", "contextMentionStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/__snapshots__/Accrual.snap", "snapshotStaysOut");
        verdicts["F2"].Evidence!.Hunks.ShouldContain(h => h.Path == "tests/AccrualKindTests.cs" && h.Tag == "related", "nameMatchStays");
        verdicts["F2"].Evidence!.Hunks.ShouldContain(h => h.Path == "tests/NamedInBody.cs" && h.Tag == "related", "pathNamedStays");
        verdicts["F2"].Evidence!.Hunks.ShouldNotContain(h => h.Path == "tests/Sym08Tests.cs", "ninthPathStaysOut");
        verdicts["F2"].Evidence!.Truncated.ShouldBeTrue("ninthPathStaysOut");

        var g = new string('3', 40);
        pr.Commits.Add(Commit(g, F));
        pr.Ranges[(F, g)] = ([], WideProducerDiff());
        var later = Finding("F2", "src/AccrualKind.cs", f2.Anchor, 3, null);
        later.Title = f2.Title;
        later.Body = f2.Body;
        var again = await Verifier(model).VerifyAsync(host, Target, new FixVerifyScope(B1, A, g, L, _ => (1, L)), [later],
            _ => Task.FromResult<string?>(AccrualHead), (_, _) => { }, null, CancellationToken.None);
        var state = model.Requests[^1].Request.State;
        var kept = again.Report.Verdicts.Single(v => v.Key == "F2");
        state.Contains("tests/AccrualParityTests.cs (related):", StringComparison.Ordinal).ShouldBeTrue("paritySurvivesBudget");
        state.Contains("tests/AccrualParityTests.cs", StringComparison.Ordinal).ShouldBeTrue("paritySurvivesBudget");
        state.Contains("IsAccrual", StringComparison.Ordinal).ShouldBeTrue("paritySurvivesBudget");
        kept.Evidence!.Truncated.ShouldBeTrue("paritySurvivesBudget");
        model.Requests[^1].Request.Questions.Single(q => q.Name == "fix_cite_f2").Options[0].Value
            .ShouldBe("tests/AccrualParityTests.cs:2", "symbolLineCitedFirst");
    }

    [Test]
    public async Task A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], Diff("docs/README.md", "+note"));
        var model = new ProviderDecisions()
            .Answer("cheap", "fix_f2", "not-fixed", 0.91)
            .Answer("cheap", "fix_thr", "not-fixed", 0.91)
            .Answer("cheap", "fix_sym", "not-fixed", 0.91);
        var f2 = Finding("F2", "src/AccrualKind.cs", "public static bool IsAccrual(this Kind kind) =>", 3, null);
        f2.Title = "Accrual classification is now in two hand-kept lists, the producer's `IsAccrual` and the consumer's `IsAccrual`";
        f2.Body = "Keep one definition, or add a test that checks the two lists match for every enum member.";
        var nrf = Quiet("NRF");
        var shorten = Quiet("SHORT");
        var embedded = Quiet("EMB");
        var bot = Quiet("BOT");
        var antiphon = Quiet("ANT");
        var other = Quiet("OTH");
        var prefix = Quiet("AB");
        var marker = Quiet("MRK");
        var otherPr = Quiet("PR8");
        var thread = Quiet("THR");
        var symbol = Quiet("SYM");
        symbol.Title = "`IsAccrual`";
        Reply(nrf, "Fixed.");
        Reply(marker, "Fixed. (code host comment abcdef1)");
        Reply(thread, "Fixed THR in abcdef1.");
        host.Comment(7, "c-f2", "dana", "OWNER", "Fixed F2 in abcdef1.");
        host.Comment(7, "c-short", "dana", "OWNER", "Fixed SHORT in abcdef.");
        host.Comment(7, "c-emb", "dana", "OWNER", "Fixed EMB in xabcdef1y.");
        host.Comment(7, "c-bot", "helper[bot]", "NONE", "Fixed BOT in abcdef1.");
        host.Comment(7, "c-ant", "antiphon[bot]", "NONE", "Fixed ANT in abcdef1.");
        host.Comment(7, "c-oth", "dana", "OWNER", "Fixed F9 in abcdef1.");
        host.Comment(7, "c-ab", "dana", "OWNER", "Fixed ABC in abcdef1.");
        host.Comment(8, "c-pr8", "dana", "OWNER", "Fixed PR8 in abcdef1.");
        host.Comment(7, "c-sym", "dana", "OWNER", "Fixed the IsAccrual split in abcdef1.");

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(),
            [f2, nrf, shorten, embedded, bot, antiphon, other, prefix, marker, otherPr, thread, symbol],
            _ => Task.FromResult<string?>(AccrualHead), (_, _) => { }, null, CancellationToken.None);

        var verdicts = result.Report.Verdicts.ToDictionary(v => v.Key);
        verdicts["F2"].Verdict.ShouldNotBe(FixVerifyVerdicts.Untouched, "shaClaimWakes");
        verdicts["F2"].Verdict.ShouldBe(FixVerifyVerdicts.NotFixed, "claimIsNotRuleFixed");
        var state = model.Requests.Single(r => r.Request.Questions.Any(q => q.Name == "fix_f2")).Request.State;
        state.Contains("Replies:", StringComparison.Ordinal).ShouldBeTrue("repliesSeen");
        state.Contains("Fixed F2 in abcdef1.", StringComparison.Ordinal).ShouldBeTrue("repliesSeen");
        model.Requests.SelectMany(r => r.Request.Questions).ShouldContain(q => q.Name == "fix_f2", "modelAsked");
        host.CommentListings.Count.ShouldBe(1, "listedOnce");
        verdicts["OTH"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "otherFindingStaysUntouched");
        verdicts["NRF"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "bareFixedStaysUntouched");
        verdicts["SHORT"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "shortShaStaysUntouched");
        verdicts["EMB"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "embeddedShaStaysUntouched");
        verdicts["BOT"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "botCommentStaysUntouched");
        verdicts["ANT"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "botCommentStaysUntouched");
        verdicts["AB"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "keyPrefixStaysUntouched");
        verdicts["MRK"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "markerShaStaysUntouched");
        verdicts["PR8"].Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "otherPrStaysUntouched");
        verdicts["THR"].Verdict.ShouldNotBe(FixVerifyVerdicts.Untouched, "threadShaWakes");
        verdicts["THR"].Verdict.ShouldBe(FixVerifyVerdicts.NotFixed);
        verdicts["SYM"].Verdict.ShouldNotBe(FixVerifyVerdicts.Untouched, "symbolCommentWakes");
        verdicts["SYM"].Verdict.ShouldBe(FixVerifyVerdicts.NotFixed);

        Exception? thrown = null;
        FixVerifyResult? failed = null;
        var fresh = Finding("F2", "src/AccrualKind.cs", "public static bool IsAccrual(this Kind kind) =>", 3, null);
        fresh.Title = f2.Title;
        fresh.Body = f2.Body;
        try
        {
            failed = await Verifier(model).VerifyAsync(new ListingFails(host), Target, Scope(), [fresh],
                _ => Task.FromResult<string?>(AccrualHead), (_, _) => { }, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        thrown.ShouldBeNull("listingFailureStaysUntouched");
        failed!.Report.Verdicts.Single(v => v.Key == "F2").Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "listingFailureStaysUntouched");
    }

    /// <summary>GitHub #383: the push after a requested fix does not touch the finding: said on the thread once, not on every push.</summary>
    [Test]
    public async Task GH383_a_push_without_the_requested_fix_says_so_once()
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], Diff("docs/README.md", "+note"));
        var asked = Quiet("F1");
        asked.ExternalCommentId = "c1";
        asked.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = asked.Id, Action = ReviewFindingAction.Reply, Intent = ReviewReplyIntent.Requested, ActorLogin = "dana",
            RequestedFrom = "agentbot[bot]", Text = "@agentbot fix this", CreatedAt = Now.AddMinutes(-5),
        });
        var quiet = Quiet("F2");
        var said = new List<ReviewFindingEvent>();
        void Add(ReviewFinding f, ReviewFindingEvent e) { said.Add(e); if (!f.Events.Contains(e)) f.Events.Add(e); }

        for (var push = 0; push < 2; push++)
            await Verifier(new ProviderDecisions()).VerifyAsync(host, Target, Scope(), [asked, quiet], _ => Task.FromResult<string?>(AccrualHead), Add, null, CancellationToken.None);

        var reply = said.ShouldHaveSingleItem("once per request, and nothing on a finding nobody asked to fix");
        reply.FindingId.ShouldBe(asked.Id);
        (reply.Action, reply.SyncState).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.Pending));
        reply.Text!.ShouldStartWith("The fix requested from @agentbot is not in `2222222`");
        asked.Status.ShouldBe(ReviewFindingStatus.Open);
    }

    /// <summary>GitHub #386: the commit named as the fix only relaxes the rule: exempted, by rule, and never fixed.</summary>
    [Test]
    [Arguments(ReviewFindingAction.Dispute, ReviewFindingStatus.Disputed, ReviewFindingStatus.Disputed)]
    [Arguments(ReviewFindingAction.Fixed, ReviewFindingStatus.Fixed, ReviewFindingStatus.Open)]
    public async Task GH386_a_claimed_fix_that_only_changes_configuration_is_exempted(ReviewFindingAction action, ReviewFindingStatus before, ReviewFindingStatus after)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], Diff(".editorconfig", "+insert_final_newline = false"));
        var said = new List<ReviewFindingEvent>();
        ReviewFinding Claiming(string key, string text)
        {
            var finding = Quiet(key);
            (finding.ExternalCommentId, finding.Status) = ("c" + key, before);
            finding.Events.Add(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(), FindingId = finding.Id, Action = action, ActorLogin = "dana", Text = text, CreatedAt = Now.AddMinutes(-5),
            });
            return finding;
        }

        var claimed = Claiming("F1", $"Fixed in {F[..7]}.");
        var unrelated = Claiming("F2", "By design.");
        var model = new ProviderDecisions();

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [claimed, unrelated], _ => Task.FromResult<string?>(AccrualHead),
            (_, e) => said.Add(e), null, CancellationToken.None);

        var verdict = result.Report.Verdicts.Single(v => v.Key == "F1");
        (verdict.Verdict, verdict.Provider, verdict.Commit, verdict.Citation).ShouldBe((FixVerifyVerdicts.Exempted, ReviewFixVerifier.RuleProvider, F, ".editorconfig"));
        verdict.Detail.ShouldBe($"exempted by `.editorconfig` in `{F[..7]}`, not fixed");
        claimed.Status.ShouldBe(after);
        said.Single(e => e.FindingId == claimed.Id).Text!.ShouldContain($"exempted by `.editorconfig` in `{F[..7]}`; `src/AccrualKind.cs` itself is unchanged.");
        result.Report.Verdicts.Single(v => v.Key == "F2").Verdict.ShouldBe(FixVerifyVerdicts.Untouched, "nobody named the configuration commit for this one");
        ReviewFixVerifySteps.SummarySection(result.Report)!.ShouldContain($"F1 exempted by `.editorconfig` in `{F[..7]}`, not fixed, still open");
    }

    /// <summary>GitHub #384: "possibly partly fixed" is kept on the finding, with what the reply said is left; a later answer takes it back.</summary>
    [Test]
    [Arguments("partly", 0.49, true)]
    [Arguments("partly", 0.92, true)]
    [Arguments("not-fixed", 0.92, false)]
    [Arguments("fixed", 0.92, false)]
    public async Task GH384_a_partly_fixed_answer_marks_the_finding(string answer, double p, bool partly)
    {
        var (host, pr) = Host();
        pr.Commits.AddRange([Commit(A), Commit(L, A), Commit(F, L)]);
        pr.Ranges[(L, F)] = ([], Diff("src/AccrualKind.cs", "+return 2;"));
        var finding = Quiet("F1");
        finding.ExternalCommentId = "c1";
        (finding.PartlyFixed, finding.Remaining) = (!partly, partly ? "the default is still read" : "old");
        var model = new ProviderDecisions().Answer("cheap", "fix_f1", answer, p).Answer("strong", "fix_f1", answer, p);

        var result = await Verifier(model).VerifyAsync(host, Target, Scope(), [finding], _ => Task.FromResult<string?>(AccrualHead), (_, _) => { }, null, CancellationToken.None);

        finding.PartlyFixed.ShouldBe(partly);
        finding.Remaining.ShouldBe(partly ? "the default is still read" : null);
        finding.Status.ShouldBe(answer == "fixed" ? ReviewFindingStatus.Fixed : ReviewFindingStatus.Open);
        if (!partly)
            return;
        finding.Events.Single().Text!.ShouldContain("still open: the default is still read");
        ReviewFixVerifySteps.SummarySection(result.Report)!.ShouldContain("still open: the default is still read");
        var line = ReviewCarriedFindings.Describe(ReviewCarriedFindings.Of([finding], 2, new ReviewPolicySettings(), null));
        line.ShouldBe("carried from round 1: F1 major, no fix check this round, partly fixed: the default is still read");
    }

    private const string AccrualHead =
        "namespace Demo;\npublic static class AccrualKind {\n    public static bool IsAccrual(this Kind kind) => kind is Kind.A;\n    public static int Other() { return 1; }\n}\n";

    private static ReviewFinding Quiet(string key)
    {
        var finding = Finding(key, "src/AccrualKind.cs", "return 1;", 4, null);
        finding.Title = "note " + key.ToLowerInvariant();
        finding.Body = "plain words only";
        return finding;
    }

    private static void Reply(ReviewFinding finding, string text) => finding.Events.Add(new ReviewFindingEvent
    {
        Id = Guid.NewGuid(),
        FindingId = finding.Id,
        Action = ReviewFindingAction.Reply,
        ActorLogin = "dana",
        ActorDisplayName = "Dana",
        Text = text,
        CreatedAt = Now,
    });

    /// <summary>Five finding-file hunks, each 1500 characters, so four of them fill the 6000-character evidence budget.</summary>
    private static string WideProducerDiff()
    {
        var body = new StringBuilder();
        foreach (var start in new[] { 40, 50, 60, 70, 80 })
        {
            var header = $"@@ -{start},1 +{start},2 @@";
            var overhead = header.Length + 1 + " context".Length + 1 + 1;
            body.Append(header).Append('\n').Append(" context").Append('\n').Append('+').Append(new string('p', 1500 - overhead)).Append('\n');
        }

        return "diff --git a/src/AccrualKind.cs b/src/AccrualKind.cs\n--- a/src/AccrualKind.cs\n+++ b/src/AccrualKind.cs\n" + body;
    }

    private static Task<string?> NoFiles(string path) => throw new CodeHostException(CodeHostFailureKind.Unsupported, "no file reads");

    private static (ScriptedCodeHost Host, ScriptedPr Pr) Host()
    {
        var host = new ScriptedCodeHost();
        return (host, host.Open(7, "Fix", "dana", A, F, [], ""));
    }

    private static CodeHostCommit Commit(string sha, params string[] parents) => new(sha, parents, $"Commit {sha[..7]}");

    private static string Diff(string path, string added, int start = 1) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -{start},1 +{start},2 @@\n context\n{added}\n";

    private static FixVerifyScope Scope() => new(B1, A, F, L, _ => (1, L));

    private static ReviewFixVerifier Verifier(ProviderDecisions model, string escalation = "decisions-strong",
        Func<ReviewFinding, FixEvidence, CancellationToken, Task<Antiphon.Server.Application.Review.Execution.ReviewExtensionOutput>>? extension = null,
        bool trustAuthor = false, bool replyOnUnverified = true, double replyMinConfidence = 0.3, string? blobRoot = null,
        bool outdatedLeanAdvice = false)
    {
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Providers["strong"] = new ReviewDecisionProvider { Dialect = "test", Model = "strong-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        settings.Chains["decisions-strong"] = [new ReviewDecisionChainEntry { Provider = "strong" }];
        var chain = new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
        return new ReviewFixVerifier(chain, new ReviewFixVerifySettings
        {
            EscalationChain = escalation, TrustAuthorFixed = trustAuthor, ReplyOnUnverified = replyOnUnverified, ReplyMinConfidence = replyMinConfidence,
            OutdatedLeanAdvice = outdatedLeanAdvice,
        }, () => Now)
        {
            CallExtension = extension,
            BlobRoot = blobRoot,
        };
    }

    /// <summary>GitHub #146: a person marks <paramref name="finding"/> Fixed in Antiphon (the response, already synced as a reply).</summary>
    private static ReviewFinding Claimed(ReviewFinding finding)
    {
        finding.Status = ReviewFindingStatus.Fixed;
        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = ReviewFindingAction.Fixed,
            ActorLogin = "dana",
            ActorDisplayName = "Dana",
            Text = "Moved the release after the flush.",
            SyncState = ReviewSyncState.Synced,
            CreatedAt = Now.AddMinutes(-1),
        });
        return finding;
    }

    private static FixVerifyScope ScopeWithDiff(params string[] paths) =>
        Scope() with { DiffPaths = paths.ToHashSet(StringComparer.Ordinal) };

    private static readonly Dictionary<string, string?> LeaseAtHead = new()
    {
        ["src/Lease.cs"] = string.Join('\n', Enumerable.Range(1, 10).Select(i => $"// {i}"))
            + "\n    {\n        try { await _db.SaveChangesAsync(ct); await _flush; }\n        finally { _lock.Release(); }\n        _released = Volatile.Read(ref _flag);\n",
        ["argocd/values.yaml"] = "replicas: 3\n",
    };

    private static ReviewFinding Finding(string key, string file, string anchor, int line, string? commentId) => new()
    {
        Id = Guid.NewGuid(),
        RunId = Guid.Empty,
        Key = key,
        CheckId = "SEED-0001",
        Severity = ReviewSeverity.Major,
        Confidence = 0.9,
        FilePath = file,
        LineStart = line,
        Anchor = anchor,
        Title = $"Title of {key}",
        Body = "The defect.",
        Status = ReviewFindingStatus.Open,
        RoundRaised = 1,
        Posted = true,
        ExternalCommentId = commentId,
        CreatedAt = Now.AddMinutes(key[1] - '0'),
        UpdatedAt = Now,
    };

    /// <summary>Answers per (provider, question); anything else is refused.</summary>
    private sealed class ProviderDecisions : IDecisionModel
    {
        private readonly Dictionary<(string Provider, string Question), (string Value, double Confidence)> _answers = new();

        public List<(string Provider, DecisionRequest Request)> Requests { get; } = [];

        public ProviderDecisions Answer(string provider, string question, string value, double confidence)
        {
            _answers[(provider, question)] = (value, confidence);
            return this;
        }

        public bool Serves(string dialect) => true;

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add((options.ProviderId, request));
            var answers = request.Questions.Where(q => _answers.ContainsKey((options.ProviderId, q.Name))).ToDictionary(q => q.Name, q =>
            {
                var (value, confidence) = _answers[(options.ProviderId, q.Name)];
                return new DecisionAnswer(q.Name, q.Kind, value, confidence, null, false);
            });
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 0), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.ProviderId + "-model")));
        }
    }

    /// <summary>Forwards the scripted host and refuses the conversation listing the way a local git host does.</summary>
    private sealed class ListingFails(ScriptedCodeHost inner) : ICodeHost
    {
        public bool Serves(ReviewHost kind) => inner.Serves(kind);

        public CodeHostCapabilities Capabilities => inner.Capabilities;

        public Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct) => inner.GetPullRequestAsync(target, ct);

        public Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
            inner.ListChangedFilesAsync(target, range, ct);

        public Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) => inner.GetDiffAsync(target, range, ct);

        public Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct) =>
            inner.CompareAsync(target, fromRef, toRef, ct);

        public Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct) =>
            inner.GetBranchStateAsync(target, baseRef, headSha, ct);

        public Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct) =>
            inner.ListFilesAsync(target, sha, directory, ct);

        public Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct) => inner.ReadFileAsync(target, sha, path, ct);

        public Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct) =>
            inner.PostReviewAsync(target, review, ct);

        public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
            inner.ReplyToThreadAsync(target, commentId, body, ct);

        public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct) => inner.ResolveThreadAsync(target, threadId, ct);

        public Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct) =>
            inner.SetCommitStatusAsync(target, sha, status, ct);

        public Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct) => inner.ApproveAsync(target, headSha, body, ct);

        public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct) =>
            inner.UpdateBranchAsync(target, expectedHeadSha, ct);

        public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct) =>
            inner.MergeAsync(target, expectedHeadSha, method, ct);

        public Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
            inner.ListOpenPullRequestsAsync(target, ct);

        public Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct) =>
            inner.PostConversationCommentAsync(target, body, ct);

        public Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct) =>
            inner.AddCommentReactionAsync(target, commentId, reaction, ct);

        public Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct) =>
            inner.ListCommitsAsync(target, baseSha, headSha, ct);

        public Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
            throw new CodeHostException(CodeHostFailureKind.Unsupported, "list conversation comments");

        /// <summary>CARD-2154 (D-7): forwarded, so the wrapper does not hide the scripted approvals.</summary>
        public Task<IReadOnlyList<CodeHostApproval>> ListApprovalsAsync(CodeHostTarget target, CancellationToken ct) => inner.ListApprovalsAsync(target, ct);
    }
}
