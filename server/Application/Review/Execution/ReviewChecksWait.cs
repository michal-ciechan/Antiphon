using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #282: bot approval waits for the PR's status checks. The <c>await-checks</c> wait reads the checks on the reviewed head and the
/// base branch's required ones: all awaited checks passed is <c>checks-passed</c>; a failed one keeps the run parked (no approval) with a
/// PR comment naming it, until a push or a re-run that passes; still pending after <c>ChecksTimeoutMinutes</c> is <c>checks-timeout</c>.
/// Check events and every poll re-read the checks (the review service's refresh).
/// </summary>
public static class ReviewChecksWait
{
    public const string Required = "required";
    public const string All = "all";
    public const string Off = "off";
    public const int DefaultTimeoutMinutes = 120;
    public const int MaxTimeoutMinutes = 7 * 24 * 60;

    /// <summary>The wait event when every awaited check passed (or none is awaited).</summary>
    public const string Passed = "checks-passed";

    /// <summary>The wait event when awaited checks were still pending at the deadline.</summary>
    public const string TimedOut = "checks-timeout";

    public static readonly IReadOnlyList<string> Events = [Passed, TimedOut];

    /// <summary>Antiphon's own statuses (<c>antiphon/review</c>, <c>antiphon/approval</c>): never awaited, so approval cannot wait on itself.</summary>
    public const string OwnPrefix = "antiphon/";

    /// <summary>GitHub #333: how the summary of checks that could not be read starts (CARD-2534: they stay pending).</summary>
    public const string UnknownPrefix = "CI unknown";

    private static readonly IReadOnlyList<string> Modes = [Required, All, Off];

    /// <summary>What the wait awaits, from the policy of the run's repo.</summary>
    public sealed record Spec(string Mode, bool FailedBlock, int TimeoutMinutes, IReadOnlyList<string> Required, IReadOnlyList<string> Ignore);

    /// <summary>An awaited check: <c>passed</c>, <c>failed</c>, <c>pending</c> or <c>expected</c> (required, not reported yet).</summary>
    public sealed record Line(string Name, string State, string? Url = null);

    public enum Verdict
    {
        Passed,
        Failed,
        Pending,
    }

    /// <summary>Where the awaited checks stand, and one line saying so (<c>CI: 3/4 passed, lint failed</c>).</summary>
    public sealed record State(Verdict Verdict, IReadOnlyList<Line> Checks, string Summary)
    {
        public IReadOnlyList<Line> Failed => Checks.Where(c => c.State == "failed").ToList();

        public IReadOnlyList<Line> Waiting => Checks.Where(c => c.State is "pending" or "expected").ToList();
    }

    /// <summary>
    /// The wait's output: its events, what it awaits, when it gives up and where the checks stood. <see cref="Reported"/> is the failed
    /// checks the PR comment last named, so one failure is announced once.
    /// </summary>
    public sealed record Output(IReadOnlyList<string> Awaits, Spec Spec, DateTime Deadline, State State, string? Reported = null);

    public static bool IsChecksWait(IReadOnlyList<string> awaits) => awaits.Contains(Passed, StringComparer.Ordinal);

    public static Spec For(ReviewPolicySettings policy) => new(
        (policy.WaitForChecks ?? Required).Trim().ToLowerInvariant(),
        policy.FailedChecksBlock ?? true,
        policy.ChecksTimeoutMinutes ?? DefaultTimeoutMinutes,
        policy.RequiredChecks?.Select(n => n.Trim()).Where(n => n.Length > 0).ToList() ?? [],
        policy.IgnoreChecks?.Select(n => n.Trim()).Where(n => n.Length > 0).ToList() ?? []);

