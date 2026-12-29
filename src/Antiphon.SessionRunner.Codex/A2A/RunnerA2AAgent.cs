using System.Text.Json;
using A2A;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// The endpoint's one <see cref="IAgentHandler"/>: routes each task to Grok, Codex or Claude. A new context takes the agent its
/// first message names in the <c>antiphon.agent</c> metadata key, or <see cref="RunnerA2ASettings.DefaultAgent"/>; the
/// context then stays with that agent, whose session it holds. A later message may repeat the name or omit it; naming the
/// other agent is rejected (start a new context instead).
/// </summary>
public sealed class RunnerA2AAgent : IAgentHandler
{
    private readonly IRunnerA2AAgent[] _agents;
    private readonly RunnerA2ASettings _settings;
    private readonly RunnerA2ATaskEnds _ends;

    public RunnerA2AAgent(IEnumerable<IRunnerA2AAgent> agents, RunnerA2ASettings settings, RunnerA2ATaskEnds ends)
    {
        _ends = ends;
        _settings = settings;
        // In the Agents setting's order, which the card's skills follow too.
        var order = settings.AgentNames.ToList();
        _agents = agents.OrderBy(agent => order.IndexOf(agent.Name) is var index and >= 0 ? index : int.MaxValue).ToArray();
    }

    public IReadOnlyList<string> Names => _agents.Select(agent => agent.Name).ToArray();

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        // The SDK needs the initial task before it can apply a status update, even if routing throws.
        await new TaskUpdater(eventQueue, context.TaskId, context.ContextId).SubmitAsync(cancellationToken: cancellationToken);
        try
        {
            await RouteAsync(context, eventQueue, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Agent cleanup has unwound, so the context and slot are free when the failure becomes visible.
            await _ends.FailAsync(context, eventQueue, exception, cancellationToken);
        }
    }

    private async Task RouteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        string? requested = null;
        if (context.Message.Metadata?.TryGetValue(HeadlessA2AAgent.AgentKey, out var value) == true)
        {
            requested = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToLowerInvariant() : null;
            if (requested is null || _agents.All(agent => agent.Name != requested))
            {
                await RejectAsync(context, eventQueue,
                    $"{HeadlessA2AAgent.AgentKey} must be one of {string.Join(", ", Names)}.", cancellationToken);
                return;
            }
        }

        var owner = _agents.FirstOrDefault(agent => agent.HasContext(context.ContextId));
        if (owner is not null && requested is not null && owner.Name != requested)
        {
            await RejectAsync(context, eventQueue,
                $"This context runs on {owner.Name}; it cannot switch to {requested}. Start a new context for {requested}.",
                cancellationToken);
            return;
        }

        var name = requested ?? _settings.DefaultAgentName;
        var target = owner ?? _agents.FirstOrDefault(agent => agent.Name == name);
        if (target is null)
        {
            await RejectAsync(context, eventQueue, $"The {name} agent is not available on this runner.", cancellationToken);
            return;
        }
        await target.ExecuteAsync(context, eventQueue, cancellationToken);
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        await StopTurnAsync(context.TaskId, cancellationToken);
        await new TaskUpdater(eventQueue, context.TaskId, context.ContextId).CancelAsync(cancellationToken: cancellationToken);
    }

    /// <summary>Stops the task's turn on whichever agent runs it. False when none does.</summary>
    public async Task<bool> StopTurnAsync(string taskId, CancellationToken cancellationToken)
    {
        foreach (var agent in _agents)
            if (await agent.StopTurnAsync(taskId, cancellationToken))
                return true;
        return false;
    }

    private async Task RejectAsync(RequestContext context, AgentEventQueue eventQueue, string reason,
        CancellationToken cancellationToken)
    {
        var end = await _ends.WriteAsync(eventQueue, _ends.Status(context, TaskState.Rejected, HeadlessA2AAgent.AgentText(reason)));
        await _ends.SaveAsync(context, end, cancellationToken);
    }
}
