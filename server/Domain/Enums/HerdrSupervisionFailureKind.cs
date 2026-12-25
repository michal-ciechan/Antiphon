namespace Antiphon.Server.Domain.Enums;

/// <summary>Classified terminal evidence for one Herdr process attempt; null evidence is unknown.</summary>
public enum HerdrSupervisionFailureKind
{
    NonQualifying = 0,
    PaneClosed = 1,
    ChildGone = 2,
    DetectTimeout = 3,

    /// <summary>
    /// GitHub #188: the attempt ended while the server was down (it started under an earlier server process and its
    /// end was first recorded right after this one booted). The server's outage, not the seat's: it neither counts
    /// toward the Herdr failure hold nor resets the streak. Assigned when the supervision state consumes the attempt
    /// (<c>ServerBootClock</c>); the session row keeps its runner evidence.
    /// </summary>
    ServerUnreachable = 4,
}
