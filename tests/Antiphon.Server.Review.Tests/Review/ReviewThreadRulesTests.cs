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
/// The thread-sync and finish-check rules on their own (CARD-2219, CARD-2221): which threads are Antiphon's, what a resolved
/// thread may close, and when a changed anchor line counts as fixed. No database, no host.
/// </summary>
[Category("Unit")]
public class ReviewThreadRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Anchor = "finally { _lock.Release(); }";
    private const string Head = "cccccccccccccccccccccccccccccccccccccccc";

    [Test]
    public void A_duplicate_comment_id_does_not_make_the_sync_throw()
    {
        var run = Run();
        var first = Finding(run, "F1", ReviewSeverity.Major, commentId: "c1");
        var second = Finding(run, "F2", ReviewSeverity.Major, commentId: "c1");
        var events = new List<ReviewFindingEvent>();
        var threads = new[] { Thread("T1", resolved: false, Comment("c1", "antiphon"), Comment("801", "dana", "Can you explain?")) };

        var result = ReviewThreadSync.Apply(run, [first, second], threads, Now, _ => { }, events.Add);

        result.Replies.ShouldBe(1, "the reply is recorded once, on one of the two findings");
        events.ShouldHaveSingleItem().Text!.ShouldEndWith(ReviewThreadSync.Marker("801"));
    }

    [Test]
    public void A_thread_opened_by_the_configured_posting_identity_is_never_imported()
    {
        var run = Run();
        var imported = new List<ReviewFinding>();
        // GraphQL names an app's bot by its slug; the configured identity is the REST form.
        var threads = new[]
        {
            Thread("T1", resolved: false, Comment("c7", "acme-reviewer", "**F1 · major** Released before the save")),
            Thread("T2", resolved: false, Comment("c8", "erin", "The save has no timeout.")),
        };

        var result = ReviewThreadSync.Apply(run, [], threads, Now, imported.Add, _ => { }, postingLogin: "acme-reviewer[bot]");

        result.Imported.ShouldBe(1);
        imported.ShouldHaveSingleItem().CheckId.ShouldBe("external:erin");
        ReviewThreadSync.IsPostingIdentity("antiphon", null).ShouldBeTrue("with no identity known, the default app bot is Antiphon");
        ReviewThreadSync.IsPostingIdentity("antiphon[bot]", "acme-reviewer[bot]").ShouldBeFalse();
    }

    [Test]
    public void A_resolved_thread_keeps_an_open_blocker_open_and_records_the_resolution()
    {
        var run = Run();
        var blocker = Finding(run, "F1", ReviewSeverity.Blocker, commentId: "c1");
        var major = Finding(run, "F2", ReviewSeverity.Major, commentId: "c2");
        var events = new List<ReviewFindingEvent>();
        var threads = new[]
        {
            Thread("T1", resolved: true, Comment("c1", "antiphon")),
            Thread("T2", resolved: true, Comment("c2", "antiphon")),
        };

        var result = ReviewThreadSync.Apply(run, [blocker, major], threads, Now, _ => { }, e => { events.Add(e); FindingOf(e, blocker, major).Events.Add(e); });
        ReviewThreadSync.Apply(run, [blocker, major], threads, Now, _ => { }, e => { events.Add(e); FindingOf(e, blocker, major).Events.Add(e); });

        blocker.Status.ShouldBe(ReviewFindingStatus.Open, "a resolved thread never clears a blocker (design 11.6)");
        major.Status.ShouldBe(ReviewFindingStatus.Accepted);
        result.Resolved.ShouldBe(1);
        var note = events.Where(e => e.FindingId == blocker.Id).ShouldHaveSingleItem("recorded once, not on every sync");
        note.Text!.ShouldContain("resolved on the code host");
        note.SyncState.ShouldBe(ReviewSyncState.NotApplicable);
        // GitHub #336: the major's move to Accepted is an event too, once, and never posted.
        var accepted = events.Where(e => e.FindingId == major.Id).ShouldHaveSingleItem();
        accepted.Text!.ShouldStartWith("The thread was resolved on GitHub, so the finding is accepted.");
        accepted.SyncState.ShouldBe(ReviewSyncState.NotApplicable);
    }

    [Test]
    public async Task A_reformatted_anchor_line_is_still_present_not_fixed()
    {
        var run = Run();
        var finding = Finding(run, "F1", ReviewSeverity.Major, commentId: "c1");
        var events = new List<ReviewFindingEvent>();
        const string file = "namespace Leasing;\n\ntry { await _db.SaveChangesAsync(ct); }\nfinally {  _lock.Release();  }\n";

        var report = await ReviewFinishCheck.CheckAsync("Merged", Head, Head, [finding], _ => Task.FromResult<string?>(file), Now, events.Add);

        finding.Status.ShouldBe(ReviewFindingStatus.Open, "only the spacing of the flagged line changed");
        events.ShouldBeEmpty();
        report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("still-present");
    }

    /// <summary>GitHub #384: the merge case: the flagged line is gone, but the last fix check did not call it fixed.</summary>
    [Test]
    [Arguments(true, "the comparison still treats the row as matched.", "with this partly fixed; still open: the comparison still treats the row as matched.")]
    [Arguments(true, null, "with this partly fixed.")]
    [Arguments(false, null, "with this still open: the last fix check did not confirm a fix.")]
    public async Task GH384_a_merge_never_fixes_what_the_last_fix_check_left_open(bool partly, string? remaining, string said)
    {
        var run = Run();
        var held = Finding(run, "F1", ReviewSeverity.Major, commentId: "c1");
        (held.PartlyFixed, held.Remaining) = (partly, remaining);
        var plain = Finding(run, "F2", ReviewSeverity.Major, commentId: "c2");
        var claimed = Claimed(Finding(run, "F3", ReviewSeverity.Major, commentId: "c3"));
        var events = new List<ReviewFindingEvent>();
        const string file = "namespace Leasing;\n\nawait _flush;\n";

        var report = await ReviewFinishCheck.CheckAsync("Merged", Head, Head, [held, plain, claimed], _ => Task.FromResult<string?>(file), Now, events.Add,
            heldOpen: partly ? new HashSet<string> { "F3" } : new HashSet<string> { "F1", "F3" });

        (held.Status, plain.Status, claimed.Status).ShouldBe((ReviewFindingStatus.Open, ReviewFindingStatus.Fixed, ReviewFindingStatus.Fixed), "only the finding no check doubted is fixed by the gone line");
        var reply = events.Single(e => e.FindingId == held.Id);
        (reply.Action, reply.SyncState, reply.Text).ShouldBe((ReviewFindingAction.Reply, ReviewSyncState.Pending, $"The PR was merged at `ccccccc` {said}"));
        events.Single(e => e.FindingId == claimed.Id).Action.ShouldBe(ReviewFindingAction.Reply, "the person's Fixed is not confirmed for them");
        report.Verdicts.Select(v => (v.Key, v.Verdict)).ShouldBe([("F1", "still-present"), ("F2", "fixed"), ("F3", "claimed")], ignoreOrder: true);
    }

    [Test]
    public void GH384_the_last_judged_verdict_holds_a_finding_open()
    {
        static FixVerdict V(string key, string verdict, double? p = null) => new(key, verdict, p, null, null, false, null, null, null, null);
        var at = Now;
        ReviewNodeExecution Node(params FixVerdict[] verdicts) => new()
        {
            NodeId = "fix-verify", CompletedAt = at = at.AddMinutes(1), OutputJson = System.Text.Json.JsonSerializer.Serialize(new FixVerifyReport("interdiff", null, Head, Head, verdicts)),
        };

        var held = ReviewFixConfirmation.HeldOpen(
        [
            Node(V("F1", "unverified", 0.49), V("F2", "partly", 0.9), V("F3", "not-fixed", 0.9), V("F4", "partly", 0.9), V("F5", "unverified")),
            Node(V("F1", "untouched"), V("F2", "unverified"), V("F3", "fixed", 0.95)),
        ], new FixVerifyReport("interdiff", null, Head, Head, [V("F4", "outdated", 1)]));

        held.ShouldBe(["F1", "F2"], ignoreOrder: true, "a check that saw nothing or gave no answer changes nothing; a later yes lets go");
    }

    [Test]
    public async Task On_a_live_pull_request_an_anchor_gone_finding_is_left_open_for_the_next_round()
    {
        var run = Run();
        var finding = Finding(run, "F1", ReviewSeverity.Blocker, commentId: "c1");
        var events = new List<ReviewFindingEvent>();
        const string file = "namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\n_lock.Release();\n";

        var report = await ReviewFinishCheck.CheckAsync("Reconciled", Head, Head, [finding], _ => Task.FromResult<string?>(file), Now, events.Add,
            replyStillPresent: true, livePullRequest: true);

        finding.Status.ShouldBe(ReviewFindingStatus.WillFix, "an anchor gone on a live PR is a claim the next round verifies");
        events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);
        report.Verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("still-present");
    }

    [Test]
    public void An_outdated_thread_confirms_a_persons_fixed_once_and_leaves_an_open_finding_open()
    {
        var run = Run();
        var claimed = Claimed(Finding(run, "F1", ReviewSeverity.Minor, commentId: "c1"));
        var open = Finding(run, "F2", ReviewSeverity.Minor, commentId: "c2");
        var events = new List<ReviewFindingEvent>();
        var threads = new[]
        {
            new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: true, "argocd/values.yaml", 98, [Comment("c1", "antiphon")]),
            new CodeHostReviewThread("T2", IsResolved: false, IsOutdated: true, "argocd/values.yaml", 99, [Comment("c2", "antiphon")]),
        };

        ReviewThreadSync.Apply(run, [claimed, open], threads, Now, _ => { }, events.Add);
        ReviewThreadSync.Apply(run, [claimed, open], threads, Now, _ => { }, events.Add);

        var confirmed = events.ShouldHaveSingleItem("confirmed once, not on every sync");
        confirmed.FindingId.ShouldBe(claimed.Id);
        (confirmed.Action, confirmed.ActorLogin, confirmed.SyncState)
            .ShouldBe((ReviewFindingAction.Fixed, Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin, ReviewSyncState.Pending),
                "finding sync posts the bot Fixed and resolves the thread");
        confirmed.Text!.ShouldContain("The thread is outdated");
        confirmed.Text!.ShouldContain("Dana marked this fixed");
        claimed.Status.ShouldBe(ReviewFindingStatus.Fixed);
        open.Status.ShouldBe(ReviewFindingStatus.Open, "an outdated thread alone does not close Antiphon's own open finding");
    }

    [Test]
    public void With_trust_author_on_an_outdated_thread_adds_nothing_to_a_persons_fixed()
    {
        var run = Run();
        var claimed = Claimed(Finding(run, "F1", ReviewSeverity.Minor, commentId: "c1"));
        var events = new List<ReviewFindingEvent>();
        var threads = new[] { new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: true, "src/Lease.cs", 4, [Comment("c1", "antiphon")]) };

        ReviewThreadSync.Apply(run, [claimed], threads, Now, _ => { }, events.Add, trustAuthor: true);

        events.ShouldBeEmpty("finding sync resolved the thread when the person marked it fixed");
    }

    [Test]
    public async Task On_merge_a_persons_fixed_is_resolved_whether_or_not_its_line_is_gone()
    {
        var run = Run();
        var stays = Claimed(Finding(run, "F1", ReviewSeverity.Major, commentId: "c1"));
        var gone = Claimed(Finding(run, "F2", ReviewSeverity.Major, commentId: "c2", anchor: "_released = true;"));
        var events = new List<ReviewFindingEvent>();
        const string file = "namespace Leasing;\n\nawait _flush;\nfinally { _lock.Release(); }\n";

        var report = await ReviewFinishCheck.CheckAsync("Merged", Head, Head, [stays, gone], _ => Task.FromResult<string?>(file), Now, events.Add);

        events.Select(e => (e.FindingId, e.Action, e.SyncState)).ShouldBe(
            [(stays.Id, ReviewFindingAction.Fixed, ReviewSyncState.Pending), (gone.Id, ReviewFindingAction.Fixed, ReviewSyncState.Pending)], ignoreOrder: true);
        events.Single(e => e.FindingId == stays.Id).Text!.ShouldStartWith("Resolved when the PR was merged at `ccccccc`: Dana marked this fixed; it was not rechecked");
        events.Single(e => e.FindingId == stays.Id).Text!.ShouldContain("the flagged line is still at src/Lease.cs:4");
        events.Single(e => e.FindingId == gone.Id).Text!.ShouldContain("the flagged line is no longer in src/Lease.cs; Dana marked this fixed");
        report.Verdicts.Select(v => (v.Key, v.Verdict)).ShouldBe([("F1", "fixed"), ("F2", "fixed")], ignoreOrder: true);
        (stays.Status, gone.Status).ShouldBe((ReviewFindingStatus.Fixed, ReviewFindingStatus.Fixed));
    }

    [Test]
    public async Task On_close_a_persons_fixed_whose_line_stayed_gets_a_final_reply_and_its_thread_stays_open()
    {
        var run = Run();
        var stays = Claimed(Finding(run, "F1", ReviewSeverity.Major, commentId: "c1"));
        var events = new List<ReviewFindingEvent>();
        const string file = "namespace Leasing;\n\nfinally { _lock.Release(); }\n";

        await ReviewFinishCheck.CheckAsync("Closed", Head, Head, [stays], _ => Task.FromResult<string?>(file), Now, events.Add);
        var trusted = Claimed(Finding(run, "F2", ReviewSeverity.Major, commentId: "c2"));
        await ReviewFinishCheck.CheckAsync("Closed", Head, Head, [trusted], _ => Task.FromResult<string?>(file), Now, events.Add, trustAuthor: true);

        var reply = events.ShouldHaveSingleItem("a trusted Fixed was resolved when it was made");
        (reply.FindingId, reply.Action, reply.SyncState).ShouldBe((stays.Id, ReviewFindingAction.Reply, ReviewSyncState.Pending));
        reply.Text!.ShouldBe("The PR was closed at `ccccccc`; Dana marked this fixed and it was not rechecked.");
    }

    [Test]
    public void A_persons_fixed_resolves_its_thread_on_sync_only_when_the_author_is_trusted()
    {
        var person = new ReviewFindingEvent { Action = ReviewFindingAction.Fixed, ActorLogin = "dana", ActorDisplayName = "Dana" };
        var bot = new ReviewFindingEvent { Action = ReviewFindingAction.Fixed, ActorLogin = Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin };

        ReviewFindingSync.Resolves(person, trustAuthor: false).ShouldBeFalse("a claim waits for the next check");
        ReviewFindingSync.ReplyText(person).ShouldBe("Dana says this is fixed; the next push rechecks it.");
        ReviewFindingSync.Resolves(person, trustAuthor: true).ShouldBeTrue();
        ReviewFindingSync.ReplyText(person, trustAuthor: true).ShouldBe("Dana marked this fixed.");
        ReviewFindingSync.Resolves(bot, trustAuthor: false).ShouldBeTrue("a bot Fixed is a confirmed fix");
        ReviewFindingSync.Resolves(new ReviewFindingEvent { Action = ReviewFindingAction.WillFix, ActorLogin = "dana" }, trustAuthor: true).ShouldBeFalse();
    }

    private const string Host15 = """{"path":"src/Lease.cs","line":15,"rule":"same file, closing bracket"}""";

    /// <summary>GitHub #93: a change under a proxy thread's host line says nothing about the finding it hosts.</summary>
    [Test]
    public void An_outdated_proxy_host_line_does_not_confirm_a_persons_fixed()
    {
        var run = Run();
        var claimed = Claimed(Finding(run, "F1", ReviewSeverity.Minor, commentId: "c1"));
        claimed.HostAnchorJson = Host15;
        var events = new List<ReviewFindingEvent>();
        var threads = new[] { new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: true, "src/Lease.cs", 15, [Comment("c1", "antiphon")]) };

        var result = ReviewThreadSync.Apply(run, [claimed], threads, Now, _ => { }, events.Add);

        events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed, "the outdated line is the proxy host, not the finding's line");
        result.Resolved.ShouldBe(0);
        claimed.Status.ShouldBe(ReviewFindingStatus.Fixed, "still the person's unconfirmed claim");
    }

    /// <summary>GitHub #93: with a host stored, a thread the code host reports without a line cannot show the host line changed.</summary>
    [Test]
    public void A_missing_thread_line_on_a_stored_host_does_not_confirm()
    {
        var run = Run();
        var claimed = Claimed(Finding(run, "F1", ReviewSeverity.Minor, commentId: "c1"));
        claimed.HostAnchorJson = Host15;
        var events = new List<ReviewFindingEvent>();
        var threads = new[] { new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: true, "src/Lease.cs", null, [Comment("c1", "antiphon")]) };

        ReviewThreadSync.Apply(run, [claimed], threads, Now, _ => { }, events.Add);

        events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);
    }

    /// <summary>Width check: an outdated thread on a line other than the stored host still confirms, as without a host.</summary>
    [Test]
    public void An_outdated_line_that_is_not_the_stored_host_still_confirms()
    {
        var run = Run();
        var claimed = Claimed(Finding(run, "F1", ReviewSeverity.Minor, commentId: "c1"));
        claimed.HostAnchorJson = Host15;
        var events = new List<ReviewFindingEvent>();
        var threads = new[] { new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: true, "src/Lease.cs", 16, [Comment("c1", "antiphon")]) };

        ReviewThreadSync.Apply(run, [claimed], threads, Now, _ => { }, events.Add);

        var confirmed = events.ShouldHaveSingleItem();
        (confirmed.FindingId, confirmed.Action, confirmed.ActorLogin)
            .ShouldBe((claimed.Id, ReviewFindingAction.Fixed, Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin));
        confirmed.Text!.ShouldContain("The thread is outdated");
    }

    /// <summary>GitHub #146: a person marks <paramref name="finding"/> Fixed in Antiphon.</summary>
    /// <summary>
    /// CARD-2154 (D-6): an outdated thread another reviewer opened stays quiet on the sync path; a verdict pass replies once per
    /// head on a bot's outdated thread, asks the model nothing about it, resolves nothing under the defaults, and stays quiet on a
    /// person's.
    /// </summary>
    [Test]
    public async Task Outdated_external_thread_is_replied_and_not_resolved_under_the_default()
    {
        var run = Run();
        var bot = External(run, "F1", "coderabbit[bot]", "961");
        var person = External(run, "F2", "erin", "962");
        var events = new List<ReviewFindingEvent>();
        var threads = new[]
        {
            new CodeHostReviewThread("T61", IsResolved: false, IsOutdated: true, "src/Lease.cs", 4, [Comment("961", "coderabbit[bot]", "Release after the save.")]),
            new CodeHostReviewThread("T62", IsResolved: false, IsOutdated: true, "src/Lease.cs", 4, [Comment("962", "erin", "The save has no timeout.")]),
        };

        ReviewThreadSync.Apply(run, [bot, person], threads, Now, _ => { }, e => { events.Add(e); (e.FindingId == bot.Id ? bot : person).Events.Add(e); });
        (bot.Status, person.Status).ShouldBe((ReviewFindingStatus.Outdated, ReviewFindingStatus.Outdated));
        events.ShouldAllBe(e => e.SyncState == ReviewSyncState.NotApplicable, "the sync path posts nothing for an outdated thread");
        // GitHub #336: each move to Outdated is recorded once, as a state event.
        events.Select(e => e.FindingId).ShouldBe([bot.Id, person.Id]);
        events.ShouldAllBe(e => ReviewThreadSync.IsStateEvent(e) && e.Text!.StartsWith("The thread is outdated on GitHub"));
        events.Clear();

        var model = new ScriptedDecisions();
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        var chain = new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
        Func<string, Task<string?>> readAtHead = _ => Task.FromResult<string?>("namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\n");
        await ReviewThreadVerdicts.ApplyAsync([bot, person], Head, new ReviewPolicySettings(), chain, readAtHead, Now, events.Add, CancellationToken.None);

        bot.Events.Where(Pending).ShouldHaveSingleItem().Text!.ShouldStartWith($"Outdated at {ReviewIntake.Short(Head)}");
        foreach (var finding in new[] { bot, person })
        {
            finding.Status.ShouldNotBe(ReviewFindingStatus.Fixed, "an outdated thread is not resolved under the defaults");
            finding.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);
        }

        model.Requests.ShouldBeEmpty("an outdated thread is not put to the model");
        person.Events.Where(Pending).ShouldBeEmpty("a person's outdated thread gets no reply under the bots default");

        var before = events.Count;
        await ReviewThreadVerdicts.ApplyAsync([bot, person], Head, new ReviewPolicySettings(), chain, readAtHead, Now.AddMinutes(1), events.Add,
            CancellationToken.None);
        events.Count.ShouldBe(before, "the outdated reply is once per head");

        static bool Pending(ReviewFindingEvent e) => e.ActorLogin == ReviewWalk.BotLogin && e.SyncState == ReviewSyncState.Pending;
    }

    /// <summary>
    /// CARD-2452 (D-1, D-3, D-5, D-6): with <c>ResolveOthersThreads</c> on, a verdict pass resolves another reviewer's outdated
    /// thread, a bot's and a person's, with one pending bot <c>Fixed</c> each, no citation needed and no model call; an empty path
    /// is never resolved, the detail says <c>, resolved</c>, and a second pass adds nothing.
    /// </summary>
    [Test]
    public async Task Outdated_threads_resolve_for_a_bot_and_a_person_when_resolve_others_is_on()
    {
        var run = Run();
        var bot = External(run, "F1", "coderabbit[bot]", "971");
        var person = External(run, "F2", "erin", "972");
        var events = new List<ReviewFindingEvent>();
        ReviewThreadSync.Apply(run, [bot, person], [OutdatedThread("971", "coderabbit[bot]"), OutdatedThread("972", "erin")], Now, _ => { },
            e => { events.Add(e); (e.FindingId == bot.Id ? bot : person).Events.Add(e); });
        events.ShouldAllBe(e => e.SyncState == ReviewSyncState.NotApplicable && ReviewThreadSync.IsStateEvent(e),
            "the sync path posts nothing for an outdated thread (GitHub #336: it records the move to Outdated)");
        events.Clear();
        (bot.Status, person.Status).ShouldBe((ReviewFindingStatus.Outdated, ReviewFindingStatus.Outdated));

        var (chain, model) = Chain();
        var policy = new ReviewPolicySettings { ResolveOthersThreads = true };

        var empty = External(run, "F3", "dana", "973");
        empty.FilePath = "";
        empty.Status = ReviewFindingStatus.Outdated;
        await ReviewThreadVerdicts.ApplyAsync([empty], Head, policy, chain, FourLines, Now, events.Add, CancellationToken.None);
        empty.Events.ShouldBeEmpty("an outdated thread with no file is not a verdict candidate");
        empty.Status.ShouldBe(ReviewFindingStatus.Outdated);

        await ReviewThreadVerdicts.ApplyAsync([bot, person], Head, policy, chain, FourLines, Now, events.Add, CancellationToken.None);
        foreach (var finding in new[] { bot, person })
        {
            finding.Status.ShouldBe(ReviewFindingStatus.Fixed, $"{finding.Key}: ResolveOthersThreads resolves another reviewer's outdated thread");
            var resolved = finding.Events.Where(PendingBot).ShouldHaveSingleItem($"{finding.Key}: one pending bot event");
            resolved.Text!.ShouldStartWith($"Outdated at {ReviewIntake.Short(Head)}");
            resolved.Action.ShouldBe(ReviewFindingAction.Fixed);
        }

        model.Requests.ShouldBeEmpty("an outdated thread is not put to the model");

        var gone = External(run, "F4", "coderabbit[bot]", "974");
        ReviewThreadSync.Apply(run, [gone], [OutdatedThread("974", "coderabbit[bot]")], Now, _ => { }, events.Add);
        gone.Status.ShouldBe(ReviewFindingStatus.Outdated);
        var verdicts = await ReviewThreadVerdicts.ApplyAsync([gone], Head, policy, chain, _ => Task.FromResult<string?>(null), Now, events.Add,
            CancellationToken.None);
        gone.Status.ShouldBe(ReviewFindingStatus.Fixed, "a missing file still resolves an outdated thread (no citation needed)");
        var note = gone.Events.Where(PendingBot).ShouldHaveSingleItem();
        note.Text!.ShouldStartWith(ReviewThreadVerdicts.OutdatedPrefix);
        note.Text!.ShouldNotContain(" at src/Lease.cs:", customMessage: "with the file missing the sentence has no file:line");

        var verdict = verdicts.ShouldHaveSingleItem();
        verdict.Verdict.ShouldBe("outdated");
        verdict.Detail.ShouldEndWith(", resolved");

        gone.Status = ReviewFindingStatus.Outdated;
        var before = events.Count;
        await ReviewThreadVerdicts.ApplyAsync([gone], Head, policy, chain, FourLines, Now.AddMinutes(1), events.Add, CancellationToken.None);
        events.Count.ShouldBe(before, "an outdated thread is given its note once");
    }

    /// <summary>
    /// CARD-2452 (D-1): with <c>ResolveOthersOnAuthorApproval</c> on, an outdated thread resolves when its author approved strictly
    /// after it, read once per pass; the flag off, an approval at or before the thread, another login's approval, or a thrown list
    /// does not resolve; no citation is needed; <c>ResolveOthersThreads</c> does not also read approvals; no model call.
    /// </summary>
    [Test]
    public async Task Outdated_thread_resolves_on_the_authors_later_approval()
    {
        var run = Run();
        var thread = Now.AddMinutes(-5);
        var (chain, model) = Chain();
        var events = new List<ReviewFindingEvent>();
        var calls = 0;
        var keys = 10;
        var approvalOn = new ReviewPolicySettings { ResolveOthersOnAuthorApproval = true };

        var off = await Pass(new ReviewPolicySettings(), [new CodeHostApproval("coderabbit", thread.AddMinutes(1))]);
        off.Status.ShouldNotBe(ReviewFindingStatus.Fixed, "the approval rule is off by default");
        calls.ShouldBe(0, "with the rule off the approvals are not read");

        var later = await Pass(approvalOn, [new CodeHostApproval("coderabbit", thread.AddMinutes(1))]);
        later.Status.ShouldBe(ReviewFindingStatus.Fixed, "the author approved after the outdated thread");
        calls.ShouldBe(1, "the approvals are read once per pass");

        (await Pass(approvalOn, [new CodeHostApproval("coderabbit", thread)])).Status
            .ShouldNotBe(ReviewFindingStatus.Fixed, "an approval at the thread's own time does not count");
        (await Pass(approvalOn, [new CodeHostApproval("coderabbit", thread.AddMinutes(-1))])).Status
            .ShouldNotBe(ReviewFindingStatus.Fixed, "an approval before the thread does not count");
        (await Pass(approvalOn, [new CodeHostApproval("dana", thread.AddMinutes(1))])).Status
            .ShouldNotBe(ReviewFindingStatus.Fixed, "another reviewer's approval does not count");
        (await Pass(approvalOn, null, throws: true)).Status
            .ShouldNotBe(ReviewFindingStatus.Fixed, "a failed approval read skips the approval rule");
        (await Pass(approvalOn, [new CodeHostApproval("coderabbit", thread.AddMinutes(1))], noLine: true)).Status
            .ShouldBe(ReviewFindingStatus.Fixed, "no citation is needed to resolve an outdated thread");

        var before = calls;
        var both = new ReviewPolicySettings { ResolveOthersThreads = true, ResolveOthersOnAuthorApproval = true };
        (await Pass(both, [new CodeHostApproval("coderabbit", thread.AddMinutes(1))])).Status.ShouldBe(ReviewFindingStatus.Fixed);
        calls.ShouldBe(before, "ResolveOthersThreads resolves without reading approvals");

        model.Requests.ShouldBeEmpty("an outdated thread is not put to the model");

        async Task<ReviewFinding> Pass(ReviewPolicySettings policy, IReadOnlyList<CodeHostApproval>? approvals, bool throws = false, bool noLine = false)
        {
            var finding = External(run, $"F{keys++}", "coderabbit[bot]", "981");
            ReviewThreadSync.Apply(run, [finding], [OutdatedThread("981", "coderabbit[bot]")], Now, _ => { }, events.Add);
            finding.Status.ShouldBe(ReviewFindingStatus.Outdated);
            if (noLine)
                finding.LineStart = null;
            await ReviewThreadVerdicts.ApplyAsync([finding], Head, policy, chain, FourLines, Now, events.Add, CancellationToken.None, _ =>
            {
                calls++;
                return throws
                    ? throw new CodeHostException(CodeHostFailureKind.Unavailable, "approvals unavailable")
                    : Task.FromResult<IReadOnlyList<CodeHostApproval>>(approvals ?? []);
            });
            return finding;
        }
    }

    private static readonly Func<string, Task<string?>> FourLines =
        _ => Task.FromResult<string?>("namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\nfinally { _lock.Release(); }\n");

    private static bool PendingBot(ReviewFindingEvent e) => e.ActorLogin == ReviewWalk.BotLogin && e.SyncState == ReviewSyncState.Pending;

    private static CodeHostReviewThread OutdatedThread(string commentId, string login) =>
        new("T" + commentId[1..], IsResolved: false, IsOutdated: true, "src/Lease.cs", 4, [Comment(commentId, login, "Release after the save.")]);

    private static (DecisionChain Chain, ScriptedDecisions Model) Chain()
    {
        var model = new ScriptedDecisions();
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        return (new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance), model);
    }

    /// <summary>An open thread imported from another reviewer (GitHub #64), with its comment and thread ids.</summary>
    private static ReviewFinding External(ReviewRun run, string key, string login, string commentId) => new()
    {
        Id = Guid.NewGuid(),
        RunId = run.Id,
        Key = key,
        CheckId = ReviewThreadSync.ExternalCheckPrefix + login,
        Severity = ReviewSeverity.Minor,
        Flags = [ReviewThreadSync.ExternalFlag],
        FilePath = "src/Lease.cs",
        LineStart = 4,
        Anchor = "(code host thread)",
        Title = "Raised on the PR",
        Body = $"Raised by {login} on the PR.",
        Status = ReviewFindingStatus.Open,
        Posted = true,
        PostingMode = "external_thread",
        ExternalCommentId = commentId,
        ExternalThreadId = "T" + commentId[1..],
        SyncState = ReviewSyncState.NotApplicable,
        CreatedAt = Now.AddMinutes(-5),
        UpdatedAt = Now.AddMinutes(-5),
    };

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
            SyncState = ReviewSyncState.Synced,
            CreatedAt = Now.AddMinutes(-3),
        });
        return finding;
    }

    private static ReviewFinding FindingOf(ReviewFindingEvent e, params ReviewFinding[] findings) => findings.Single(f => f.Id == e.FindingId);

    private static ReviewRun Run() => new()
    {
        Id = Guid.NewGuid(),
        Status = ReviewRunStatus.AwaitingFixes,
        Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42 },
    };

    private static ReviewFinding Finding(ReviewRun run, string key, ReviewSeverity severity, string? commentId, string anchor = Anchor) => new()
    {
        Id = Guid.NewGuid(),
        RunId = run.Id,
        Key = key,
        CheckId = "SEED-0001",
        Severity = severity,
        Confidence = 0.9,
        FilePath = "src/Lease.cs",
        LineStart = 4,
        Anchor = anchor,
        Title = "Released before the save",
        Body = "The lease is released early.",
        Status = ReviewFindingStatus.Open,
        RoundRaised = 1,
        Posted = true,
        ExternalCommentId = commentId,
        CreatedAt = Now.AddMinutes(-10),
        UpdatedAt = Now.AddMinutes(-10),
    };

    private static CodeHostReviewThread Thread(string id, bool resolved, params CodeHostThreadComment[] comments) =>
        new(id, resolved, IsOutdated: false, "src/Lease.cs", 4, comments);

    private static CodeHostThreadComment Comment(string id, string author, string body = "**F1** Released before the save") =>
        new(id, author, body, Now.AddMinutes(-5), null);
}
