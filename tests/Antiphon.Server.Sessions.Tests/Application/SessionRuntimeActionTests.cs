using System.Collections.Concurrent;
using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<SessionRuntimeActionLoadLimit>]
public class SessionRuntimeActionTests
{
    [Test]
    [Arguments("batch-fail")]
    [Arguments("fallback-fail")]
    [Arguments("safe-stub")]
    [Arguments("replay-after-ack")]
    [Arguments("commit-wake-gap")]
    [Arguments("cancel-before-commit")]
    [Arguments("cancel-after-commit")]
    public async Task C1259_commit_and_effect_admission_are_atomic(string variant)
    {
        using var cancel = new CancellationTokenSource();
        var fault = new CommitFault(variant, cancel);
        var receiver = new Receiver();
        await using var f = await SessionStateTestFixture.CreateAsync(fault, configure: s => s.AddSingleton<IEventBus>(receiver));
        var entry = f.Event(1, "ToolResult", text: "original payload", uuid: "target");
        if (variant == "safe-stub") entry = entry with { ToolName = new string('x', 201), ToolInput = "distinct lost input" };
        if (variant == "cancel-before-commit")
        {
            using var lease = await f.Store.BeginWriteAsync(f.SessionId, default);
            var ingest = f.Runtime.PersistTranscriptAsync(f.SessionId, [entry], cancel.Token);
            await cancel.CancelAsync();
            try { await ingest; } catch (OperationCanceledException) { }
        }
        else
        {
            var entries = variant == "fallback-fail"
                ? new[] { f.Event(1, "ToolResult", text: "first", uuid: "first"), entry with { Sequence = 2 }, f.Event(3, "ToolResult", text: "third", uuid: "third") }
                : variant == "safe-stub" ? new[] { entry, f.Event(2, "CompactBoundary", text: "Context compacted (manual)", uuid: "manual-stub")
                    with { ToolName = new string('y', 201) } }
                : new[] { entry };
            try { await f.Runtime.PersistTranscriptAsync(f.SessionId, entries, cancel.Token); }
            catch (OperationCanceledException) when (variant == "cancel-after-commit") { }
        }
        await using (var db = f.Db())
        {
            var rows = await db.TranscriptEntries.OrderBy(t => t.Sequence).ToListAsync();
            var actions = await db.SessionRuntimeActions.OrderBy(a => a.Sequence).ToListAsync();
            actions.Select(a => a.TranscriptEntryId).ShouldBe(rows.Select(t => (Guid?)t.Id));
            actions.Select(a => a.Sequence).ShouldBe(rows.Select(t => t.Sequence));
            if (variant is "batch-fail" or "cancel-before-commit")
            { rows.ShouldBeEmpty(); actions.ShouldBeEmpty(); }
            else if (variant == "fallback-fail")
                rows.Select(t => t.Uuid).ShouldBe(["first", "third"]);
            else
            {
                if (variant == "safe-stub")
                {
                    rows.Count.ShouldBe(2); actions.Count.ShouldBe(2);
                    rows[0].Text.ShouldBe("[transcript text not persistable: 22001]");
                    rows[0].ToolInput.ShouldBeNull(); actions[0].UiProjectionDelta.ShouldNotBeEmpty();
                }
                else { rows.ShouldHaveSingleItem(); actions.ShouldHaveSingleItem(); }
            }
        }
        receiver.Payloads.ShouldBeEmpty("admission cannot run an external effect");
        if (variant == "safe-stub")
        {
            await using (var db = f.Db())
            {
                db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = f.SessionId,
                    Sequence = 1, CreatedAt = DateTime.UtcNow, Body = "wait for authoritative idle", Status = QueuedMessageStatus.Pending });
                await db.SaveChangesAsync();
            }
            await Actions(f).DrainPageAsync(f.SessionId, default);
            await using var verify = f.Db();
            var remaining = await verify.SessionRuntimeActions.ToListAsync();
            remaining.Count.ShouldBe(1, "a safe stub must retain the original manual compaction's narrow queue obligation");
            remaining[0].Sequence.ShouldBe(2); remaining[0].Phase.ShouldBe(8);
            (await verify.SessionQueuedMessages.SingleAsync()).DeliveryAttempts.ShouldBe(0,
                "the stored stub still owns working state; source intent cannot authorize input");
        }
        if (variant is "batch-fail" or "fallback-fail" or "cancel-after-commit") fault.Hits.ShouldBeGreaterThan(0);
        if (variant == "cancel-after-commit")
            (await f.Store.ReadAsync(f.SessionId, default)).Count.ShouldBe(1);
        if (variant == "cancel-before-commit")
        {
            using var saveCancel = new CancellationTokenSource();
            var saveFault = new CancelAtInsert(saveCancel);
            await using var saving = await SessionStateTestFixture.CreateAsync(saveFault);
            try { await saving.Runtime.PersistTranscriptAsync(saving.SessionId,
                [saving.Event(1, "ToolResult", text: "must roll back", uuid: "cancel-save")], saveCancel.Token); }
            catch (OperationCanceledException) { }
            saveFault.Hits.ShouldBeGreaterThan(0, "the cancellation must reach actual database I/O");
            saveFault.Cancellable.ShouldBeTrue("the storage command must observe its caller's cancellation");
            (await saving.RowsAsync()).ShouldBeEmpty();
            await using var verifySave = saving.Db();
            (await verifySave.SessionRuntimeActions.CountAsync()).ShouldBe(0);
            Console.WriteLine("V-3 actual-save cancellation: reached command; zero rows/actions");
        }
        if (variant == "replay-after-ack")
        {
            await using (var db = f.Db())
                await db.SessionRuntimeActions.ExecuteUpdateAsync(u => u.SetProperty(a => a.Phase, 3));
            await f.Runtime.PersistTranscriptAsync(f.SessionId, [entry]);
            await using (var db = f.Db())
            { (await db.SessionRuntimeActions.SingleAsync()).Phase.ShouldBe(3); }
            await Actions(f).DrainPageAsync(f.SessionId, default);
            await f.Runtime.PersistTranscriptAsync(f.SessionId, [entry]);
            await using var verify = f.Db();
            (await verify.SessionRuntimeActions.CountAsync()).ShouldBe(0);
            (await verify.TranscriptEntries.CountAsync()).ShouldBe(1);
            var original = new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = f.SessionId,
                Sequence = 1, TriggerKind = "status", Phase = 3, CreatedAt = DateTime.UtcNow, DueAt = DateTime.UtcNow };
            verify.SessionRuntimeActions.Add(original); await verify.SaveChangesAsync();
            await using var duplicate = f.Db();
            duplicate.SessionRuntimeActions.Add(new SessionRuntimeAction { Id = Guid.NewGuid(), AgentSessionId = f.SessionId,
                Sequence = 1, TriggerKind = "status", Phase = 0, CreatedAt = DateTime.UtcNow, DueAt = DateTime.UtcNow });
            var conflict = await Should.ThrowAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
            conflict.InnerException.ShouldBeOfType<PostgresException>().SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
            (await verify.SessionRuntimeActions.AsNoTracking().SingleAsync()).Phase.ShouldBe(3);
            Console.WriteLine("V-3 migrated unique key: duplicate rejected; existing phase remains 3");
        }
        if (variant == "commit-wake-gap")
        {
            await using var restarted = f.NewContainer();
            await RunUntilAsync(restarted, async () =>
            { await using var db = f.Db(); return !await db.SessionRuntimeActions.AnyAsync(); });
            receiver.Payloads.ShouldHaveSingleItem();
            Text(receiver.Payloads.Single()).ShouldBe("original payload");
        }
    }

    [Test]
    [Arguments("mixed-stream-pulls")]
    [Arguments("same-api-siblings")]
    [Arguments("synthetic-race")]
    [Arguments("missing-store")]
    [Arguments("queue-lock-catchup")]
    public async Task C1259_stream_pull_and_replay_preserve_order(string variant)
    {
        var runner = new ScriptedSessionRunnerClient();
        var writes = new WriterProbe();
        await using var f = await SessionStateTestFixture.CreateAsync(writes, configure: s => s.AddSingleton<ISessionRunnerClient>(runner));
        var entries = new[] { f.Event(1, "UserPrompt", text: "prompt", uuid: "shared"),
            f.Event(1, "AssistantText", text: "answer", uuid: "shared"),
            f.Event(1, "TurnEnd", uuid: "shared") with { StopReason = "end_turn" } };
        if (variant == "missing-store")
        {
            var runtime = new AgentSessionRuntime(runner, new MockEventBus(),
                Microsoft.Extensions.Options.Options.Create(new Antiphon.Server.Application.Settings.AgentSessionSettings()),
                f.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<AgentSessionRuntime>.Instance);
            await runtime.ObserveTranscriptAsync(entries[0], default);
            (await f.RowsAsync()).ShouldBeEmpty();
            await using var db = f.Db(); (await db.SessionRuntimeActions.CountAsync()).ShouldBe(0);
            runtime.TryGetTranscriptPersistFailure(f.SessionId, out _).ShouldBeTrue();
            return;
        }
        if (variant == "same-api-siblings")
        {
            var api = Guid.NewGuid().ToString();
            entries = [entries[0], entries[1] with { ApiCallId = api }, entries[2] with { ApiCallId = api },
                entries[2] with { Uuid = "second-end", ApiCallId = api }];
            await f.Runtime.PersistTranscriptAsync(f.SessionId, entries);
            await using var db = f.Db();
            (await db.SessionRuntimeActions.CountAsync(a => a.TurnBoundary)).ShouldBe(1);
        }
        else if (variant == "queue-lock-catchup")
        {
            runner.SetTranscript(new(f.SessionId, entries, 1));
            var gate = f.Services.GetRequiredService<SessionMessageQueueService>().GetLock(f.SessionId);
            await gate.WaitAsync();
            var sync = f.Runtime.SyncTranscriptAsync(f.SessionId, default);
            try
            {
                await AwaitReadyAsync(sync, "The catch-up sync");
                sync.IsCompletedSuccessfully.ShouldBeTrue("catch-up returns while the queue lock is still held");
                gate.CurrentCount.ShouldBe(0);
            }
            finally { gate.Release(); }
            await using (var held = f.Db())
                (await held.SessionRuntimeActions.CountAsync(a => a.TriggerKind == "catchup")).ShouldBe(1);
            await Actions(f).DrainPageAsync(f.SessionId, default);
            await using var routed = f.Db();
            (await routed.SessionRuntimeActions.CountAsync(a => a.TriggerKind == "catchup")).ShouldBe(0,
                "catch-up debt routes once the queue lock is released");
            (await routed.TranscriptEntries.CountAsync(t => t.AgentSessionId == f.SessionId)).ShouldBe(entries.Length);
            Console.WriteLine("V-4 queue-lock catch-up: returned under the lock; debt routed");
            return;
        }
        else if (variant == "synthetic-race")
        {
            await f.Runtime.PersistTranscriptAsync(f.SessionId, [entries[0]]);
            writes.Armed = true;
            var boundary = f.Runtime.WriteRestartBoundaryIfInterruptedAsync(f.SessionId, default);
            await AwaitReadyAsync(writes.Entered.Task, "The restart-boundary write");
            var live = f.Runtime.PersistTranscriptAsync(f.SessionId, [entries[1] with { Uuid = "live" }]);
            var pull = f.Runtime.SyncTranscriptAsync(f.SessionId, default);
            var secondPull = f.Runtime.SyncTranscriptAsync(f.SessionId, default);
            try
            {
                writes.Peak.ShouldBe(1, "the restart boundary shares the session writer with live ingestion");
                boundary.IsCompleted.ShouldBeFalse();
                live.IsCompleted.ShouldBeFalse();
            }
            finally { writes.Release.TrySetResult(); await Task.WhenAll(boundary, live, pull, secondPull); }
            var rows = await f.RowsAsync();
            rows.Select(t => t.Sequence).ShouldBe([1L, 2L, 3L]);
            rows.Count(t => t.Kind == "SessionRestartBoundary").ShouldBe(1);
            rows.Count(t => t.Uuid == "live").ShouldBe(1);
            await using var db = f.Db();
            var actions = await db.SessionRuntimeActions.Where(a => a.AgentSessionId == f.SessionId).ToListAsync();
            actions.Count(a => a.TriggerKind != "catchup").ShouldBe(3);
            actions.Count(a => a.TriggerKind == "catchup").ShouldBe(1, "an overlapping pull admitted catch-up debt beside the boundary");
            Console.WriteLine("V-4 synthetic-race: one writer across the boundary, the live persist and two pulls");
            return;
        }
        else
        {
            runner.SetTranscript(new(f.SessionId, entries, 1));
            writes.Armed = true;
            var ingest = f.Runtime.PersistTranscriptAsync(f.SessionId, entries);
            await AwaitReadyAsync(writes.Entered.Task, "The transcript write");
            var pull = f.Runtime.SyncTranscriptAsync(f.SessionId, default);
            var secondPull = f.Runtime.SyncTranscriptAsync(f.SessionId, default);
            try
            {
                await f.Runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: "other session advances") with { SessionId = f.OtherId }, default);
                await using var before = f.Db();
                (await before.TranscriptEntries.CountAsync(t => t.AgentSessionId == f.OtherId)).ShouldBe(1);
                ingest.IsCompleted.ShouldBeFalse();
                writes.Peak.ShouldBe(1, "overlapping stream/snapshot writes share the actual mutation lease");
            }
            finally { writes.Release.TrySetResult(); await Task.WhenAll(ingest, pull, secondPull); }
        }
        await f.Runtime.PersistTranscriptAsync(f.SessionId, entries);
        var saved = await f.RowsAsync();
        saved.Select(t => (t.Uuid, t.Kind)).ShouldBe(entries.Select(t => (t.Uuid, t.Kind)));
        saved.Select(t => t.Sequence).ShouldBe(Enumerable.Range(1, entries.Length).Select(i => (long)i));
        await using var verify = f.Db();
        (await verify.SessionRuntimeActions.CountAsync(a => a.AgentSessionId == f.SessionId && a.TriggerKind == "transcript")).ShouldBe(entries.Length);
        writes.Peak.ShouldBe(1);
    }

    [Test]
    [Arguments("production-capacity")]
    [Arguments("duplicate-owner")]
    [Arguments("overflow")]
    [Arguments("backstop")]
    [Arguments("poison-page")]
    public async Task C1259_saturation_keeps_ingestion_live_and_recovers_overflow(string variant)
    {
        if (variant == "poison-page") await VerifyHostedExecutionPageYieldAsync();
        var receiver = new Receiver();
        var clock = DatabaseClock();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, configure: s => s.AddSingleton<IEventBus>(receiver));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new ConcurrentDictionary<Guid, int>();
        var holding = new HashSet<Guid>();
        var blockCount = variant == "duplicate-owner" ? 1 : 4;
        var extras = variant is "production-capacity" or "overflow" or "poison-page" ? 130 : 1;
        var ids = Enumerable.Range(0, blockCount + extras).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = f.Db())
        {
            foreach (var id in ids) db.AgentSessions.Add(new AgentSession { Id = id, DefinitionName = "action-capacity",
                Cwd = Path.GetTempPath(), Status = SessionStatus.Running, CreatedAt = clock.GetUtcNow().UtcDateTime,
                StartedAt = clock.GetUtcNow().UtcDateTime, LastSeenAt = clock.GetUtcNow().UtcDateTime });
            await db.SaveChangesAsync();
        }
        foreach (var id in ids.Take(blockCount)) holding.Add(id);
        receiver.BeforeReceive = async (payload, ct) =>
        {
            var id = (Guid)payload.GetType().GetProperty("sessionId")!.GetValue(payload)!;
            if (variant == "poison-page" && id == ids[0]) throw new IOException("poison session");
            if (holding.Contains(id) && variant is not "poison-page" and not "backstop")
            { entered.AddOrUpdate(id, 1, (_, count) => count + 1); await release.Task.WaitAsync(ct); }
        };
        await using var restarted = f.NewContainer();
        var coordinator = restarted.GetRequiredService<SessionRuntimeActionCoordinator>();
        using var worker = new SessionRuntimeActionHostedService(coordinator);
        await worker.StartAsync(default);
        try
        {
            foreach (var id in ids.Take(blockCount))
                await restarted.GetRequiredService<AgentSessionRuntime>().ObserveTranscriptAsync(f.Event(1, "ToolResult", text: id.ToString()) with { SessionId = id }, default);
            if (variant is not "poison-page" and not "backstop")
            {
                await UntilAsync(() => Task.FromResult(entered.Count == blockCount));
                if (variant == "production-capacity")
                    entered.Count.ShouldBe(4, "four owners occupy the worker cohort");
            }
            if (variant == "duplicate-owner")
            {
                for (var i = 0; i < 100; i++) coordinator.Hint(ids[0]);
            }
            foreach (var id in ids.Skip(blockCount))
            {
                var runtime = variant == "backstop" ? f.Runtime : restarted.GetRequiredService<AgentSessionRuntime>();
                await runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: id.ToString()) with { SessionId = id }, default);
            }
            await using (var db = f.Db())
                (await db.TranscriptEntries.CountAsync(t => ids.Contains(t.AgentSessionId))).ShouldBe(ids.Length);
            if (variant == "duplicate-owner")
            {
                await UntilAsync(() => Task.FromResult(receiver.Payloads.Any(p => Text(p) == ids[^1].ToString())));
                entered[ids[0]].ShouldBe(1);
            }
            release.TrySetResult();
            if (variant == "overflow")
                Console.WriteLine("V-8 overflow: no one-second backstop advance");
            else
                clock.Advance(TimeSpan.FromSeconds(1));
            await UntilAsync(async () =>
            {
                await using var db = f.Db();
                return !await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId != ids[0] || variant != "poison-page");
            });
            receiver.Payloads.Select(Text).Distinct().Count().ShouldBe(ids.Length - (variant == "poison-page" ? 1 : 0));
            if (variant == "poison-page")
            {
                await using var db = f.Db();
                var poison = await db.SessionRuntimeActions.SingleAsync();
                poison.AgentSessionId.ShouldBe(ids[0]); poison.Attempts.ShouldBeGreaterThan(0); poison.Phase.ShouldBe(0);
                Console.WriteLine("V-8 poison-page: the poisoned session stayed owed while the other owners completed");
            }
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Test]
    public async Task C1259_stop_joins_a_worker_cancelled_before_execution()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var coordinator = new SessionRuntimeActionCoordinator(services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<SessionRuntimeActionCoordinator>.Instance);
        using var worker = new SessionRuntimeActionHostedService(coordinator);

        // Cancelling startup before scheduling gives the same task state as stopping
        // while BackgroundService's queued execution is still waiting for a thread.
        await worker.StartAsync(new CancellationToken(canceled: true));
        worker.ExecuteTask!.IsCanceled.ShouldBeTrue();
        await worker.StopAsync(default);
    }

    [Test]
    public async Task C1259_stop_rethrows_a_worker_fault()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var coordinator = new SessionRuntimeActionCoordinator(services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<SessionRuntimeActionCoordinator>.Instance);
        using var stopping = new CancellationTokenSource();
        var running = coordinator.RunAsync(stopping.Token);
        try
        {
            using var worker = new SessionRuntimeActionHostedService(coordinator);
            await worker.StartAsync(default);

            var workerFault = await Should.ThrowAsync<InvalidOperationException>(() => worker.ExecuteTask!);
            workerFault.Message.ShouldBe("Action workers already running.");
            var stopFault = await Should.ThrowAsync<InvalidOperationException>(() => worker.StopAsync(default));
            stopFault.ShouldBeSameAs(workerFault);
        }
        finally
        {
            await stopping.CancelAsync();
            await running;
        }
    }

    [Test]
    [Arguments("before-wake")]
    [Arguments("during-confirm")]
    [Arguments("after-input")]
    [Arguments("after-effect-before-ack")]
    [Arguments("uncooperative-effect")]
    [Arguments("reconnect-cohort")]
    public async Task C1259_shutdown_joins_and_restart_reconciles_submission(string variant)
    {
        if (variant == "after-input")
        {
            await using var clone = await TestDbFixture.CreateIsolatedSchemaAsync();
            await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = clone.ConnectionString });
            await h.InsertTurnAsync("previous", "previous answer");
            var message = await h.SeedPendingMessageAsync("one complete queued body");
            var prior = h.Adapter.OnSubmitted!;
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseInput = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Adapter.OnSubmitted = async body => { await prior(body); submitted.TrySetResult(); await releaseInput.Task; };
            var coordinator = h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>();
            await coordinator.RequestAsync(h.SessionId, "status", default);
            using var worker = new SessionRuntimeActionHostedService(coordinator);
            await worker.StartAsync(default);
            Task? stop = null;
            try
            {
                await AwaitReadyAsync(submitted.Task, "The submitted input");
                stop = worker.StopAsync(default);
                stop.IsCompleted.ShouldBeFalse("the submitted input callback is still owned");
            }
            finally { releaseInput.TrySetResult(); if (stop is not null) await stop; else await worker.StopAsync(default); }
            h.Adapter.OnSubmitted = prior;
            // Retry the durable action; the existing complete prompt must prevent another body.
            await coordinator.DrainPageAsync(h.SessionId, default);
            h.Adapter.SubmittedBodies.ShouldBe(["one complete queued body"]);
            await using var db = h.CreateObserverContext();
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == message)).DeliveryVerdict
                .ShouldBeOneOf(DeliveryVerdict.Delivered, DeliveryVerdict.LateConfirmed);
            return;
        }
        var receiver = new Receiver();
        var fault = new AckFault { Armed = variant == "after-effect-before-ack" };
        var lifecycle = new LifecycleProbe();
        await using var f = await SessionStateTestFixture.CreateAsync(fault, configure: s =>
        {
            s.AddSingleton<IEventBus>(receiver);
            if (variant == "uncooperative-effect") lifecycle.Register(s);
        });
        var adapter = new Antiphon.Tests.Agents.FakeAgentProtocolAdapter();
        if (variant == "uncooperative-effect")
        {
            f.Runtime.Register(f.SessionId, adapter);
            await using var seat = f.Db();
            await seat.AgentSessions.Where(s => s.Id == f.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Running).SetProperty(s => s.RunnerId, LifecycleProbe.Seat)
                .SetProperty(s => s.RunnerStoreId, LifecycleProbe.SeatStore).SetProperty(s => s.RunnerCwd, LifecycleProbe.SeatCwd));
        }
        var entry = f.Event(1, variant == "during-confirm" ? "UserPrompt" : "ToolResult", text: "complete original body");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (variant == "uncooperative-effect") receiver.BeforeReceive = async (_, _) => { entered.TrySetResult(); await release.Task; };
        SemaphoreSlim? queueGate = null;
        if (variant == "during-confirm")
        {
            await using var db = f.Db();
            db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = f.SessionId,
                Sequence = 1, Status = QueuedMessageStatus.Sent, Origin = QueuedMessageOrigin.Delegation,
                ConversationKey = "refine:shutdown", Body = entry.Text!, CreatedAt = DateTime.UtcNow, SentAt = DateTime.UtcNow,
                LastDeliveryBaselineSequence = 0, DeliveryAttempts = 1 });
            await db.SaveChangesAsync();
            queueGate = f.Services.GetRequiredService<SessionMessageQueueService>().GetLock(f.SessionId);
            await queueGate.WaitAsync();
        }
        await f.Runtime.ObserveTranscriptAsync(entry, default);
        if (variant == "before-wake")
        {
            receiver.Payloads.ShouldBeEmpty();
            await using var cold = f.NewContainer();
            await RunUntilAsync(cold, async () => { await using var db = f.Db(); return !await db.SessionRuntimeActions.AnyAsync(); });
            receiver.Payloads.Select(Text).ShouldBe([entry.Text]); return;
        }
        using var first = new SessionRuntimeActionHostedService(Actions(f));
        await first.StartAsync(default);
        Task? stopping = null;
        try
        {
            if (variant == "uncooperative-effect")
            {
                await AwaitReadyAsync(entered.Task, "The uncooperative effect");
                var shutdownClock = new FakeTimeProvider();
                var shutdownBudget = TimeSpan.FromMilliseconds(1);
                using var deadline = new CancellationTokenSource(shutdownBudget, shutdownClock);
                shutdownClock.Advance(shutdownBudget);
                deadline.IsCancellationRequested.ShouldBeTrue();
                stopping = first.StopAsync(deadline.Token);
                stopping.IsCompleted.ShouldBeFalse("an expired host deadline cannot release the held effect");
                receiver.Payloads.ShouldBeEmpty();
                // CARD-1304 D-2: while Stop waits on the held effect, its owner and scope stay live.
                OwnerCount(Actions(f)).ShouldBe(1, "the held effect still owns its session");
                lifecycle.LiveScopes.ShouldBeGreaterThan(0, "the held effect's scope is not disposed before release");
                await lifecycle.AssertNoStopKillOrSeatReleaseAsync(f, adapter, "held");
                Console.WriteLine("V-9 uncooperative-effect held: owners=1 liveScopes=" + lifecycle.LiveScopes + " kill=0 seat-release=0");
            }
            else if (variant == "during-confirm")
            {
                await UntilAsync(async () => { await using var db = f.Db(); return await db.SessionRuntimeActions.AnyAsync(a => a.Phase == 2); });
                await first.StopAsync(default);
                await using var db = f.Db();
                (await db.SessionQueuedMessages.SingleAsync()).DeliveryVerdict.ShouldBeNull();
                (await db.SessionRuntimeActions.SingleAsync()).Phase.ShouldBe(2);
            }
            else if (variant == "after-effect-before-ack")
                await UntilAsync(async () => { await using var db = f.Db(); return await db.SessionRuntimeActions.AnyAsync(a => a.Attempts == 1); });
            else
                await UntilAsync(async () => { await using var db = f.Db(); return !await db.SessionRuntimeActions.AnyAsync(); });
        }
        finally
        {
            release.TrySetResult(); queueGate?.Release();
            if (stopping is not null) await stopping; else await first.StopAsync(default);
        }
        if (variant == "uncooperative-effect")
        {
            OwnerCount(Actions(f)).ShouldBe(0, "no owner remains after the joined stop");
            lifecycle.LiveScopes.ShouldBe(0, "every action scope was disposed by the joined stop");
            lifecycle.CreatedScopes.ShouldBeGreaterThan(0);
            await lifecycle.AssertNoStopKillOrSeatReleaseAsync(f, adapter, "joined");
            receiver.Payloads.Count.ShouldBe(1, "the released effect completed exactly once");
            Console.WriteLine("V-9 uncooperative-effect joined: owners=0 liveScopes=0 created=" + lifecycle.CreatedScopes + " kill=0 seat-release=0");
        }
        receiver.BeforeReceive = null;
        await using (var db = f.Db()) await db.SessionRuntimeActions.ExecuteUpdateAsync(u => u.SetProperty(a => a.DueAt, DateTime.UtcNow));
        await using var restarted = f.NewContainer();
        await RunUntilAsync(restarted, async () => { await using var db = f.Db(); return !await db.SessionRuntimeActions.AnyAsync(); });
        if (variant == "during-confirm")
        { await using var db = f.Db(); (await db.SessionQueuedMessages.SingleAsync()).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed); }
        else receiver.Payloads.ShouldNotBeEmpty();
        if (variant == "after-effect-before-ack") fault.Hits.ShouldBe(1);
        var beforeReplay = receiver.Payloads.Count;
        await restarted.GetRequiredService<AgentSessionRuntime>().ObserveTranscriptAsync(entry, default);
        await restarted.GetRequiredService<SessionRuntimeActionCoordinator>().DrainPageAsync(f.SessionId, default);
        receiver.Payloads.Count.ShouldBe(beforeReplay);
    }

    [Test]
    [Arguments("retry-clock")]
    [Arguments("phase-failure")]
    [Arguments("prune-candidate")]
    [Arguments("prune-race")]
    [Arguments("correlation-retention")]
    public async Task C1259_retry_and_retention_preserve_pending_turn(string variant)
    {
        var receiver = new Receiver();
        var clock = DatabaseClock();
        var attempts = 0;
        receiver.BeforeReceive = (_, _) =>
        { Interlocked.Increment(ref attempts); throw new IOException("receiver unavailable"); };
        var phaseFault = new AckFault { Armed = variant == "phase-failure", Phase = 2 };
        await using var f = await SessionStateTestFixture.CreateAsync(phaseFault, clock: clock, configure: s => s.AddSingleton<IEventBus>(receiver));
        // A prompt has a second phase with work after the UI; a tool result has none.
        await f.Runtime.ObserveTranscriptAsync(
            f.Event(1, variant == "phase-failure" ? "UserPrompt" : "ToolResult", text: "retained turn"), default);
        if (variant == "phase-failure")
        {
            await VerifyEveryPhaseEffectFailureAsync();
            await VerifyEveryPhaseAcknowledgementAsync();
            receiver.BeforeReceive = null;
            await Actions(f).DrainPageAsync(f.SessionId, default);
            await using (var db = f.Db())
            { var failed = await db.SessionRuntimeActions.SingleAsync(); failed.Phase.ShouldBe(2); failed.Attempts.ShouldBe(1); }
            phaseFault.Hits.ShouldBe(1); receiver.Payloads.Count.ShouldBe(1);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Actions(f).DrainPageAsync(f.SessionId, default);
            receiver.Payloads.Count.ShouldBe(1, "the acknowledged UI phase cannot run again after a later phase fails");
            await using var verify = f.Db(); (await verify.SessionRuntimeActions.CountAsync()).ShouldBe(0);
            return;
        }
        if (variant == "retry-clock")
        {
            await VerifyFourFailedOwnersAsync();
            foreach (var seconds in new[] { 1, 2, 4, 8, 16, 30, 30 })
            {
                var at = clock.GetUtcNow().UtcDateTime;
                await Actions(f).DrainPageAsync(f.SessionId, default);
                await using var db = f.Db(); var debt = await db.SessionRuntimeActions.SingleAsync();
                debt.DueAt.ShouldBe(at.AddSeconds(seconds)); debt.Phase.ShouldBe(0);
                var before = attempts;
                await Actions(f).DrainPageAsync(f.SessionId, default);
                attempts.ShouldBe(before, "not due yet");
                clock.Advance(TimeSpan.FromSeconds(seconds));
            }
            receiver.BeforeReceive = null;
            clock.Advance(TimeSpan.FromDays(100));
            await using (var overdue = f.Db())
                (await overdue.SessionRuntimeActions.CountAsync()).ShouldBe(1, "old unfinished work cannot expire");
            await Actions(f).DrainPageAsync(f.SessionId, default);
            receiver.Payloads.Select(Text).ShouldBe(["retained turn"]);
            await using var verify = f.Db(); (await verify.SessionRuntimeActions.CountAsync()).ShouldBe(0);
            return;
        }
        await using var retentionDb = f.Db();
        var old = clock.GetUtcNow().UtcDateTime.AddDays(-100);
        await retentionDb.AgentSessions.Where(s => s.Id == f.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped).SetProperty(s => s.LastSeenAt, old));
        await retentionDb.TranscriptEntries.ExecuteUpdateAsync(u => u.SetProperty(t => t.CreatedAt, old));
        var queueId = Guid.NewGuid();
        retentionDb.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = queueId, AgentSessionId = f.SessionId,
            Sequence = 1, Body = "source correlation", CreatedAt = old, Status = QueuedMessageStatus.Sent,
            Origin = variant == "correlation-retention" ? QueuedMessageOrigin.Channel : QueuedMessageOrigin.Ui,
            ReviewThreadId = variant == "correlation-retention" ? Guid.NewGuid() : null,
            ChannelReplySettledAt = variant == "correlation-retention" ? old : null });
        await retentionDb.SaveChangesAsync();
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(retentionDb, new EfUnitOfWork(retentionDb)), new EfUnitOfWork(retentionDb), Options.Create(new RetentionSettings()), audit,
            clock, NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(retentionDb), new EfUnitOfWork(retentionDb), new EfSetBasedWriter(retentionDb), audit), f.Store);
        (await retention.PruneTranscriptsAsync(default)).ShouldBe(0);
        (await retention.PruneQueuedMessagesAsync(default)).ShouldBe(0);
        (await retention.PruneSessionsAsync(default)).ShouldBe(0);
        Console.WriteLine("V-10 " + variant + ": transcript, queued-message and session prune ran as separate calls while debt existed");
        (await retentionDb.TranscriptEntries.CountAsync()).ShouldBe(1);
        (await retentionDb.SessionQueuedMessages.CountAsync()).ShouldBe(1);
        receiver.BeforeReceive = null;
        await Actions(f).DrainPageAsync(f.SessionId, default);
        if (variant == "prune-race")
        {
            var gate = new DeleteGate();
            await using var racingDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(retentionDb.Database.GetConnectionString()).AddInterceptors(gate).Options);
            var racing = new DataRetentionService(new DataRetentionStore(racingDb, new EfUnitOfWork(racingDb)), new EfUnitOfWork(racingDb), Options.Create(new RetentionSettings()), audit,
                clock, NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(racingDb), new EfUnitOfWork(racingDb), new EfSetBasedWriter(racingDb), audit), f.Store);
            var prune = racing.PruneTranscriptsAsync(default);
            Task? ingest = null;
            try
            {
                await AwaitReadyAsync(gate.Entered.Task, "The retention delete");
                ingest = f.Runtime.ObserveTranscriptAsync(f.Event(2, "ToolResult", text: "new action after pruning"), default);
                ingest.IsCompleted.ShouldBeFalse("retention owns the actual mutation lease");
            }
            finally { gate.Release.TrySetResult(); await prune; if (ingest is not null) await ingest; }
            (await f.RowsAsync()).Select(t => t.Text).ShouldBe(["new action after pruning"]);
            await using var raceVerify = f.Db();
            (await raceVerify.SessionRuntimeActions.SingleAsync()).Sequence.ShouldBe(2);
            (await retention.PruneQueuedMessagesAsync(default)).ShouldBe(0);
            return;
        }
        (await retention.PruneTranscriptsAsync(default)).ShouldBe(1);
        if (variant == "correlation-retention")
        {
            (await retention.PruneQueuedMessagesAsync(default)).ShouldBe(0, "review consumption owns correlation retention independently of action completion");
            await retentionDb.SessionQueuedMessages.Where(m => m.Id == queueId)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.ReviewReplyConsumedAt, old));
        }
        (await retention.PruneQueuedMessagesAsync(default)).ShouldBe(1);
    }

    private static FakeTimeProvider DatabaseClock()
    {
        var now = DateTimeOffset.UtcNow;
        return new(new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero));
    }

    private static async Task VerifyHostedExecutionPageYieldAsync()
    {
        var receiver = new Receiver();
        await using var f = await SessionStateTestFixture.CreateAsync(configure: s => s.AddSingleton<IEventBus>(receiver));
        var blockers = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        await using (var db = f.Db())
        {
            foreach (var id in blockers) db.AgentSessions.Add(new AgentSession { Id = id, DefinitionName = "page-owner",
                Cwd = Path.GetTempPath(), Status = SessionStatus.Running, CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var held = new ConcurrentDictionary<Guid, byte>();
        var firstPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOwners = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bSeen = 0;
        var bBeforeSecond = false;
        receiver.BeforeReceive = async (payload, ct) =>
        {
            var id = (Guid)payload.GetType().GetProperty("sessionId")!.GetValue(payload)!;
            if (blockers.Contains(id)) { held[id] = 0; await releaseOwners.Task.WaitAsync(ct); }
            if (Text(payload) == "page-128") { firstPage.TrySetResult(); await releasePage.Task.WaitAsync(ct); }
            if (Text(payload) == "B-page")
                Interlocked.Exchange(ref bSeen, 1);
            if (Text(payload) == "page-129")
            {
                bBeforeSecond = Volatile.Read(ref bSeen) == 1;
                secondPage.TrySetResult(); await releaseSecond.Task.WaitAsync(ct);
            }
        };
        foreach (var id in blockers)
            await f.Runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: "held-owner") with { SessionId = id }, default);
        await f.Runtime.PersistTranscriptAsync(f.SessionId, Enumerable.Range(1, 130)
            .Select(i => f.Event(i, "ToolResult", text: "page-" + i)).ToArray());
        await f.Runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: "B-page") with { SessionId = f.OtherId }, default);
        using var worker = new SessionRuntimeActionHostedService(Actions(f));
        await worker.StartAsync(default);
        try
        {
            await AwaitReadyAsync(firstPage.Task, "The hosted page yield");
            held.Count.ShouldBe(3);
            Volatile.Read(ref bSeen).ShouldBe(0, "the fourth owner still holds its first page");
            await using (var db = f.Db())
            {
                (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == f.SessionId)).ShouldBe(130);
                (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == f.OtherId)).ShouldBe(1);
            }
            releasePage.TrySetResult();
            await AwaitReadyAsync(secondPage.Task, "The second hosted page");
            bBeforeSecond.ShouldBeTrue("the worker must release A and service queued B before A's second page");
            receiver.Payloads.Select(Text).Where(t => t!.StartsWith("page-")).ShouldBe(
                Enumerable.Range(1, 128).Select(i => "page-" + i));
            releaseSecond.TrySetResult(); releaseOwners.TrySetResult();
            await UntilAsync(async () => { await using var db = f.Db(); return !await db.SessionRuntimeActions.AnyAsync(); });
            receiver.Payloads.Select(Text).Where(t => t!.StartsWith("page-")).ShouldBe(
                Enumerable.Range(1, 130).Select(i => "page-" + i));
            Console.WriteLine("V-8 hosted execution pages: 128 then B then 2, exact ordered UI receipts");
        }
        finally
        {
            releasePage.TrySetResult(); releaseSecond.TrySetResult(); releaseOwners.TrySetResult();
            await worker.StopAsync(default);
        }
    }

    private sealed class DeleteGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (command.CommandText.StartsWith("DELETE FROM \"TranscriptEntries\"", StringComparison.Ordinal))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }

    // Every phase that does something for the row's kind has its own acknowledgement save.
    private static async Task VerifyEveryPhaseAcknowledgementAsync()
    {
        foreach (var (kind, phases) in new[] {
            ("ToolResult", new[] { 0 }), ("UserPrompt", [0, 1, 2]), ("CompactBoundary", [0, 3]), ("AssistantText", [0, 4, 5, 6]) })
        foreach (var phase in phases)
        {
            var label = kind + " acknowledgement of phase " + phase;
            var clock = DatabaseClock();
            var fault = new AckFault { Armed = true, Phase = phase };
            var receiver = new Receiver();
            await using var f = await SessionStateTestFixture.CreateAsync(fault, clock: clock,
                configure: s => s.AddSingleton<IEventBus>(receiver));
            await f.Runtime.ObserveTranscriptAsync(f.Event(1, kind, text: "ack " + phase), default);
            await Actions(f).DrainPageAsync(f.SessionId, default);
            fault.Hits.ShouldBe(1, label);
            await using (var before = f.Db())
            {
                var retained = await before.SessionRuntimeActions.SingleAsync();
                retained.Phase.ShouldBe(phase, label);
                retained.Attempts.ShouldBe(1, label);
            }
            receiver.Payloads.Count.ShouldBe(1, label);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Actions(f).DrainPageAsync(f.SessionId, default);
            receiver.Payloads.Count.ShouldBe(phase == 0 ? 2 : 1,
                label + ": only an unacknowledged external acceptance may repeat");
            await using var verify = f.Db();
            (await verify.SessionRuntimeActions.CountAsync()).ShouldBe(0, label);
            Console.WriteLine("V-10 " + label + ": retained, retried, completed");
        }
    }

    [Test]
    [Arguments("ToolCall", new[] { 8 })]
    [Arguments("ToolResult", new[] { 8 })]
    [Arguments("CompactBoundary", new[] { 3, 8 })]
    [Arguments("UserPrompt", new[] { 1, 2, 8 })]
    [Arguments("AssistantText", new[] { 4, 5, 6, 8 })]
    public async Task The_phase_is_saved_once_for_each_phase_that_has_work(string kind, int[] saved)
    {
        var saves = new AckFault();
        var receiver = new Receiver();
        await using var f = await SessionStateTestFixture.CreateAsync(saves, configure: s => s.AddSingleton<IEventBus>(receiver));
        await f.Runtime.ObserveTranscriptAsync(f.Event(1, kind, text: "one row"), default);
        await Actions(f).DrainPageAsync(f.SessionId, default);
        saves.Saved.ShouldBe(saved);
        receiver.Payloads.Count.ShouldBe(1);
        await using var db = f.Db();
        (await db.SessionRuntimeActions.CountAsync()).ShouldBe(0);
    }

    // CARD-1304 D-3: a downstream effect fails at each injectable phase in turn. A UserPrompt
    // row reaches the capacity effect (phase 1); an AssistantText row routes the UI (0), channel
    // (4), review (5) and task (6) effects. Phases 2, 3 and 7 have no replaceable downstream
    // for these rows here; the acknowledgement saves are VerifyEveryPhaseAcknowledgementAsync.
    private static async Task VerifyEveryPhaseEffectFailureAsync()
    {
        foreach (var phase in new[] { 0, 1, SessionRuntimeActionCoordinator.ChannelReplyPhase, 5, 6 })
        {
            var label = "V-10 effect failure phase " + phase;
            var clock = DatabaseClock();
            var receiver = new Receiver();
            var effect = new EffectFault(phase);
            receiver.BeforeReceive = (_, _) => effect.Enter(0) ? throw new IOException(label) : Task.CompletedTask;
            await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, configure: s =>
            {
                s.AddSingleton<IEventBus>(receiver);
                s.AddScoped(_ => effect.Resolve<CapacityRecoveryService>(1, label));
                s.AddScoped(_ => effect.Resolve<ChannelReplyDispatcher>(SessionRuntimeActionCoordinator.ChannelReplyPhase, label));
                s.AddScoped(_ => effect.Resolve<ReviewReplyDispatcher>(5, label));
                s.AddScoped(_ => effect.Resolve<AgentTaskReplyService>(6, label));
            });
            await f.Runtime.ObserveTranscriptAsync(f.Event(1, phase == 1 ? "UserPrompt" : "AssistantText",
                text: "effect " + phase), default);
            await Actions(f).DrainPageAsync(f.SessionId, default);
            effect.Hits.ShouldBe(1, label + ": the injected downstream failure ran");
            await using (var before = f.Db())
            {
                var retained = await before.SessionRuntimeActions.SingleAsync();
                retained.Phase.ShouldBe(phase, label + ": the failed phase is not acknowledged");
                retained.Attempts.ShouldBe(1, label);
                retained.FailureReason.ShouldBe(nameof(IOException), label);
                retained.DueAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddSeconds(1), label);
            }
            receiver.Payloads.Count.ShouldBe(phase == 0 ? 0 : 1, label);
            await Actions(f).DrainPageAsync(f.SessionId, default);
            effect.Calls.ShouldBe(1, label + ": no retry before the due time");
            clock.Advance(TimeSpan.FromSeconds(1));
            await Actions(f).DrainPageAsync(f.SessionId, default);
            effect.Hits.ShouldBe(1, label + ": the failure was injected once");
            effect.Calls.ShouldBeGreaterThan(1, label + ": the failed effect ran again at its due time");
            receiver.Payloads.Count.ShouldBe(1, label + ": the acknowledged UI phase never repeats");
            await using var verify = f.Db();
            (await verify.SessionRuntimeActions.CountAsync()).ShouldBe(0, label);
            Console.WriteLine(label + ": failed, retained unacknowledged, retried once at due, completed");
        }
    }

    // CARD-1304 D-3: four failing owners occupy all four workers at once, then fail. A later
    // session still progresses, no failed owner keeps a worker between retries, and after the
    // clock passes retention and retry age every failed turn recovers exactly once.
    private static async Task VerifyFourFailedOwnersAsync()
    {
        var clock = DatabaseClock();
        var receiver = new Receiver();
        await using var f = await SessionStateTestFixture.CreateAsync(clock: clock, configure: s => s.AddSingleton<IEventBus>(receiver));
        var failing = Enumerable.Range(0, SessionRuntimeActionCoordinator.WorkerCount).Select(_ => Guid.NewGuid()).ToArray();
        var later = Guid.NewGuid();
        await using (var db = f.Db())
        {
            foreach (var id in failing.Append(later)) db.AgentSessions.Add(new AgentSession { Id = id, DefinitionName = "failed-owners",
                Cwd = Path.GetTempPath(), Status = SessionStatus.Running, CreatedAt = clock.GetUtcNow().UtcDateTime,
                StartedAt = clock.GetUtcNow().UtcDateTime, LastSeenAt = clock.GetUtcNow().UtcDateTime });
            await db.SaveChangesAsync();
        }
        var armed = true;
        var entered = new ConcurrentDictionary<Guid, int>();
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.BeforeReceive = async (payload, ct) =>
        {
            var id = (Guid)payload.GetType().GetProperty("sessionId")!.GetValue(payload)!;
            if (!Volatile.Read(ref armed) || !failing.Contains(id)) return;
            entered.AddOrUpdate(id, 1, (_, count) => count + 1);
            if (entered.Count == failing.Length) allEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            throw new IOException("failed owner " + id);
        };
        var coordinator = Actions(f);
        using var worker = new SessionRuntimeActionHostedService(coordinator);
        await worker.StartAsync(default);
        try
        {
            var failedAt = clock.GetUtcNow().UtcDateTime;
            foreach (var id in failing)
                await f.Runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: id.ToString()) with { SessionId = id }, default);
            await AwaitReadyAsync(allEntered.Task, "Four failing owners");
            OwnerCount(coordinator).ShouldBe(SessionRuntimeActionCoordinator.WorkerCount, "four failing owners fill every worker slot");
            release.TrySetResult();
            await UntilAsync(async () =>
            {
                await using var db = f.Db();
                return await db.SessionRuntimeActions.CountAsync(a => failing.Contains(a.AgentSessionId) && a.Attempts == 1) == failing.Length;
            });
            await OwnersSettledAsync(coordinator);
            OwnerCount(coordinator).ShouldBe(0, "the four failed owners released their workers");
            await f.Runtime.ObserveTranscriptAsync(f.Event(1, "ToolResult", text: "later progresses") with { SessionId = later }, default);
            await UntilAsync(async () =>
            {
                await using var db = f.Db();
                return !await db.SessionRuntimeActions.AnyAsync(a => a.AgentSessionId == later);
            });
            receiver.Payloads.Select(Text).ShouldBe(["later progresses"], "a later session progresses past four failed owners");
            await OwnersSettledAsync(coordinator);
            OwnerCount(coordinator).ShouldBe(0, "no failed owner occupies a worker between retries");
            await using (var db = f.Db())
            {
                var debts = await db.SessionRuntimeActions.Where(a => failing.Contains(a.AgentSessionId)).ToListAsync();
                debts.Count.ShouldBe(failing.Length);
                debts.ShouldAllBe(a => a.Phase == 0 && a.Attempts == 1 && a.FailureReason == nameof(IOException));
                debts.ShouldAllBe(a => a.DueAt == failedAt.AddSeconds(1));
            }
            entered.Values.ShouldAllBe(count => count == 1, "no failed owner retried before its due time");
            Console.WriteLine("V-10 four failed owners: slots=4 owners-after=0 later progressed debts=4");
            Volatile.Write(ref armed, false);
            clock.Advance(TimeSpan.FromDays(100));
            await UntilAsync(async () =>
            {
                await using var db = f.Db();
                return !await db.SessionRuntimeActions.AnyAsync();
            });
            receiver.Payloads.Select(Text).Order().ShouldBe(failing.Select(id => id.ToString()).Append("later progresses").Order(),
                "every failed turn recovers exactly once beyond retention and retry age");
            Console.WriteLine("V-10 four failed owners: recovered after the clock passed retention and retry age");
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    // The owner leaves only after the drain that removed the action row returns. Poll for that
    // bounded release; the caller then asserts the count, so a leaked owner still fails.
    private static async Task OwnersSettledAsync(SessionRuntimeActionCoordinator coordinator)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (OwnerCount(coordinator) != 0 && DateTime.UtcNow < until) await Task.Delay(20);
    }

    private sealed class EffectFault(int phase)
    {
        public int Hits;
        public int Calls;
        public bool Enter(int at)
        {
            if (at != phase) return false;
            Interlocked.Increment(ref Calls);
            if (Interlocked.CompareExchange(ref Hits, 1, 0) != 0) return false;
            return true;
        }
        public T Resolve<T>(int at, string label) where T : class =>
            Enter(at) ? throw new IOException(label + " " + typeof(T).Name) : null!;
    }

    private sealed class CancelAtInsert(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public int Hits;
        public bool Cancellable;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"TranscriptEntries\"", StringComparison.Ordinal))
            { Hits++; Cancellable = ct.CanBeCanceled; cancellation.Cancel(); }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class WriterProbe : SaveChangesInterceptor
    {
        public bool Armed;
        private readonly ConcurrentDictionary<Guid, int> _active = new();
        private readonly ConcurrentDictionary<DbContext, Guid> _contexts = new();
        public int Peak;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            var row = data.Context!.ChangeTracker.Entries<TranscriptEntry>().FirstOrDefault(e => e.State == EntityState.Added);
            if (row is null) return result;
            _contexts[data.Context] = row.Entity.AgentSessionId;
            var active = _active.AddOrUpdate(row.Entity.AgentSessionId, 1, (_, count) => count + 1);
            int old;
            do { old = Peak; if (active <= old) break; } while (Interlocked.CompareExchange(ref Peak, active, old) != old);
            if (Armed) { Armed = false; Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
        private void End(DbContext? context)
        {
            if (context is not null && _contexts.TryRemove(context, out var id))
                _active.AddOrUpdate(id, 0, (_, count) => count - 1);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        { End(data.Context); return ValueTask.FromResult(result); }
        public override Task SaveChangesFailedAsync(DbContextErrorEventData data, CancellationToken ct = default)
        { End(data.Context); return Task.CompletedTask; }
        public override Task SaveChangesCanceledAsync(DbContextEventData data, CancellationToken ct = default)
        { End(data.Context); return Task.CompletedTask; }
    }

    private static int OwnerCount(SessionRuntimeActionCoordinator coordinator) =>
        ((System.Collections.ICollection)typeof(SessionRuntimeActionCoordinator)
            .GetField("_owners", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(coordinator)!).Count;

    // CARD-1304 D-2: records action scope lifetimes (every action scope resolves AppDbContext),
    // stop/kill requests and the session's seat, so a kill, a seat release or a leaked scope
    // on an uncooperative effect is a counted failure rather than an unobserved side effect.
    private sealed class LifecycleProbe : IDelegateSessionStopper
    {
        public const string Seat = "c1304-seat";
        public const string SeatCwd = "/c1304/seat";
        public static readonly Guid SeatStore = Guid.Parse("13041304-0000-4000-8000-000000000d02");
        private int _created;
        private int _disposed;
        public int Kills;
        public int CreatedScopes => Volatile.Read(ref _created);
        public int LiveScopes => Volatile.Read(ref _created) - Volatile.Read(ref _disposed);
        public Task KillAsync(Guid sessionId, CancellationToken ct) { Interlocked.Increment(ref Kills); return Task.CompletedTask; }
        public void Register(IServiceCollection s)
        {
            s.Remove(s.Last(d => d.ServiceType == typeof(AppDbContext)));
            s.AddScoped(sp => new ScopeLease(this));
            s.AddScoped(sp =>
            {
                sp.GetRequiredService<ScopeLease>();
                return new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>());
            });
            s.AddSingleton<IDelegateSessionStopper>(this);
        }
        public async Task AssertNoStopKillOrSeatReleaseAsync(SessionStateTestFixture f,
            Antiphon.Tests.Agents.FakeAgentProtocolAdapter adapter, string label)
        {
            Volatile.Read(ref Kills).ShouldBe(0, label + ": no session stop/kill request");
            adapter.Killed.ShouldBeFalse(label + ": the registered adapter was not killed");
            await using var db = f.Db();
            var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == f.SessionId);
            session.Status.ShouldBe(SessionStatus.Running, label + ": no park or stop");
            session.RunnerId.ShouldBe(Seat, label + ": the session keeps its seat");
            session.RunnerStoreId.ShouldBe(SeatStore, label);
            session.RunnerCwd.ShouldBe(SeatCwd, label);
            session.EndedAt.ShouldBeNull(label);
            session.ExitStopIntentJson.ShouldBeNull(label);
        }
        private sealed class ScopeLease : IDisposable
        {
            private readonly LifecycleProbe _probe;
            private int _done;
            public ScopeLease(LifecycleProbe probe) { _probe = probe; Interlocked.Increment(ref probe._created); }
            public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Increment(ref _probe._disposed); }
        }
    }

    private sealed class AckFault : SaveChangesInterceptor
    {
        public bool Armed;
        // The phase whose acknowledgement fails: the stored one, which the save would move on.
        public int Phase;
        public int Hits;
        public List<int> Saved { get; } = [];
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var moved = data.Context!.ChangeTracker.Entries<SessionRuntimeAction>()
                .Where(e => e.State == EntityState.Modified && e.Property(a => a.Phase).IsModified).ToList();
            Saved.AddRange(moved.Select(e => e.Entity.Phase));
            if (Armed && moved.Any(e => e.Property(a => a.Phase).OriginalValue == Phase))
            { Armed = false; Hits++; throw new IOException("accepted UI publication, acknowledgement did not commit"); }
            return ValueTask.FromResult(result);
        }
    }

    private static SessionRuntimeActionCoordinator Actions(SessionStateTestFixture f) => f.Services.GetRequiredService<SessionRuntimeActionCoordinator>();
    private static string? Text(object payload) => (string?)payload.GetType().GetProperty("text")!.GetValue(payload);

    private static Task AwaitReadyAsync(Task signal, string label) =>
        LoadTimeoutWait.UntilSignaledAsync(signal, clock: null, budget: null,
            LoadTimeoutBounds.SessionRuntimeActionWait, label: label);

    private static async Task RunUntilAsync(ServiceProvider services, Func<Task<bool>> done)
    {
        using var worker = new SessionRuntimeActionHostedService(services.GetRequiredService<SessionRuntimeActionCoordinator>());
        await worker.StartAsync(default);
        try { await UntilAsync(done); }
        finally { await worker.StopAsync(default); }
    }

    private static Task UntilAsync(Func<Task<bool>> done) =>
        LoadTimeoutWait.UntilSignaledAsync(async ct =>
        {
            while (!await done()) await Task.Delay(20, ct);
        }, clock: null, budget: null, LoadTimeoutBounds.SessionRuntimeActionWait,
            label: "The session runtime action");

    private sealed class Receiver : IEventBus
    {
        public ConcurrentQueue<object> Payloads { get; } = new();
        public Func<object, CancellationToken, Task>? BeforeReceive { get; set; }
        public async Task PublishToGroupAsync(string group, string name, object payload, CancellationToken ct = default)
        {
            if (name != "SessionTranscript") return;
            if (BeforeReceive is { } before) await before(payload, ct);
            Payloads.Enqueue(payload);
        }
        public Task PublishToAllAsync(string name, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CommitFault(string variant, CancellationTokenSource cancel) : SaveChangesInterceptor
    {
        public int Hits;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            var target = data.Context!.ChangeTracker.Entries<TranscriptEntry>().Any(e => e.State == EntityState.Added && e.Entity.Uuid == "target");
            if (!target) return ValueTask.FromResult(result);
            if (variant == "batch-fail") { Hits++; throw new InvalidOperationException("before transcript/action commit"); }
            if (variant == "fallback-fail") { Hits++; throw new DbUpdateException("row rejected", new PostgresException("planned", "ERROR", "ERROR", "XX000")); }
            return ValueTask.FromResult(result);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        {
            if (variant == "cancel-after-commit" && data.Context!.ChangeTracker.Entries<TranscriptEntry>().Any())
            { Hits++; cancel.Cancel(); throw new OperationCanceledException(cancel.Token); }
            return ValueTask.FromResult(result);
        }
    }
}
