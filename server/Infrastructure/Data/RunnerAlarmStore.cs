using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class RunnerAlarmStore(AppDbContext db) : IRunnerAlarmStore
{
    private static readonly AgentTaskStatus[] OpenStatuses =
    [
        AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked,
    ];

    public async Task<List<string>> ListRepositoryPathsAsync(CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking()
            .Where(project => project.ArchivedAt == null && project.LocalRepositoryPath != null && project.LocalRepositoryPath != "")
            .Select(project => project.LocalRepositoryPath!)
            .ToListAsync(ct);
        var open = await db.AgentTasks.AsNoTracking()
            .Where(task => task.RepoPath != null && task.RepoPath != "")
            .Where(task => OpenStatuses.Contains(task.Status))
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(task => task.RepoPath!)
            .ToListAsync(ct);
        var pending = await db.AgentTaskLandRequests.AsNoTracking()
            .Where(request => request.IsPending)
            .Join(db.AgentTasks.Where(task => task.RepoPath != null && task.RepoPath != ""),
                request => request.TaskId, task => task.Id, (_, task) => task.RepoPath!)
            .ToListAsync(ct);
        return [.. projects, .. open, .. pending];
    }

    public Task<RunnerAlarmQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => message.Id == messageId)
            .Select(message => new RunnerAlarmQueuedMessage(message.Status, message.DeliveryAttempts))
            .SingleOrDefaultAsync(ct);

    public Task<List<Guid>> ListUnattemptedPendingSessionsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken ct) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(message => messageIds.Contains(message.Id) && message.Status == QueuedMessageStatus.Pending && message.DeliveryAttempts == 0)
            .Select(message => message.AgentSessionId)
            .Distinct()
            .ToListAsync(ct);

    public Task<List<RunnerAlarmPinnedTask>> ListPinnedTasksAsync(string runnerId, CancellationToken ct) =>
        db.AgentTasks.AsNoTracking()
            .Where(task => task.RunnerId == runnerId && OpenStatuses.Contains(task.Status))
            .Where(AgentTaskRoles.NotSpecialist)
            .Select(task => new RunnerAlarmPinnedTask(task.Id, task.ParentSessionId, task.ReplyTo))
            .ToListAsync(ct);

    public Task<int> CountLiveSessionsAsync(string runnerId, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().CountAsync(session => session.RunnerId == runnerId
            && (session.Status == SessionStatus.Created || session.Status == SessionStatus.Starting
                || session.Status == SessionStatus.Running || session.Status == SessionStatus.Stopping), ct);
}
