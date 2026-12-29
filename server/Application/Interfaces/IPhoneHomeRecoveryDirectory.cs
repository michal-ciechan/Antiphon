using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;

namespace Antiphon.Server.Application.Interfaces;

public interface IPhoneHomeRecoveryDirectory : ISessionRunnerDirectory
{
    IReadOnlyList<string> RemoteRunnerIds { get; }
    TimeSpan DefaultInventoryRequestTimeout { get; }
    IPhoneHomeRecoveryConnection? SnapshotRecoveryConnection(string runnerId);
    string? LeaseRecoveryRefusal(IPhoneHomeRecoveryConnection connection);
    bool TryRecoverLease(IPhoneHomeRecoveryConnection connection, out string? refusal);
    void MarkRecovered(IPhoneHomeRecoveryConnection connection);
}

/// <summary>A particular connection epoch used to recover inventory and observe events.</summary>
public interface IPhoneHomeRecoveryConnection
{
    string RunnerId { get; }
    Guid RunnerStoreId { get; }
    long Epoch { get; }
    TimeProvider Clock { get; }
    bool SocketOpen { get; }
    bool DispatchEligible { get; }
    bool EventsCompleted { get; }
    CancellationToken Closed { get; }
    void BeginCatchUp();
    void HoldSession(Guid sessionId);
    void ReleaseSession(Guid sessionId);
    void EndCatchUp();
    int PendingEvents { get; }
    long? LastCatchUpMs { get; set; }
    double OldestPendingEventMs { get; }
    long BeginInventoryRead();
    void ReplaceKnownLiveSessions(IEnumerable<(Guid SessionId, DateTime? Generation)> live, long readStamp);
    void NoteSessionGone(Guid sessionId, DateTime? generation);
    void NoteSessionConfirmed(Guid sessionId);
    ISessionRunnerClient RecoveryClient { get; }
    PhoneHomeActiveObserver? TakeSlowWarning();
    string DiagnosticsJson();
    void ObservePhase(int worker, Guid sessionId, string eventName, string phase);
    Task ObserveEventsAsync(int concurrency, Func<int, string?, SessionRunnerEvent, CancellationToken, Task> observe,
        Action<string?, Exception> failed, CancellationToken ct);
}
