namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1470: the build-slot note a landing verifier appends to
/// <see cref="Domain.Entities.AgentTaskLanding.VerificationCommand"/> after <see cref="Marker"/>.
/// A Core value (CARD-1729) so the landing evidence DTO can read it without the landing protocol.
/// </summary>
public static class LandingBuildSlotNote
{
    public const string Marker = "; build-slot=";

    /// <summary>The recorded memory-floor wait or fallback of an operation's verifier, if any.</summary>
    public static string? Read(string? verificationCommand) =>
        verificationCommand?.LastIndexOf(Marker, StringComparison.Ordinal) is int at and >= 0
            ? verificationCommand[(at + Marker.Length)..]
            : null;
}
