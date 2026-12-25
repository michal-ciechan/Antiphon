using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>The latest task bound to a session, plus the owner task (Queued, Dispatched, Working or Blocked) when that is a different row.</summary>
public sealed record SeatBoundTask(
    Guid Id,
    AgentTaskStatus Status,
    int Attempt,
    AgentTaskRole Role,
    Guid? CardId,
    Guid? BoardId,
    Guid? AgentId,
    DateTime? CompletedAt);

/// <summary>The owner's current-attempt park episode, or null when that attempt has no park row.</summary>
public sealed record SeatParkRow(
    Guid ParkId,
    AgentTaskParkState State,
    string ReasonCode,
    Guid? ReleaseId,
    AgentTaskParkSyncState SyncState);

/// <summary>
/// Desktop facts for one runner session. <see cref="OpenTaskId"/> is the owner task: the latest
/// Queued, Dispatched, Working or Blocked task bound to the session. <see cref="LatestTask"/> is
/// the newest task on the session regardless of status.
/// </summary>
public readonly record struct SeatDesktopRow(
    bool Live,
    string? Status,
    Guid? OpenTaskId,
    SeatBoundTask? LatestTask,
    DateTime? BlockedAt,
    bool PooledWarm,
    bool PublicationReceipt,
    SeatParkRow? Park = null);
