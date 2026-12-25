using System.Globalization;
using System.Reflection;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class MigrationTargetAttribute(string id, bool needsPredecessor = false) : Attribute
{
    internal string Id { get; } = id;
    internal bool NeedsPredecessor { get; } = needsPredecessor;
}

[Category("Unit")]
public sealed class MigrationWindowGuardTests
{
    internal const int RecentMigrationCount = 5;
    internal const int RecentMigrationDays = 7;

    internal static IEnumerable<Type> MigrationTestClasses => typeof(MigrationWindowGuardTests).Assembly
        .GetTypes().Where(type => type.GetMethods().Any(method => method.IsDefined(typeof(TestAttribute))));

    [Test]
    public void Per_migration_tests_target_only_recent_migrations()
    {
        using var db = MigrationDatabase.Open("Host=localhost;Database=metadata_only");
        var ids = db.Database.GetMigrations().ToArray();
        var baseline = ids[0];
        baseline.ShouldEndWith("_Baseline");
        ids.Intersect(LegacyMigrationChain.LegacyIds, StringComparer.Ordinal).ShouldBeEmpty();
        var recent = RecentIds(ids);

        var failures = new List<string>();
        foreach (var type in MigrationTestClasses)
        {
            if (type == typeof(MigrationWindowGuardTests)
                || type == typeof(WholeMigrationHistoryTests)
                || type == typeof(BaselineEquivalenceTests)
                || type == typeof(LegacyMigrationChainTests)
                || type == typeof(MigrationTargetModelTests))
                continue;

            var targets = type.GetCustomAttributes<MigrationTargetAttribute>().ToArray();
            if (targets.Length == 0)
                failures.Add($"{type.FullName} must declare a migration target.");
            if (targets.Any(target => target.Id == baseline && target.NeedsPredecessor))
                failures.Add($"{type.FullName} cannot clone a predecessor for the baseline.");

            foreach (var target in targets.Where(target => !recent.Contains(target.Id)))
                foreach (var test in type.GetMethods().Where(method => method.IsDefined(typeof(TestAttribute))))
                    failures.Add($"Delete {type.FullName}.{test.Name}: {target.Id} is outside the recent migration window.");
        }

        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Test]
    public async Task Baseline_has_no_predecessor_template(CancellationToken ct)
    {
        using var db = MigrationDatabase.Open("Host=127.0.0.1;Port=1;Database=metadata_only");
        var baseline = db.Database.GetMigrations().First();
        var error = await Should.ThrowAsync<ArgumentException>(() => MigrationDatabase.ClonePredecessorAsync(baseline, ct));
        error.Message.ShouldContain(baseline);
    }

    [Test]
    public void Window_includes_the_count_floor_and_the_inclusive_timestamp_boundary()
    {
        string[] sparse = ["20260101000000_A", "20260201000000_B", "20260301000000_C",
            "20260401000000_D", "20260501000000_E", "20260608000000_F"];
        RecentIds(sparse.Reverse()).Order(StringComparer.Ordinal).ShouldBe(sparse.Skip(1));

        string[] dense = ["20260531235959_A", "20260601000000_B", "20260602000000_C",
            "20260603000000_D", "20260604000000_E", "20260605000000_F", "20260608000000_G"];
        RecentIds(dense).Order(StringComparer.Ordinal).ShouldBe(dense.Skip(1));
    }

    private static HashSet<string> RecentIds(IEnumerable<string> migrations)
    {
        var ids = migrations.Order(StringComparer.Ordinal).ToArray();
        var cutoff = Timestamp(ids[^1]).AddDays(-RecentMigrationDays);
        return ids.TakeLast(RecentMigrationCount).Concat(ids.Where(id => Timestamp(id) >= cutoff))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static DateTime Timestamp(string id) =>
        DateTime.ParseExact(id[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
