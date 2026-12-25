using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-2419: the Application-owned port through which the phone-home runner directory records a
/// runner's heartbeat host sample. <c>HostStatsCache</c> implements it, so Infrastructure never names
/// the concrete Application cache.
/// </summary>
public interface IHostStatsRecorder
{
    void Record(string hostId, RunnerHostStatsDto dto);
}
