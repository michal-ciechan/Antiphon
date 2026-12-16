using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #262: other reviewers' open threads are open twins from the first round on, and a later thread links to Antiphon's finding.</summary>
[Category("Unit")]
public class ReviewExternalTwinsTests
{
    private static readonly DateTime At = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static CodeHostReviewThread Thread(string id, string author, string body, int line = 13, bool resolved = false, bool outdated = false,
        string path = "src/Lease.cs") =>
        new(id, resolved, outdated, path, line, [new CodeHostThreadComment($"c-{id}", author, body, At, $"https://github.example/{id}")]);

    private static FindingCandidate Candidate(string title, int line = 13, string check = "SEED-0001") =>
        new("C1", "correctness", check, ReviewSeverity.Major, 0.9, "src/Lease.cs", line, null, true, "finally { _lock.Release(); }", title,
            "The lease is released before SaveChangesAsync completes.", "await save; _lock.Release();", [], null);

    [Test]
    public void Only_open_unheld_threads_by_other_people_can_be_twins()
    {
        var held = new ReviewFinding { Key = "F1", ExternalCommentId = "c-T5" };
        var open = ReviewExternalTwins.Open(
        [
            Thread("T1", "erin", "The lease is released before the save completes.\nIt can lose the write."),
            Thread("T2", "erin", "Resolved one", resolved: true),
            Thread("T3", "erin", "Outdated one", outdated: true),
            Thread("T4", "antiphon-bot", "Antiphon's own thread"),
            Thread("T5", "erin", "Already imported"),
        ], "antiphon-bot", [held]);

        var thread = open.ShouldHaveSingleItem();
        (thread.ThreadId, thread.CommentId, thread.Author, thread.Path, thread.Line).ShouldBe(("T1", "c-T1", "erin", "src/Lease.cs", 13));
        thread.Title.ShouldBe("The lease is released before the save completes.");
        thread.Url.ShouldBe("https://github.example/T1");
    }

    [Test]
    public void A_candidate_near_a_thread_with_a_similar_title_is_its_twin_and_the_drop_names_the_thread()
    {
        var threads = ReviewExternalTwins.Open([Thread("T1", "erin", "The lease is released before the save completes.")], "antiphon-bot", []);
        var policy = new ReviewPolicySettings();

        var twin = ReviewExternalTwins.Twin(Candidate("Lease released before the save completes", line: 14), threads, policy).ShouldNotBeNull();
        ReviewExternalTwins.Twin(Candidate("A timer callback can observe a disposed cache"), threads, policy).ShouldBeNull("titles share no words");
        ReviewExternalTwins.Twin(Candidate("Lease released before the save completes", line: 40), threads, policy)
            .ShouldNotBeNull("highly overlapping titles open the 80-line wide window");
        ReviewExternalTwins.Twin(Candidate("Lease released before the save completes", line: 200), threads, policy).ShouldBeNull("too far apart");
        ReviewExternalTwins.Twin(Candidate("Lease released before the save completes"), threads, new ReviewPolicySettings { CrossCheckDedupeLines = -1 })
            .ShouldBeNull("-1 turns the near rule off");

        ReviewExternalTwins.DropReason(twin, 14, "similar title")
            .ShouldBe("duplicate of an external thread https://github.example/T1 (raised by @erin at src/Lease.cs:13, 1 lines apart, similar title)");
    }

    [Test]
    public void The_reply_carries_the_finding_its_check_and_its_suggested_change()
    {
        var thread = ReviewExternalTwins.Open([Thread("T1", "erin", "The lease is released early.")], null, []).Single();
        var twin = ReviewExternalTwins.Of(thread, Candidate("Lease released before the save completes"), "similar title");

        ReviewExternalTwins.ReplyBody(twin).ShouldBe(
            "Antiphon's review found the same defect (major, check SEED-0001), so it is not opening a second thread:\n\n"
            + "**Lease released before the save completes**\n\nThe lease is released before SaveChangesAsync completes.\n"
            + "\nSuggested change:\n\n```\nawait save; _lock.Release();\n```\n");
        ReviewExternalTwins.ReplyBody(twin with { Check = "none", Suggestion = null })
            .ShouldStartWith("Antiphon's review found the same defect (major), so it is not opening a second thread:");
    }

    [Test]
    public void A_later_thread_on_the_defect_of_an_open_antiphon_finding_is_linked_once_not_imported()
    {
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1 };
        var mine = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0001", Severity = ReviewSeverity.Major, Status = ReviewFindingStatus.Open,
            FilePath = "src/Lease.cs", LineStart = 13, Title = "Lease released before the save completes", ExternalCommentId = "c1",
        };
        var findings = new List<ReviewFinding> { mine };
        var added = new List<ReviewFinding>();
        var events = new List<ReviewFindingEvent>();
        CodeHostReviewThread[] threads =
        [
            new("T1", false, false, "src/Lease.cs", 13, [new CodeHostThreadComment("c1", "antiphon-bot", "**F1** Lease released before the save completes", At, null)]),
            Thread("T2", "erin", "The lease is released before the save completes.", line: 14),
            Thread("T3", "erin", "Rename the counter", line: 11),
        ];

        var result = ReviewThreadSync.Apply(run, findings, threads, At, added.Add, events.Add, "antiphon-bot", dedupe: new ReviewPolicySettings());

        result.Linked.ShouldBe(1);
        result.Imported.ShouldBe(1, "T3 is another defect, imported as before");
        added.ShouldHaveSingleItem().Title.ShouldBe("Rename the counter");
        var link = events.ShouldHaveSingleItem();
        (link.FindingId, link.ImportedCommentId, link.ActorLogin).ShouldBe((mine.Id, "c-T2", "erin"));
        link.Text.ShouldStartWith("Also raised by erin in a thread of their own (https://github.example/T2): The lease is released before the save completes.");
        mine.Flags.ShouldContain(ReviewExternalTwins.AlsoRaisedFlag);
        ReviewThreadSync.FoundByOthers(findings.Concat(added)).ShouldBe(2);

        mine.Events.Add(link);
        findings.AddRange(added);
        var again = ReviewThreadSync.Apply(run, findings, threads, At, added.Add, events.Add, "antiphon-bot", dedupe: new ReviewPolicySettings());
        (again.Linked, again.Imported).ShouldBe((0, 0));
        events.Count.ShouldBe(1, "the link is made once");

        var withoutPolicy = new List<ReviewFinding> { new() { Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0001",
            Status = ReviewFindingStatus.Open, FilePath = "src/Lease.cs", LineStart = 13, Title = mine.Title, ExternalCommentId = "c1" } };
        var imported = new List<ReviewFinding>();
        ReviewThreadSync.Apply(run, withoutPolicy, threads, At, imported.Add, _ => { }, "antiphon-bot").Imported.ShouldBe(2, "no policy imports as before");
    }
}
