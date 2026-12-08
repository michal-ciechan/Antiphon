using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9, round (d): the reads behind <c>CardDiagnosisSweep</c>, on the scoped context.</summary>
public interface ICardDiagnosisSweepStore
{
    /// <summary>
    /// Untracked unarchived cards on unarchived boards in one of <paramref name="openStatuses"/> with no Labels diagnosis
    /// at or after <paramref name="retryAfter"/> and fewer than <paramref name="maxAttempts"/> non-Applied Labels
    /// diagnoses since the card last changed. Label presence is left to the caller (LabelsJson is jsonb).
    /// </summary>
    Task<List<Card>> ListCandidatesAsync(
        CardStatus[] openStatuses, DateTime retryAfter, int maxAttempts, CancellationToken ct);

    /// <summary>The summed cost of Diagnose tasks created in [<paramref name="start"/>, <paramref name="end"/>) (EF coalesces an empty sum to 0).</summary>
    Task<decimal?> SumDiagnoseCostAsync(DateTime start, DateTime end, CancellationToken ct);
}
