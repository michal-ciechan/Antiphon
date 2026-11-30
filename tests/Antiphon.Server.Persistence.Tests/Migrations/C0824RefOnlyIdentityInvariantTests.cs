using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Integration")]
[Timeout(60_000)]
public sealed class C0824RefOnlyIdentityInvariantTests
{
    [Test]
    public async Task Ref_only_model_and_migration_are_declared()
    {
        await using (var model = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                         .UseNpgsql("Host=localhost;Database=metadata_only").Options))
        {
            var task = model.Model.FindEntityType(typeof(AgentTask))!;
            task.FindProperty(nameof(AgentTask.DesktopWorkspaceKind)).ShouldNotBeNull("persisted-mode=RefOnly");
            Convert.ToInt32(task.FindProperty(nameof(AgentTask.DesktopWorkspaceKind))!.GetDefaultValue())
                .ShouldBe((int)DesktopWorkspaceKind.Checkout, "legacy-default=Checkout");
            task.FindProperty(nameof(AgentTask.TaskRefWorkspaceBindingId)).ShouldNotBeNull("persisted-binding=expected");
            var bindingModel = model.Model.FindEntityType(typeof(TaskRefWorkspaceBinding)).ShouldNotBeNull("durable-binding-schema");
            bindingModel.GetIndexes().Any(i => i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual([nameof(TaskRefWorkspaceBinding.TaskId)]))
                .ShouldBeTrue("duplicate-task-rejected");
            bindingModel.GetIndexes().Any(i => i.IsUnique && i.Properties.Select(p => p.Name)
                .SequenceEqual([nameof(TaskRefWorkspaceBinding.RepositoryPath), nameof(TaskRefWorkspaceBinding.FullRef)]))
                .ShouldBeTrue("duplicate-ref-rejected");
        }
        var migrations = LegacyMigrationChain.LegacyIds.ToArray();
        var migration = Array.FindIndex(migrations, m => m.EndsWith("_Card0824RefOnlyDesktopCoordinates", StringComparison.Ordinal));
        migration.ShouldBeGreaterThan(0, "generated-upgrade-present");
    }
}
