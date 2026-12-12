using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewActivationSourcePin(string Name, string ConfigSha, string Sha);

public sealed record ReviewActivationPolicyLayer(string Scope, string Key, string? PolicyJson);

/// <summary>Private inputs for one activation comparison intake or dry-run walk.</summary>
public sealed class ReviewActivationEvalContext
{
    public bool Starting { get; set; }
    public ReviewActivationPolicyLayer? Policy { get; set; }
    public ReviewActivationSourcePin? Pin { get; set; }
}

internal sealed class ReviewActivationPinStore(IReviewSourcePinStore store, ReviewActivationEvalContext context) : IReviewSourcePinStore
{
    public Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct) =>
        store.EventsForAsync(sourceNames, ct);

    public Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) =>
        store.HistoryAsync(sourceName, ct);

    public Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct) => store.AddAsync(pinEvent, ct);
}
