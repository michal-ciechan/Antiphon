using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Reacts to a <c>CompactBoundary</c> transcript entry: records an Info-level
/// <see cref="AgentIncidentKind.ContextCompacted"/> incident (timeline row, NO alert — compaction
/// is normal operation) and, for agents with a channel preamble configured
/// (<c>Agent.SystemPromptAppend</c>), queues the recovery note telling the agent to re-read its
/// workspace files. The channel contract itself needs no re-injection — it lives in the system
/// prompt, which survives compaction by construction (the appended-system-prompt canary pins this).
///
/// Replay-proof: <c>TranscriptTailer</c> restarts at offset 0 on every runner restart/adoption and
/// republishes every historical event, so dedupe is a persisted per-session high-water mark
/// (<c>AgentSession.CompactionRecoveryWatermark</c>) — an incident-row check would be defeated by
/// incident pruning. The in-memory latch just keeps the common same-process replay cheap.
/// </summary>
public sealed class CompactionRecoveryService(IServiceScopeFactory scopeFactory)
{
    private readonly ConcurrentDictionary<Guid, long> _handledSequences = new();

    public async Task OnCompactBoundaryAsync(Guid sessionId, long sequence, CancellationToken ct)
    {
        using (var rulesScope = scopeFactory.CreateScope())
        {
            var rulesStore = rulesScope.ServiceProvider.GetRequiredService<ICompactionRecoveryStore>();
            if (await rulesStore.UsesGrokRulesAsync(sessionId, ct))
            {
                await rulesScope.ServiceProvider.GetRequiredService<GrokRulesRefreshService>().ReconcileAsync(sessionId, ct);
                return;
            }
        }
        // Cheap same-process dedupe; the durable check below is the one that matters.
        var seen = _handledSequences.GetOrAdd(sessionId, 0);
        if (sequence <= seen)
            return;
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICompactionRecoveryStore>();
        var session = await store.FindSessionAsync(sessionId, ct);
        if (session is null || session.CompactionRecoveryWatermark >= sequence) return;
        var agent = await store.FindStandingAgentAsync(sessionId, ct);
        var runtime = scope.ServiceProvider.GetRequiredService<ICompactionRecoveryRuntime>();
        var recoveryBody = string.IsNullOrWhiteSpace(agent?.SystemPromptAppend) ? null : ChannelPreamble.RecoveryNoteBody;
        var compactionBody = session.AgentKind == AgentKind.ClaudeCode ? null
            : await runtime.ReadInstructionsNoteAsync(session, ct);

        // The transcript action remains the durable obligation until these stable queue keys
        // exist. An interrupted second enqueue retries without duplicating the first note.
        if (recoveryBody is not null)
            await runtime.EnqueueAsync(sessionId, recoveryBody, $"compaction:{sequence}:recovery", ct);
        if (compactionBody is not null)
            await runtime.EnqueueAsync(sessionId, compactionBody, $"compaction:{sequence}:instructions", ct);

        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var writer = scope.ServiceProvider.GetRequiredService<ISetBasedWriter>();
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var advanced = await writer.UpdateAsync<AgentSession>(s => s.Id == sessionId
            && (s.CompactionRecoveryWatermark == null || s.CompactionRecoveryWatermark < sequence),
            [ColumnValue<AgentSession>.Of(s => s.CompactionRecoveryWatermark, sequence)], ct);
        if (advanced > 0 && agent is not null)
        {
            await runtime.RecordIncidentAsync(agent.Id, sessionId, sequence, ct);
            await unitOfWork.SaveAsync(ct);
        }
        await tx.CommitAsync(ct);
        _handledSequences.AddOrUpdate(sessionId, sequence, (_, prior) => Math.Max(prior, sequence));
    }
}
