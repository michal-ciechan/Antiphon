using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    private static readonly string Base = new('a', 40);
    private static readonly string Head = new('d', 40);
    private const string ValuesPath = "tenants/orders/prod/values.yaml";
    private const int PrNumber = 7;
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

    [Test]
    [Timeout(20_000)]
    public async Task Template_bumps_include_the_link_and_do_not_request_it(CancellationToken ct)
    {
        const string body = "Ships the outbox.\n\n- https://github.com/acme/payments/compare/v2.0.0...v2.1.0\n- " + Link + "\n";
        using var world = new World(sources: true, body);
        var walk = world.Walk();

        var bumps = await walk.TemplateBumpsAsync(ct);

        bumps.ShouldBe(
        [
            new ShippedBump(ValuesPath, "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150"),
            new ShippedBump("pull request body", "release-notes", "v2.0.0", "v2.1.0", "acme/payments", "v2.0.0", "v2.1.0"),
        ], "the values bump first, then the payments link; the orders link names the same range as the values bump and is dropped");
        world.Host.SourceReads.ShouldBeEmpty("detect neither requests the link nor compares the range");
        (await walk.TemplateBumpsAsync(ct)).ShouldBeSameAs(bumps);

        // A repository with no ShippedSources has not opted in: a link in its body is not a bump.
        using var none = new World(sources: false, body);
        (await none.Walk().TemplateBumpsAsync(ct)).ShouldBeEmpty();
        none.Host.SourceReads.ShouldBeEmpty();
    }

    /// <summary>A deployment PR whose values file moves the orders image tag from 1.2.100 to 1.2.150, with the given body.</summary>
    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;
        public ScriptedCodeHost Host { get; } = new();

        public World(bool sources, string body)
        {
            Host.Capabilities = Host.Capabilities with { SupportsCommitStatuses = false, CanReadFiles = true };
            var pr = Host.Open(PrNumber, "Bump the orders image", "dana", Base, Head,
                [new CodeHostChangedFile(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], "");
            pr.Description = body;
            Host.FileContents[(Base, ValuesPath)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.100\n";
            Host.FileContents[(Head, ValuesPath)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.150\n";

            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var policy = new ReviewPolicySettings
            {
                ShippedSources = sources
                    ? [new ReviewShippedSource { Files = ["tenants/**/values.yaml"], Keys = ["**.image.tag"], SourceRepo = "acme/orders", RefTemplate = "v{version}" }]
                    : null,
            };
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(policy))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        public ReviewWalk Walk()
        {
            var iteration = new ReviewIteration { Iteration = 1, Round = 1, BaseSha = Base, HeadSha = Head };
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 1,
                Iterations = [iteration],
                Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/deployments", PrNumber = PrNumber, BaseSha = Base, HeadSha = Head },
            };
            return new ReviewWalk(_services, null!, null!, run, iteration, ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
