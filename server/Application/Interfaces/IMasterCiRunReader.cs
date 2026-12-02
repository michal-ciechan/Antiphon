namespace Antiphon.Server.Application.Interfaces;

public interface IMasterCiRunReader
{
    Task<MasterCiReadResult> ReadAsync(CancellationToken cancellationToken);
}

public enum MasterCiReadOutcome
{
    Observed,
    NoConclusiveRun,
    InvalidTarget,
    CredentialUnavailable,
    CredentialTimeout,
    ProcessUnavailable,
    TimedOut,
    Truncated,
    RateLimited,
    CommandFailed,
    InvalidResponse
}

public enum MasterCiConclusion
{
    Success,
    Failure,
    TimedOut,
    StartupFailure
}

public sealed record MasterCiRun(
    long RunId,
    long RunNumber,
    int Attempt,
    string HeadSha,
    MasterCiConclusion Conclusion,
    DateTimeOffset UpdatedAt,
    Uri RunUrl);

public sealed record MasterCiReadResult(MasterCiReadOutcome Outcome, MasterCiRun? Run = null);
