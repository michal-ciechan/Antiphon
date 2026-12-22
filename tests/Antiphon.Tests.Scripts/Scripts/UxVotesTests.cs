using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>The ux-votes command: what it reads from vote issues, and what it does with doubles, broken blocks and odd text.</summary>
[Category("Unit")]
public sealed class UxVotesTests
{
    private static object Issue(int number, string by, string block, string day = "01") =>
        new { number, author = new { login = by }, createdAt = "2026-12-" + day + "T10:00:00Z", body = "- **Menu**: words\r\n\r\n```json ux-votes\r\n" + block + "\r\n```\r\n" };

    private static (int Exit, string Output, string Error) Run(params object[] issues)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = UxVotes.Run([], _ => JsonSerializer.Serialize(issues), output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [Test]
    public void Votes_are_counted_per_suggestion_and_a_persons_newer_vote_replaces_their_older_one()
    {
        // Listed newest first, as gh gives them: the date decides, not the order.
        var (exit, output, _) = Run(
            Issue(9, "lee", """[{"id":"side-menu","pick":"after","first":"before","useful":["Counts"],"note":"faster"}]""", "05"),
            Issue(8, "sam", """[{"id":"side-menu","pick":"before","first":"before","useful":["Counts"],"useless":["Icons"]}]""", "03"),
            Issue(7, "lee", """[{"id":"side-menu","pick":"before","first":"before"},{"id":"needs-you","pick":"same","first":"after"}]""", "01"));

        exit.ShouldBe(0);
        output.ShouldContain("side-menu: 1 for the new version, 1 for today's, 0 no preference");
        output.ShouldContain("picked whichever they saw first: 1 of 2");
        output.ShouldContain("used: Counts 2");
        output.ShouldContain("would not miss: Icons 1");
        output.ShouldContain("#9 lee (after): faster");
        output.ShouldContain("needs-you: 0 for the new version, 0 for today's, 1 no preference");
    }

    [Test]
    public void A_block_that_cannot_be_read_is_named_and_not_counted_and_control_characters_are_removed()
    {
        var (exit, output, error) = Run(
            Issue(1, "a", "not json"),
            Issue(2, "b", """[{"id":"../x","pick":"after"}]"""),
            Issue(3, "c", """[{"id":"menu","pick":"yes"}]"""),
            Issue(4, "d", """[{"id":"menu","pick":"after","first":"after","note":"red\u001b[31m\nline"}]"""),
            new { number = 5, author = new { login = "e" }, createdAt = "", body = "talks about ux-votes only" });

        exit.ShouldBe(0);
        output.ShouldContain("menu: 1 for the new version");
        output.ShouldNotContain("\u001b");
        output.ShouldContain("red [31m line");
        foreach (var number in new[] { 1, 2, 3 })
            error.ShouldContain("#" + number + ":");
        error.ShouldNotContain("#5");
    }

    [Test]
    public void No_votes_a_failing_gh_and_a_wrong_argument_each_say_so()
    {
        Run().Output.ShouldContain("No votes yet");
        var error = new StringWriter();
        UxVotes.Run([], _ => throw new GithubIssueQueueException("gh issue list failed: not signed in"), new StringWriter(), error).ShouldBe(1);
        error.ToString().ShouldContain("not signed in");
        Should.Throw<NightlyUsageException>(() => UxVotes.Run(["--all"], _ => "[]", new StringWriter(), new StringWriter()));
    }
}
