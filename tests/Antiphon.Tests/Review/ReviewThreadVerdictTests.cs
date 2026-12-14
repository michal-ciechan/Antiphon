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
/// CARD-2154 (GitHub #66): the verdict pass over other reviewers' threads on its own. A reply is a bot event left
/// <c>Pending</c> (finding sync posts only those); "no reply" is no <c>Pending</c> event. Resolve is status <c>Fixed</c> with a
/// <c>Fixed</c> event. No process, no database, no host: a dictionary stands in for the file at the head and
/// <see cref="ScriptedDecisions"/> for the decision model.
/// </summary>
[Category("Unit")]
public class ReviewThreadVerdictTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string File = "src/Lease.cs";
    private const string Bot = "coderabbit[bot]";
    private const string FiveLines = "one\r\ntwo\r\nawait _db.SaveChangesAsync(ct).WaitAsync(TimeSpan.FromSeconds(30));\r\nfour\r\nfive\r\n";

    [Test]
    public async Task Addressed_reply_cites_the_file_and_line()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.9, new ReviewPolicySettings { ResolveOthersThreads = true });

        var fixedEvent = finding.Events.ShouldHaveSingleItem();
        fixedEvent.Action.ShouldBe(ReviewFindingAction.Fixed);
        fixedEvent.Text!.ShouldStartWith($"Looks addressed at {ReviewIntake.Short(Head)} at {File}:3 ");
        finding.Status.ShouldBe(ReviewFindingStatus.Fixed);
    }

    [Test]
    public async Task Addressed_without_a_line_does_not_resolve()
    {
        var policy = new ReviewPolicySettings { ResolveOthersThreads = true };

        var noLine = External(Bot, line: null);
        await Apply(noLine, 0.9, policy);
        NotResolved(noLine, "a thread with no line has no citation");

        var pastEnd = External(Bot, line: 6);
        await Apply(pastEnd, 0.9, policy);
        NotResolved(pastEnd, "line 6 is past the last of five lines");

        var gone = External(Bot, line: 3);
        await Apply(gone, 0.9, policy, fileAtHead: null);
        NotResolved(gone, "the file is not at the head");
    }

    [Test]
    public async Task Unclear_band_replies_and_does_not_resolve()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.5, new ReviewPolicySettings { ResolveOthersThreads = true });

        Replies(finding).ShouldHaveSingleItem().Text!.ShouldStartWith("Could not decide at");
        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        finding.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed);
    }

    [Test]
    public async Task Missing_decision_chain_posts_no_reply()
    {
        var finding = External(Bot, line: 3);

        var verdicts = await ReviewThreadVerdicts.ApplyAsync([finding], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, chain: null,
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);

        finding.Events.ShouldBeEmpty();
        verdicts.ShouldHaveSingleItem().Verdict.ShouldBe("unclear");
    }

    [Test]
    public async Task Human_thread_gets_no_reply_under_the_bots_default()
    {
        var stillOpen = External("erin", line: 3);
        await Apply(stillOpen, 0.1, new ReviewPolicySettings());
        Replies(stillOpen).ShouldBeEmpty("a person's still-open thread gets no reply under the bots default");

        var unclear = External("erin", line: 3);
        await Apply(unclear, 0.5, new ReviewPolicySettings());
        Replies(unclear).ShouldBeEmpty("a person's unclear thread gets no reply under the bots default");

        var unprefixed = External("erin", line: 3);
        unprefixed.CheckId = "erin";
        await Apply(unprefixed, 0.1, new ReviewPolicySettings());
        Replies(unprefixed).ShouldBeEmpty("an author with no external: prefix is a person");
    }

    [Test]
    public async Task Bot_thread_still_open_reply_cites_the_file_and_line()
    {
        var finding = External(Bot, line: 3);

        await Apply(finding, 0.1, new ReviewPolicySettings());

        Replies(finding).ShouldHaveSingleItem().Text!.ShouldStartWith($"Still open at {ReviewIntake.Short(Head)} at {File}:3 ");
    }

    [Test]
    public async Task Refused_answer_posts_no_reply()
    {
        var refused = External(Bot, line: 3);
        var model = new ScriptedDecisions();
        await ReviewThreadVerdicts.ApplyAsync([refused], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, Chain(model),
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);
        model.Requests.ShouldNotBeEmpty("the question was asked and left unscripted");
        refused.Events.ShouldBeEmpty("a refused answer posts nothing");

        var thrown = External(Bot, line: 3);
        var offline = new ScriptedDecisions { Offline = true };
        offline.Yes(ReviewThreadVerdicts.QuestionName(thrown.Key), 0.9);
        var verdicts = await ReviewThreadVerdicts.ApplyAsync([thrown], Head, new ReviewPolicySettings { ResolveOthersThreads = true }, Chain(offline),
            ReadAtHead(FiveLines), Now, _ => { }, CancellationToken.None);
        thrown.Events.ShouldBeEmpty("a thrown decision posts nothing");
        verdicts.ShouldHaveSingleItem().Detail.ShouldStartWith("no verdict:");
    }

    [Test]
    public void Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key()
    {
        var report = new ReviewFinishReport("Merged", Head, Head, HeadMoved: false,
        [
            new ReviewFinishVerdict("F1", "fixed", "the anchor is gone at bbbbbbb"),
            new ReviewFinishVerdict("F2", "outdated", "src/Gone.cs is gone at bbbbbbb"),
            new ReviewFinishVerdict("F3", "addressed", $"{File}:3 p=0.90"),
            new ReviewFinishVerdict("F4", "not-addressed", $"{File}:4 p=0.10"),
            new ReviewFinishVerdict("F5", "unclear", "p=0.50"),
        ], ExternalOpen: 0);

        var lines = report.Summary().Split('\n');

        foreach (var (key, verdict) in new[] { ("F1", "fixed"), ("F2", "outdated"), ("F3", "addressed"), ("F4", "not-addressed"), ("F5", "unclear") })
            lines.ShouldContain(l => l.StartsWith($"{key} {verdict}", StringComparison.Ordinal), $"{key} is listed on its own line as {verdict}");
        lines.Single(l => l.StartsWith("F3 addressed", StringComparison.Ordinal)).ShouldContain($"{File}:3");
        report.Summary().ShouldContain("Other reviewers' threads (GitHub #66): 1 addressed, 1 not addressed, 1 unclear");
    }

    [Test]
    public async Task Off_audience_posts_no_reply_even_when_replies_are_on()
    {
        var policy = new ReviewPolicySettings
        {
            OthersReplyAudience = ReviewOthersReplyAudience.Off, ReplyToOthersThreads = true, ResolveOthersThreads = false,
        };

        var stillOpen = External(Bot, line: 3);
        await Apply(stillOpen, 0.1, policy);
        Replies(stillOpen).ShouldBeEmpty("audience off posts no still-open reply");

        var unclear = External(Bot, line: 3);
        await Apply(unclear, 0.5, policy);
        Replies(unclear).ShouldBeEmpty("audience off posts no unclear reply");
    }

    [Test]
    public void Validator_refuses_an_unknown_or_empty_reply_audience()
    {
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = "everyone" })
            .ShouldContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), "an unknown audience refuses");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = "" })
            .ShouldContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), "an empty audience refuses");
        foreach (var audience in new[] { "off", "bots", "all" })
            ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { OthersReplyAudience = audience })
                .ShouldNotContain(p => p.Contains("OthersReplyAudience", StringComparison.Ordinal), audience);
    }

    private static int _next;

    /// <summary>
    /// An open thread imported from another reviewer (GitHub #64): flag <c>external</c>, check <c>external:&lt;login&gt;</c>, a
    /// comment id (without one no event is ever <c>Pending</c>, and a "no reply" oracle is vacuous) and a thread id.
    /// </summary>
    private static ReviewFinding External(string login, int? line, DateTime? createdAt = null)
    {
        var n = Interlocked.Increment(ref _next);
        return new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            Key = $"F{n}",
            CheckId = ReviewThreadSync.ExternalCheckPrefix + login,
            Severity = ReviewSeverity.Minor,
            Flags = [ReviewThreadSync.ExternalFlag],
            FilePath = File,
            LineStart = line,
            Anchor = $"(code host thread T{n})",
            Title = "The save has no timeout.",
            Body = $"Raised by {login} on the PR.\n\nThe save has no timeout.",
            Status = ReviewFindingStatus.Open,
            Posted = true,
            PostingMode = "external_thread",
            ExternalCommentId = $"95{n}",
            ExternalThreadId = $"T{n}",
            SyncState = ReviewSyncState.NotApplicable,
            CreatedAt = createdAt ?? Now.AddHours(-1),
            UpdatedAt = Now.AddHours(-1),
        };
    }

    /// <summary>One verdict pass over <paramref name="finding"/> with a fresh scripted answer set.</summary>
    private static async Task<ScriptedDecisions> Apply(ReviewFinding finding, double p, ReviewPolicySettings policy, string? fileAtHead = FiveLines)
    {
        var model = new ScriptedDecisions();
        model.Yes(ReviewThreadVerdicts.QuestionName(finding.Key), p);
        await ReviewThreadVerdicts.ApplyAsync([finding], Head, policy, Chain(model), ReadAtHead(fileAtHead), Now, _ => { }, CancellationToken.None);
        return model;
    }

    private static Func<string, Task<string?>> ReadAtHead(string? text)
    {
        var files = new Dictionary<string, string?>(StringComparer.Ordinal) { [File] = text };
        return path => Task.FromResult(files.GetValueOrDefault(path));
    }

    private static DecisionChain Chain(ScriptedDecisions model)
    {
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private static List<ReviewFindingEvent> Replies(ReviewFinding finding) =>
        finding.Events.Where(e => e.ActorLogin == ReviewWalk.BotLogin && e.SyncState == ReviewSyncState.Pending).ToList();

    private static void NotResolved(ReviewFinding finding, string why)
    {
        finding.Status.ShouldBe(ReviewFindingStatus.Open, why);
        finding.Events.ShouldNotContain(e => e.Action == ReviewFindingAction.Fixed, why);
    }
}
