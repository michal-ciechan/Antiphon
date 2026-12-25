using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #346 (design 11.5): the code signals that name the person behind a pull request a service account opened, in their order
/// (requested-by, co-authored-by, commit-author, ticket, branch), with AI tools' and bots' identities left out, display names and emails
/// mapped through the directory, a conflict when they name more than one person, and unknown when none names anyone. Plus the
/// <c>openedby:</c> qualifier and the <c>Review:Authors</c> validator. The cases follow the issue's examples.
/// </summary>
[Category("Unit")]
public sealed class ReviewAuthorResolutionTests
{
    private const string Bot = "agent-bot-1[bot]";

    private static readonly ReviewAuthorResolution.Person[] Directory =
    [
        new("person-one", "Person One", "person.one@example.com"),
        new("person-two", "Person Two", "p2@example.com"),
        new("person-four", "Person Four", null),
    ];

    private static readonly string[] Members = ["person-three", "person-five", "person-six"];

    [Test]
    public void C346_a_requested_by_login_line_names_the_author_even_with_text_after_it()
    {
        var outcome = Resolve("Adds the thing.\n\nRequested by: @person-two. Please review the draft and mark it as ready when you are happy with it.");

        outcome.Login.ShouldBe("person-two");
        outcome.DisplayName.ShouldBe("Person Two");
        outcome.By.ShouldBe(ReviewAuthorResolution.RequestedBy);
        outcome.Conflict.ShouldBeFalse();
        outcome.Candidates.Single().Evidence.ShouldContain("Requested by: @person-two");
    }

    [Test]
    public void C346_a_display_name_mention_maps_to_its_login_and_an_unknown_one_names_nobody()
    {
        var mapped = Resolve("Requested by: @Person One",
            Commit("a1", "Do it\n\nCo-authored-by: Person One <person.one@example.com>\nCo-authored-by: Claude <noreply@anthropic.com>"));
        mapped.Login.ShouldBe("person-one");
        mapped.By.ShouldBe(ReviewAuthorResolution.RequestedBy);
        mapped.Conflict.ShouldBeFalse("the trailer names the same person, and the AI tool's identity never counts");
        mapped.Candidates.Select(c => (c.Login, c.Signal)).ShouldBe(
            [("person-one", ReviewAuthorResolution.RequestedBy), ("person-one", ReviewAuthorResolution.CoAuthoredBy)]);

        // E: a display name only, with a co-author trailer of the same name.
        Resolve("On behalf of: @Person Four", Commit("e1", "x\n\nCo-Authored-By: Person Four <p4@users.example>")).Login.ShouldBe("person-four");

        var unknown = Resolve("Requested by: @Someone Else");
        unknown.Login.ShouldBeNull("two capitalised words read as a display name nobody has, not as the login 'Someone'");
        unknown.By.ShouldBe(ReviewAuthorResolution.Unknown);
    }

    [Test]
    public void C346_a_human_co_author_trailer_names_the_author_when_the_body_does_not()
    {
        var outcome = Resolve("Fixes the build.",
            Commit("d1", "fix\n\nCo-Authored-By: person-three <person-three@corp.example>\nCo-authored-by: Copilot <198982749+Copilot@users.noreply.github.com>"),
            Commit("d2", "more\n\nCo-authored-by: Cursor Agent <cursoragent@cursor.com>"));

        outcome.Login.ShouldBe("person-three");
        outcome.By.ShouldBe(ReviewAuthorResolution.CoAuthoredBy);
        outcome.Candidates.ShouldAllBe(c => c.Login == "person-three");
    }

    [Test]
    public void C346_commit_authors_map_by_host_account_and_email_and_the_bot_and_host_identities_do_not_count()
    {
        // F: no body line; the commit's author email (first.last@) maps to the member login first-last.
        var byEmail = Resolve(null, Commit("f1", "one", author: new("Person Five", "person.five@corp.example", null),
            committer: new("GitHub", "noreply@github.com", "web-flow")));
        byEmail.Login.ShouldBe("person-five");
        byEmail.By.ShouldBe(ReviewAuthorResolution.CommitAuthor);
        byEmail.Candidates.Single().Evidence.ShouldContain("author of f1");

        // C: the code host's account wins over the name and email; the bot's own commits are skipped.
        var byAccount = Resolve("", Commit("c1", "one", author: new("P. Two", "laptop@home.example", "person-two")),
            Commit("c2", "two", author: new("agent", "bot@agents.example", Bot)));
        byAccount.Login.ShouldBe("person-two");
        byAccount.Candidates.Count.ShouldBe(1);

        // GitHub's noreply form carries the login.
        Resolve("", Commit("n1", "x", author: new("Six", "123+person-six@users.noreply.github.com", null))).Login.ShouldBe("person-six");
    }

    [Test]
    public void C346_signals_that_name_different_people_are_a_conflict_whose_first_signal_stands_until_a_model_chooses()
    {
        var outcome = Resolve("Requested by: @person-two", Commit("x1", "x", author: new("Person Three", "person-three@corp.example", null)));

        outcome.Conflict.ShouldBeTrue();
        outcome.People.ShouldBe(["person-two", "person-three"]);
        outcome.Login.ShouldBe("person-two");
        outcome.By.ShouldBe(ReviewAuthorResolution.RequestedBy);
        ReviewAuthorResolution.SignalFor(outcome, "person-three").ShouldBe(ReviewAuthorResolution.CommitAuthor);
    }