    /// <summary>The policy check: a known mode, a timeout in range, and names that are not blank.</summary>
    public static IEnumerable<string> Problems(string prefix, string? mode, int? timeoutMinutes, IReadOnlyList<string>? required,
        IReadOnlyList<string>? ignore)
    {
        if (mode is not null && !Modes.Contains(mode.Trim().ToLowerInvariant(), StringComparer.Ordinal))
            yield return $"{prefix}:WaitForChecks '{mode}' is not {string.Join(", ", Modes)}.";
        if (timeoutMinutes is < 1 or > MaxTimeoutMinutes)
            yield return $"{prefix}:ChecksTimeoutMinutes {timeoutMinutes} is not between 1 and {MaxTimeoutMinutes}.";
        foreach (var (key, names) in new[] { ("RequiredChecks", required), ("IgnoreChecks", ignore) })
        {
            for (var i = 0; i < (names?.Count ?? 0); i++)
            {
                if (string.IsNullOrWhiteSpace(names![i]))
                    yield return $"{prefix}:{key}:{i} is blank.";
                else if (names[i].Length > 200)
                    yield return $"{prefix}:{key}:{i} is longer than 200 characters.";
            }
        }
    }

    /// <summary>
    /// Where the awaited checks stand. <c>required</c> awaits the branch's required checks and <see cref="Spec.Required"/> (a name not
    /// reported yet is expected, so pending); <c>all</c> awaits every reported check too. Ignored names and Antiphon's own statuses are
    /// never awaited. A failed check fails the wait when <see cref="Spec.FailedBlock"/> (even while others run); otherwise it is named and
    /// passed over. CARD-2534: an unknown result never passes: a host that reads no checks while <see cref="Spec.Required"/> names an
    /// awaited (not ignored) check, and a required list the host could not read (or read only in part) while <see cref="Spec.Required"/>
    /// names no awaited check, keep the wait pending (<c>CI unknown</c>); it goes to a person only when a refresh finds it past the
    /// deadline (CARD-2535).
    /// </summary>
    public static State Evaluate(CodeHostChecks? read, Spec spec)
    {
        if (spec.Mode == Off)
            return new(Verdict.Passed, [], "Not waiting for checks (WaitForChecks off)");
        // CARD-2534 (Review 40574444 D-1): only the RequiredChecks names that are awaited declare the required list; a name that is
        // ignored (Antiphon's own status, or an IgnoreChecks glob) is never awaited, so a list of only those declares nothing.
        var declared = spec.Required.Where(n => !Ignored(n, spec)).ToList();
        if (read is null)
            return declared.Count == 0
                ? new(Verdict.Passed, [], "The code host reports no checks")
                : new(Verdict.Pending, [], $"{UnknownPrefix}: the code host reports no checks, and RequiredChecks names {string.Join(", ", declared)}");

        var reported = read.Checks.Where(c => !Ignored(c.Name, spec)).ToList();
        var awaited = new List<Line>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(CodeHostCheck check)
        {
            if (seen.Add(check.Name))
                awaited.Add(new Line(check.Name, check.State.ToString().ToLowerInvariant(), check.Url));
        }

        var names = spec.Required.Concat(read.Required ?? []).Where(n => !Ignored(n, spec));
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            var matches = reported.Where(c => Matches(name, c.Name)).ToList();
            if (matches.Count == 0)
            {
                if (seen.Add(name))
                    awaited.Add(new Line(name, "expected"));
                continue;
            }
            matches.ForEach(Add);
        }
        if (spec.Mode == All)
            reported.ForEach(Add);

