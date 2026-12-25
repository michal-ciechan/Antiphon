using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0505 V-2. Durable seed, inheritance, audit and races on isolated PostgreSQL.</summary>
[Category("Integration")]
public class DispatchConcurrencySettingsTests
{
    [Test]
    public Task Import_preserves_bound_values_once() =>
        DispatchConcurrencySettingsDecisionTests.Import_preserves_bound_values_onceCase();

    [Test]
    public Task Project_override_isolated_and_clear_restores_inheritance() =>
        DispatchConcurrencySettingsDecisionTests.Project_override_isolated_and_clear_restores_inheritanceCase();

    [Test]
    public Task Stale_scope_or_global_revision_writes_nothing() =>
        DispatchConcurrencySettingsDecisionTests.Stale_scope_or_global_revision_writes_nothingCase();

    [Test]
    public Task Auto_cannot_replace_or_shadow_human() =>
        DispatchConcurrencySettingsDecisionTests.Auto_cannot_replace_or_shadow_humanCase();

    [Test]
    public Task Noop_preserves_revision_human_claim_audits() =>
        DispatchConcurrencySettingsDecisionTests.Noop_preserves_revision_human_claim_auditsCase();

    [Test]
    public Task History_paginates_and_survives_clear() =>
        DispatchConcurrencySettingsDecisionTests.History_paginates_and_survives_clearCase();

    [Test]
    public async Task Concurrent_initialization_writes_one_seed()
    {
        await using var shop = await DispatchConcurrencyShop.Open();
        var pause = new PauseSettingsSaveInterceptor();
        await using var left = shop.Db(pause);
        var leftRun = shop.Service(left).EnsureInitializedAsync(CancellationToken.None);
        await pause.AtSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var right = shop.Db();
        var rightRun = shop.Service(right).EnsureInitializedAsync(CancellationToken.None);
        var blocked = await DispatchConcurrencyLockProbe.WaitForUngrantedAdvisoryAsync(
            shop.ConnectionString, TimeSpan.FromSeconds(10));
        blocked.ShouldBeTrue("initializer-B-blocked=true");
        pause.Release.TrySetResult();
        await Task.WhenAll(leftRun, rightRun);

        await using var read = shop.Db();
        (await read.DispatchConcurrencySettings.CountAsync()).ShouldBe(1, "one-seed");
        (await read.DispatchConcurrencyRevisions.CountAsync()).ShouldBe(1, "one-seed");
        shop.Bus.PublishedEvents.Count(item => item.EventName == "DispatchConcurrencyChanged").ShouldBe(1, "one-seed");
        var snapshot = await shop.ReadGlobalAsync();
        snapshot.Revision.ShouldBe(1, "one-seed");
        snapshot.Seed.MaxParallel.ShouldBe(9, "one-seed");
        snapshot.Seed.ImportedAt.ShouldBe(DispatchConcurrencyTestHost.SeedInstant.UtcDateTime, "one-seed");
        snapshot.Provenance.ShouldBe("Migration", "one-seed");
    }

    [Test]
    public async Task Global_put_changes_existing_service_reads()
    {
        await using var shop = await DispatchConcurrencyShop.Open();
        await using var readerDb = shop.Db();
        var reader = shop.Service(readerDb);
        (await reader.GetGlobalAsync(CancellationToken.None)).Revision.ShouldBe(1);
        var taskId = await SeedTaskAsync(shop, "untouched");
        var before = await SideAsync(shop, taskId);

        var changed = await shop.PutGlobalAsync(
            1, """{"maxParallel":7,"maxQueued":6,"roles":{"Code":{"maxParallel":4}}}""", "raise the global cap");
        changed.Revision.ShouldBe(2);
        var next = await reader.GetGlobalAsync(CancellationToken.None);
        next.Revision.ShouldBe(2);
        next.Effective.MaxParallel.ShouldBe(7);
        next.Effective.MaxParallelSource.ShouldBe("global");
        next.Effective.MaxQueued.ShouldBe(6);
        next.Effective.MaxQueuedSource.ShouldBe("global");
        next.Effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(4);
        next.Effective.Roles.Single(role => role.Role == "Code").MaxParallelSource.ShouldBe("global");

        foreach (var project in new Guid?[] { shop.ProjectP, shop.ProjectQ, null })
        {
            var effective = project is Guid id
                ? (await shop.ReadProjectAsync(id)).Effective
                : (await shop.ReadGlobalAsync()).NullProject;
            effective.MaxParallel.ShouldBe(7);
            effective.Roles.Single(role => role.Role == "Code").MaxParallel.ShouldBe(4);
        }

        (await SideAsync(shop, taskId)).ShouldBe(before);
    }

