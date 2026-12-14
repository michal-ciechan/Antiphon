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
        var note = events.ShouldHaveSingleItem("recorded once, not on every sync");
        note.FindingId.ShouldBe(blocker.Id);
        note.Text!.ShouldContain("resolved on the code host");
        note.SyncState.ShouldBe(ReviewSyncState.NotApplicable);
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

        ReviewThreadSync.Apply(run, [bot, person], threads, Now, _ => { }, events.Add);
        (bot.Status, person.Status).ShouldBe((ReviewFindingStatus.Outdated, ReviewFindingStatus.Outdated));
        events.ShouldBeEmpty("the sync path posts nothing for an outdated thread");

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
