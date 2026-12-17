using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IGitHubReviewPickupStore
{
    Task<bool> InsertAsync(GitHubReviewPickup pickup, CancellationToken ct);
}
