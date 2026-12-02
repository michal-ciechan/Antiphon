using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The standing-specialist role and the physical-seat test, in Core so callers outside the server
/// assembly (the Herdr placement lock) can ask it. <c>StandingSpecialistSeatPolicy</c> owns the
/// rest of the V1 standing-specialist policy and forwards its <c>Role</c> and <c>IsCheck(Agent)</c> here.
/// </summary>
public static class StandingSpecialistSeats
{
    /// <summary>V1's standing-specialist subsystem is Check-only by schema (CARD-0415).</summary>
    public const AgentTaskRole Role = AgentTaskRole.Check;

    /// <summary>Any physical seat: the logical owner or one of its declared alternates.</summary>
    public static bool IsSeat(Agent agent) => agent.StandingSpecialistRole == Role;
}