    [Test]
    public async Task Concurrent_puts_have_one_winner()
    {
        await using var shop = await DispatchConcurrencyShop.Open();
        await shop.ReadGlobalAsync();
        var global = await RaceGlobalAsync(shop, 1, """{"maxParallel":7}""", """{"maxParallel":8}""");
        global.Revision.ShouldBe(2, "one-put-winner");
        global.Effective.MaxParallel.ShouldBe(7, "one-put-winner");
        (await HistoryCountAsync(shop)).ShouldBe(2, "one-put-winner");

        var project = await RaceProjectAsync(shop, shop.ProjectP, 0, 2, """{"maxQueued":1}""", """{"maxQueued":2}""");
        project.Revision.ShouldBe(1, "one-put-winner");
        project.Effective.MaxQueued.ShouldBe(1, "one-put-winner");

        var pauseGlobal = new PauseSettingsSaveInterceptor();
        await using var globalDb = shop.Db(pauseGlobal);
        var globalFirst = shop.Service(globalDb).PutGlobalAsync(
            DispatchConcurrencyTestHost.Put(2, """{"maxParallel":6}""", "global first"), null, CancellationToken.None);
        await pauseGlobal.AtSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var staleProject = shop.PutProjectAsync(shop.ProjectP, 1, 2, """{"maxQueued":4}""", "stale against global");
        (await DispatchConcurrencyLockProbe.WaitForUngrantedAdvisoryAsync(shop.ConnectionString, TimeSpan.FromSeconds(10)))
            .ShouldBeTrue("one-put-winner");
        pauseGlobal.Release.TrySetResult();
        var globalSaved = await globalFirst;
        var stale = await Should.ThrowAsync<ConflictException>(() => staleProject);
        globalSaved.Revision.ShouldBe(3, "one-put-winner");
        stale.Extensions!["globalRevision"].ShouldBe(3L, "one-put-winner");
        stale.Extensions["projectRevision"].ShouldBe(1L, "one-put-winner");

        var pauseProject = new PauseSettingsSaveInterceptor();
        await using var projectDb = shop.Db(pauseProject);
        var projectFirst = shop.Service(projectDb).PutProjectAsync(
            shop.ProjectP,
            DispatchConcurrencyTestHost.Put(1, """{"maxQueued":5}""", "project first", expectedGlobalRevision: 3),
            null, CancellationToken.None);
        await pauseProject.AtSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var globalSecond = shop.PutGlobalAsync(3, """{"maxParallel":5}""", "global second");
        (await DispatchConcurrencyLockProbe.WaitForUngrantedAdvisoryAsync(shop.ConnectionString, TimeSpan.FromSeconds(10)))
            .ShouldBeTrue("one-put-winner");
        pauseProject.Release.TrySetResult();
        var projectSaved = await projectFirst;
        var globalAfter = await globalSecond;
        projectSaved.Revision.ShouldBe(2, "one-put-winner");
        globalAfter.Revision.ShouldBe(4, "one-put-winner");
        (await shop.ReadProjectAsync(shop.ProjectP)).GlobalRevision.ShouldBe(4, "one-put-winner");
    }

    [Test]
    public async Task Restart_and_event_failure_preserve_committed_policy()
    {
        await using var shop = await DispatchConcurrencyShop.Open();
        await shop.ReadGlobalAsync();
        var bus = new CommitVisibleBus(shop.ConnectionString);
        await using var db = shop.Db();
        var saved = await shop.Service(db, bus: bus).PutGlobalAsync(
            DispatchConcurrencyTestHost.Put(1, """{"mode":"SeparateQueues","maxParallel":6}""", "keep"),
            null, CancellationToken.None);
        bus.SawCommittedRevision.ShouldBe(2, "event-after-commit");
        saved.Revision.ShouldBe(2, "event-after-commit");
        var read = await shop.ReadGlobalAsync();
        read.Effective.Mode.ShouldBe("SeparateQueues", "restart-durable");
        read.Effective.MaxParallel.ShouldBe(6, "restart-durable");

        var divergent = new DelegationSettings { MaxOpenTasks = 2 };
        divergent.RolePolicy["Code"].RecommendedInFlight = 1;
        await using var restarted = shop.Db();
        var after = await shop.Service(restarted, divergent, new MockEventBus()).GetGlobalAsync(CancellationToken.None);
        after.Seed.MaxParallel.ShouldBe(9, "restart-durable");
        after.Effective.MaxParallel.ShouldBe(6, "restart-durable");
        after.Effective.Mode.ShouldBe("SeparateQueues", "restart-durable");
        (await restarted.AgentSessions.CountAsync()).ShouldBe(0, "restart-durable");
    }

