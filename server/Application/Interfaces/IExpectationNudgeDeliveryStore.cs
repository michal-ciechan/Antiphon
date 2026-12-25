using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public sealed record ExpectationNudgeAgent(Guid Id, bool IsPoolDelegate, string? PersistentSessionId);
public sealed record ExpectationNudgeSession(Guid? StandingAgentId, SessionStatus Status, DateTime StartedAt);
public sealed record ExpectationNudgeReceiptCandidate(string? Text, DateTime? Timestamp, DateTime CreatedAt, long Sequence);

public sealed record ExpectationNudgeAuditTarget(Guid? DestinationSessionId, Guid AuditCommentId, string CheckEventIdsJson);

public interface IExpectationNudgeDeliveryStore
{
    Task<ExpectationNudge?> FindNudgeAsync(Guid id, CancellationToken ct);
    Task<string> ResolveConfigDigestAsync(ExpectationDirectiveSettings directive, ExpectationTimingSettings timing, CancellationToken ct);
    Task<ExpectationNudgeAgent?> FindAgentAsync(Guid id, CancellationToken ct);
    Task<ExpectationNudgeSession?> FindSessionAsync(Guid id, CancellationToken ct);
    Task<DateTime?> ReadSessionStartAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<ExpectationNudgeReceiptCandidate>> ListReceiptCandidatesAsync(Guid sessionId, long floor, CancellationToken ct);
    Task<int> SetDebtOutcomeAsync(Guid id, ExpectationAttemptState from, ExpectationAttemptState to, DateTime now, CancellationToken ct);
    Task AddAuditAsync(Guid id, string text, string author, DateTime now, CancellationToken ct);
    Task<ExpectationNudgeAuditTarget> ReadHoldAuditTargetAsync(Guid id, CancellationToken ct);
    Task AddHoldAuditAsync(ExpectationNudgeAuditTarget target, string text, string author, DateTime now, CancellationToken ct);
}
