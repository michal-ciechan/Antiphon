using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the tasks whose <c>refs/antiphon/{land,progress}/&lt;task&gt;/</c> refs must stay (CARD-1432 D-5,
/// with the CARD-1446 D-3 and D-4 corrections). The rule is a set of row clauses over tasks, land requests,
/// landings, sync debts and worktree retirements; it lives with the EF implementation, whose clause test pins it.
/// A task with no row is not protected.
/// </summary>
public interface IRefProtectionReader
{
    /// <summary>The protected subset of <paramref name="taskIds"/>, or the whole protected set when it is null.</summary>
    Task<HashSet<Guid>> ProtectedTaskIdsAsync(IReadOnlyCollection<Guid>? taskIds, CancellationToken ct);
}

/// <summary>CARD-1729 Phase 9: one task's landing operations, as <c>LandRefRetention</c> weighs them.</summary>
public interface ILandingOperationReader
{
    /// <summary>Every landing operation of the task, untracked, in no particular order.</summary>
    Task<IReadOnlyList<LandingOperationRow>> OperationsAsync(Guid taskId, CancellationToken ct);
}

public sealed record LandingOperationRow(Guid Id, LandPhase Phase, DateTime CreatedAt, DateTime UpdatedAt);
