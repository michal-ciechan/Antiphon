using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="ITaskProgressStore"/>. The transcript rows are given; the Working
/// read is scripted (<see cref="Working"/>), not computed from them, so keep tests of the shared Working rule on
/// PostgreSQL.
/// </summary>
internal sealed class InMemoryTaskProgressStore : ITaskProgressStore
{
    public List<TaskProgressTranscriptRow> Rows { get; } = [];
    public List<long> SupervisionPromptSequences { get; } = [];
    public int PendingDelegations { get; set; }
    public bool Working { get; set; } = true;
    public int WorkingReads { get; private set; }

    public Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct)
    {
        WorkingReads++;
        return Task.FromResult(Working);
    }

    public Task<List<TaskProgressTranscriptRow>> LoadTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Rows.ToList());

    public Task<List<long>> ListSupervisionPromptSequencesAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(SupervisionPromptSequences.ToList());

    public Task<int> CountPendingDelegationsAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(PendingDelegations);
}
