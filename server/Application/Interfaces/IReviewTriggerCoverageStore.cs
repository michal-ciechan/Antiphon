using System.Text.Json;

namespace Antiphon.Server.Application.Interfaces;

public sealed record ReviewTriggerCoverageNote(
    Guid Id, DateTimeOffset CreatedAt, string Kind, string? EventType, string? Action,
    string? Repo, int? Pr, string Reason, string? DeliveryId, JsonElement Details);

public sealed record ReviewTriggerCoverageSample(string? DeliveryId, int? Pr);

public sealed record ReviewTriggerCoverageGroup(
    string Kind, string? EventType, string? Action, string Reason, int Count,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen, double? FallbackChangedShare,
    IReadOnlyList<ReviewTriggerCoverageSample> Samples);

public interface IReviewTriggerCoverageStore
{
    Task AddAsync(ReviewTriggerCoverageNote note, CancellationToken ct);
    Task<IReadOnlyList<ReviewTriggerCoverageGroup>> ReportAsync(DateTimeOffset since, string? kind, CancellationToken ct);
    Task<int> PruneBatchAsync(DateTimeOffset before, CancellationToken ct);
}
