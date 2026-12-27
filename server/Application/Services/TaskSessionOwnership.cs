using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>Whom a session serves, seen from one task.</summary>
public enum TaskSessionUser
{
    /// <summary>The data does not decide it. Whoever wants to stop something leaves the session alone.</summary>
    Unknown,

    /// <summary>
    /// Nobody but this task, as far as open tasks and the generation say. A new attempt or a cancel of this task may
    /// stop it. It is not a permission to clean up: pending messages, open child tasks, a later task that ended in the
    /// same session and the release rules of the agent are not looked at here.
    /// </summary>
    Owner,

    /// <summary>It goes on without this task.</summary>
    Others,
}

/// <param name="Why">The reason as a clause for a message, for example "another open task works in it".</param>
public readonly record struct TaskSessionAnswer(TaskSessionUser User, string Why);

/// <summary>
/// CARD-2805. The one definition of whether a session still belongs to a task. It reads two rows, asks no runner, stops
/// nothing and writes nothing. It does not say whether the session is idle, and the answer can be old a moment later.
/// </summary>
public static class TaskSessionOwnership
{
    public static async Task<TaskSessionAnswer> AskAsync(
        IAgentTaskStore store, AgentTask task, AgentSession session, CancellationToken ct)
    {
        // The row is not live, so it says nothing about its process.
        if (session.Status is not (SessionStatus.Starting or SessionStatus.Running))
            return new(TaskSessionUser.Unknown, $"its row is {session.Status}");
        // Another open task is bound to this session, whoever's agent it is.
        if (await store.SessionHasOtherOpenTaskAsync(session.Id, task.Id, ct))
            return new(TaskSessionUser.Others, "another open task works in it");
        // The task lost its session, or the caller mixed up two rows.
        if (task.AgentSessionId != session.Id)
            return new(TaskSessionUser.Unknown, "the task does not name it as its session");
        // Without the agent nobody can say whether it is a pool delegate. The row of a retired delegate is deleted.
        if (task.AgentId is not Guid agentId || await store.FindAgentUntrackedAsync(agentId, ct) is not { } agent)
            return new(TaskSessionUser.Unknown, "its agent cannot be found");
        // A pool delegate works for tasks only, and no other one is open.
        if (agent.IsPoolDelegate)
            return new(TaskSessionUser.Owner, "no other open task works in it");
        // The conversation of a standing agent goes on after a task.
        if (AgentTaskService.IsSettled(task.Status))
            return new(TaskSessionUser.Others, "its standing agent goes on after this task");
        // The open task was never dispatched, so its generation of the session is not known.
        if (task.DispatchedAt is not { } dispatched)
            return new(TaskSessionUser.Unknown, "the task has no dispatch time");
        // Somebody started the standing agent again, so the process of the task is gone.
        if (session.StartedAt > dispatched && !SessionGeneration.Equal(session.StartedAt, dispatched))
            return new(TaskSessionUser.Others, "its standing agent was started again after this task was dispatched");
        // The open task still works in the generation that it was dispatched to.
        return new(TaskSessionUser.Owner, "this task still works in it");
    }
}
