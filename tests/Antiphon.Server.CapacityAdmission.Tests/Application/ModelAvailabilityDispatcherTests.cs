using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0022 S3: queued work whose model is held stays Queued; other models on the same tick
/// still dispatch. Isolated schema so TickAsync / ListAvailable do not see other suites'
/// holds or Queued rows (CARD-0336).
/// </summary>
[Category("Integration")]
[NotInParallel]
public class ModelAvailabilityDispatcherTests
{
    [Test]
    public async Task A_fable_hold_skips_fable_and_dispatches_sonnet_on_the_same_tick()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = WarmAgentDispatchFixture.CreateDispatcher(schema.ConnectionString);
        var (fableAgent, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var (sonnetAgent, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var fable = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: fableAgent, level: AgentModelLevel.Frontier, title: "fable plan");
        var sonnet = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: sonnetAgent, level: AgentModelLevel.Medium, title: "sonnet docs");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddHours(1), manual: false);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.SkippedModelAvailability.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fable.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        (await verify.AgentTasks.SingleAsync(t => t.Id == sonnet.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        var held = await verify.AgentTaskEvents
            .Where(e => e.AgentTaskId == fable.Id && e.Type == AgentTaskEventType.Held)
            .ToListAsync();
        held.ShouldContain(e => e.Detail.Contains("fable"));
    }

    [Test]
    public async Task A_manual_fable_hold_skips_queued_fable_and_dispatches_sonnet()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = WarmAgentDispatchFixture.CreateDispatcher(schema.ConnectionString);
        var (fableAgent, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var (sonnetAgent, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var fable = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: fableAgent, level: AgentModelLevel.Frontier, title: "manual fable");
        var sonnet = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: sonnetAgent, level: AgentModelLevel.Medium, title: "manual sonnet");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddHours(1), manual: true);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.SkippedModelAvailability.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == fable.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
        (await verify.AgentTasks.SingleAsync(t => t.Id == sonnet.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    public async Task An_expired_hold_clears_and_then_dispatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var holdId = Guid.NewGuid();
        var dispatcher = WarmAgentDispatchFixture.CreateDispatcher(schema.ConnectionString);
        var (agentId, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, workspace.Path);
        var task = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, pinnedAgentId: agentId, level: AgentModelLevel.Frontier, title: "expired hold");
        await SeedHoldAsync(schema.ConnectionString, holdId, "fable", until: DateTime.UtcNow.AddSeconds(-2));

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext(schema.ConnectionString);
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
        (await verify.ModelAvailabilityHolds.SingleAsync(h => h.Id == holdId)).ClearedAt
            .ShouldNotBeNull();
    }

    private static async Task SeedHoldAsync(
        string connectionString, Guid id, string alias, DateTime? until, bool manual = false)
    {
        await using var db = CreateContext(connectionString);
        await db.ModelAvailabilityHolds
            .Where(h => h.Kind == AgentKind.ClaudeCode && h.ModelAlias == alias && h.ClearedAt == null)
            .ExecuteDeleteAsync();
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = id,
            Kind = AgentKind.ClaudeCode,
            ModelAlias = alias,
            Source = manual ? ModelAvailabilitySource.Manual : ModelAvailabilitySource.AutoDetected,
            DisabledUntil = until,
            HitAt = DateTime.UtcNow,
            Reason = manual
                ? "manual hold"
                : until is null ? "Fable 5 per-model cap (no reset stated)" : "session-limit resets 18:10 Europe/London",
        });
        await db.SaveChangesAsync();
    }

    private static AppDbContext CreateContext(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-model-hold").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}