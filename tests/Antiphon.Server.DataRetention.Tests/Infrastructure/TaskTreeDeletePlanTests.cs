using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2896 S3. The delete plan comes from <see cref="TaskReferenceInventory"/> and the EF model: dependents go before the rows
/// they reference, set-null foreign keys become archived updates, and every foreign key the database does not resolve becomes a hold.
/// </summary>
[Category("Unit")]
public sealed class TaskTreeDeletePlanTests
{
    [Test]
    public void Dependents_are_deleted_before_the_rows_they_reference()
    {
        using var db = NewContext();
        var steps = TaskTreeDeletePlan.Build(db.Model);
        var deletes = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).Select(s => s.Table).ToList();

        deletes.ShouldBeUnique();
        deletes[^1].ShouldBe("AgentTasks");
        Before(deletes, "TaskWorktreeRetirementAttempts", "TaskWorktreeRetirements");
        Before(deletes, "SessionQueuedMessages", "AgentTaskLandNotifications");
        Before(deletes, "AgentTaskLandNotifications", "AgentTaskEvents");
        deletes.ShouldContain("TaskRetentionMarks");
        deletes.ShouldContain("AgentTaskDecisionQuestions");
        deletes.ShouldNotContain("TaskRetentionArchives");
        steps.Single(s => s.Table == "AgentTasks").LeafColumn.ShouldBe("ParentTaskId");

        // Set-null steps run after every delete, so the rows they change are the ones that stay.
        var firstSetNull = steps.ToList().FindIndex(s => s.Kind == TaskTreeDeleteKind.SetNull);
        steps.Take(firstSetNull).ShouldAllBe(s => s.Kind == TaskTreeDeleteKind.Delete);
        steps.Where(s => s.Kind == TaskTreeDeleteKind.SetNull).Select(s => $"{s.Table}.{s.NulledColumn}").Order(StringComparer.Ordinal)
            .ShouldBe(["Diagnoses.DiagnoseTaskId", "OutputDistillations.DistillTaskId", "WorktreeHealthFindings.TaskId"]);
    }

    [Test]
    public void Every_cascade_into_a_deleted_table_is_a_step_of_its_own()
    {
        using var db = NewContext();
        var steps = TaskTreeDeletePlan.Build(db.Model);
        var tables = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).Select(s => s.Table).ToHashSet(StringComparer.Ordinal);

        var cascades = db.Model.GetEntityTypes()
            .Where(e => e.GetTableName() is { } name && tables.Contains(name))
            .SelectMany(e => e.GetReferencingForeignKeys())
            .Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade && !fk.IsOwnership)
            .Select(fk => fk.DeclaringEntityType.GetTableName()!)
            .Distinct().ToList();

        cascades.ShouldNotBeEmpty();
        cascades.ShouldAllBe(table => tables.Contains(table));
    }

    /// <summary>
    /// Shows what the generator finds today. The hold itself does not use this list: a new foreign key that the database does not
    /// resolve becomes a hold without an entry here, and this test then names it for the reader.
    /// </summary>
    [Test]
    public void Today_four_foreign_keys_from_outside_the_tree_become_holds()
    {
        using var db = NewContext();
        var edges = TaskTreeDeletePlan.RestrictEdges(db.Model, TaskTreeDeletePlan.Build(db.Model));

        edges.Select(e => e.Name).Order(StringComparer.Ordinal).ShouldBe([
            "restrict:AgentTaskDispatchWarningIntents.DispatchEventId",
            "restrict:AgentTaskLandNotifications.SourceEventId",
            "restrict:CardWorktreeCleanupTargets.RetirementId",
            "restrict:WorktreeCleanupAttempts.TerminalEventId",
        ]);
    }

    [Test]
    public void The_plan_sql_has_no_braces_and_uses_only_its_parameters()
    {
        using var db = NewContext();
        var steps = TaskTreeDeletePlan.Build(db.Model);
        var sql = string.Join("\n", steps.SelectMany(s => new[] { s.ReadSql, s.WriteSql, s.CountSql })
            .Concat(TaskTreeDeletePlan.RestrictEdges(db.Model, steps).Select(e => e.HoldSql)));

        // Raw query text goes through string.Format.
        sql.IndexOfAny(['{', '}']).ShouldBe(-1);
        System.Text.RegularExpressions.Regex.Matches(sql, "@[a-z_]+").Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)
            .ShouldBe([TaskTreeDeletePlan.MembersParameter, TaskTreeDeletePlan.RootsParameter]);
    }

    private static void Before(List<string> order, string first, string then) =>
        order.IndexOf(first).ShouldBeLessThan(order.IndexOf(then), $"{first} must go before {then}: {string.Join(", ", order)}");

    private static AppDbContext NewContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=model_guard;Username=unused;Password=unused",
                o => o.MigrationsAssembly(AppDbContext.MigrationsAssembly))
            .Options);
}
