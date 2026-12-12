using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewActivationSourcePin(string Name, string ConfigSha, string Sha, string? SourceFingerprint = null);

public sealed record ReviewActivationPolicyLayer(string Scope, string Key, string? PolicyJson);

/// <summary>Private inputs for one activation comparison intake or dry-run walk.</summary>
public sealed class ReviewActivationEvalContext
{
    public bool Starting { get; set; }
    public ReviewWorkflowRevision? LiveOverlay { get; set; }
    public ReviewActivationPolicyLayer? Policy { get; set; }
    public ReviewActivationSourcePin? Pin { get; set; }
}

internal sealed class ReviewActivationPinStore(IReviewSourcePinStore store, ReviewActivationEvalContext context) : IReviewSourcePinStore
{
    internal ReviewActivationSourcePin? Input => context.Pin;

    public async Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct)
    {
        var live = await store.EventsForAsync(sourceNames, ct);
        if (Input is not { } pin || !sourceNames.Contains(pin.Name))
            return live;
        return [.. live.Where(row => row.SourceName != pin.Name), new ReviewSourcePinEvent
        {
            SourceName = pin.Name, ConfigSha = pin.ConfigSha, ToSha = pin.Sha, Action = ReviewSourcePins.Accepted,
        }];
    }

    public Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) =>
        store.HistoryAsync(sourceName, ct);

    public Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct) => store.AddAsync(pinEvent, ct);
}

/// <summary>Carries the pin that must be readable for activation eval evidence through the existing source loader.</summary>
internal sealed class ReviewActivationPinMap(Dictionary<string, string> pins, string source) : Dictionary<string, string>(pins, StringComparer.Ordinal)
{
    public string Source { get; } = source;
}
