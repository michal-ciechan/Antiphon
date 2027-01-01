using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// The one grant order (CARD-0447). A re-armed wait rejoins at <see cref="CapacityRecoveryWait.DueAt"/>;
/// every other wait stays at <see cref="CapacityRecoveryWait.BlockedAt"/>. Persistence orders by
/// <see cref="GrantOrderAt"/>; the in-memory comparison uses <see cref="Apply"/>.
/// </summary>
public static class CapacityRecoveryGrantOrder
{
    public const string GrantExpiredReason = "grant-expired";
    public const string NewWallWaveReason = "new-wall-wave";

    public static readonly Expression<Func<CapacityRecoveryWait, DateTime>> GrantOrderAt =
        wait => wait.OutcomeReason == GrantExpiredReason || wait.OutcomeReason == NewWallWaveReason
            ? wait.DueAt ?? wait.BlockedAt
            : wait.BlockedAt;

    private static readonly Func<CapacityRecoveryWait, DateTime> Compiled = GrantOrderAt.Compile();

    public static DateTime Apply(CapacityRecoveryWait wait) => Compiled(wait);
}
