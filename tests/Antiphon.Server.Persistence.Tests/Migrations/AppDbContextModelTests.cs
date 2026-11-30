using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Unit")]
public sealed class AppDbContextModelTests
{
    [Test]
    public void Current_model_matches_migration_snapshot()
    {
        using var db = NewContext();
        db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Test]
    public void Model_sql_fragments_have_no_carriage_returns()
    {
        using var db = NewContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        var checkedFragments = 0;
        var offenders = new List<string>();

        void Check(string location, string? sql)
        {
            if (sql is null)
                return;

            checkedFragments++;
            if (sql.Contains('\r'))
                offenders.Add(location);
        }

        foreach (var entity in model.GetEntityTypes())
        {
            foreach (var index in entity.GetIndexes())
                Check($"{entity.Name} index {index.GetDatabaseName()} filter", index.GetFilter());

            foreach (var property in entity.GetProperties())
            {
                Check($"{entity.Name}.{property.Name} computed SQL", property.GetComputedColumnSql());
                Check($"{entity.Name}.{property.Name} default SQL", property.GetDefaultValueSql());
            }

            foreach (var constraint in entity.GetCheckConstraints())
                Check($"{entity.Name} constraint {constraint.Name}", constraint.Sql);
        }

        checkedFragments.ShouldBeGreaterThan(0);
        offenders.ShouldBeEmpty($"Model SQL contains carriage returns: {string.Join(", ", offenders)}");
    }

    /// <summary>
    /// CARD-1329. KeepSixShortfall groups AgentTasks by project and counts status.
    /// IX_AgentTasks_Status does not lead with ProjectId.
    /// </summary>
    [Test]
    public void AgentTasks_has_project_id_status_index()
    {
        using var db = NewContext();
        var index = db.Model.FindEntityType(typeof(AgentTask))!
            .GetIndexes()
            .SingleOrDefault(candidate => candidate.GetDatabaseName() == "IX_AgentTasks_ProjectId_Status");
        index.ShouldNotBeNull();
        index!.Properties.Select(property => property.Name).ShouldBe(["ProjectId", "Status"]);
    }

    private static AppDbContext NewContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=model_guard;Username=unused;Password=unused")
            .Options);

    [Test]
    [Arguments(typeof(AgentTask), "CommitUpstreamBaselineJson", "text")]
    [Arguments(typeof(AgentTask), "CommitBaselineSha", null)]
    [Arguments(typeof(AgentTask), "CommitOnSettle", null)]
    [Arguments(typeof(Project), "CommitOnSettle", null)]
    [Arguments(typeof(AgentTask), "WorkspaceSource", "text")]
    [Arguments(typeof(Project), "DefaultWorkerWorkspace", "text")]
    [Arguments(typeof(AgentTask), "RequestedModelAlias", null)]
    [Arguments(typeof(AgentTaskLanding), "VerificationFailingProjects", null)]
    [Arguments(typeof(AgentTaskLanding), "VerificationFailureOutput", null)]
    [Arguments(typeof(AgentTaskLanding), "VerificationFailureStep", null)]
    [Arguments(typeof(ReviewNodeExecution), "Warnings", "text[]")]
    public void Legacy_optional_columns_remain_nullable(Type entityType, string name, string? storeType)
    {
        using var db = NewContext();
        var property = db.Model.FindEntityType(entityType)!.FindProperty(name).ShouldNotBeNull();
        property.IsNullable.ShouldBeTrue();
        if (storeType is not null)
            property.GetColumnType().ShouldBe(storeType);
        if (name is "WorkspaceSource" or "DefaultWorkerWorkspace")
        {
            property.GetDefaultValue().ShouldBeNull();
            property.GetDefaultValueSql().ShouldBeNull();
        }
    }

    [Test]
    public void Agent_model_has_two_label_columns_and_no_herdr_id_columns()
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(typeof(Agent))!;
        entity.FindProperty(nameof(Agent.HerdrWorkspaceLabel))!.GetMaxLength().ShouldBe(256);
        entity.FindProperty(nameof(Agent.HerdrTabLabel))!.GetMaxLength().ShouldBe(256);
        entity.FindProperty(nameof(Agent.HerdrWorkspaceLabel))!.IsNullable.ShouldBeTrue();
        entity.FindProperty(nameof(Agent.HerdrTabLabel))!.IsNullable.ShouldBeTrue();
        entity.GetProperties().Select(p => p.Name)
            .ShouldNotContain(n => n.EndsWith("PaneId") || n.EndsWith("TabId") || n.EndsWith("WorkspaceId"));
    }

    [Test]
    public void Herdr_model_has_nullable_evidence_and_state_columns()
    {
        using var db = NewContext();
        db.Model.FindEntityType(typeof(AgentSession))!.FindProperty("HerdrSupervisionFailureKind")!.IsNullable.ShouldBeTrue();
        var state = db.Model.FindEntityType(typeof(AgentSupervisionState))!;
        state.FindProperty("HerdrConsecutiveFailures")!.GetDefaultValue().ShouldBe(0);
        foreach (var name in new[] { "HerdrFailureHeldAt", "LastHerdrFailureKind", "LastHerdrObservedSessionId", "LastHerdrObservedStartedAt", "HerdrHealthySince" })
            state.FindProperty(name)!.IsNullable.ShouldBeTrue();
    }

    [Test]
    public void Land_verification_failure_index_targets_only_build_failures()
    {
        using var db = NewContext();
        var index = db.Model.FindEntityType(typeof(AgentTaskLanding))!.GetIndexes()
            .Single(candidate => candidate.GetDatabaseName() == "IX_AgentTaskLandings_TargetBuildFailure");
        index.GetFilter().ShouldBe("\"VerificationFailureStep\" = 'build'");
    }
}
