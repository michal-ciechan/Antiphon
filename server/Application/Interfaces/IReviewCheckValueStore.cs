using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A check one round's selection considered: whether it was selected, and whether it is a shadow check reviewed in shadow.</summary>
public sealed record ReviewCheckValueSelectionRow(Guid RunId, int Iteration, string CheckId, string? Title, bool Selected, bool Shadow, bool ShadowSelected);

/// <summary>
/// A reviewer group of one round, as the group step stored it: its checks and whether it is a check's own group, a bypass group or a
/// shadow group. <paramref name="SettingsKey"/> is the original group's key for a replica, else the key.
/// </summary>
public sealed record ReviewCheckValueGroupRow(Guid RunId, int Iteration, string Key, string SettingsKey, IReadOnlyList<string> CheckIds, bool Own,
    bool Bypass, bool Shadow);

/// <summary>One reviewer call (an item execution of the review fan-out), keyed by the group it reviewed, and what it cost.</summary>
public sealed record ReviewCheckValueCallRow(Guid RunId, int Iteration, string GroupKey, decimal CostUsd);

/// <summary>A finding the review raised (imported threads left out), where it was placed and its state; whether its run has ended.</summary>
public sealed record ReviewCheckValueFindingRow(Guid RunId, string CheckId, string? Placement, ReviewFindingStatus Status, bool RunEnded);

/// <summary>A finding the verifier dropped, by check.</summary>
public sealed record ReviewCheckValueDropRow(Guid RunId, string CheckId);

public sealed record ReviewCheckValueData(
    IReadOnlyList<ReviewCheckValueSelectionRow> Selections,
    IReadOnlyList<ReviewCheckValueGroupRow> Groups,
    IReadOnlyList<ReviewCheckValueCallRow> Calls,
    IReadOnlyList<ReviewCheckValueFindingRow> Findings,
    IReadOnlyList<ReviewCheckValueDropRow> Drops);

/// <summary>GitHub #358: the per-check cost and value report's reads for a set of runs.</summary>
public interface IReviewCheckValueStore
{
    Task<ReviewCheckValueData> LoadAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);
}