    private static async Task<DispatchConcurrencyGlobalDto> RaceGlobalAsync(
        DispatchConcurrencyShop shop, long revision, string winnerJson, string loserJson)
    {
        var pause = new PauseSettingsSaveInterceptor();
        await using var db = shop.Db(pause);
        var winner = shop.Service(db).PutGlobalAsync(
            DispatchConcurrencyTestHost.Put(revision, winnerJson, "winner"), null, CancellationToken.None);
        await pause.AtSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var loser = shop.PutGlobalAsync(revision, loserJson, "loser");
        (await DispatchConcurrencyLockProbe.WaitForUngrantedAdvisoryAsync(shop.ConnectionString, TimeSpan.FromSeconds(10)))
            .ShouldBeTrue("one-put-winner");
        pause.Release.TrySetResult();
        var saved = await winner;
        await Should.ThrowAsync<ConflictException>(() => loser);
        return saved;
    }

    private static async Task<DispatchConcurrencyProjectDto> RaceProjectAsync(
        DispatchConcurrencyShop shop, Guid project, long revision, long globalRevision, string winnerJson, string loserJson)
    {
        var pause = new PauseSettingsSaveInterceptor();
        await using var db = shop.Db(pause);
        var winner = shop.Service(db).PutProjectAsync(
            project, DispatchConcurrencyTestHost.Put(revision, winnerJson, "winner", expectedGlobalRevision: globalRevision),
            null, CancellationToken.None);
        await pause.AtSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var loser = shop.PutProjectAsync(project, revision, globalRevision, loserJson, "loser");
        (await DispatchConcurrencyLockProbe.WaitForUngrantedAdvisoryAsync(shop.ConnectionString, TimeSpan.FromSeconds(10)))
            .ShouldBeTrue("one-put-winner");
        pause.Release.TrySetResult();
        var saved = await winner;
        await Should.ThrowAsync<ConflictException>(() => loser);
        saved.Overrides.GetRawText().ShouldContain("1", Case.Sensitive, "one-put-winner");
        return saved;
    }

    private static async Task<int> HistoryCountAsync(DispatchConcurrencyShop shop)
    {
        await using var db = shop.Db();
        return await db.DispatchConcurrencyRevisions.CountAsync();
    }

    private static async Task<Guid> SeedTaskAsync(DispatchConcurrencyShop shop, string title)
    {
        var id = Guid.NewGuid();
        await using var db = shop.Db();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = title,
            Goal = title,
            Role = AgentTaskRole.Code,
            Status = AgentTaskStatus.Queued,
            ProjectId = shop.ProjectP,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = "/tmp/card-0505",
            CreatedAt = shop.Clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<string> SideAsync(DispatchConcurrencyShop shop, Guid taskId)
    {
        await using var db = shop.Db();
        var budget = await db.HostBudgets.AsNoTracking().SingleAsync();
        var routing = await db.RunnerRoutingSettings.AsNoTracking().SingleAsync();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(item => item.Id == taskId);
        var pins = await db.RoutingPins.CountAsync();
        return $"{budget.HostId}:{budget.MaxInFlight}:{budget.Reason}:{budget.Revision}|{routing.Revision}:{routing.GlobalRunnerId}|{task.Title}:{task.Status}|{pins}";
    }
}

file sealed class CommitVisibleBus(string connectionString) : IEventBus
{
    public long SawCommittedRevision { get; private set; }

    public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
        Task.CompletedTask;

    public async Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        SawCommittedRevision = await db.DispatchConcurrencySettings.AsNoTracking()
            .Where(row => row.ScopeKey == DispatchConcurrencySettings.GlobalScopeKey)
            .Select(row => row.Revision)
            .SingleAsync(ct);
        throw new InvalidOperationException("event delivery failed");
    }
}