        // CARD-2534: without RequiredChecks, a required list that could not be read (or only in part) may leave out the very check that
        // failed or has not reported yet.
        var unknown = declared.Count == 0 && (read.Required is null || read.RequiredIncomplete is not null)
            ? read.RequiredIncomplete ?? "the branch protection and rulesets could not be read"
            : null;
        var failed = awaited.Where(c => c.State == "failed").ToList();
        var waiting = awaited.Where(c => c.State is "pending" or "expected").ToList();
        var passed = awaited.Count(c => c.State == "passed");
        var counts = $"CI: {passed}/{awaited.Count} passed";
        if (failed.Count > 0 && spec.FailedBlock)
            return new(Verdict.Failed, awaited, $"{counts}, {Names(failed)} failed" + (waiting.Count > 0 ? $", {Names(waiting)} still running" : ""));
        if (unknown is not null)
            return new(Verdict.Pending, awaited,
                $"{UnknownPrefix}: cannot read the required checks ({unknown}); set RequiredChecks, or WaitForChecks off for a repo without CI");
        if (awaited.Count == 0)
            return new(Verdict.Passed, [], "No checks are required");
        if (waiting.Count > 0)
            return new(Verdict.Pending, awaited, $"Waiting on CI: {Names(waiting)}" + (failed.Count > 0 ? $" ({Names(failed)} failed; FailedChecksBlock off)" : ""));
        return new(Verdict.Passed, awaited, failed.Count > 0 ? $"{counts}, {Names(failed)} failed (FailedChecksBlock off)" : counts);
    }

    /// <summary>
    /// GitHub #283: the checks as the run keeps them (<see cref="ReviewRun.ChecksJson"/>): the head, where they stand, the counts and
    /// each awaited check (at most 50).
    /// </summary>
    public static string Record(State state, Spec spec, string headSha, DateTime now) => ReviewWalk.ToJson(Kept(state, spec, headSha, now));

    /// <summary>GitHub #333: the checks as <see cref="Record"/> keeps them, before they are written.</summary>
    public static ReviewRunChecksDto Kept(State state, Spec spec, string headSha, DateTime now)
    {
        var word = spec.Mode == Off ? "off" : state.Checks.Count == 0 && state.Verdict == Verdict.Passed ? "none" : state.Verdict.ToString().ToLowerInvariant();
        return new ReviewRunChecksDto(headSha, word, state.Checks.Count(c => c.State == "passed"), state.Checks.Count, state.Summary, now,
            state.Checks.Take(50).Select(c => new ReviewRunCheckDto(c.Name, c.State, c.Url)).ToList());
    }

    /// <summary>GitHub #283: the kept checks when they were read on <paramref name="headSha"/>; null otherwise, or when none were kept.</summary>
    public static ReviewRunChecksDto? Snapshot(string? json, string headSha)
    {
        if (string.IsNullOrEmpty(json))
            return null;
        try
        {
            var checks = System.Text.Json.JsonSerializer.Deserialize<ReviewRunChecksDto>(json, ReviewWalk.Json);
            return checks is not null && string.Equals(checks.HeadSha, headSha, StringComparison.OrdinalIgnoreCase) ? checks : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the checks; a code host that could not answer leaves them pending, to be read again on the next event or poll.</summary>
    public static async Task<(CodeHostChecks? Read, string? Problem)> ReadAsync(ICodeHost host, CodeHostTarget target, string baseRef, string sha,
        CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Checks();
        try
        {
            return (await host.GetChecksAsync(target, baseRef, sha, ct), null);
        }
        catch (CodeHostException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>The state when the checks could not be read: pending (CARD-2534: never passed), so the wait reads them again.</summary>
    public static State Unreadable(string problem) => new(Verdict.Pending, [], $"{UnknownPrefix}: cannot read the checks ({problem})");

    /// <summary>The PR comment for failed checks: each named with its link, and how the run goes on.</summary>
    public static string FailureComment(State state, string headSha) =>
        $"**Antiphon is not approving {ReviewIntake.Short(headSha)}: a required check failed.**\n\n"
        + string.Join("\n", state.Failed.Select(c => $"- required check failed: {(c.Url is { Length: > 0 } url ? $"[{c.Name}]({url})" : $"`{c.Name}`")}"))
        + "\n\nPush a fix, or re-run the check: the review goes on to approval once every required check passes.";

    /// <summary>The failed checks as one key, so a failure already announced is not announced again.</summary>
    public static string? FailureKey(State state, string headSha) =>
        state.Verdict == Verdict.Failed ? $"{headSha}:{string.Join(",", state.Failed.Select(c => c.Name))}" : null;

    /// <summary>How a run waiting here reads: awaiting checks; on the bot while they run, on the author once one failed.</summary>
    public static ParkState Park(State state) =>
        new(ReviewRunStatus.AwaitingChecks, ReviewStage.Approval, state.Verdict == Verdict.Failed ? ReviewWaitingOn.Author : ReviewWaitingOn.Bot);

    /// <summary>The <c>await-checks</c> wait as the walk reaches it: decided now, or parked until a check event, a poll or the deadline.</summary>
    internal static async Task<NodeResult> WaitAsync(ReviewWalk walk, WorkflowNode node, IReadOnlyList<string> awaits, CancellationToken ct)
    {
        var run = walk.Run;
        var spec = For(walk.Policy.ForRepo(run.Subject.Repo).Policy);
        var state = spec.Mode == Off ? Evaluate(null, spec) : await ReadStateAsync(walk.Host, walk.Binding.Target, run.Subject.BaseRef, walk.HeadSha, spec, ct);
        var output = new Output(awaits, spec, walk.Now().AddMinutes(spec.TimeoutMinutes), state);
        run.ChecksJson = Record(state, spec, walk.HeadSha, walk.Now());
        if (state.Verdict == Verdict.Passed)
            return NodeResult.Ok(Passed, state.Summary, output);
        if (run.DryRun)
            return NodeResult.Stop(ReviewRunStatus.Closed, "would-wait", $"Dry run: would wait at {node.Id}: {state.Summary}.", output);

        if (state.Verdict == Verdict.Failed)
            output = output with { Reported = await AnnounceAsync(walk.Host, walk.Binding.Target, run, state, walk.HeadSha, null, ct) };
        return NodeResult.Wait(state.Summary, Park(state), output);
    }

    /// <summary>Reads and evaluates the checks on <paramref name="sha"/>.</summary>
    public static async Task<State> ReadStateAsync(ICodeHost host, CodeHostTarget target, string baseRef, string sha, Spec spec, CancellationToken ct)
    {
        var (read, problem) = await ReadAsync(host, target, baseRef, sha, ct);
        return problem is not null ? Unreadable(problem) : Evaluate(read, spec);
    }

    /// <summary>
    /// Posts the failure comment once per failed set: returns the key now announced (<paramref name="reported"/> when it was already, or
    /// when the host takes no comments or refused it, so it is tried again).
    /// </summary>
    public static async Task<string?> AnnounceAsync(ICodeHost host, CodeHostTarget target, ReviewRun run, State state, string headSha, string? reported,
        CancellationToken ct)
    {
        var key = FailureKey(state, headSha);
        if (key is null || key == reported || run.Subject.PrNumber is null || !host.Capabilities.CanPostConversation)
            return key ?? reported;
        try
        {
            await host.PostConversationCommentAsync(target, FailureComment(state, headSha), ct);
            return key;
        }
        catch (CodeHostException)
        {
            return reported;
        }
    }

    private static bool Ignored(string name, Spec spec) =>
        name.StartsWith(OwnPrefix, StringComparison.OrdinalIgnoreCase) || spec.Ignore.Any(pattern => Matches(pattern, name));

    /// <summary>A name or a <c>*</c> glob (any run of characters), case-insensitive.</summary>
    public static bool Matches(string pattern, string name) => pattern.Contains('*')
        ? Regex.IsMatch(name, "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100))
        : string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);

    private static string Names(IReadOnlyList<Line> checks) =>
        checks.Count <= 4 ? string.Join(", ", checks.Select(c => c.Name)) : string.Join(", ", checks.Take(3).Select(c => c.Name)) + $" and {checks.Count - 3} more";
}
