using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #381: <c>Review:Policy:OutOfDiffFindings</c>, what a finding outside the PR's diff does when the verifier links it to the change
/// (facts above the floor, worth at least <see cref="ReviewPolicySettings.WorthSummaryBelow"/>). Findings it rates unrelated or could not
/// rate are advice in every mode (GitHub #348). The mode is applied when a finding is published and stays with it.
/// </summary>
public static class ReviewOutOfDiff
{
    /// <summary>Shown as advice, never blocking (the default).</summary>
    public const string Advice = "advice";

    /// <summary>A finding at <see cref="ReviewPolicySettings.OutOfDiffBlockAtLeast"/> or above asks a person; the rest is advice.</summary>
    public const string BlockersGate = "blockersGate";

    /// <summary>The normal round bar and approval rules.</summary>
    public const string Block = "block";

    /// <summary>Only the engine sets this: the finding waits for a person's decision at the human gate instead of a fix.</summary>
    public const string GateFlag = "out-of-diff-gate";

    /// <summary>Why such a finding does not block, for the run page and the summary.</summary>
    internal const string GateReason = "it is outside this PR's diff, so a person decides it at the human gate instead of waiting for a fix (OutOfDiffFindings blockersGate)";

    private static readonly string[] Modes = [Advice, BlockersGate, Block];

    internal static string Mode(ReviewPolicySettings policy) => Modes[Rank(policy.OutOfDiffFindings)];

    /// <summary>What the comment on such a finding's thread opens with: that it does not block, or who decides; null for any other finding.</summary>
    internal static string? ThreadNote(ReviewFinding finding) =>
        WaitsForPerson(finding) ? "It is outside this PR's diff, so a person decides it. It needs no fix to continue."
        : ReviewRoundsPolicy.IsOutOfDiffAdvice(finding) ? "Advice: it is outside this PR's diff and does not block approval."
        : null;

    /// <summary>From least to most strict; unset is <see cref="Advice"/>, and anything startup would refuse reads as <see cref="Block"/>.</summary>
    internal static int Rank(string? mode) => string.IsNullOrWhiteSpace(mode) ? 0 :
        Array.FindIndex(Modes, m => m.Equals(mode?.Trim(), StringComparison.OrdinalIgnoreCase)) is >= 0 and var rank ? rank : Modes.Length - 1;

    internal static ReviewSeverity GateAtLeast(ReviewPolicySettings policy) =>
        string.Equals(policy.OutOfDiffBlockAtLeast?.Trim(), "major", StringComparison.OrdinalIgnoreCase) ? ReviewSeverity.Major : ReviewSeverity.Blocker;

    internal static bool WaitsForPerson(ReviewFinding finding) => finding.Flags.Contains(GateFlag, StringComparer.Ordinal);

    /// <summary>The approval question's reason for the open findings that wait for a person, or null. One the round's bar hid does not count.</summary>
    internal static string? Reason(IEnumerable<ReviewFinding> findings)
    {
        var waiting = findings.Where(f => WaitsForPerson(f) && ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)
                && (f.Severity == ReviewSeverity.Blocker || f.BypassesRoundBar || f.Placement != ReviewPlacementNames.BelowBar))
            .OrderByDescending(f => f.Severity).ThenBy(f => f.CreatedAt).ToList();
        if (waiting.Count == 0)
            return null;
        var worst = waiting[0].Severity.ToString().ToLowerInvariant();
        return $"a {worst} outside the diff needs a person's decision ({string.Join(", ", waiting.Select(f => f.Key))}, OutOfDiffFindings)";
    }

    internal static IEnumerable<string> Problems(string prefix, string? mode, string? atLeast)
    {
        if (mode is not null && !Modes.Contains(mode.Trim(), StringComparer.OrdinalIgnoreCase))
            yield return $"{prefix}:OutOfDiffFindings '{mode}' is not {string.Join(", ", Modes)}.";
        if (atLeast is not null && atLeast.Trim().ToLowerInvariant() is not ("blocker" or "major"))
            yield return $"{prefix}:OutOfDiffBlockAtLeast '{atLeast}' is not blocker, major.";
    }
}
