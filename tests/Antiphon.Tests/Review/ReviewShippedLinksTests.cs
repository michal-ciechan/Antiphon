using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2418 S3 (GitHub #95, D-3): a three-dot GitHub compare link in the pull request body is a shipped bump. The body is
/// the one the walk already read, and the link is parsed, never requested.
/// </summary>
[Category("Unit")]
public class ReviewShippedLinksTests
{
    private const string Link = "https://github.com/acme/orders/compare/v1.2.100...v1.2.150";

    private static readonly ShippedBump LinkBump =
        new("pull request body", "release-notes", "v1.2.100", "v1.2.150", "acme/orders", "v1.2.100", "v1.2.150");

    [Test]
    [Timeout(20_000)]
    public Task A_three_dot_github_compare_link_is_a_bump(CancellationToken ct)
    {
        ReviewShippedLinks.LinkBumps($"Ships the outbox. Release notes: [compare]({Link}).").ShouldBe([LinkBump],
            "the markdown link and the sentence's full stop are not part of the refs");

        ReviewShippedLinks.LinkBumps(Link.Replace("https://", "http://", StringComparison.Ordinal)).ShouldBeEmpty("plain http is not accepted");
        ReviewShippedLinks.LinkBumps(Link.Replace("https://", "https://bot:secret@", StringComparison.Ordinal)).ShouldBeEmpty("a userinfo URL is not accepted");

        var fiveRejected = string.Join("\n", Enumerable.Range(1, 5).Select(i => $"http://github.com/acme/orders/compare/v{i}...v{i + 1}"));
        ReviewShippedLinks.LinkBumps($"{fiveRejected}\n{Link}").ShouldBeEmpty("only the first five links are read; the sixth is ignored");
        var six = string.Join("\n", Enumerable.Range(1, 6).Select(i => $"https://github.com/acme/orders/compare/v1.{i}.0...v1.{i}.1"));
        ReviewShippedLinks.LinkBumps(six).Select(b => b.ToRef).ShouldBe(["v1.1.1", "v1.2.1", "v1.3.1", "v1.4.1", "v1.5.1"],
            "five links become bumps and the sixth does not");

        ReviewShippedLinks.LinkBumps(null).ShouldBeEmpty();
        foreach (var other in new[]
        {
            "https://github.example.com/acme/orders/compare/v1.2.100...v1.2.150",
            "https://github.com:8443/acme/orders/compare/v1.2.100...v1.2.150",
            "https://github.com/acme/orders/compare/v1.2.100..v1.2.150",
            "https://github.com/acme/orders/compare/v1.2.100....v1.2.150",
            "https://github.com/../orders/compare/v1.2.100...v1.2.150",
            "https://github.com/acme/orders/compare/v1.2.100...main@{1}",
            "https://github.com/acme/orders/releases/tag/v1.2.150",
            "https://github.com/acme/orders/compare/v1.2.100...v1.2.150/extra",
        })
            ReviewShippedLinks.LinkBumps(other).ShouldBeEmpty(other);

        var past = new string(' ', 65_536) + Link;
        ReviewShippedLinks.LinkBumps(past).ShouldBeEmpty("only the first 65536 characters are scanned");
        return Task.CompletedTask;
    }
}
