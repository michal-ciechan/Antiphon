using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>CARD-2512: one awaited check as the <c>await-checks</c> node judged it; <see cref="Url"/> is the code host's link, when given.</summary>
public sealed record ReviewAwaitedCheck(string Name, string State, string? Url);

/// <summary>
/// CARD-2512: what the <c>await-checks</c> node found. <see cref="Outcome"/> is <c>green</c>, <c>pending</c>, <c>failed</c> or
/// <c>timed-out</c>; <see cref="Read"/> is false when the code host could not read checks (or waiting is off), so CI stays not checked.
/// <see cref="RequiredSource"/> is <c>policy</c>, <c>branch protection</c>, <c>all</c> or <c>none</c>.
/// </summary>
public sealed record ReviewChecksVerdict(string Outcome, bool Read, string Mode, string RequiredSource, IReadOnlyList<ReviewAwaitedCheck> Checks,
    string Summary)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<ReviewAwaitedCheck> Failed => Checks.Where(c => c.State == ReviewChecksGate.Failure);
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<ReviewAwaitedCheck> Pending => Checks.Where(c => c.State == ReviewChecksGate.Pending);
}

/// <summary>
/// CARD-2512: decides whether a PR's status checks let the bot approve. Pure: the caller reads the checks from the code host. Antiphon's
/// own statuses (<c>antiphon/review</c>, <c>antiphon/approval</c> and any other <c>antiphon/</c> context) and <c>IgnoreChecks</c>
/// never count, so its own status writes can never hold or release a run.
/// </summary>
public static class ReviewChecksGate
{
    public const string Required = "required";
    public const string All = "all";
    public const string Off = "off";
    public static readonly IReadOnlyList<string> Modes = [Required, All, Off];

    public const string Green = "green";
    public const string PendingOutcome = "pending";
    public const string Failed = "failed";
    public const string TimedOut = "timed-out";
    public static readonly IReadOnlyList<string> Outcomes = [Green, PendingOutcome, Failed, TimedOut];

    internal const string Success = "success";
    internal const string Failure = "failure";
    internal const string Pending = "pending";

    /// <summary>The default <c>ChecksTimeoutMinutes</c>.</summary>
    public const int DefaultTimeoutMinutes = 120;

    public static string? ParseMode(string? value) =>
        Modes.FirstOrDefault(mode => string.Equals(mode, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string ModeOf(ReviewPolicySettings policy) => ParseMode(policy.WaitForChecks) ?? Required;

    public static TimeSpan TimeoutOf(ReviewPolicySettings policy) =>
        TimeSpan.FromMinutes(policy.ChecksTimeoutMinutes is >= 1 and var minutes ? minutes : DefaultTimeoutMinutes);

    /// <summary>True for Antiphon's own commit statuses, which are never awaited.</summary>
    public static bool IsOwn(string name) =>
        name.StartsWith("antiphon/", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, ReviewWalk.ReviewStatusContext, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, ReviewWalk.ApprovalStatusContext, StringComparison.OrdinalIgnoreCase);

    public static ReviewChecksVerdict Evaluate(CodeHostChecks? host, ReviewPolicySettings policy)
    {
        var mode = ModeOf(policy);
        if (mode == Off)
            return new(Green, false, mode, "none", [], "CI checks are not awaited (waitForChecks: off)");
        if (host is null)
            return new(Green, false, mode, "none", [], "CI checks could not be read from the code host; not checked");

        var ignored = new HashSet<string>(policy.IgnoreChecks ?? [], StringComparer.OrdinalIgnoreCase);
        bool Counts(string name) => name.Length > 0 && !IsOwn(name) && !ignored.Contains(name);
        var configured = policy.RequiredChecks?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
        var (names, source) = configured is { Count: > 0 } ? (configured, "policy")
            : host.Required is { Count: > 0 } protection ? (protection.ToList(), "branch protection")
            : ([], "none");
        if (mode == All)
        {
            names = names.Concat(host.Checks.Select(c => c.Name)).ToList();
            source = "all";
        }

        var awaited = names.Where(Counts).Distinct(StringComparer.OrdinalIgnoreCase).Select(name => Judge(name, host.Checks)).ToList();
        if (awaited.Count == 0)
            return new(Green, true, mode, source, [], mode == All ? "CI: no checks on the head" : "CI: no required checks");

        var failBlocks = policy.FailedChecksBlock ?? true;
        var failed = awaited.Where(c => c.State == Failure).ToList();
        var pending = awaited.Where(c => c.State == Pending).ToList();
        var outcome = failed.Count > 0 && failBlocks ? Failed : pending.Count > 0 ? PendingOutcome : Green;
        var summary = $"CI: {awaited.Count(c => c.State == Success)}/{awaited.Count} passed"
            + (failed.Count > 0 ? $", {string.Join(", ", failed.Select(c => c.Name))} failed" + (failBlocks ? "" : " (failedChecksBlock: false)") : "")
            + (pending.Count > 0 ? $"; waiting on CI: {string.Join(", ", pending.Select(c => c.Name))}" : "")
            + (outcome == Failed ? "; " + string.Join("; ", failed.Select(GateReason)) : "");
        return new(outcome, true, mode, source, awaited, summary);
    }

    /// <summary>The gate reason a failed check gives: <c>required check failed: build (https://...)</c>.</summary>
    public static string GateReason(ReviewAwaitedCheck check) =>
        $"required check failed: {check.Name}" + (check.Url is { Length: > 0 } url ? $" ({url})" : "");

    /// <summary>A check missing from the head is pending; a name reported twice (a run and a status) takes its worst state.</summary>
    private static ReviewAwaitedCheck Judge(string name, IReadOnlyList<CodeHostCheck> checks)
    {
        var matches = checks.Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            return new(name, Pending, null);
        var worst = matches.FirstOrDefault(c => c.State == CodeHostCheckState.Failure)
            ?? matches.FirstOrDefault(c => c.State == CodeHostCheckState.Pending)
            ?? matches[0];
        return new(name, worst.State switch
        {
            CodeHostCheckState.Success => Success,
            CodeHostCheckState.Failure => Failure,
            _ => Pending,
        }, worst.Url);
    }
}
