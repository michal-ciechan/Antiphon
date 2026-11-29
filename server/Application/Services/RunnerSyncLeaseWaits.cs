using System.Collections.Concurrent;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0657 R4. The start of a runner-bound task attempt's settlement sync, shared by its
/// workspace admission and repository lease waits across dispatcher sweeps.
///
/// In memory by design: no task column or settlement evidence records an unsettled attempt, and a
/// server restart only restarts the wait (one more budget), never skips it. An entry is removed as
/// soon as an attempt ends any other way than still waiting.
/// </summary>
public sealed class RunnerSyncLeaseWaits
{
    /// <summary>The one map this server process uses; every sweep's scope builds its own sync service.</summary>
    public static RunnerSyncLeaseWaits Process { get; } = new();

    internal sealed class Wait(DateTimeOffset startedAt)
    {
        public DateTimeOffset StartedAt { get; } = startedAt;
        public volatile bool AdmissionDeferred;
    }

    private readonly ConcurrentDictionary<(Guid TaskId, int Attempt), Wait> _started = new();

    /// <summary>When the task's current wait began: <paramref name="now"/> if none is running.</summary>
    internal Wait Start(Guid taskId, int attempt, DateTimeOffset now) =>
        _started.GetOrAdd((taskId, attempt), static (_, time) => new(time), now);

    /// <summary>The task's wait, if any, is over.</summary>
    public void End(Guid taskId, int attempt) => _started.TryRemove((taskId, attempt), out _);
}
