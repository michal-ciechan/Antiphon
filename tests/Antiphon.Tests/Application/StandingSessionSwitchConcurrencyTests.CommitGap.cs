using System.Data.Common;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class StandingSessionSwitchConcurrencyTests
{
    [Test]
    public async Task Supervisor_resuming_same_conversation_conflicts_with_preflighted_prompt_retry()
    {
        const string prompt = "Retry the standing work after supervision.\nKeep the complete second line.";
        var retryInPreflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var supervisorAdapter = new FakeAgentProtocolAdapter();
        var retryAdapter = new FakeAgentProtocolAdapter().WithClaudeDialogObservation();
        await using var f = new StandingRecoveryFixture(services =>
        {
            services.AddScoped<AgentSupervisorService>();
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddScoped<IAlertStore, AlertStore>();
            services.AddScoped<IAlertService, AlertService>();
            services.AddScoped<IAlertRouter, NullAlertRouter>();
        }, supervisorAdapter, retryAdapter);
        f.Harness.Provider.GetRequiredService<IOptions<AgentSessionSettings>>().Value.BootProbeEnabled = false;
        await f.SeedAsync();
        var runtime = f.Harness.Provider.GetRequiredService<AgentSessionRuntime>();
        supervisorAdapter.RegisterOnStart = runtime;
        retryAdapter.RegisterOnStart = runtime;
        retryAdapter.OnSubmitted = async body =>
        {
            await BridgeQueueHarness.InsertEntryAsync(f.B.Id, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow);
            await BridgeQueueHarness.InsertEntryAsync(f.B.Id, TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };

        await using var db = f.Db();
        await db.Agents.Where(a => a.Id == f.Agent.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.AlwaysOn, true));
        db.AgentSupervisionStates.Add(new AgentSupervisionState
        {
            AgentId = f.Agent.Id,
            NextRestartAt = DateTime.UtcNow.AddMinutes(-1),
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var original = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
        original.Status.ShouldBe(SessionStatus.Stopped);

        var runnerListCalls = 0;
        f.Harness.Runner.ListOverride = async ct =>
        {
            if (Interlocked.Increment(ref runnerListCalls) == 1)
            {
                retryInPreflight.TrySetResult();
                await releaseRetry.Task.WaitAsync(ct);
            }
            return [];
        };

        var request = new StartAgentRequest(Prompt: prompt);
        var retry = f.StartAsync(request);
        try
        {
            await retryInPreflight.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using (var scope = f.Harness.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().TickAsync(default);
            await f.IdleAsync();
            var winner = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
            winner.StartedAt.ShouldBeGreaterThan(original.StartedAt);
            winner.Status.ShouldBe(SessionStatus.Running);
            supervisorAdapter.StartedSessionId.ShouldBe(f.B.Id);
            supervisorAdapter.StartedArgs.ShouldContain("--resume");

            releaseRetry.TrySetResult();
            var conflict = await Should.ThrowAsync<ConflictException>(retry);
            conflict.StatusCode.ShouldBe(409);
            conflict.Code.ShouldBe("standing_resume_current_active");
            (await f.StartAsync(new(Prompt: "This Start initially observes a live session.")))
                .PersistentSessionId.ShouldBe(f.B.Id.ToString("D"));

            var afterRefusal = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
            afterRefusal.StartedAt.ShouldBe(winner.StartedAt);
            afterRefusal.Status.ShouldBe(SessionStatus.Running);
            supervisorAdapter.SubmittedBodies.ShouldBeEmpty();
            retryAdapter.Started.ShouldBeFalse();
            (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == f.B.Id)).ShouldBeFalse();

            await using (var scope = f.Harness.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentControlService>().StopAsync(f.Agent.Id, default);
            (await f.StartAsync(request)).PersistentSessionId.ShouldBe(f.B.Id.ToString("D"));
            await f.IdleAsync();
            retryAdapter.StartedAcceptedGeneration!.Value.ShouldBeGreaterThan(winner.StartedAt);
            (await db.TranscriptEntries.Where(t => t.AgentSessionId == f.B.Id && t.Kind == TranscriptKinds.UserPrompt)
                .Select(t => t.Text).ToListAsync()).ShouldBe([prompt]);
        }
        finally
        {
            releaseRetry.TrySetResult();
            try { await retry; } catch (ConflictException) { }
            await f.IdleAsync();
        }
    }

    [Test]
    public async Task Recovery_in_the_commit_to_worker_gap_cannot_drop_the_accepted_prompt()
    {
        const string prompt = "Retry the standing launch.\nKeep the complete second line.";
        var gate = new FreshCommitGate();
        var adapter = new FakeAgentProtocolAdapter().WithClaudeDialogObservation();
        await using var f = new StandingRecoveryFixture(
            s => s.AddDbContext<AppDbContext>(b => b.AddInterceptors(gate)), adapter);
        await f.SeedAsync();
        gate.AgentId = f.Agent.Id;
        adapter.RegisterOnStart = f.Harness.Provider.GetRequiredService<AgentSessionRuntime>();
        adapter.OnSubmitted = async body =>
        {
            var sessionId = adapter.StartedSessionId!.Value;
            await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow);
            await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };

        var start = f.StartAsync(new(Fresh: true, Prompt: prompt));
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using var db = f.Db();
            var id = Guid.Parse((await db.Agents.FindAsync(f.Agent.Id))!.PersistentSessionId!);
            var accepted = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id);
            accepted.Status.ShouldBe(SessionStatus.Starting);

            f.Harness.LaunchQueue.ResumeInterrupted(id, f.Agent.Id);
            await f.IdleAsync();
            f.Harness.LaunchQueue.OwnsGeneration(id, accepted.StartedAt)
                .ShouldBeTrue("the accepted generation must still own its prompt after recovery tries to claim it");

            gate.Release.TrySetResult();
            (await start).PersistentSessionId.ShouldBe(id.ToString("D"));
            await f.IdleAsync();
            adapter.StartedAcceptedGeneration.ShouldBe(accepted.StartedAt);
            (await db.TranscriptEntries.Where(t => t.AgentSessionId == id && t.Kind == TranscriptKinds.UserPrompt)
                .Select(t => t.Text).ToListAsync()).ShouldBe([prompt]);
        }
        finally
        {
            gate.Release.TrySetResult();
            await start;
            await f.IdleAsync();
        }
    }

    [Test]
    public async Task Recovery_ownership_after_admission_refuses_the_prompt_before_accepting_a_generation()
    {
        var adapter = new FakeAgentProtocolAdapter();
        var gate = new ClaimBeforeInteractiveCommit();
        await using var f = new StandingRecoveryFixture(
            s => s.AddDbContext<AppDbContext>(b => b.AddInterceptors(gate)), adapter);
        await f.SeedAsync();
        gate.Claim = () => f.Harness.LaunchQueue.TryRegister(f.B.Id).ShouldBeTrue();
        var request = new StartAgentRequest(Prompt: "Retry this work.\nKeep the complete second line.");
        try
        {
            var conflict = await Should.ThrowAsync<ConflictException>(() => f.StartAsync(request));
            conflict.Code.ShouldBe("standing_start_cleanup_pending");
            await using var db = f.Db();
            var stopped = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
            stopped.Status.ShouldBe(SessionStatus.Stopped);
            stopped.StartedAt.ShouldBe(f.B.StartedAt, TimeSpan.FromMilliseconds(1));
            adapter.Started.ShouldBeFalse();
        }
        finally
        {
            gate.Claim = null;
            f.Harness.LaunchQueue.Unregister(f.B.Id);
        }

        await f.StartAsync(request);
        await f.IdleAsync();
        adapter.Started.ShouldBeTrue();
    }

    [Test]
    public async Task Recovery_registered_during_reservation_refuses_start_and_preserves_the_complete_retry_prompt()
    {
        const string prompt = "Retry the standing launch after recovery.\nKeep the complete second line.";
        var adapter = new FakeAgentProtocolAdapter().WithClaudeDialogObservation();
        var boundary = new ReservationOwnershipBoundary();
        await using var f = new StandingRecoveryFixture(
            s => s.AddSingleton<LandDeliveryBoundary>(boundary), adapter);
        await f.SeedAsync();
        adapter.RegisterOnStart = f.Harness.Provider.GetRequiredService<AgentSessionRuntime>();
        adapter.OnSubmitted = async body =>
        {
            await BridgeQueueHarness.InsertEntryAsync(f.B.Id, TranscriptKinds.UserPrompt, body, timestamp: DateTime.UtcNow);
            await BridgeQueueHarness.InsertEntryAsync(f.B.Id, TranscriptKinds.TurnEnd, stopReason: "end_turn");
        };

        await using var db = f.Db();
        var original = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
        boundary.Claim = id =>
        {
            id.ShouldBe(f.B.Id);
            f.Harness.LaunchQueue.TryRegister(id).ShouldBeTrue();
        };
        var request = new StartAgentRequest(Prompt: prompt);
        try
        {
            var conflict = await Should.ThrowAsync<ConflictException>(() => f.StartAsync(request));
            conflict.StatusCode.ShouldBe(409);
            conflict.Code.ShouldBe("standing_start_cleanup_pending");
            f.Harness.LaunchQueue.Owns(f.B.Id).ShouldBeTrue();
            var stopped = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
            stopped.StartedAt.ShouldBe(original.StartedAt);
            stopped.Status.ShouldBe(SessionStatus.Stopped);
            adapter.Started.ShouldBeFalse();
            (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == f.B.Id)).ShouldBeFalse();
        }
        finally
        {
            f.Harness.LaunchQueue.Unregister(f.B.Id);
        }

        (await f.StartAsync(request)).PersistentSessionId.ShouldBe(f.B.Id.ToString("D"));
        await f.IdleAsync();
        var resumed = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.B.Id);
        resumed.StartedAt.ShouldBeGreaterThan(original.StartedAt);
        resumed.Status.ShouldBe(SessionStatus.Running);
        (await db.TranscriptEntries.Where(t => t.AgentSessionId == f.B.Id && t.Kind == TranscriptKinds.UserPrompt)
            .Select(t => t.Text).ToListAsync()).ShouldBe([prompt]);
    }

    private sealed class ReservationOwnershipBoundary : LandDeliveryBoundary
    {
        public Action<Guid>? Claim { get; set; }

        public override Task ReachedAsync(string boundary, Guid agentId, Guid sessionId, CancellationToken ct)
        {
            if (boundary == "standing-start-reservation-ownership" && Claim is { } claim)
            {
                Claim = null;
                claim(sessionId);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class ClaimBeforeInteractiveCommit : SaveChangesInterceptor
    {
        public Action? Claim { get; set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken ct = default)
        {
            if (data.Context!.Database.CurrentTransaction is not null
                && data.Context.ChangeTracker.Entries<AgentSession>().Any(e => e.Entity.Status == SessionStatus.Starting)
                && Claim is { } claim)
            {
                Claim = null;
                claim();
            }
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task Delayed_fresh_enqueue_cannot_launch_over_a_later_resumed_generation()
    {
        var gate = new FreshCommitGate();
        var resumed = new FakeAgentProtocolAdapter();
        var obsolete = new FakeAgentProtocolAdapter();
        await using var f = new StandingRecoveryFixture(
            s => s.AddDbContext<AppDbContext>(b => b.AddInterceptors(gate)), resumed, obsolete);
        await f.SeedAsync();
        gate.AgentId = f.Agent.Id;
        var fresh = f.StartAsync(new(Fresh: true));
        Task<AgentDetailDto>? laterResume = null;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Guid selected;
            DateTime freshGeneration;
            await using (var db = f.Db())
            {
                selected = Guid.Parse((await db.Agents.FindAsync(f.Agent.Id))!.PersistentSessionId!);
                freshGeneration = (await db.AgentSessions.FindAsync(selected))!.StartedAt;
            }
            f.Harness.LaunchQueue.Owns(selected).ShouldBeFalse();
            // The retained review reproducer gated this exact commit-to-enqueue gap.
            // Fresh must now hold C's queue lock, so Stop can revoke it but a later
            // resume cannot advance C's generation until enqueue has taken ownership.
            await using (var scope = f.Harness.Provider.CreateAsyncScope())
            {
                var queueLock = scope.ServiceProvider.GetRequiredService<SessionMessageQueueService>().GetLock(selected);
                var acquired = await queueLock.WaitAsync(0);
                if (acquired) queueLock.Release();
                acquired.ShouldBeFalse("Fresh must protect its new target across commit-to-enqueue");
            }
            await using (var scope = f.Harness.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentControlService>().StopAsync(f.Agent.Id, default);
            var resumePreflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Harness.Runner.ListOverride = ct =>
            {
                resumePreflight.TrySetResult();
                return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
            };
            laterResume = f.StartAsync(new(ResumeSessionId: selected));
            await resumePreflight.Task.WaitAsync(TimeSpan.FromSeconds(15));
            laterResume.IsCompleted.ShouldBeFalse("resume must wait for the Fresh reservation's target lock");
            gate.Release.TrySetResult();
            await fresh;
            await laterResume.WaitAsync(TimeSpan.FromSeconds(15));
            await f.IdleAsync();
            // A request finding queue ownership may return the existing stopped row.
            // Once the revoked worker settles, the next Start must resume it normally.
            await f.StartAsync(new(ResumeSessionId: selected));
            await f.IdleAsync();
            resumed.Started.ShouldBeTrue();
            resumed.StartedArgs.ShouldContain("--resume");
            // Independently exercise the immutable queued generation: even if obsolete
            // work is delivered after the winner settles, it cannot borrow that generation.
            f.Harness.LaunchQueue.EnqueueInteractiveSession(selected, f.Agent.Id, freshGeneration,
                new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "fake", [],
                    new Dictionary<string, string>(), f.Root, 120, 30), null,
                initialPrompt: "obsolete fresh prompt must not be delivered");
            await f.IdleAsync();
            obsolete.Started.ShouldBeFalse("the original Fresh reservation was superseded by Stop and a later resume");
            obsolete.Killed.ShouldBeFalse();
            obsolete.Disposed.ShouldBeFalse();
            await using var verify = f.Db();
            var winner = (await verify.AgentSessions.FindAsync(selected))!;
            winner.StartedAt.ShouldBeGreaterThan(freshGeneration);
            winner.Status.ShouldBe(SessionStatus.Running);
            winner.InteractiveLaunchCompletedAt.ShouldNotBeNull();
            winner.FailureReason.ShouldBeNull();
            winner.RestartFailureKind.ShouldBeNull();
            (await verify.Agents.FindAsync(f.Agent.Id))!.Status.ShouldBe(AgentStatus.Running);
            (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == selected)).ShouldBe(0);
        }
        finally
        {
            gate.Release.TrySetResult();
            await fresh;
            if (laterResume is not null) await laterResume.WaitAsync(TimeSpan.FromSeconds(15));
            await f.IdleAsync();
        }
    }

    private sealed class FreshCommitGate : DbTransactionInterceptor
    {
        public Guid AgentId { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hits;
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data,
            CancellationToken ct = default)
        {
            if (AgentId != Guid.Empty && data.Context!.ChangeTracker.Entries<AgentIncident>().Any(e =>
                    e.Entity.AgentId == AgentId && e.Entity.Kind == AgentIncidentKind.StandingFreshSelected)
                && Interlocked.CompareExchange(ref _hits, 1, 0) == 0)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
        }
    }
}
