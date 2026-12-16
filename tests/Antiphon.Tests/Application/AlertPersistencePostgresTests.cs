using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AlertPersistencePostgresTests
{
    /// <summary>
    /// The collateral-damage half, isolated: someone else's bad row is staged on the shared context
    /// before we ever get there. The alert is not ours to lose over it — it goes out on a context of
    /// its own. This is what killed the census alert 110 times.
    /// </summary>
    [Test]
    public async Task A_poisoned_caller_context_does_not_silence_the_alert()
    {
        var key = NewKey();
        var poisonKey = $"{key}-poison";
        try
        {
            await using var db = NewContext();

            // Staged straight onto the entity, past every clip: the caller's problem, not the alert's.
            db.Alerts.Add(new Alert
            {
                Id = Guid.NewGuid(),
                Severity = AlertSeverity.Warning,
                Source = "someone-else",
                Title = "staged by the caller and too long to save",
                Detail = new string('x', Alert.DetailMaxLength + 1),
                DedupKey = poisonKey,
                CreatedAt = DateTime.UtcNow,
            });

            await NewAlertService(db).RaiseAsync(
                new AlertRaise(
                    AlertSeverity.Critical, "reconciler",
                    $"{AgentIncidentKind.PtyHostCensusDiverged}: session census",
                    Detail: "Session census diverged.",
                    DedupKey: key),
                CancellationToken.None);

            await using var verify = NewContext();
            (await verify.Alerts.AnyAsync(a => a.DedupKey == poisonKey))
                .ShouldBeFalse("the poison row is the one that cannot save");
            (await verify.Alerts.SingleAsync(a => a.DedupKey == key)).Severity
                .ShouldBe(AlertSeverity.Critical);

            // And our row is not left tracked on the caller's context, where it would re-fail every
            // later save in that scope — the mechanism that turned one bad alert into a silent
            // detector for four days.
            db.ChangeTracker.Entries<Alert>()
                .Count(e => e.State == EntityState.Added && e.Entity.DedupKey == key)
                .ShouldBe(0);
        }
        finally
        {
            await CleanupPrefixAsync(key);
        }
    }

    [Test]
    public async Task Admission_marker_rolls_back_when_the_alert_cannot_be_saved()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "Queued", Goal = "Test admission rollback",
            Role = AgentTaskRole.Code, Status = AgentTaskStatus.Queued, CreatedAt = now,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        var poison = new Alert
        {
            Id = Guid.NewGuid(), Severity = AlertSeverity.Warning, Source = "caller", Title = "Rejected",
            Detail = new string('x', Alert.DetailMaxLength + 1), DedupKey = "poison", CreatedAt = now,
        };
        db.Alerts.Add(poison);
        var alertId = Guid.NewGuid();
        var entry = new AdmissionQueueEntry(taskId, task.ConcurrencyToken, "test", Guid.NewGuid(), now, 1);
        var raise = new AlertRaise(AlertSeverity.Warning, "test", "Queue admission");
        await Should.ThrowAsync<DbUpdateException>(() =>
            NewAlertService(db).TryRaiseAdmissionAsync(raise, alertId, entry, CancellationToken.None));

        await using var retry = new AppDbContext(options);
        (await retry.Alerts.AnyAsync()).ShouldBeFalse();
        (await retry.AgentTaskAdmissionAlerts.AnyAsync()).ShouldBeFalse();

        (await NewAlertService(retry).TryRaiseAdmissionAsync(raise, alertId, entry, CancellationToken.None))
            .ShouldBeTrue();
        (await retry.Alerts.SingleAsync()).Id.ShouldBe(alertId);
        (await retry.AgentTaskAdmissionAlerts.SingleAsync()).EntryId.ShouldBe(entry.Id);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>
    /// One service provider for the whole class, over the SHARED test connection string. It exists
    /// only to give <see cref="AlertService"/>'s out-of-band retry a context of its own; building
    /// one per test (or per isolated schema) would leave a pooled Npgsql data source behind for
    /// every distinct connection string, and this assembly already runs close to the server's
    /// connection ceiling.
    /// </summary>
    private static readonly ServiceProvider Provider = new ServiceCollection()
        .AddDbContext<AppDbContext>(options => options.UseNpgsql(
            TestDbFixture.ConnectionString,
            npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }))
        .AddScoped<IAlertStore, AlertStore>()
        .AddScoped<IUnitOfWork, EfUnitOfWork>()
        .BuildServiceProvider();

    private static string NewKey() => $"card-0205-{Guid.NewGuid():N}";

    private static AppDbContext NewContext() => new(TestDbFixture.CreateDbContextOptions());

    private static AlertService NewAlertService(AppDbContext db) =>
        new(
            new AlertStore(db),
            new EfUnitOfWork(db),
            new MockEventBus(),
            new NullAlertRouter(),
            Provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<AlertService>.Instance);

    private static async Task CleanupPrefixAsync(string key)
    {
        await using var db = NewContext();
        await db.Alerts.Where(a => a.DedupKey.StartsWith(key)).ExecuteDeleteAsync();
    }
}
