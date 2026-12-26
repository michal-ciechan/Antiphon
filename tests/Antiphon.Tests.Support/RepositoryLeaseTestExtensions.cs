using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests;

/// <summary>Contention fixtures that need only a competing owner. Production has no two-argument acquire.</summary>
internal static class RepositoryLeaseTestExtensions
{
    public static Task<RepositoryLease?> TryAcquireAsync(this IRepositoryMutationLease leases,
        string repository, CancellationToken ct) =>
        leases.TryAcquireAsync(repository, new RepositoryLeaseOwnerTag(null, "test-holder"), ct);
}
