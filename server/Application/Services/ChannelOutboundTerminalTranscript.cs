using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The terminal transcript proof. CARD-1729 Phase 9: the session and stored-row reads go through the caller's
/// <see cref="IChannelOutboundTerminalTranscriptStore"/> (the dispatcher passes one over its scope's context); the runner
/// and the session runtime still come from <c>services</c>.
/// </summary>
internal static class ChannelOutboundTerminalTranscript
{
    internal sealed record Proof(DateTime Generation, IReadOnlySet<long> StoredSequences);
    // Null means unknown, including old/unreachable runners, stale generations and partial persistence.
    internal static async Task<Proof?> CatchUpAsync(IChannelOutboundTerminalTranscriptStore store, IServiceProvider services,
        Guid sessionId, CancellationToken ct)
    {
        var session = await store.FindSessionAsync(sessionId, ct);
        if (session is null || session.Status is not (SessionStatus.Stopped or SessionStatus.Failed)) return null;
        var runner = services.GetService<ISessionRunnerClient>();
        var runtime = services.GetService<AgentSessionRuntime>();
        if (runner is null || runtime is null) return null;
        Dtos.SessionRunnerTranscriptDto snapshot;
        try { snapshot = await runner.GetTranscriptAsync(sessionId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (!snapshot.TerminalComplete || snapshot.SessionId != sessionId
            || snapshot.AcceptedStartedAt != session.StartedAt || snapshot.Entries.Count == 0
            || snapshot.Entries.Any(e => e.SessionId != sessionId)
            || snapshot.LastSequence != snapshot.Entries[^1].Sequence) return null;
        await runtime.PersistTranscriptAsync(sessionId, snapshot.Entries);
        var matchedSequences = new HashSet<long>();
        // UUID identity survives runner sequence rebasing. Check payload as well: a metadata stub
        // or an ignored failed insert is not proof of a complete persisted transcript.
        foreach (var page in snapshot.Entries.Chunk(128))
        {
            var uuids = page.Where(e => e.Uuid != null).Select(e => e.Uuid!).ToArray();
            var sequences = page.Where(e => e.Uuid == null).Select(e => e.Sequence).ToArray();
            var stored = await store.ListStoredEntriesAsync(sessionId, uuids, sequences, ct);
            foreach (var entry in page)
            {
                var match = stored.FirstOrDefault(t => (entry.Uuid is null ? t.Sequence == entry.Sequence : t.Uuid == entry.Uuid)
                    && t.Kind == entry.Kind && TranscriptEnvironment.MatchesPayload(entry, t.Text, t.ToolInput)
                    && t.StopReason == entry.StopReason && t.IsApiError == entry.IsApiError);
                if (match is null) return null;
                matchedSequences.Add(match.Sequence);
            }
        }
        return await store.IsStillTerminalAsync(sessionId, session.StartedAt, ct)
            ? new Proof(session.StartedAt, matchedSequences) : null;
    }
}
