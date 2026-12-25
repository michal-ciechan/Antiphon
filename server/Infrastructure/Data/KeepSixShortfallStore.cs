using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class KeepSixShortfallStore(AppDbContext db) : IKeepSixShortfallStore
{
    public async Task<IReadOnlyDictionary<Guid, Guid>> ReadBoardProjectsAsync(Guid[] boardIds, CancellationToken ct) =>
        boardIds.Length == 0
            ? new Dictionary<Guid, Guid>()
            : await db.Boards.AsNoTracking()
                .Where(board => boardIds.Contains(board.Id))
                .ToDictionaryAsync(board => board.Id, board => board.ProjectId, ct)
                .ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> ReadCandidatesAsync(
        Guid[] boardIds, DateTime asOf, CancellationToken ct)
    {
        var selection = await PipelineBacklogSelection.SelectAsync(db, PipelineScope.Fleet, asOf, ct, boardIds)
            .ConfigureAwait(false);
        return selection.Candidates.GroupBy(card => card.BoardId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(card => card.Identifier).ToArray());
    }

    public async Task<IReadOnlyDictionary<Guid, KeepSixProjectRollup>> ReadProjectRollupsAsync(
        Guid[] projectIds, CancellationToken ct)
    {
        // The cards tab polls this every five seconds. Open is a count of Queued, Dispatched,
        // and Working rows; last dispatch and completion are MAX aggregates, so a terminal row
        // still supplies its timestamp without the GET loading every task.
        var byProject = new Dictionary<Guid, KeepSixProjectRollup>();
        if (projectIds.Length > 0)
        {
            var rollups = await db.AgentTasks.AsNoTracking()
                .Where(task => task.ProjectId != null && projectIds.Contains(task.ProjectId.Value))
                .Where(AgentTaskRoles.NotSpecialist)
                .GroupBy(task => task.ProjectId)
                .Select(group => new
                {
                    ProjectId = group.Key,
                    Open = group.Count(task =>
                        task.Status == AgentTaskStatus.Queued
                        || task.Status == AgentTaskStatus.Dispatched
                        || task.Status == AgentTaskStatus.Working),
                    LastCreated = group.Max(task => (DateTime?)task.CreatedAt),
                    LastCompleted = group.Max(task => task.CompletedAt),
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var rollup in rollups)
            {
                if (rollup.ProjectId is Guid projectId)
                    byProject[projectId] = new KeepSixProjectRollup(rollup.Open, rollup.LastCreated, rollup.LastCompleted);
            }
        }
        return byProject;
    }
}
