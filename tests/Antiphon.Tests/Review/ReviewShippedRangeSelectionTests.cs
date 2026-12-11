using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #95: a resolved shipped range enters check selection and can refuse the simple edge.</summary>
[Category("Unit")]
public class ReviewShippedRangeSelectionTests
{
    private static readonly ShippedBump Bump = new(
        "tenants/orders/prod/values.yaml", "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150");

    private static readonly CodeHostChangedFile Values = Changed("tenants/orders/prod/values.yaml");

    private static readonly HashSet<string> None = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ReviewCheck Seed0003 = new(
        "SEED-0003",
        "A schema or data change can lose or corrupt stored data",
        "data",
        ReviewSeverity.Blocker,
        [],
        "active",
        true,
        new ReviewCheckTriggers(["**/Migrations/**", "**/migrations/**", "**/*.sql"], [], [], []),
        [],
        [],
        "hash",
        "memory");

    [Test]
    public void A_resolved_migration_path_is_a_seed_0003_trigger()
    {
        var publisher = Changed("src/Orders/Publisher.cs");
        var migration = Changed("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added);
        var files = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(publisher, migration)]);

        ReviewSelectionSteps.Trigger(Seed0003, files, None, None, "").ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs");

        var publisherOnly = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(publisher)]);
        publisherOnly.Select(file => file.Path).ShouldContain("src/Orders/Publisher.cs");
        ReviewSelectionSteps.Trigger(Seed0003, publisherOnly, None, None, "").ShouldBeNull();
        ReviewShippedChanges.NormalReason([Resolved(publisher)]).ShouldBeNull();

        var displayed = Enumerable.Range(0, 100).Select(n => Changed($"src/Orders/F{n}.cs")).Append(migration).ToArray();
        var pastDisplay = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(displayed)]);
        ReviewSelectionSteps.Trigger(Seed0003, pastDisplay, None, None, "").ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs");
    }

    [Test]
    public void A_resolved_migration_path_refuses_the_simple_edge()
    {
        var migration = Changed("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added);
        ReviewShippedChanges.NormalReason([Resolved(Changed("src/Orders/Publisher.cs"), migration)]).ShouldBe(
            "shipped range contains a migration or schema path (src/Orders/Migrations/20261101_AddOutbox.cs): the normal review");

        foreach (var path in new[] { "src/Orders/data-migrations/Note.cs", "docs/how-migrations-work.md" })
        {
            var list = ReviewSelectionSteps.FilesForSelection([Values], [Resolved(Changed(path))]);
            ReviewShippedChanges.NormalReason([Resolved(Changed(path))]).ShouldBeNull();
            ReviewSelectionSteps.Trigger(Seed0003, list, None, None, "").ShouldBeNull();
        }
    }

    private static CodeHostChangedFile Changed(string path, CodeHostFileStatus status = CodeHostFileStatus.Modified) =>
        new(path, status, 1, 0);

    private static ShippedRange Resolved(params CodeHostChangedFile[] files) =>
        new(Bump, new CodeHostComparison("v1.2.100", "v1.2.150", "", files.Length, 0, files), null, null);
}
