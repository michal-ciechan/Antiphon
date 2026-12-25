using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class LandRecoveryWitnessStore(AppDbContext db) : ILandRecoveryWitnessStore
{
    public Task<List<AgentTaskLandRequest>> ListOtherRequestsAsync(Guid taskId, Guid currentId, string expectedSourceSha,
        CancellationToken ct) =>
        db.AgentTaskLandRequests.AsNoTracking()
            .Where(r => r.TaskId == taskId && r.Id != currentId && r.ExpectedSourceSha == expectedSourceSha)
            .ToListAsync(ct);
}
