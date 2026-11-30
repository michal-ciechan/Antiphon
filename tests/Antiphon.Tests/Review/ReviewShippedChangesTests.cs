using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #95: an image bump is reviewed as the source range it ships.</summary>
[Category("Unit")]
public class ReviewShippedChangesTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly ReviewShippedSource Orders = new()
    {
        Files = ["tenants/**/values.yaml"],
        Keys = ["**.image.tag"],
        SourceRepo = "acme/orders",
        RefTemplate = "v{version}",
    };

    [Test]
    public async Task A_changed_tag_under_a_configured_key_is_a_bump_with_refs_from_the_template()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        const string path = "tenants/orders/prod/values.yaml";
        host.FileContents[(Base, path)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.100\n  replicas: 2\n";
        host.FileContents[(Head, path)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.150\n  replicas: 3\n";
        var target = new CodeHostTarget("github", ReviewHost.GitHub, "acme/deployments", 7);

        var bumps = await ReviewShippedChanges.DetectAsync(host, target, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 2, 2), new("README.md", CodeHostFileStatus.Modified, 1, 1)], [Orders], CancellationToken.None);

        bumps.ShouldBe([new ShippedBump(path, "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150")],
            "replicas is not a configured key, and README.md is outside the files");
    }

    [Test]
    public void The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved()
    {
        var bump = new ShippedBump("tenants/orders/values.yaml", "image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150");
        var comparison = new CodeHostComparison("v1.2.100", "v1.2.150", "", 12, 0,
        [
            new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 20, 5),
            new("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added, 80, 0),
        ]);
        var diff = "diff --git a/src/Orders/Publisher.cs b/src/Orders/Publisher.cs\n--- a/src/Orders/Publisher.cs\n+++ b/src/Orders/Publisher.cs\n@@ -1 +1 @@\n-a\n+b\n";
        var resolved = new ShippedRange(bump, comparison, diff, null);
        var missing = new ShippedRange(bump with { ToRef = "v9.9.9", To = "9.9.9" }, null, null, "Not Found");

        var section = ReviewShippedChanges.Section([resolved, missing], 24_000);

        section.ShouldContain("## Shipped changes");
        section.ShouldContain("acme/orders v1.2.100..v1.2.150: 12 commits, 2 files.");
        section.ShouldContain("Migrations and schema files: src/Orders/Migrations/20261101_AddOutbox.cs");
        section.IndexOf("A src/Orders/Migrations", StringComparison.Ordinal).ShouldBeLessThan(section.IndexOf("M src/Orders/Publisher.cs", StringComparison.Ordinal));
        section.ShouldContain("+++ b/src/Orders/Publisher.cs");
        section.ShouldContain("Source range not resolved: Not Found");
        resolved.Note.ShouldBe("reviewed bump 1.2.100 -> 1.2.150 = acme/orders v1.2.100..v1.2.150 (12 commits, 2 files)");
        missing.Note.ShouldContain("source range not resolved (Not Found)");
        ReviewShippedChanges.Section([], 24_000).ShouldBe("");
    }
}
