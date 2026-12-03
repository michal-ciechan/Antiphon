using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class StandingSpecialistSeatTests
{
    [Test]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    [Arguments(AgentTaskStatus.Blocked)]
    public async Task Card0415_V08_active_identity_edit_is_refused_without_mutating_the_certificate(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = new DelegationSettings();
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString, Delegation = settings });
        await using var scope = h.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await OwnerAsync(h, db, settings);
        var taskId = Guid.NewGuid();
        db.AgentTasks.Add(new() { Id = taskId, RootTaskId = taskId, AgentId = owner.Id,
            Role = AgentTaskRole.Check, Status = status, CreatedAt = DateTime.UtcNow });
        db.StandingSpecialistCandidateStates.Add(new() { Id = Guid.NewGuid(), AgentId = owner.Id,
            PhysicalAgentId = owner.Id, AgentKind = owner.Kind, ModelLevel = owner.ModelLevel, ModelAlias = "haiku",
            Status = StandingSpecialistCandidateStatus.Qualified, QualifiedAt = DateTime.UtcNow, Fingerprint = "original" });
        await db.SaveChangesAsync();
        var request = new UpdateAgentRequest(owner.Name, owner.WorkingDirectory, owner.Details,
            owner.DefaultWorkflowTemplateId, owner.AssignmentPolicy, SystemPromptAppend: "changed contract");
        var error = await Should.ThrowAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<AgentService>()
            .UpdateAsync(owner.Id, request, CancellationToken.None));
        error.Message.ShouldContain("active work");
        db.ChangeTracker.Clear();
        (await db.Agents.SingleAsync(a => a.Id == owner.Id)).SystemPromptAppend.ShouldNotBe("changed contract");
        (await db.StandingSpecialistCandidateStates.SingleAsync()).Status.ShouldBe(StandingSpecialistCandidateStatus.Qualified);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Card0415_V13_delete_retains_a_live_or_task_owned_managed_seat(bool liveSession)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = new DelegationSettings();
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString, Delegation = settings });
        await using var scope = h.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await OwnerAsync(h, db, settings);
        if (!liveSession)
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
            var taskId = Guid.NewGuid();
            db.AgentTasks.Add(new() { Id = taskId, RootTaskId = taskId, AgentId = owner.Id,
                Role = AgentTaskRole.Check, Status = AgentTaskStatus.Queued, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var error = await Should.ThrowAsync<ConflictException>(() => scope.ServiceProvider.GetRequiredService<AgentService>()
            .DeleteAsync(owner.Id, CancellationToken.None));
        error.Message.ShouldContain("owned work settle");
        (await db.Agents.AsNoTracking().AnyAsync(a => a.Id == owner.Id)).ShouldBeTrue();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    private static async Task<Agent> OwnerAsync(BridgeQueueHarness h, AppDbContext db, DelegationSettings settings)
    {
        var owner = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
        owner.Kind = AgentKind.ClaudeCode;
        owner.ModelLevel = AgentModelLevel.Low;
        owner.Slug = settings.CheckInterpreterAgentSlug;
        owner.StandingSpecialistOwnerId = owner.Id;
        owner.StandingSpecialistRole = AgentTaskRole.Check;
        await db.SaveChangesAsync();
        return owner;
    }

    private static StandingSpecialistSeatService Service(BridgeQueueHarness h, AppDbContext db, DelegationSettings settings) =>
        new(new StandingSpecialistSeatStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db),
            Options.Create(settings), TimeProvider.System,
            new StandingSpecialistSeatRuntime(db, h.Runtime, h.Scope.ServiceProvider.GetRequiredService<AgentSessionService>()));

    [Test]
    public async Task Owner_reconciliation_waits_for_the_row_before_reading_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = "primary-" + Guid.NewGuid().ToString("N") };
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString, Delegation = settings });
        var dbOptions = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var holder = new AppDbContext(dbOptions);
        var owner = await OwnerAsync(h, holder, settings);
        owner.StandingSpecialistOwnerId = null;
        owner.StandingSpecialistRole = null;
        await holder.SaveChangesAsync();

        var signal = new OwnerLockObserver();
        await using var writer = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString, signal));
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var tx = await holder.Database.BeginTransactionAsync(budget.Token);
        owner.Slug = "renamed-while-locked";
        await holder.SaveChangesAsync(budget.Token);
        var reconcile = Service(h, writer, settings).ReconcileOwnerAsync(owner.Id, budget.Token);
        try
        {
            await signal.Entered.Task.WaitAsync(budget.Token);
            reconcile.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            await tx.CommitAsync(CancellationToken.None);
            await reconcile;
        }

        (await writer.StandingSpecialistCandidateStates.AnyAsync()).ShouldBeFalse();
        (await writer.Agents.AsNoTracking().SingleAsync(a => a.Id == owner.Id)).StandingSpecialistRole.ShouldBeNull();
    }

    private sealed class OwnerLockObserver : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("\"Agents\"", StringComparison.Ordinal))
                Entered.TrySetResult();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Test]
    public async Task Card0415_V13_declared_alternates_have_stable_separate_seats_without_inherited_profiles_or_qualification()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = "primary-" + Guid.NewGuid().ToString("N") };
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString, Delegation = settings });
        await using var scope = h.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await OwnerAsync(h, db, settings);
        var routing = new StandingSpecialistRoutingService(new StandingSpecialistRoutingStore(db),
            new EfUnitOfWork(db), new EfSetBasedWriter(db), Options.Create(settings), TimeProvider.System, h.EventBus, NullLogger<StandingSpecialistRoutingService>.Instance);
        var saved = await routing.PutAsync(owner.Id, new(null, true,
            [new(AgentKind.ClaudeCode, AgentModelLevel.Low), new(AgentKind.ClaudeCode, AgentModelLevel.Medium), new(AgentKind.Codex, AgentModelLevel.Low)]), CancellationToken.None);
        var service = Service(h, db, settings);
        await service.ReconcileOwnerAsync(owner.Id, CancellationToken.None);
        db.ChangeTracker.Clear();
        var alternate = await db.Agents.SingleAsync(a => a.StandingSpecialistOwnerId == owner.Id && a.Id != owner.Id);
        var candidate = await db.StandingSpecialistCandidateStates.SingleAsync(c => c.PhysicalAgentId == alternate.Id);
        alternate.AlwaysOn.ShouldBeTrue();
        alternate.IsPoolDelegate.ShouldBeFalse();
        alternate.TuiProfileId.ShouldBeNull();
        AgentLaunchEnv.Parse(alternate.LaunchEnvJson).ShouldBeEmpty();
        alternate.BoardId.ShouldBeNull();
        alternate.RemoteControlEnabled.ShouldBeFalse();
        alternate.WorkingDirectory.ShouldNotBe(owner.WorkingDirectory);
        candidate.Status.ShouldBe(StandingSpecialistCandidateStatus.DeclaredButUnprovisioned);
        candidate.UnprovisionedAt.ShouldNotBeNull();
        candidate.QualifiedAt.ShouldBeNull();
        (await StandingSpecialistSeatPolicy.StartRefusalAsync(db, alternate, settings, true, CancellationToken.None))!.ShouldContain("no certified");
        var codex = await db.StandingSpecialistCandidateStates.SingleAsync(c => c.AgentKind == AgentKind.Codex);
        codex.Status.ShouldBe(StandingSpecialistCandidateStatus.PendingDependency);
        codex.PhysicalAgentId.ShouldBeNull();
        await routing.PutAsync(owner.Id, new(saved.ConcurrencyToken, true,
            [new(AgentKind.ClaudeCode, AgentModelLevel.Low), new(AgentKind.Codex, AgentModelLevel.Low), new(AgentKind.ClaudeCode, AgentModelLevel.Medium)]), CancellationToken.None);
        await service.ReconcileOwnerAsync(owner.Id, CancellationToken.None);
        (await db.Agents.CountAsync(a => a.StandingSpecialistOwnerId == owner.Id)).ShouldBe(2);
        (await db.StandingSpecialistCandidateStates.AsNoTracking().SingleAsync(c => c.Id == candidate.Id)).PhysicalAgentId.ShouldBe(alternate.Id);
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments("feature")]
    [Arguments("routing")]
    [Arguments("suspended")]
    [Arguments("liveness")]
    public async Task Card0415_V22_start_intent_respects_current_owner_barriers(string barrier)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var settings = new DelegationSettings { CheckInterpreterAgentSlug = "primary-" + Guid.NewGuid().ToString("N") };
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString, Delegation = settings });
        await using var scope = h.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await OwnerAsync(h, db, settings);
        (await StandingSpecialistSeatPolicy.StartRefusalAsync(db, owner, settings, true, CancellationToken.None)).ShouldBeNull();
        if (barrier == "feature") settings.CheckInterpreterEnabled = false;
        else if (barrier == "routing") db.StandingSpecialistRoutings.Add(new() { Id = Guid.NewGuid(), AgentId = owner.Id, Enabled = false });
        else db.AgentSupervisionStates.Add(new() { AgentId = owner.Id,
            Suspended = barrier == "suspended", LivenessLatchedAt = barrier == "liveness" ? DateTime.UtcNow : null });
        await db.SaveChangesAsync();
        (await StandingSpecialistSeatPolicy.StartRefusalAsync(db, owner, settings, true, CancellationToken.None)).ShouldNotBeNull();
        h.Adapter.Inputs.ShouldBeEmpty();
    }

    [Test]
    public void Card0415_V02_typed_Check_floor_contains_no_workspace_reading_ritual()
    {
        var owner = new Agent { Id = Guid.NewGuid(), Name = "renamed interpreter", StandingSpecialistRole = AgentTaskRole.Check };
        owner.StandingSpecialistOwnerId = owner.Id;
        var floor = AgentWorkspaceProvisioner.Render(owner, Path.GetTempPath());
        floor.ShouldContain(CheckInterpretation.Contract);
        floor.ShouldNotContain("AGENTS.md");
        floor.ShouldNotContain("Read before");
    }
}
