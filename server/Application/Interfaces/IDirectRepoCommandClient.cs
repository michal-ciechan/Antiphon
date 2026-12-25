using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #256: Command schedules' commands on the direct-mode (desktop) runner, over loopback HTTP (<see cref="DirectRepoCommandWire"/>)
/// with the transport secret. The same requests and answers as the phone-home operations (GitHub #257).
/// </summary>
public interface IDirectRepoCommandClient
{
    /// <summary>Starts a run. Null when the runner could not be asked (not listening, not opted in); a refusal is a done status with its error.</summary>
    Task<PhoneHomeRepoCommandStatus?> RunRepoCommandAsync(PhoneHomeRunRepoCommandRequest request, CancellationToken ct);

    /// <summary>How a started run is doing. Null when the runner could not say now (ask again on the next poll).</summary>
    Task<PhoneHomeRepoCommandStatus?> RepoCommandStatusAsync(PhoneHomeRepoCommandStatusRequest request, CancellationToken ct);
}
