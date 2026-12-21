using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #362: the ownership findings. No owner team raises "Could not resolve the owning team"; a service-account PR that author
/// resolution could not resolve raises "Could not resolve the author" (not for an excluded author, nor for a resolved one); both are
/// file-less, advice unless BlocksApproval, at the configured severity, and off raises neither.
/// </summary>
[Category("Unit")]
public sealed class ReviewOwnershipFindingsTests
{
    private static ReviewSubject Subject(IReadOnlyList<string>? teams = null, string? resolvedBy = null, string opener = "svc-release") => new()
    {
        Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Bump", AuthorLogin = resolvedBy is null or "unknown" ? opener : "dana",
        OpenedByLogin = opener, AuthorResolvedBy = resolvedBy, OwnerTeams = [.. teams ?? []], CreatedAt = DateTime.UtcNow,
    };

    [Test]
    public void No_owner_team_and_an_unresolved_service_account_raise_one_finding_each_as_advice()
    {
        var findings = ReviewOwnershipFindings.Raise(Subject(resolvedBy: "unknown"), null, "no CODEOWNERS and no fallback configured");

        findings.Select(f => (f.Check, f.Severity, f.File, f.Anchor, f.Title)).ShouldBe([
            (ReviewOwnershipFindings.TeamCheck, "major", "", ReviewOwnershipFindings.TeamCheck, "Could not resolve the owning team"),
            (ReviewOwnershipFindings.AuthorCheck, "major", "", ReviewOwnershipFindings.AuthorCheck, "Could not resolve the author"),
        ]);
        findings.ShouldAllBe(f => f.Flags.Contains(ReviewRoundsPolicy.WorthAdviceFlag), "BlocksApproval false: shown, not blocking");
        findings[0].Body.ShouldContain("(no CODEOWNERS and no fallback configured)");
        findings[0].Recommendation!.ShouldContain("CODEOWNERS line");
        findings[1].Body.ShouldContain("`svc-release`");
        findings[1].Recommendation!.ShouldContain("`Requested by: @login`");
    }

    [Test]
    public void A_resolved_owner_team_or_author_raises_nothing()
    {
        ReviewOwnershipFindings.Raise(Subject(["acme/payments"], "requested-by"), null, null).ShouldBeEmpty();
        ReviewOwnershipFindings.Raise(Subject(["acme/payments"], null, opener: "dana"), null, null).ShouldBeEmpty("not a service account");
    }

    [Test]
    public void Severity_off_blocks_approval_and_excluded_authors_follow_the_settings()
    {
        var settings = new ReviewOwnershipSettings
        {
            UnresolvedTeam = new() { Severity = "off" },
            UnresolvedAuthor = new() { Severity = "minor", BlocksApproval = true, ExcludeAuthors = ["renovate*"] },
        };

        var raised = ReviewOwnershipFindings.Raise(Subject(resolvedBy: "unknown"), settings, null).ShouldHaveSingleItem();
        (raised.Check, raised.Severity, raised.Flags.Count).ShouldBe((ReviewOwnershipFindings.AuthorCheck, "minor", 0));
        ReviewOwnershipFindings.Raise(Subject(["acme/x"], "unknown", opener: "renovate[bot]"), settings, null).ShouldBeEmpty("an excluded author");
    }

    [Test]
    public void The_settings_refuse_an_unknown_severity_and_a_blank_excluded_author()
    {
        new ReviewOwnershipSettings { UnresolvedTeam = new() { Severity = "Blocker" } }.Problems("Review:Policy:Ownership").ShouldBeEmpty();
        new ReviewOwnershipSettings
        {
            UnresolvedTeam = new() { Severity = "loud" },
            UnresolvedAuthor = new() { Severity = "2", ExcludeAuthors = [" "] },
        }.Problems("Review:Policy:Ownership").ShouldBe([
            "Review:Policy:Ownership:UnresolvedTeam:Severity 'loud' is not off, nit, minor, major or blocker.",
            "Review:Policy:Ownership:UnresolvedAuthor:Severity '2' is not off, nit, minor, major or blocker.",
            "Review:Policy:Ownership:UnresolvedAuthor:ExcludeAuthors:0 is blank; give a login or a glob such as renovate*.",
        ]);
        ReviewOwnershipFindings.IsOwnershipCheck("Ownership/Unresolved-Team").ShouldBeTrue();
        ReviewOwnershipFindings.IsOwnershipCheck("SEED-0001").ShouldBeFalse();
    }
}
