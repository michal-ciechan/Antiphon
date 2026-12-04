using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IDiagnoseStore
{
    Task<AgentTask?> FindTaskAsync(Guid id, bool tracked, CancellationToken ct);
    Task<Card?> FindCardAsync(Guid id, bool tracked, CancellationToken ct);
    Task<string?> FindCardIdentifierAsync(Guid id, CancellationToken ct);
    Task<decimal> SumSpendAsync(DateTime start, DateTime end, CancellationToken ct);
    Task<DiagnosisLedgerRows> ListAsync(Guid? cardId, Guid? taskId, DateTime? since,
        DiagnosisOutcome? outcome, DiagnosisKind? kind, int take, CancellationToken ct);
    Task<IReadOnlyList<DiagnosisRecord>> ListForStatsAsync(DateTime? start, CancellationToken ct);
    void AddEvent(AgentTaskEvent taskEvent);
    void AddDiagnosis(DiagnosisRecord diagnosis);
    Task SaveLabelsAsync(string cardIdentifier, CancellationToken ct);
}

public sealed record DiagnosisLedgerRows(
    IReadOnlyList<DiagnosisRecord> Rows,
    IReadOnlyDictionary<Guid, string> Cards,
    IReadOnlyDictionary<Guid, Guid> Tasks);
