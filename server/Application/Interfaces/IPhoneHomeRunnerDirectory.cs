using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Phone-home runner state, liveness and connected-client access.</summary>
public interface IPhoneHomeRunnerDirectory : ISessionRunnerDirectory
{
    DateTimeOffset CodexCliEvidenceNow { get; }
    PhoneHomeRunnerStatusDto Status(string runnerId);
    void ApplyState(string runnerId, RunnerState state);
    int? KnownLiveSessionCount(string runnerId);
    IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId);
}
