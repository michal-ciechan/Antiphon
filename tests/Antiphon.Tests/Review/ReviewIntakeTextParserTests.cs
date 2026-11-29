using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>The "New review" text read by pattern alone (<see cref="ReviewIntakeTextParser"/>): no network, no file system.</summary>
[Category("Unit")]
public class ReviewIntakeTextParserTests
{
    private static readonly ReviewIntakeKnownHost GitHub = new("github", new Uri("https://github.com/"), Enterprise: false);
    private static readonly ReviewIntakeKnownHost Enterprise = new("ghe", new Uri("https://ghe.example.com/"), Enterprise: true);
    private static readonly IReadOnlyList<ReviewIntakeKnownHost> Hosts = [GitHub, Enterprise];

    [Test]
    public void A_github_com_pull_request_link_names_its_host_repo_and_number()
    {
        var parsed = ReviewIntakeTextParser.Parse("  https://github.com/acme/widgets/pull/612  ", Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.PullRequestLink);
        parsed.Host.ShouldBe(GitHub);
        parsed.Repo.ShouldBe("acme/widgets");
        parsed.Number.ShouldBe(612);
        parsed.Text.ShouldBe("https://github.com/acme/widgets/pull/612", "the text is trimmed");
    }

    [Test]
    [Arguments("https://github.com/acme/widgets/pull/612/files")]
    [Arguments("https://github.com/acme/widgets/pull/612/commits/0123abcd")]
    [Arguments("https://github.com/acme/widgets/pull/612/")]
    [Arguments("https://github.com/acme/widgets/pull/612?diff=split&w=1")]
    [Arguments("https://github.com/acme/widgets/pull/612#discussion_r1234")]
    [Arguments("https://github.com/acme/widgets/pull/612/files?diff=unified#diff-abc")]
    [Arguments("http://www.github.com/acme/widgets/pull/612")]
    [Arguments("github.com/acme/widgets/pull/612")]
    [Arguments("<https://github.com/acme/widgets/pull/612>")]
    public void Trailing_segments_a_query_a_fragment_and_a_missing_scheme_are_tolerated(string text)
    {
        var parsed = ReviewIntakeTextParser.Parse(text, Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.PullRequestLink);
        parsed.Host.ShouldBe(GitHub);
        parsed.Repo.ShouldBe("acme/widgets");
        parsed.Number.ShouldBe(612);
    }

    [Test]
    public void An_enterprise_server_link_matches_the_configured_enterprise_host()
    {
        var parsed = ReviewIntakeTextParser.Parse("https://ghe.example.com/platform/billing/pull/7/files", Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.PullRequestLink);
        parsed.Host.ShouldBe(Enterprise);
        parsed.Host!.Enterprise.ShouldBeTrue();
        parsed.Host.Url.ShouldBe("https://ghe.example.com");
        parsed.Repo.ShouldBe("platform/billing");
        parsed.Number.ShouldBe(7);
    }

    [Test]
    public void A_web_root_with_a_path_owns_only_the_links_under_it()
    {
        IReadOnlyList<ReviewIntakeKnownHost> hosts = [new("corp", new Uri("https://corp.example.com/github/"), Enterprise: true)];

        var under = ReviewIntakeTextParser.Parse("https://corp.example.com/github/acme/widgets/pull/3", hosts);
        var beside = ReviewIntakeTextParser.Parse("https://corp.example.com/acme/widgets/pull/3", hosts);

        under.Shape.ShouldBe(ReviewIntakeTextShape.PullRequestLink);
        under.Repo.ShouldBe("acme/widgets");
        under.Number.ShouldBe(3);
        beside.Shape.ShouldBe(ReviewIntakeTextShape.UnknownHostLink);
    }

    [Test]
    public void A_link_on_a_host_that_is_not_configured_is_not_matched()
    {
        var parsed = ReviewIntakeTextParser.Parse("https://git.other.example/acme/widgets/pull/612", Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.UnknownHostLink);
        parsed.Host.ShouldBeNull();
        parsed.LinkHost.ShouldBe("git.other.example");
        parsed.Number.ShouldBe(612, "what the link names is kept for the reader, but no host matched");
    }

    [Test]
    [Arguments("https://github.com/acme/widgets/tree/feature/login")]
    [Arguments("https://github.com/acme/widgets/issues/612")]
    [Arguments("https://github.com/acme/widgets/pull/abc")]
    [Arguments("https://github.com/acme/widgets/pull/0")]
    public void A_link_on_a_known_host_that_is_not_a_pull_request_is_another_link(string text)
    {
        var parsed = ReviewIntakeTextParser.Parse(text, Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.OtherLink);
        parsed.Host.ShouldBe(GitHub);
        parsed.Number.ShouldBeNull();
    }

    [Test]
    [Arguments("acme/widgets#612", "acme", "widgets")]
    [Arguments("acme/widgets #612", "acme", "widgets")]
    [Arguments("widgets#612", null, "widgets")]
    [Arguments("my-org/some.repo_name#612", "my-org", "some.repo_name")]
    public void Shorthand_names_a_repo_and_a_number_with_or_without_an_owner(string text, string? owner, string repo)
    {
        var parsed = ReviewIntakeTextParser.Parse(text, Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.PullRequestShorthand);
        parsed.Owner.ShouldBe(owner);
        parsed.RepoName.ShouldBe(repo);
        parsed.Number.ShouldBe(612);
    }

    [Test]
    [Arguments("widgets#0")]
    [Arguments("fix the bug in #612")]
    [Arguments("acme/widgets")]
    [Arguments("the lease fix dana opened yesterday")]
    public void Text_that_is_no_link_shorthand_or_path_is_free_text(string text)
    {
        ReviewIntakeTextParser.Parse(text, Hosts).Shape.ShouldBe(ReviewIntakeTextShape.FreeText);
    }

    [Test]
    [Arguments(@"C:\src\antiphon", @"C:\src\antiphon")]
    [Arguments("C:/src/antiphon", "C:/src/antiphon")]
    [Arguments("\"C:\\My Projects\\widgets\"", @"C:\My Projects\widgets")]
    [Arguments(@"\\build01\repos\widgets", @"\\build01\repos\widgets")]
    [Arguments("/srv/repos/widgets", "/srv/repos/widgets")]
    [Arguments("~/code/widgets", "~/code/widgets")]
    [Arguments(@"..\widgets", @"..\widgets")]
    [Arguments("./widgets", "./widgets")]
    public void A_path_is_detected_by_its_shape_without_touching_the_disk(string text, string path)
    {
        var parsed = ReviewIntakeTextParser.Parse(text, Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.Path);
        parsed.Path.ShouldBe(path);
    }

    [Test]
    public void Repo_at_branch_names_a_branch_of_a_repository()
    {
        var parsed = ReviewIntakeTextParser.Parse("demo@feature/login", Hosts);

        parsed.Shape.ShouldBe(ReviewIntakeTextShape.BranchShorthand);
        parsed.RepoName.ShouldBe("demo");
        parsed.Branch.ShouldBe("feature/login");
    }
}
