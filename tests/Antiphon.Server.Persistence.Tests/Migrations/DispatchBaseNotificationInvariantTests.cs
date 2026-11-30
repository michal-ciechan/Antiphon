using Antiphon.Server.Infrastructure.Data;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Integration")]
[Timeout(90_000)]
public sealed class DispatchBaseNotificationInvariantTests
{
    [Test]
    public void Dispatch_warning_migration_has_a_predecessor()
    {
        var migrations = LegacyMigrationChain.LegacyIds.ToArray();
        var cut = Array.FindIndex(migrations, m => m.EndsWith("_AddDispatchBaseWarningIntent", StringComparison.Ordinal));
        cut.ShouldBeGreaterThan(0);
    }
}
