using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Integration")]
public sealed class Card1619ExitPersistenceInvariantTests
{
    [Test]
    public void Exit_evidence_migration_and_nullable_metadata_are_declared()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=metadata_only").Options);
        var migrations = LegacyMigrationChain.LegacyIds.ToArray();
        var added = migrations.SingleOrDefault(m => m.EndsWith("_AddSessionExitSignalEvidence", StringComparison.Ordinal));
        added.ShouldNotBeNull("the additive nullable migration must exist");
        foreach (var entity in new[] { typeof(AgentSession), typeof(RunAttempt), typeof(AgentIncident) })
            db.Model.FindEntityType(entity)!.FindProperty("ExitSignal")!.IsNullable.ShouldBeTrue();
        db.Model.FindEntityType(typeof(AgentSession))!.FindProperty("ExitStopIntentJson")!.IsNullable.ShouldBeTrue();
    }
}
