using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public enum RunnerHostPollStatus
{
    Received,
    Offline,
    TimedOut,
    Unsupported,
}

public readonly record struct RunnerHostPollResult<T>(RunnerHostPollStatus Status, T? Value = null)
    where T : class
{
    public bool Unavailable => Status is RunnerHostPollStatus.Offline or RunnerHostPollStatus.TimedOut;
}

/// <summary>Nonthrowing outcomes for expected conditions from periodic host observations.</summary>
public interface IRunnerHostPollClient
{
    /// <summary>The connection generation for a remote runner. Direct HTTP has no generation.</summary>
    long? ConnectionEpoch => null;

    Task<RunnerHostPollResult<RunnerHostStatsDto>> PollHostStatsAsync(CancellationToken ct);
    Task<RunnerHostPollResult<HostLoadHistoryPage>> PollHostHistoryAsync(string? after, CancellationToken ct);
}
