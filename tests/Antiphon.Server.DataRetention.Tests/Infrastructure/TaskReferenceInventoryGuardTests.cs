using System.Reflection;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2896 S1. A new field that names a task, a new JSON column or a renamed decision site turns this red until
/// <see cref="TaskReferenceInventory"/> decides it.
/// </summary>
[Category("Unit")]
public sealed class TaskReferenceInventoryGuardTests
{
    [Test]
    public void Every_task_id_column_and_foreign_key_to_a_task_is_decided()
    {
        using var db = NewContext();
        var decided = Decided();
        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null))
        {
            var toTask = entity.GetForeignKeys().Where(fk => fk.PrincipalEntityType.ClrType == typeof(AgentTask))
                .SelectMany(fk => fk.Properties).ToHashSet();
            foreach (var property in entity.GetProperties())
            {
                var guid = property.ClrType == typeof(Guid) || property.ClrType == typeof(Guid?);
                if (!guid || property.IsPrimaryKey() && entity.ClrType == typeof(AgentTask))
                    continue;
                if (!property.Name.EndsWith("TaskId", StringComparison.Ordinal) && !toTask.Contains(property))
                    continue;
                var name = $"{entity.GetTableName()}.{property.GetColumnName()}";
                if (!decided.Contains(name))
                    missing.Add(name);
            }
        }

        missing.Distinct().Order().ShouldBeEmpty("Add each column to TaskReferenceInventory.References with a decision. In doubt, keep.");
    }

    [Test]
    public void Every_json_column_is_decided_or_listed_without_task_ids()
    {
        using var db = NewContext();
        var decided = Decided();
        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null))
        {
            foreach (var property in entity.GetProperties().Where(p => p.ClrType == typeof(string)))
            {
                var column = property.GetColumnName();
                if (!column.EndsWith("Json", StringComparison.Ordinal) && !column.EndsWith("Snapshot", StringComparison.Ordinal))
                    continue;
                var name = $"{entity.GetTableName()}.{column}";
                if (!decided.Contains(name) && !TaskReferenceInventory.NoTaskIdColumns.Contains(name))
                    missing.Add(name);
            }
        }

        missing.Distinct().Order().ShouldBeEmpty(
            "Decide each JSON column in TaskReferenceInventory.References, or list it in NoTaskIdColumns if it never holds a task id.");
    }

    [Test]
    public void Every_entry_names_a_real_column_of_the_right_kind()
    {
        using var db = NewContext();
        var problems = new List<string>();
        foreach (var reference in TaskReferenceInventory.References)
        {
            var scope = new TaskReferenceSqlScope(db.Model, reference.Table, "r");
            var column = Find(scope, reference.Column);
            if (column is null)
            {
                problems.Add($"{reference.Name}: no such column");
                continue;
            }
            var text = column.ClrType == typeof(string);
            if (reference.Form is TaskReferenceForm.Json or TaskReferenceForm.JsonIdOrShortId or TaskReferenceForm.StoredReviewReport && !text)
                problems.Add($"{reference.Name}: {reference.Form} needs a text column");
            if ((reference.Form is TaskReferenceForm.Json or TaskReferenceForm.JsonIdOrShortId) != (reference.JsonPath is { Length: > 0 }))
                problems.Add($"{reference.Name}: a JSON path belongs to the JSON forms only");
            if (reference.Decision == TaskReferenceDecision.KeepsTarget)
            {
                if (reference.OwnerColumn is not { } owner || Find(scope, owner) is not { } ownerColumn
                    || (Nullable.GetUnderlyingType(ownerColumn.ClrType) ?? ownerColumn.ClrType) != typeof(Guid))
                    problems.Add($"{reference.Name}: KeepsTarget needs a uuid owner column");
            }
            else if (reference.OwnerColumn is not null)
            {
                problems.Add($"{reference.Name}: only KeepsTarget has an owner");
            }
            if (reference.ClosedRowsGoWithTree && reference.OpenWhen is null)
                problems.Add($"{reference.Name}: closed rows need an open condition");
            if (reference.Form == TaskReferenceForm.ExistingReader && !Resolves(reference.Reader))
                problems.Add($"{reference.Name}: reader {reference.Reader} not found");
        }

        problems.ShouldBeEmpty();
        TaskReferenceInventory.References.Select(r => r.Name).ShouldBeUnique();
        TaskReferenceInventory.References.Count(r => r.Form == TaskReferenceForm.StoredReviewReport).ShouldBe(1);
    }

    [Test]
    public void Every_existence_dependency_names_the_code_that_decides()
    {
        TaskReferenceInventory.ExistenceDependencies.Where(d => !Resolves(d.CodeSite)).Select(d => $"{d.Name}: {d.CodeSite}")
            .ShouldBeEmpty("A renamed or removed decision site needs its existence dependency reviewed.");
        TaskReferenceInventory.ExistenceDependencies.Select(d => d.Name).ShouldBeUnique();
    }

    [Test]
    public void The_generated_queries_render_against_the_model()
    {
        using var db = NewContext();
        var references = TaskQuery(() => TaskReferenceQuery.BuildReferences(db.Model, TaskReferenceInventory.References));
        var holds = TaskQuery(() => TaskReferenceQuery.BuildExistenceHolds(db.Model, TaskReferenceInventory.ExistenceDependencies));

        references.Split("UNION ALL").Length.ShouldBe(TaskReferenceInventory.References.Count(r => r.Generated));
        holds.Split("UNION ALL").Length.ShouldBe(TaskReferenceInventory.ExistenceDependencies.Count);
        holds.ShouldContain(TaskReferenceSqlScope.CutoffParameter);
        // Raw query text goes through string.Format.
        (references + holds).IndexOfAny(['{', '}']).ShouldBe(-1);
    }

    [Test]
    public void Enum_literals_follow_how_the_column_is_stored()
    {
        using var db = NewContext();
        var stored = db.Model.FindEntityType(typeof(AgentTask))!.FindProperty(nameof(AgentTask.Status))!;
        var byName = stored.GetProviderClrType() == typeof(string);
        new TaskReferenceSqlScope(db.Model, "AgentTasks", "t").In("Status", Server.Domain.Enums.AgentTaskStatus.Failed)
            .ShouldBe(byName ? """t."Status" IN ('Failed')""" : $"""t."Status" IN ({(int)Server.Domain.Enums.AgentTaskStatus.Failed})""");
        new TaskReferenceSqlScope(db.Model, "AgentTasks", "t").NotIn("FailureCode", Server.Domain.Enums.AgentTaskFailureCode.CyberPolicyLoop)
            .ShouldStartWith("""(t."FailureCode" IS NULL OR """);
    }

    private static string TaskQuery(Func<string> build)
    {
        var sql = Should.NotThrow(build);
        sql.ShouldNotBeNullOrWhiteSpace();
        return sql;
    }

    private static IProperty? Find(TaskReferenceSqlScope scope, string column)
    {
        try
        {
            return scope.Property(column);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static HashSet<string> Decided() =>
        TaskReferenceInventory.References.Select(r => $"{r.Table}.{r.Column}").ToHashSet(StringComparer.Ordinal);

    /// <summary>A "Namespace.Type.Member" name that names a member of a loaded Antiphon type.</summary>
    private static bool Resolves(string? site)
    {
        if (site is null || site.LastIndexOf('.') is var dot && dot <= 0)
            return false;
        var typeName = site[..dot];
        var member = site[(dot + 1)..];
        var type = ServerAssemblies.Value.Select(assembly => assembly.GetType(typeName)).FirstOrDefault(t => t is not null);
        return type?.GetMember(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Length > 0;
    }

    private static readonly Lazy<System.Reflection.Assembly[]> ServerAssemblies = new(() => Directory
        .GetFiles(AppContext.BaseDirectory, "Antiphon.*.dll")
        .Select(path => System.Reflection.Assembly.Load(AssemblyName.GetAssemblyName(path)))
        .ToArray());

    private static AppDbContext NewContext() => new(
        new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=model_guard;Username=unused;Password=unused",
                o => o.MigrationsAssembly(AppDbContext.MigrationsAssembly))
            .Options);
}