    [Test]
    public void C346_no_signal_leaves_the_author_unknown_and_the_opener_and_service_accounts_never_count()
    {
        // G: an automation section and no person.
        var none = Resolve("## Automation\nTriggered by rule https://automation.example/rules/12.", Commit("g1", "auto", author: new("bot", null, Bot)));
        none.Login.ShouldBeNull();
        none.By.ShouldBe(ReviewAuthorResolution.Unknown);
        none.Candidates.ShouldBeEmpty();

        Resolve($"Requested by: @{Bot}").Login.ShouldBeNull("the opening account is never its own requester");
        Resolve("Requested by: @renovate[bot]").Login.ShouldBeNull("a service account is never the person");
    }

    [Test]
    public void C346_a_card_key_in_the_title_or_branch_names_its_owner_after_the_commit_signals_and_a_known_branch_prefix_last()
    {
        ReviewAuthorResolution.TicketKeys("Status checks: throttle (CARD-1860)", "delegate/card-1860-status-throttle").ShouldBe(["CARD-1860"]);
        ReviewAuthorResolution.TicketKeys("PAY-42 and OPS-7", "feature/x").ShouldBe(["PAY-42", "OPS-7"]);

        var ticket = Resolve("", headRef: "delegate/card-1860-status-throttle", tickets: [new("CARD-1860", "person-three")]);
        ticket.Login.ShouldBe("person-three");
        ticket.By.ShouldBe(ReviewAuthorResolution.Ticket);

        var branch = Resolve("", headRef: "person-six/try-it");
        branch.Login.ShouldBe("person-six");
        branch.By.ShouldBe(ReviewAuthorResolution.Branch);
        Resolve("", headRef: "feature/try-it").Login.ShouldBeNull("only a known login's prefix counts");
    }

    [Test]
    public void C346_openedby_tests_the_opening_account_while_author_tests_the_resolved_person()
    {
        var resolved = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(1, "person-two", "acme/api", "Agent PR") with { OpenedByLogin = "svc-agent", AuthorResolvedBy = "requested-by" },
            ReviewRunStatus.AtGate);
        var renovate = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(2, "svc-renovate", "acme/api", "Bump"), ReviewRunStatus.AtGate);
        var context = ReviewQueryContext.Empty(DateTime.UtcNow) with { ViewerLogin = "person-two" };
        int[] Matching(string query) => new[] { resolved, renovate }.Where(r => ReviewRunQuery.Parse(query).Matches(r, context))
            .Select(r => r.Subject.PrNumber!.Value).ToArray();

        Matching("-author:svc*").ShouldBe([1], "a pull request resolved to a person is no longer hidden by an author filter for bots");
        Matching("-openedby:svc-renovate").ShouldBe([1]);
        Matching("openedby:svc*").ShouldBe([1, 2]);
        Matching("author:@me").ShouldBe([1]);
        Matching("openedby:@me").ShouldBeEmpty();
        ReviewRunQuery.Qualifiers.ShouldContain("openedby");
    }

    [Test]
    public void C346_the_settings_validator_refuses_blank_entries_and_patterns_without_a_group()
    {
        var validator = new ReviewAuthorSettingsValidator();
        validator.Validate(null, new ReviewAuthorSettings()).Succeeded.ShouldBeTrue();
        validator.Validate(null, new ReviewAuthorSettings { RequestedByPatterns = ["Requested by: .+"] }).FailureMessage.ShouldContain("no group");
        validator.Validate(null, new ReviewAuthorSettings { RequestedByPatterns = ["(unclosed"] }).FailureMessage.ShouldContain("not a valid regex");
        validator.Validate(null, new ReviewAuthorSettings { IgnoreIdentities = [" "] }).FailureMessage.ShouldContain("IgnoreIdentities:0 is blank");
        new ReviewAuthorSettings { Chain = " " }.EffectiveChain.ShouldBeNull();
        new ReviewAuthorSettings().EffectiveChain.ShouldBe("decisions-default");
    }

    private static ReviewAuthorResolution.Outcome Resolve(string? body, params CodeHostCommit[] commits) => Resolve(body, commits, null, []);

    private static ReviewAuthorResolution.Outcome Resolve(string? body, string? headRef, IReadOnlyList<ReviewAuthorResolution.TicketPerson>? tickets = null) =>
        Resolve(body, [], headRef, tickets ?? []);

    private static ReviewAuthorResolution.Outcome Resolve(string? body, IReadOnlyList<CodeHostCommit> commits, string? headRef,
        IReadOnlyList<ReviewAuthorResolution.TicketPerson> tickets) =>
        ReviewAuthorResolution.Resolve(new ReviewAuthorResolution.Input(Bot, body, headRef ?? "agent/change", commits, Directory, Members,
            ReviewRunQuery.DefaultServiceAccounts, ReviewAuthorSettings.DefaultIgnoreIdentities, ReviewAuthorSettings.DefaultRequestedByPatterns)
        {
            Tickets = tickets,
        });

    private static CodeHostCommit Commit(string sha, string message, CodeHostCommitPerson? author = null, CodeHostCommitPerson? committer = null) =>
        new(sha, ["p"], message) { Author = author, Committer = committer };
}
