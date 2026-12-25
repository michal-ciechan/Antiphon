using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AgentTaskDispatcher
{
    private readonly IGitHubReviewPickupStore? _pickupStore;

    private async Task<DispatchOneResult> DispatchPickupAsync(AgentTask task, DateTime now,
        AdmissionCandidate? candidate, CancellationToken ct)
    {
        if (await RefuseParallelAsync(task, ct))
            return await FinishParallelHoldAsync(task, ct);

        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = $"Verification {task.Id:N}", Slug = $"verify-{task.Id:N}",
            Kind = task.AgentKind, ModelLevel = task.ModelLevel, WorkingDirectory = task.WorkingDirectory,
            IsPoolDelegate = true, Status = AgentStatus.Running, CreatedAt = now, UpdatedAt = now
        };
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), AgentKind = task.AgentKind, DefinitionName = GitHubReviewWorker.Definition,
            EffectiveModelId = ModelLevelAliases.ForLaunch(task.AgentKind, task.ModelLevel),
            Cwd = task.WorkingDirectory, Status = SessionStatus.Running, StartedAt = now, CreatedAt = now, LastSeenAt = now
        };
        agent.PersistentSessionId = session.Id.ToString();
        _store.Add(agent);
        _store.Add(session);
        task.AgentId = agent.Id;
        task.AgentName = agent.Name;
        task.AgentSessionId = session.Id;
        task.Status = AgentTaskStatus.Dispatched;
        task.DispatchedAt = now;
        task.ConcurrencyToken = Guid.NewGuid();
        _store.Tasks.AddTaskEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, AgentSessionId = session.Id, At = now,
            Type = AgentTaskEventType.Dispatched, ModelLevel = task.ModelLevel,
            Detail = $"Verification only ({session.EffectiveModelId})"
        });
        await _store.SaveAsync(ct);
        if (await ConsumeAndCommitLaunchAsync(task, session.Id, ct) != LaunchCommit.Committed)
            return DispatchOneResult.NotClaimed;
        _launchQueue.ResumeInterrupted(session.Id, agent.Id);
        if (candidate != null) candidate.LaunchAccepted = true;
        return DispatchOneResult.Dispatched;
    }
}
