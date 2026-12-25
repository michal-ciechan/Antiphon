using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0716 D-2. Drains launches, records what a shutdown interrupts, then stops the host.
/// CARD-1729 Phase 9: the launch reads and events go through an <see cref="IOperatorShutdownStore"/> and the save
/// through the <see cref="IUnitOfWork"/> of a fresh scope; a host without the store (no database) records nothing.
/// </summary>
public sealed class OperatorShutdownCoordinator
{
    private readonly ILaunchDrain _drain;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IOptions<OperatorSettings> _settings;
    private readonly ILogger<OperatorShutdownCoordinator> _logger;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;

    public OperatorShutdownCoordinator(
        ILaunchDrain drain,
        IHostApplicationLifetime lifetime,
        IOptions<OperatorSettings> settings,
        ILogger<OperatorShutdownCoordinator> logger,
        IServiceScopeFactory scopes,
        TimeProvider clock)
    {
        _drain = drain;
        _lifetime = lifetime;
        _settings = settings;
        _logger = logger;
        _scopes = scopes;
        _clock = clock;
    }

    public async Task StopAsync(string? reason, CancellationToken ct = default)
    {
        var seconds = _settings.Value.ShutdownDrainSeconds;
        var drained = true;
        var sw = Stopwatch.StartNew();
        if (seconds > 0)
        {
            try
            {
                await _drain.WaitForIdleAsync(TimeSpan.FromSeconds(seconds), ct);
            }
            catch (OperationCanceledException)
            {
                drained = false;
            }
        }

        IReadOnlyList<Guid> starting = [];
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetService<IOperatorShutdownStore>();
            if (store is not null)
                starting = await RecordInterruptedLaunchesAsync(store, scope.ServiceProvider.GetRequiredService<IUnitOfWork>(),
                    reason, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Operator shutdown could not record interrupted launches");
        }

        _logger.LogInformation(
            "Operator shutdown: reason={Reason} drained={Drained} in {DrainMs}ms; starting launches {Count} ({SessionIds})",
            reason, drained, (int)sw.ElapsedMilliseconds, starting.Count, string.Join(',', starting));
        _lifetime.StopApplication();
    }

    /// <summary>
    /// Distinct Starting sessions that have a Dispatched task, the same set
    /// <see cref="RecordInterruptedLaunchesAsync"/> records. The 202 body reports this
    /// count before the drain; a database fault logs and returns 0 so the shutdown still answers.
    /// </summary>
    public async Task<int> CountStartingLaunchesAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetService<IOperatorShutdownStore>();
            if (store is null)
                return 0;
            var startingIds = await store.ListStartingSessionIdsAsync(ct);
            if (startingIds.Count == 0)
                return 0;
            return await store.CountDispatchedSessionsAsync(startingIds, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Operator shutdown could not count starting launches");
            return 0;
        }
    }

    public async Task<IReadOnlyList<Guid>> RecordInterruptedLaunchesAsync(
        IOperatorShutdownStore store, IUnitOfWork work, string? reason, CancellationToken ct)
    {
        var sessions = await store.ListStartingSessionsAsync(ct);
        if (sessions.Count == 0)
            return [];

        var ids = sessions.Select(s => s.Id).ToArray();
        var tasks = await store.ListDispatchedLaunchesAsync(ids, ct);
        if (tasks.Count == 0)
            return [];

        var runnerBySession = sessions.ToDictionary(s => s.Id, s => s.RunnerId);
        var now = _clock.GetUtcNow().UtcDateTime;
        var recorded = new List<Guid>();
        foreach (var task in tasks)
        {
            runnerBySession.TryGetValue(task.SessionId, out var runnerId);
            var runner = string.IsNullOrWhiteSpace(runnerId) ? "local" : runnerId;
            store.AddEvent(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = task.TaskId,
                Type = AgentTaskEventType.Warning,
                Detail =
                    $"launch interrupted by an operator shutdown (reason={reason}) while Starting on runner '{runner}'; "
                    + "the restart reconciler re-attaches it if the runner holds it, or fails it with a restart reason",
                At = now,
            });
            if (!recorded.Contains(task.SessionId))
                recorded.Add(task.SessionId);
        }

        await work.SaveAsync(ct);
        return recorded;
    }
}
