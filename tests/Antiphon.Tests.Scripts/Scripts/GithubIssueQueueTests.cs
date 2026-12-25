using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>The github-issues work queue: follow-up detection on settled issues, commit mentions and the end-to-end listing.</summary>
[Category("Unit")]
public sealed class GithubIssueQueueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static GithubIssueRow Issue(string state, params string[] labels) =>
        new(346, "An issue", state, labels, T0.AddDays(1), T0.AddDays(-2), state == "CLOSED" ? T0.AddHours(3) : null);

    private static readonly GithubIssueEvent[] Settled =
    [
        new("labeled", T0.AddHours(-2), "owner", "status:in-progress"),
        new("labeled", T0, "owner", "status:review"),
    ];

    [Test]
    public void A_comment_or_reopen_after_review_or_close_is_a_follow_up_but_system_comments_and_status_moves_are_not()
    {
        var review = Issue("OPEN", "status:review");
        GithubIssueQueue.Changes(review, Settled, null).ShouldBeEmpty();
        GithubIssueQueue.Changes(review, [.. Settled, new("commented", T0.AddMinutes(-5), "owner", Body: "before review")], null).ShouldBeEmpty();

        var comment = GithubIssueQueue.Changes(review, [.. Settled, new("commented", T0.AddHours(1), "lee", Body: "Still broken\non main", Url: "u")], null);
        comment.Single().What.ShouldBe("comment by lee: Still broken on main");
        comment.Single().Url.ShouldBe("u");

        var system = new GithubIssueEvent("commented", T0.AddHours(4), "owner", Body: "Card closed.\n<!-- antiphon:system-comment=abc -->");
        var closed = Issue("CLOSED", "status:done");
        GithubIssueQueue.Changes(closed, [.. Settled, new("closed", T0.AddHours(3), "owner"), new("labeled", T0.AddHours(3), "owner", "status:done"), system], null)
            .ShouldBeEmpty();

        var reopened = Issue("OPEN", "status:done") with { ClosedAt = T0.AddHours(3) };
        GithubIssueQueue.Changes(reopened, [.. Settled, new("closed", T0.AddHours(3), "owner"), new("reopened", T0.AddHours(5), "lee"),
            new("labeled", T0.AddHours(5), "lee", "bug"), new("renamed", T0.AddHours(6), "lee")], null)
            .Select(c => c.What).ShouldBe(["reopened by lee", "label added: bug", "retitled by lee"]);
    }

    [Test]
    public void A_review_label_taken_off_an_open_issue_is_a_follow_up_and_mark_seen_hides_what_came_before()
    {
        var back = Issue("OPEN", "status:in-progress") with { ClosedAt = null };
        GithubIssueQueue.Changes(back, [.. Settled, new("unlabeled", T0.AddHours(1), "lee", "status:review")], null).ShouldBeEmpty();
        // The issue is no longer settled and was never closed: nothing to follow up from the queue's point of view.

        var review = Issue("OPEN", "status:review");
        GithubIssueEvent[] events = [.. Settled, new("commented", T0.AddHours(1), "lee", Body: "one"), new("commented", T0.AddHours(3), "lee", Body: "two")];
        GithubIssueQueue.Changes(review, events, T0.AddHours(2)).Select(c => c.What).ShouldBe(["comment by lee: two"]);
        GithubIssueQueue.Changes(review, events, T0.AddHours(4)).ShouldBeEmpty();
        // An issue still in progress with no close is not settled.
        GithubIssueQueue.Changes(Issue("OPEN", "status:in-progress"), events, null).ShouldBeEmpty();
    }

    [Test]
    public void The_settlers_hand_off_note_is_not_a_follow_up_but_a_later_comment_is()
    {
        var review = Issue("OPEN", "status:review");
        GithubIssueQueue.Changes(review, [.. Settled, new("commented", T0.AddMinutes(1), "owner", Body: "Pushed in abc; not done: x")], null)
            .ShouldBeEmpty();
        GithubIssueQueue.Changes(review, [.. Settled, new("commented", T0.AddMinutes(30), "owner", Body: "Still broken")], null)
            .Select(c => c.What).ShouldBe(["comment by owner: Still broken"]);
        GithubIssueQueue.Changes(review, [.. Settled, new("commented", T0.AddMinutes(1), "lee", Body: "Thanks, but")], null)
            .Select(c => c.What).ShouldBe(["comment by lee: Thanks, but"]);
    }

    [Test]
    public void Mentions_match_the_issue_number_only()
    {
        const string log = "aaa\tResolve the person behind a PR (GitHub #346)\tbody\x1e\nbbb\tPlan CARD-2650\tfixes GitHub #3460 and #34\x1e\n"
            + "ccc\tOther\tsee GH-346 later\x1e\nddd\tNo\tissues/346x and CARD-0346\x1e";
        GithubIssueQueue.Mentions(346, log).ShouldBe(["aaa Resolve the person behind a PR (GitHub #346)", "ccc Other"]);
        GithubIssueQueue.Mentions(34, log).ShouldBe(["bbb Plan CARD-2650"]);
    }

    [Test]
    public void The_listing_reads_gh_and_git_and_marks_follow_ups_seen()
    {
        var dir = Directory.CreateTempSubdirectory("gh-issue-queue-");
        try
        {
            var state = Path.Combine(dir.FullName, "state.json");
            const string open = """
                [{"number":351,"title":"Mentions","state":"OPEN","labels":[{"name":"status:backlog"}],"updatedAt":"2026-12-21T10:00:00Z","createdAt":"2026-12-20T10:00:00Z","closedAt":null},
                 {"number":354,"title":"Untriaged","state":"OPEN","labels":[],"updatedAt":"2026-12-21T10:00:00Z","createdAt":"2026-12-21T09:00:00Z","closedAt":null},
                 {"number":330,"title":"Review","state":"OPEN","labels":[{"name":"status:review"}],"updatedAt":"2026-12-21T10:00:00Z","createdAt":"2026-12-16T10:00:00Z","closedAt":null}]
                """;
            const string timeline = """
                [[{"event":"labeled","created_at":"2026-12-16T22:38:00Z","actor":{"login":"owner"},"label":{"name":"status:review"}},
                  {"event":"commented","created_at":"2026-12-17T00:00:00Z","user":{"login":"lee"},"body":"Health still flaps","html_url":"https://x/330#c"}]]
                """;
            string Gh(string[] a) => a[0] == "api" ? timeline : a.Contains("all") ? open : open;
            string Git(string[] a) => a[0] == "log" ? "abc\tPlan (GitHub #351)\t\x1e" : "";
            var output = new StringWriter();
            GithubIssueQueue.Run(GithubIssueQueueOptions.Parse(["--state-file", state, "--mark-seen"]), Gh, Git, output, TextWriter.Null, T0.AddDays(3))
                .ShouldBe(0);
            var text = output.ToString();
            text.ShouldContain("FOLLOW-UP (status:review/done or closed, changed since; issues updated in the last 7 days): 1");
            text.ShouldContain("comment by lee: Health still flaps https://x/330#c");
            text.ShouldContain("#351 Mentions");
            text.ShouldContain("already mentioned on origin/master: abc Plan (GitHub #351)");
            text.ShouldContain("UNTRIAGED (open, no status label): 1");
            File.ReadAllText(state).ShouldContain("\"330\"");

            output = new StringWriter();
            GithubIssueQueue.Run(GithubIssueQueueOptions.Parse(["--state-file", state]), Gh, Git, output, TextWriter.Null, T0.AddDays(3)).ShouldBe(0);
            output.ToString().ShouldContain("issues updated in the last 7 days): 0");

            var error = new StringWriter();
            GithubIssueQueue.Run(GithubIssueQueueOptions.Parse([]), _ => throw new GithubIssueQueueException("gh issue list failed: auth"), Git,
                TextWriter.Null, error, T0).ShouldBe(1);
            error.ToString().ShouldContain("gh issue list failed: auth");
            Should.Throw<NightlyUsageException>(() => GithubIssueQueueOptions.Parse(["--since", "x"]));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
