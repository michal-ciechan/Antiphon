using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1446 S1 (D-1, V-1, V-2): the daily reconciler refuses an unpublished landing that stopped in a
/// resumable phase, whose task is terminal, with no pending request and no update for
/// <c>WorktreeResidue:AbandonedLandingDays</c>. Rows are seeded directly; no Git runs.
/// </summary>
[Category("Unit")]
public sealed class AbandonedLandingReconcilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 22, 10, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// V-1. An 8-day-old schema-3 <c>push_rejected</c> operation at <c>PushStarted</c> with
    /// <c>PushExitCode=1</c>, task Succeeded and request Completed becomes <c>Refused</c>/<c>Refused</c>,
    /// its <c>LastReason</c> is prefixed <c>landing_abandoned:</c>, and exactly one Warning event is written.
    /// A second run is a no-op.
    /// </summary>
    [Test]
    public async Task C1446_abandoned_push_rejected_landing_becomes_refused_after_seven_days()
    {
        var store = new InMemoryAbandonedLandingStore();
        var taskId = Guid.NewGuid();
        var request = Request(taskId, LandRequestState.Completed);
        SeedTask(store, taskId, AgentTaskStatus.Succeeded, request.Id);
        store.Requests.Insert(request);
        var op = Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime.AddDays(-8), "push_rejected", pushExitCode: 1);
        store.Landings.Insert(op);

        var logger = new CapturingLogger();
        (await Reconciler(store, logger, days: 7).RunAsync(CancellationToken.None)).ShouldBe(1);

        var saved = store.Landings.Snapshot().Single(o => o.Id == op.Id);
        saved.Phase.ShouldBe(LandPhase.Refused);
        saved.Publication.ShouldBe(LandPublicationOutcome.Refused);
        saved.Active.ShouldBeTrue("a refused operation stays the active row until -Land replaces it");
        saved.LastReason.ShouldBe("landing_abandoned:push_rejected");
        saved.UpdatedAt.ShouldBe(Now.UtcDateTime);
        var events = store.Events.Snapshot().Where(e => e.AgentTaskId == taskId).ToList();
        events.Count.ShouldBe(1);
        events[0].Type.ShouldBe(AgentTaskEventType.Warning);
        events[0].LandingOperationId.ShouldBe(op.Id);
        events[0].Detail.ShouldStartWith("landing_abandoned: operation " + op.Id.ToString("N") + " refused push_rejected at PushStarted on ");
        events[0].Detail.ShouldContain("no resume within 7 days; the next land starts a fresh operation");

        (await Reconciler(store, logger, days: 7).RunAsync(CancellationToken.None)).ShouldBe(0, "already refused");
        store.Events.Snapshot().Count(e => e.AgentTaskId == taskId).ShouldBe(1, "no second event");
    }

    /// <summary>
    /// V-2. Guard rows: a push that returned 0 is kept and logged at Warning; six days is not seven;
    /// a pending request keeps the operation; a published operation is untouched; a schema-2
    /// <c>TargetAdvanceStarted source_changed</c> row is refused by the same rule; days=0 disables the reconciler.
    /// </summary>
    [Test]
    [Arguments("push-exit-zero")]
    [Arguments("six-days")]
    [Arguments("pending-request")]
    [Arguments("published")]
    [Arguments("schema2-target-advance")]
    [Arguments("days-zero")]
    public async Task C1446_guard_rows(string row)
    {
        var store = new InMemoryAbandonedLandingStore();
        var taskId = Guid.NewGuid();
        var days = row == "days-zero" ? 0 : 7;
        var age = row == "six-days" ? TimeSpan.FromDays(6) : TimeSpan.FromDays(30);
        var pending = row == "pending-request";
        var expectRefused = row == "schema2-target-advance";
        var request = Request(taskId, pending ? LandRequestState.Queued : LandRequestState.Completed);
        SeedTask(store, taskId, AgentTaskStatus.Succeeded, request.Id);
        store.Requests.Insert(request);
        var op = row switch
        {
            "push-exit-zero" => Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime - age, "push_unconfirmed", pushExitCode: 0),
            "published" => Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime - age, "push_rejected", pushExitCode: 1,
                publication: LandPublicationOutcome.Landed, remoteConfirmedAt: Now.UtcDateTime - age),
            "schema2-target-advance" => Landing(taskId, LandPhase.TargetAdvanceStarted, Now.UtcDateTime - age, "source_changed",
                schema: 2),
            _ => Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime - age, "push_rejected", pushExitCode: 1),
        };
        store.Landings.Insert(op);

        var logger = new CapturingLogger();
        (await Reconciler(store, logger, days).RunAsync(CancellationToken.None)).ShouldBe(expectRefused ? 1 : 0, row);

        var saved = store.Landings.Snapshot().Single(o => o.Id == op.Id);
        var events = store.Events.Snapshot().Count(e => e.AgentTaskId == taskId);
        if (expectRefused)
        {
            saved.Phase.ShouldBe(LandPhase.Refused, row);
            saved.Publication.ShouldBe(LandPublicationOutcome.Refused, row);
            saved.LastReason.ShouldBe("landing_abandoned:source_changed", row);
            events.ShouldBe(1, row);
            return;
        }

        saved.Phase.ShouldBe(row == "schema2-target-advance" ? LandPhase.TargetAdvanceStarted : LandPhase.PushStarted, row);
        saved.Publication.ShouldBe(row == "published" ? LandPublicationOutcome.Landed : LandPublicationOutcome.Unconfirmed, row);
        (saved.LastReason ?? string.Empty).StartsWith("landing_abandoned:", StringComparison.Ordinal).ShouldBeFalse(row);
        saved.UpdatedAt.ShouldBe(Now.UtcDateTime - age, row);
        events.ShouldBe(0, row);

        if (row == "push-exit-zero")
            logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("push_unconfirmed", StringComparison.Ordinal),
                "a zero push exit that was never confirmed is a human decision");
        else
            logger.Entries.ShouldNotContain(e => e.Level == LogLevel.Warning, row);
    }

    /// <summary>
    /// CARD-1459. A <c>PushStarted</c> row whose push was recorded and then stopped before an exit
    /// was stored (<c>PushExitCode</c> null) is kept for a human, the same as exit 0.
    /// </summary>
    [Test]
    public async Task C1459_null_push_exit_is_kept()
    {
        var store = new InMemoryAbandonedLandingStore();
        var taskId = Guid.NewGuid();
        var updated = Now.UtcDateTime.AddDays(-8);
        var request = Request(taskId, LandRequestState.Completed);
        SeedTask(store, taskId, AgentTaskStatus.Succeeded, request.Id);
        store.Requests.Insert(request);
        var op = Landing(taskId, LandPhase.PushStarted, updated, "push_rejected", pushExitCode: null);
        op.PushStartedAt = updated;
        store.Landings.Insert(op);

        var logger = new CapturingLogger();
        (await Reconciler(store, logger, days: 7).RunAsync(CancellationToken.None)).ShouldBe(0);

        var saved = store.Landings.Snapshot().Single(o => o.Id == op.Id);
        saved.Phase.ShouldBe(LandPhase.PushStarted);
        saved.Publication.ShouldBe(LandPublicationOutcome.Unconfirmed);
        saved.LastReason.ShouldBe("push_rejected");
        saved.UpdatedAt.ShouldBe(updated);
        store.Events.Snapshot().Count(e => e.AgentTaskId == taskId).ShouldBe(0);

        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("no push exit", StringComparison.Ordinal),
            "a push that never recorded an exit is a human decision");
    }

    /// <summary>
    /// CARD-1459. A task that is still <c>Working</c> keeps its resumable landing.
    /// </summary>
    [Test]
    public async Task C1459_working_task_is_kept()
    {
        var store = new InMemoryAbandonedLandingStore();
        var taskId = Guid.NewGuid();
        var request = Request(taskId, LandRequestState.Completed);
        SeedTask(store, taskId, AgentTaskStatus.Working, request.Id);
        store.Requests.Insert(request);
        var op = Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime.AddDays(-8), "push_rejected", pushExitCode: 1);
        store.Landings.Insert(op);

        (await Reconciler(store, new CapturingLogger(), days: 7).RunAsync(CancellationToken.None)).ShouldBe(0);
        store.Landings.Snapshot().Single(o => o.Id == op.Id).Phase.ShouldBe(LandPhase.PushStarted);
    }

    /// <summary>
    /// CARD-1459. The task's current request is still <c>Running</c> even when <c>IsPending</c> is false,
    /// so the landing is kept.
    /// </summary>
    [Test]
    public async Task C1459_live_current_request_is_kept()
    {
        var store = new InMemoryAbandonedLandingStore();
        var taskId = Guid.NewGuid();
        var request = Request(taskId, LandRequestState.Completed);
        request.State = LandRequestState.Running;
        request.IsPending = false;
        SeedTask(store, taskId, AgentTaskStatus.Succeeded, request.Id);
        store.Requests.Insert(request);
        var op = Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime.AddDays(-8), "push_rejected", pushExitCode: 1);
        store.Landings.Insert(op);

        (await Reconciler(store, new CapturingLogger(), days: 7).RunAsync(CancellationToken.None)).ShouldBe(0);
        store.Landings.Snapshot().Single(o => o.Id == op.Id).Phase.ShouldBe(LandPhase.PushStarted);
    }

    /// <summary>
    /// CARD-1459. The reconciler and the residue sweep share one context. A failed refuse save must not
    /// leave the Refused landing tracked, or the sweep's next save writes it outside the task lock.
    /// </summary>
    [Test]
    public async Task C1459_failed_refuse_save_does_not_leak_into_the_sweep()
    {
        var store = new InMemoryAbandonedLandingStore { FailNextSave = true };
        var taskId = Guid.NewGuid();
        var request = Request(taskId, LandRequestState.Completed);
        SeedTask(store, taskId, AgentTaskStatus.Succeeded, request.Id);
        store.Requests.Insert(request);
        var op = Landing(taskId, LandPhase.PushStarted, Now.UtcDateTime.AddDays(-8), "push_rejected", pushExitCode: 1);
        store.Landings.Insert(op);

        (await Reconciler(store, new CapturingLogger(), days: 7).RunAsync(CancellationToken.None)).ShouldBe(0);
        store.Refusals.ShouldBe(1, "the refuse save failed once");
        await store.UnitOfWork.SaveAsync(default);

        var saved = store.Landings.Snapshot().Single(o => o.Id == op.Id);
        saved.Phase.ShouldBe(LandPhase.PushStarted);
        saved.Publication.ShouldBe(LandPublicationOutcome.Unconfirmed);
        store.Events.Snapshot().Count(e => e.AgentTaskId == taskId).ShouldBe(0);
    }

    private static AbandonedLandingReconciler Reconciler(InMemoryAbandonedLandingStore store, CapturingLogger logger, int days) => new(
        store, store.UnitOfWork, new InMemoryRowLocks(store.UnitOfWork),
        Options.Create(new WorktreeResidueSettings { AbandonedLandingDays = days }),
        new FakeTimeProvider(Now),
        logger);

    private static void SeedTask(InMemoryAbandonedLandingStore store, Guid id, AgentTaskStatus status, Guid currentLandRequestId)
    {
        store.Tasks.Insert(new AgentTask
        {
            Id = id, RootTaskId = id, Title = "C1446", Goal = "C1446",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "/repo", RepoPath = "/repo", Status = status,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.UtcDateTime.AddDays(-40),
            CompletedAt = Now.UtcDateTime.AddDays(-31),
            CurrentLandRequestId = currentLandRequestId,
            LandRequestedAt = Now.UtcDateTime.AddDays(-31),
        });
    }

    private static AgentTaskLandRequest Request(Guid taskId, LandRequestState state) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, RequestedAt = Now.UtcDateTime.AddDays(-31),
        LastEvaluatedAt = Now.UtcDateTime.AddDays(-31), LastProgressAt = Now.UtcDateTime.AddDays(-31), State = state,
        IsPending = state is LandRequestState.Queued or LandRequestState.Held or LandRequestState.Running or LandRequestState.NeedsResolution,
        ExpectedSourceSha = new string('a', 40),
    };

    internal static AgentTaskLanding Landing(Guid taskId, LandPhase phase, DateTime updatedAt, string lastReason,
        int? pushExitCode = null, int schema = 3, LandPublicationOutcome publication = LandPublicationOutcome.Unconfirmed,
        DateTime? remoteConfirmedAt = null) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, SchemaVersion = schema, Active = true, Phase = phase,
        Publication = publication, RemoteConfirmedAt = remoteConfirmedAt, LastReason = lastReason,
        // CK_AgentTaskLandings_V2Approval: a schema-2/3 row carries its approval and reviewed source.
        ApprovalLandRequestId = Guid.NewGuid(), ReviewedSourceSha = new string('a', 40), ApprovalKind = LandApprovalKind.ExplicitCaller,
        PushExitCode = pushExitCode, PushStartedAt = pushExitCode is null ? null : updatedAt,
        RepositoryPath = "/repo", WorktreePath = "/trees/x", LandWorktreePath = "/trees/land/x",
        CommonDirectory = "/repo/.git", GitDirectory = "/repo/.git", SourceFullRef = "refs/heads/feat/x",
        TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
        OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
        SourceLocalSha = new string('a', 40), LocalTargetBeforeSha = new string('b', 40),
        CreatedAt = updatedAt.AddHours(-1), UpdatedAt = updatedAt,
    };

    private sealed class CapturingLogger : ILogger<AbandonedLandingReconciler>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
