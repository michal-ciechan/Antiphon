using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the candidate-session read behind <c>RemoteControlModalWatchService</c>.</summary>
public interface IRemoteControlModalWatchStore
{
    /// <summary>The Starting, Running or Stopping sessions among <paramref name="runnerSessionIds"/>, untracked.</summary>
    Task<List<AgentSession>> ListLiveSessionsAsync(HashSet<Guid> runnerSessionIds, CancellationToken ct);
}
