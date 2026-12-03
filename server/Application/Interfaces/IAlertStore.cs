using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IAlertStore
{
    Task<bool> ExistsAsync(Guid id, CancellationToken ct);
    Task<bool> IsQueuedRevisionAsync(Guid taskId, Guid revision, CancellationToken ct);
    Task<int> TryAdvanceAdmissionAsync(AdmissionQueueEntry entry, CancellationToken ct);
    void Add(Alert alert);
    void Detach(Alert alert);
}

public sealed record AdmissionQueueEntry(Guid TaskId, Guid Revision, string Kind, Guid Id, DateTime EnteredAt, int Attempt);
