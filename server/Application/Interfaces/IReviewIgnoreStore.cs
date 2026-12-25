using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #344: who ignores which pull request in their review queue.</summary>
public interface IReviewIgnoreStore
{
    /// <summary>Every ignore of these pull requests (<see cref="ReviewPrIgnore.PrKey"/>), by anyone.</summary>
    Task<List<ReviewPrIgnore>> ForPrsAsync(IReadOnlyCollection<string> prKeys, CancellationToken ct);

    /// <summary>Every pull request this person (lower case) ignores.</summary>
    Task<List<ReviewPrIgnore>> ForLoginAsync(string login, CancellationToken ct);

    /// <summary>Adds the ignore, or replaces the person's earlier one of the same pull request (its time and snapshot).</summary>
    Task SetAsync(ReviewPrIgnore ignore, CancellationToken ct);

    /// <summary>Removes the person's ignore of the pull request; false when there was none.</summary>
    Task<bool> RemoveAsync(string prKey, string login, CancellationToken ct);
}
