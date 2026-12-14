using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2469 (GitHub #262): other reviewers' open threads are open twins. Which threads count, the import that links a thread to an
/// Antiphon finding on the same defect, and the reply body. No database, no host.
/// </summary>
[Category("Unit")]
public class ReviewExternalThreadTwinTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Title = "The cache entry is not invalidated after the write";

    [Test]
    public void Only_open_unmapped_line_threads_of_other_reviewers_are_twins()
    {
        var mapped = new ReviewFinding { Key = "F1", ExternalCommentId = "c1", FilePath = "src/Cache.cs", LineStart = 40 };
        var threads = new[]
        {
            Thread("T1", "c1", "antiphon-bot", 40),
            Thread("T2", "c2", "erin", 40),
            Thread("T3", "c3", "erin", 41, resolved: true),
            Thread("T4", "c4", "erin", 42, outdated: true),
            Thread("T5", "c5", "erin", null),
            Thread("T6", "c6", "acme-reviewer", 43),
        };

        var twins = ReviewThreadSync.OpenExternalThreads([mapped], threads, "acme-reviewer[bot]");

        var twin = twins.ShouldHaveSingleItem();
        twin.CheckId.ShouldBe("external:erin");
        (twin.FilePath, twin.LineStart, twin.Title).ShouldBe(("src/Cache.cs", 40, Title));
        (twin.ExternalCommentId, twin.ExternalThreadId, twin.ExternalThreadUrl).ShouldBe(("c2", "T2", "https://github.example/c/c2"));
        ReviewThreadSync.ExternalLogin(twin.CheckId).ShouldBe("erin");
    }

    [Test]
    public void A_candidate_matching_an_external_thread_is_its_twin_by_the_near_rule()
    {
        var twin = ReviewThreadSync.OpenExternalThreads([], [Thread("T2", "c2", "erin", 40)], null).ShouldHaveSingleItem();
        var policy = new ReviewPolicySettings();

        Twin(Candidate(41, "Cache entry not invalidated after the write"), twin, policy).ShouldBeSameAs(twin);
        Twin(Candidate(41, "Rename the variable"), twin, policy).ShouldBeNull("another defect");
        Twin(Candidate(41, Title) with { File = "src/Other.cs" }, twin, policy).ShouldBeNull("another file");
        Twin(Candidate(41, Title), twin, new ReviewPolicySettings { CrossCheckDedupeLines = -1 }).ShouldBeNull("-1 turns the rule off");
    }

    [Test]
    public void A_thread_import_on_an_open_antiphon_finding_links_to_it_and_leaves_one_open_finding()
    {
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1 };
        var antiphon = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0004", Severity = ReviewSeverity.Major, FilePath = "src/Cache.cs",
            LineStart = 41, Title = "Cache entry not invalidated after the write", Status = ReviewFindingStatus.Open, ExternalCommentId = "c1",
        };
        var imported = new List<ReviewFinding>();
        var events = new List<ReviewFindingEvent>();

        var result = ReviewThreadSync.Apply(run, [antiphon], [Thread("T2", "c2", "erin", 40)], Now, imported.Add, events.Add,
            dedupe: new ReviewPolicySettings());

        result.Imported.ShouldBe(1);
        var external = imported.ShouldHaveSingleItem();
        external.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        antiphon.Status.ShouldBe(ReviewFindingStatus.Open);
        events.Single(e => e.FindingId == external.Id).Text!.ShouldStartWith("Same defect as F1 (src/Cache.cs:41)");
        var also = events.Single(e => e.FindingId == antiphon.Id);
        also.Text.ShouldBe("Also raised by erin on the PR: https://github.example/c/c2");
        (also.ActorLogin, also.SyncState).ShouldBe((ReviewWalk.BotLogin, ReviewSyncState.NotApplicable), "a note, never posted");
    }

    [Test]
    public void A_thread_import_without_an_open_antiphon_twin_stays_an_open_finding()
    {
        var run = new ReviewRun { Id = Guid.NewGuid(), Round = 1 };
        var fixedTwin = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0004", FilePath = "src/Cache.cs", LineStart = 40, Title = Title,
            Status = ReviewFindingStatus.Fixed, ExternalCommentId = "c1",
        };
        var other = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F2", CheckId = "SEED-0001", FilePath = "src/Cache.cs", LineStart = 40, Title = "Rename the variable",
            Status = ReviewFindingStatus.Open, ExternalCommentId = "c3",
        };
        var imported = new List<ReviewFinding>();
        var events = new List<ReviewFindingEvent>();

        ReviewThreadSync.Apply(run, [fixedTwin, other], [Thread("T2", "c2", "erin", 40)], Now, imported.Add, events.Add, dedupe: new ReviewPolicySettings());
        ReviewThreadSync.Apply(run, [], [Thread("T4", "c4", "erin", 40)], Now, imported.Add, events.Add);

        imported.Select(f => f.Status).ShouldBe([ReviewFindingStatus.Open, ReviewFindingStatus.Open], "a closed twin, another defect, or no policy links nothing");
        events.ShouldBeEmpty();
    }

    [Test]
    public void The_reply_body_carries_severity_check_title_body_and_suggestion()
    {
        var body = ReviewReviewSteps.ExternalTwinReplyBody(Candidate(41, Title) with { Suggestion = "_cache.Remove(key);" });

        body.ShouldStartWith($"Antiphon found this too (major, SEED-0004): **{Title}**");
        body.ShouldContain("A stale value is served after the write.");
        body.ShouldEndWith("```suggestion\n_cache.Remove(key);\n```");
        ReviewReviewSteps.ExternalTwinReplyBody(Candidate(41, Title) with { Check = "none" }).ShouldStartWith($"Antiphon found this too (major): **{Title}**");
    }

    private static ReviewFinding? Twin(FindingCandidate candidate, ReviewFinding twin, ReviewPolicySettings policy) =>
        ReviewCrossCheckDedupe.OpenTwin(candidate, [twin], policy.CrossCheckDedupeLines, policy.CrossCheckDedupeTitleOverlap,
            policy.CrossCheckDedupeWideLines, policy.CrossCheckDedupeWideTitleOverlap);

    private static FindingCandidate Candidate(int line, string title) =>
        new("C1", "correctness", "SEED-0004", ReviewSeverity.Major, 0.9, "src/Cache.cs", line, null, true, "_cache[key] = value;", title,
            "A stale value is served after the write.", null, [], null);

    private static CodeHostReviewThread Thread(string id, string commentId, string author, int? line, bool resolved = false, bool outdated = false) =>
        new(id, resolved, outdated, "src/Cache.cs", line,
            [new CodeHostThreadComment(commentId, author, Title + "\nDetails follow.", Now.AddMinutes(-8), $"https://github.example/c/{commentId}")]);
}
