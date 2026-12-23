using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

/// <summary>
/// The designer model copies (BuildTargetModel, about 750 KB each) are cut by <c>scripts/antiphon slim-migration-designers</c>
/// (docs/database-migrations.md). A migration keeps its copy when it is one of the two newest (<c>dotnet ef migrations remove</c>
/// rebuilds the snapshot from the second newest's model), when its Up has data operations, or when the next migration's Down
/// has them (that Down runs on this model). EF builds an empty model for the others. The first test keeps the rule. The second
/// checks that a migration's SQL needs its copy only for data operations, while it still has the copy: every migration is one
/// of the two newest for a while, so each Up and Down is checked before its model is cut.
/// </summary>
[Category("Unit")]
public sealed class MigrationTargetModelTests
{
    private const int KeepNewest = 2;
    private const string Offline = "Host=localhost;Database=metadata_only";

    [Test]
    public void Only_the_newest_two_and_the_migrations_next_to_data_operations_keep_a_model_copy()
    {
        using var db = MigrationDatabase.OpenUnshared(Offline);
        var migrations = Load(db);
        migrations.Count.ShouldBeGreaterThan(KeepNewest);
        var wrong = new List<string>();
        for (var i = 0; i < migrations.Count; i++)
        {
            var reason = i >= migrations.Count - KeepNewest ? "one of the two newest"
                : HasData(migrations[i].Up) ? "its Up has data operations"
                : HasData(migrations[i + 1].Down) ? $"the Down of {migrations[i + 1].Id} has data operations"
                : null;
            if (reason is null && migrations[i].HasCopy)
                wrong.Add($"{migrations[i].Id} keeps a model copy it does not need: run scripts/antiphon slim-migration-designers");
            else if (reason is not null && !migrations[i].HasCopy)
                wrong.Add($"{migrations[i].Id} needs its model copy ({reason}) but has none: scripts/antiphon slim-migration-designers prints the git command that restores it");
        }

        wrong.ShouldBeEmpty(string.Join(Environment.NewLine, wrong));
    }

    [Test]
    public void A_migration_with_a_model_copy_needs_it_only_for_data_operations()
    {
        using var db = MigrationDatabase.OpenUnshared(Offline);
        var migrations = Load(db);
        var generator = db.GetService<IMigrationsSqlGenerator>();
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var empty = initializer.Initialize(new ModelBuilder().FinalizeModel());
        var compared = new List<string>();
        var differing = new List<string>();
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].HasCopy && !HasData(migrations[i].Up))
                Compare($"{migrations[i].Id} Up", migrations[i].Up, migrations[i].Migration.TargetModel!);
            if (i > 0 && migrations[i - 1].HasCopy && migrations[i].Down is { } down && !HasData(down))
                Compare($"{migrations[i].Id} Down", down, migrations[i - 1].Migration.TargetModel!);
        }

        compared.ShouldNotBeEmpty();
        differing.ShouldBeEmpty(string.Join(Environment.NewLine, differing));

        void Compare(string name, IReadOnlyList<MigrationOperation> operations, IModel model)
        {
            compared.Add(name);
            if (Sql(operations, initializer.Initialize(model)) != Sql(operations, empty))
                differing.Add($"{name}: its SQL changes without the model copy, though it has no data operations. Keep that copy:"
                    + " extend the rule in MigrationDesignerSlimming and in this class.");
        }

        string Sql(IReadOnlyList<MigrationOperation> operations, IModel model) =>
            string.Join("\n", generator.Generate(operations, model).Select(command => command.CommandText));
    }

    private sealed record Loaded(string Id, Migration Migration, bool HasCopy, IReadOnlyList<MigrationOperation> Up,
        IReadOnlyList<MigrationOperation>? Down);

    private static List<Loaded> Load(DbContext db)
    {
        var assembly = db.GetService<IMigrationsAssembly>();
        return assembly.Migrations.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var migration = assembly.CreateMigration(pair.Value, db.Database.ProviderName!);
            var copy = pair.Value.GetMethod("BuildTargetModel", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return new Loaded(pair.Key, migration, copy is not null, migration.UpOperations, DownOf(migration));
        }).ToList();
    }

    /// <summary>The Down operations, or null for a migration whose Down refuses (it throws before any operation).</summary>
    private static IReadOnlyList<MigrationOperation>? DownOf(Migration migration)
    {
        try { return migration.DownOperations; }
        catch (NotSupportedException) { return null; }
    }

    private static bool HasData(IReadOnlyList<MigrationOperation>? operations) =>
        operations is not null && operations.Any(operation => operation is InsertDataOperation or UpdateDataOperation or DeleteDataOperation);
}
