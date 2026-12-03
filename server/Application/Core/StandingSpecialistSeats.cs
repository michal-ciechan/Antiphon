using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Standing-specialist identity shared by seat policy, persistence and the Herdr placement lock.
/// </summary>
public static class StandingSpecialistSeats
{
    /// <summary>V1's standing-specialist subsystem is Check-only by schema (CARD-0415).</summary>
    public const AgentTaskRole Role = AgentTaskRole.Check;

    /// <summary>A physical seat whose logical owner is somebody else.</summary>
    public static readonly Expression<Func<Agent, bool>> Alternate =
        a => a.StandingSpecialistRole == Role && a.StandingSpecialistOwnerId != a.Id;

    /// <summary>The logical owner — the seat that owns itself.</summary>
    public static readonly Expression<Func<Agent, bool>> Owner =
        a => a.StandingSpecialistRole == Role && a.StandingSpecialistOwnerId == a.Id;

    /// <summary>Work admitted to a standing seat.</summary>
    public static readonly Expression<Func<AgentTask, bool>> SeatWork = t => t.Role == Role;

    /// <summary>The logical owner or the compatibility seat awaiting adoption.</summary>
    public static Expression<Func<Agent, bool>> OwnerOrSlug(string slug) =>
        a => a.Slug == slug || (a.StandingSpecialistRole == Role && a.StandingSpecialistOwnerId == a.Id);

    /// <summary>Any physical seat: the logical owner or one of its declared alternates.</summary>
    public static bool IsSeat(Agent agent) => agent.StandingSpecialistRole == Role;
}
