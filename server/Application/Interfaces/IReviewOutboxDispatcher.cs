namespace Antiphon.Server.Application.Interfaces;

internal interface IReviewOutboxDispatcher
{
    // A successful callback acknowledges the event, including when the caller filters it out.
    Task<bool> DispatchNextAsync(Func<ReviewOutboxMessage, CancellationToken, Task> publish, CancellationToken ct);
    Task<int?> ReplayAsync(Guid runId, CancellationToken ct);
}

internal sealed record ReviewOutboxMessage(
    Guid Id, Guid RunId, string Type, DateTime OccurredAt, string Data, string? Repo, int? PrNumber, string? Url);
