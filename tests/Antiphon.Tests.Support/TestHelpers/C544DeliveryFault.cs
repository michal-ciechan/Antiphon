using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Persistence cuts on the Completion path, cloned from ReceiptFailureDeliveryTests.CallerFailureFault
/// with <c>Kind == Completion</c> in the predicate. Each armed cut fires once.
/// </summary>
internal sealed class C544DeliveryFault : SaveChangesInterceptor, IDbTransactionInterceptor
{
    public string? Cut { get; set; }
    public Guid? TaskId { get; set; }
    public int Throws { get; private set; }
    private bool _afterSave;
    private bool _afterCommit;
    private bool _beforeCommit;

    /// <summary>Arm the same one-shot cut again. The default path still fires at most once.</summary>
    public void Rearm(string cut)
    {
        Throws = 0;
        Cut = cut;
        _afterSave = false;
        _afterCommit = false;
        _beforeCommit = false;
    }

    private static bool Matches(Guid? taskId, Guid candidate) => taskId is null || taskId == candidate;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (Cut is null || Throws > 0) return ValueTask.FromResult(result);
        var tracker = data.Context!.ChangeTracker;
        var obligation = tracker.Entries<AgentTaskLandNotification>().Any(e => e.State == EntityState.Added
            && e.Entity.Kind == LandNotificationKind.TaskCompletion && Matches(TaskId, e.Entity.TaskId));
        if (obligation && Cut == "obligation-insert") Fire();
        if (obligation && Cut == "settled-committed") _afterSave = true;
        var keyedInsert = tracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Added
            && e.Entity.SourceLandNotificationId != null && e.Entity.SourceTaskId is Guid t && Matches(TaskId, t));
        if (keyedInsert && Cut == "note-insert") Fire();
        if (keyedInsert && Cut == "note-committed") _afterSave = true;
        var claim = tracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Modified
            && e.Entity.SourceLandNotificationId != null && e.Entity.Status == QueuedMessageStatus.Sent
            && e.Entity.DeliveryVerdict is null && e.Property(m => m.DeliveryAttempts).IsModified
            && e.Entity.SourceTaskId is Guid c && Matches(TaskId, c));
        if (claim && Cut == "render-committed") _afterCommit = true;
        if (claim && Cut == "spill-written") _beforeCommit = true;
        var verdict = tracker.Entries<SessionQueuedMessage>().Any(e => e.State == EntityState.Modified
            && e.Entity.SourceLandNotificationId != null && e.Entity.DeliveryVerdict == DeliveryVerdict.Delivered
            && e.Entity.SourceTaskId is Guid v && Matches(TaskId, v));
        if (verdict && Cut == "attempt-committed") Fire();
        var receipt = tracker.Entries<AgentTaskLandNotification>().Any(e => e.State == EntityState.Modified
            && e.Entity.Kind == LandNotificationKind.TaskCompletion && e.Entity.State == LandNotificationState.Confirmed
            && Matches(TaskId, e.Entity.TaskId));
        if (receipt && Cut == "prompt-accepted") Fire();
        return ValueTask.FromResult(result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
    {
        if (_afterSave && data.Context!.Database.CurrentTransaction is null)
        {
            _afterSave = false;
            Fire();
        }
        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (_beforeCommit)
        {
            _beforeCommit = false;
            Fire();
        }
        return ValueTask.FromResult(result);
    }

    public Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (_afterCommit || _afterSave)
        {
            _afterCommit = false;
            _afterSave = false;
            Fire();
        }
        return Task.CompletedTask;
    }

    private void Fire()
    {
        Throws++;
        var cut = Cut;
        Cut = null;
        throw new IOException("c544 completion persistence cut: " + cut);
    }
}
