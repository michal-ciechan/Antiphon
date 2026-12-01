using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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

    private static ReviewFinding FindingOf(ReviewFindingEvent e, params ReviewFinding[] findings) => findings.Single(f => f.Id == e.FindingId);

    private static ReviewRun Run() => new()
    {
        Id = Guid.NewGuid(),
        Status = ReviewRunStatus.AwaitingFixes,
        Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42 },
    };

    private static ReviewFinding Finding(ReviewRun run, string key, ReviewSeverity severity, string? commentId) => new()
    {
        Id = Guid.NewGuid(),
        RunId = run.Id,
        Key = key,
        CheckId = "SEED-0001",
        Severity = severity,
        Confidence = 0.9,
        FilePath = "src/Lease.cs",
        LineStart = 4,
        Anchor = Anchor,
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
