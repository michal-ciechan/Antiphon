using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public static class StandingRecoveryQuery
{
    // Include legacy feed rows even for disabled agents, and failures with no supervision history.
    public static Task<List<StandingRecoveryCandidate>> ListAsync(AppDbContext db, CancellationToken ct) =>
        (from agent in db.Agents.AsNoTracking()
         join supervision in db.AgentSupervisionStates.AsNoTracking() on agent.Id equals supervision.AgentId into states
         from state in states.DefaultIfEmpty()
         where state.ContinuityHeldAt != null || state.HerdrFailureHeldAt != null
            || agent.AlwaysOn && (agent.Status == AgentStatus.Failed || state.LivenessLatchedAt != null)
         select new StandingRecoveryCandidate(agent, state)).ToListAsync(ct);
}
