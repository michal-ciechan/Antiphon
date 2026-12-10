using System.Data.Common;
using Antiphon.Server.Application.Services;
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
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.WallRerouteFixture;

namespace Antiphon.Tests.Application;

// CARD-2145 S4. A committed claim that throws before enqueue must still deliver one caller note.
// The attachment fault is not a database exception, and the commit cut stands in for the crash.
[Category("Integration")]
[NotInParallel("AgentQueue")]
public sealed class PostClaimCallerNoteTests
{
    [Test]
    public async Task Crash_before_enqueue_delivers_one_user_prompt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            schema.ConnectionString, workspace.Path, level: AgentModelLevel.High);
        var (_, parentId) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            schema.ConnectionString, workspace.Path);
        var task = await ModelAvailabilityDispatcherTests.SeedQueuedTaskAsync(
            schema.ConnectionString, workspace.Path, agentId, AgentModelLevel.High, "post-claim caller note");
        await using (var db = CreateContext(schema))
        {
            await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ReplyTo, AgentTaskReplyTo.Session)
                .SetProperty(t => t.ParentSessionId, parentId)
                .SetProperty(t => t.LaunchEnvOverrideJson, "{\"ANTIPHON_POSTCLAIM\":\"spawn\"}"));
        }

        var clock = new OffsetClock();
        await using (var producer = CreateProvider(schema, new PostClaimCut(task.Id), clock))
        {
            var capacity = producer.GetRequiredService<CapacityRecoveryService>();
            await capacity.EnsureWaitAsync(new CapacityWaitRegistration
            {
                ConsumerKey = $"task:{task.Id:N}",
                ConsumerKind = CapacityWaitConsumerKind.QueuedTask,
                ExecutionKind = AgentKind.ClaudeCode,
                RequestedKind = AgentKind.ClaudeCode,
                RequestedAlias = "opus",
                TaskId = task.Id,
                HoldAlreadyCleared = true,
                BlockedAt = clock.GetUtcNow().UtcDateTime,
            }, CancellationToken.None);
            (await capacity.GrantReadyAsync(CancellationToken.None)).ShouldBe(1);
            await using var scope = producer.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);
        }

        await using var verify = CreateContext(schema);
        var stored = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.DispatchedAt.ShouldNotBeNull();
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed)).ShouldBe(1);
        (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == parentId)).ShouldBe(0);
        var notes = await verify.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == task.Id).ToListAsync();
        var body = notes.Count == 1 ? notes[0].Body : "";

        clock.Advance(TimeSpan.FromSeconds(1));
        await using var caller = new FakeAgentProtocolAdapter();
        await caller.EnableClaudeDialogObservationAsync(schema.ConnectionString, parentId);
        caller.OnSubmitted = async submitted =>
        {
            await BridgeQueueHarness.InsertEntryAsync(parentId, TranscriptKinds.UserPrompt, submitted,
                timestamp: clock.GetUtcNow().UtcDateTime, connectionString: schema.ConnectionString);
            await BridgeQueueHarness.InsertEntryAsync(parentId, TranscriptKinds.TurnEnd,
                stopReason: TranscriptKinds.StopReasons.EndTurn, connectionString: schema.ConnectionString);
        };
        await using var recovered = CreateProvider(schema, null, clock);
        recovered.GetRequiredService<AgentSessionRuntime>().Register(parentId, caller);
        await using (var scope = recovered.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .RemindUnacknowledgedFailuresAsync(CancellationToken.None);
        await recovered.GetRequiredService<SessionMessageQueueService>()
            .FlushStrandedQueuesAsync(CancellationToken.None);

        var complete = (await verify.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == parentId && t.Kind == TranscriptKinds.UserPrompt)
                .ToListAsync())
            .Where(p => PromptSubmissionMatch.IsCompleteIn(body, p.Text))
            .ToList();
        complete.Count.ShouldBe(1);
        notes.Count.ShouldBe(1);
        var queued = await verify.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == parentId);
        queued.SourceLandNotificationId.ShouldBe(notes[0].Id);
        await using (var scope = recovered.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .RemindUnacknowledgedFailuresAsync(CancellationToken.None);
        (await verify.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == parentId && t.Kind == TranscriptKinds.UserPrompt)
                .ToListAsync())
            .Count(p => PromptSubmissionMatch.IsCompleteIn(body, p.Text))
            .ShouldBe(1);
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static ServiceProvider CreateProvider(IsolatedTestSchema schema, IInterceptor? fault, TimeProvider clock) =>
        CapacityRecoveryTaskTests.CreateDispatcherProvider(schema.ConnectionString, fault, clock,
            new DeliveryVerificationSettings
            {
                EvidenceTimeoutSeconds = 1,
                PollIntervalMs = 50,
                PostSubmitAdvanceTimeoutSeconds = 1,
                StrandedAgeSeconds = 0,
                TranscriptConfirmTimeoutSeconds = 3,
                ReEnterIntervalSeconds = 1,
                PostFailureConfirmGraceSeconds = 3,
                UnobservableBaselineConfirmClockToleranceSeconds = 30,
                BootPromptRetryDelaySeconds = 0,
            });

    private sealed class OffsetClock : TimeProvider
    {
        private TimeSpan _offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;
        public void Advance(TimeSpan amount) => _offset += amount;
    }

    private sealed class PostClaimCut(Guid taskId) : DbCommandInterceptor, ISaveChangesInterceptor, IDbTransactionInterceptor
    {
        private bool _claimSeen;
        private int _attachmentThrows;
        private Guid? _failureTransaction;
        private bool _cut;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_failureTransaction is null && eventData.Context is AppDbContext db
                && db.Database.CurrentTransaction is { } transaction
                && db.ChangeTracker.Entries<AgentTaskEvent>().Any(e => e.State == EntityState.Added
                    && e.Entity.AgentTaskId == taskId && e.Entity.Type == AgentTaskEventType.Failed))
                _failureTransaction = transaction.TransactionId;
            return ValueTask.FromResult(result);
        }

        public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Cut(eventData);

        public Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Cut(eventData);
            return Task.CompletedTask;
        }

        private void Observe(DbCommand command)
        {
            if (IsClaim(command))
            {
                _claimSeen = true;
                return;
            }

            if (_claimSeen && _attachmentThrows == 0 && command.CommandText.Contains("AgentBundleAttachments"))
            {
                _attachmentThrows++;
                throw new InvalidOperationException("post-claim attachment read");
            }
        }

        private bool IsClaim(DbCommand command) =>
            command.Transaction is not null
            && command.CommandText.Contains("FOR UPDATE")
            && command.CommandText.Contains("\"ConcurrencyToken\"")
            && command.CommandText.Contains("\"Status\"")
            && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, taskId));

        private void Cut(TransactionEndEventData eventData)
        {
            if (_cut || _failureTransaction is not Guid id || eventData.TransactionId != id)
                return;
            _cut = true;
            throw new InvalidOperationException("cut after failure commit, before enqueue");
        }
    }
}
