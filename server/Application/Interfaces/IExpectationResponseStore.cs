using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IExpectationResponseStore
{
    Task<string> ResolveDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct);
    Task<List<ExpectationNudge>> ReadRotatedPageAsync(string directiveId, bool published, DateTime now, int pageSize, CancellationToken ct);
    Task<DateTime?> FindSessionStartAsync(Guid sessionId, CancellationToken ct);
    Task<List<TranscriptEntry>> ReadPromptsAsync(Guid sessionId, long after, CancellationToken ct);
    Task<long?> FindNextPromptAsync(Guid sessionId, long after, CancellationToken ct);
    Task<List<TranscriptEntry>> ReadAnswersAsync(Guid sessionId, long after, long? before, CancellationToken ct);
    Task<int> TryRecordAnswerAsync(Guid nudgeId, long sequence, DateTime at, CancellationToken ct);
    Task<ExpectationResponsePublication> ReadPublicationAsync(Guid nudgeId, CancellationToken ct);
    Task AddAuditAsync(Guid nudgeId, string detail, string author, TimeProvider time, CancellationToken ct);
}

public sealed record ExpectationResponsePublication(
    ExpectationOperatorOutboxState OperatorOutboxState, int OperatorPublicationOrdinal);
