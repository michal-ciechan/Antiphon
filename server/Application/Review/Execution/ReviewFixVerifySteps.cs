using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #115: the <c>fix-verify</c> node. On every iteration after the first, whatever delta's scope (GitHub #163: a moved base
/// reviews only the files the author changed, or the whole change), each still-open finding is checked against the author's own change since it was raised
/// (<see cref="ReviewFixVerifier"/>), before categorise, select and review, so route counts findings only after it and the packs
/// carry its verdicts. The node records each finding's verdict, confidence, evidence and model. It runs before
/// <c>simple-change</c>, so a simple change gets it too; GitHub #146: a person's unconfirmed <c>Fixed</c> is among the findings it
/// checks, and its "no longer in the diff" shortcut reads the PR's whole file list.
/// </summary>
public static class ReviewFixVerifySteps
{
    public const string Step = "FixVerify";

    public static async Task<NodeResult> FixVerifyAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        var settings = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.FixVerify;
        if (!settings.Enabled)
            return NodeResult.Skip("Fix verification is off (Review:Policy:FixVerify:Enabled); delta's still_present recheck applies");
        var current = walk.Iteration.Iteration;
        var previous = walk.Run.Iterations.Where(i => i.Iteration < current && i.HeadSha != null).MaxBy(i => i.Iteration);
        if (previous is null)
            return NodeResult.Skip("The first iteration: no earlier findings to verify");

        // GitHub #362: ownership findings are settled by the regex-checks step when the owner or author resolves, never by a fix check.
        var findings = (await walk.Store.TrackedOpenFindingsWithEventsAsync(walk.Key, [.. ReviewRoundsPolicy.FixCheckStatuses], ct))
            .Where(f => !ReviewOwnershipFindings.IsOwnershipCheck(f.CheckId)).ToList();
        var head = walk.Iteration.HeadSha ?? walk.HeadSha;
        var scope = new FixVerifyScope(walk.Iteration.BaseSha ?? walk.Run.Subject.BaseSha, previous.BaseSha, head, previous.HeadSha!,
            f => RaisedAt(walk.Run.Iterations, f, current))
        {
            IsAuthor = login => ReviewDisputes.IsAuthor(walk.Run, login),
            DiffPaths = !settings.TrustAuthorFixed && findings.Any(ReviewRoundsPolicy.IsClaimedFixed) ? await DiffPathsAsync(walk, ct) : null,
        };
        var verifier = new ReviewFixVerifier(walk.Services.GetService<DecisionChain>(), settings, walk.Now)
        {
            BlobRoot = ReviewProxyAnchor.BlobRoot(walk.Run.Subject.Url),
            CallExtension = string.IsNullOrWhiteSpace(settings.Extension) ? null
                : (finding, evidence, token) => ReviewExtensionSteps.CallAsync(walk, settings.Extension,
                    ReviewFixVerifier.ExtensionArguments(finding, evidence), token),
            ReadDescription = walk.PullRequestDescriptionAsync,
        };
        var disputed = ReviewDisputes.DisputedInputs(findings);
        var result = await verifier.VerifyAsync(walk.Host, walk.Binding.Target, scope, findings, ReadAsync, (_, e) => walk.Store.AddFindingEvent(e),
            walk.Overrides?.DecisionChain is { Length: > 0 } runChain ? runChain : node.StringParam("chain"), ct);
        await ReviewDisputes.ReconcileCheckedAsync(walk, disputed, ct);
        var usage = result.Calls.Count > 0 ? NodeUsage.From(result.Calls, result.CostUsd) : null;
        var report = result.Report;
        var summary = report.Describe();
        // GitHub #326: findings judged on cut evidence, so "below the bar because the evidence was cut" is visible.
        var cut = report.Verdicts.Where(v => v.Evidence?.Dropped is { Count: > 0 }).ToList();
        if (cut.Count > 0)
            summary += "\nEvidence cut: " + string.Join("; ", cut.Select(v =>
                $"{v.Key} {v.Evidence!.Dropped!.Count} hunk{(v.Evidence.Dropped.Count == 1 ? "" : "s")} left out of {v.Evidence.Budget} chars"));
        if (result.Failure is { } failure && report.Verdicts.All(v => v.Verdict is FixVerifyVerdicts.Unverified or FixVerifyVerdicts.Untouched)
            && report.Verdicts.Any(v => v.Verdict == FixVerifyVerdicts.Unverified))
        {
            var reason = $"No fix verdict: {failure}";
            return walk.ContinuesOnFailure(node)
                ? NodeResult.Ok(null, summary, report, usage).AsDegraded(reason)
                : NodeResult.Fail(reason, usage, report);
        }

        return NodeResult.Ok(null, summary, report, usage);

        async Task<string?> ReadAsync(string path)
        {
            if (!walk.Host.Capabilities.CanReadFiles)
                throw new CodeHostException(CodeHostFailureKind.Unsupported, "The code host reads no files.");
            return await walk.Host.ReadFileAsync(walk.Binding.Target, head, path, ct);
        }
    }

    /// <summary>GitHub #146: the paths in the PR's whole diff, for the "no longer in the diff" shortcut; null when the host fails.</summary>
    private static async Task<IReadOnlySet<string>?> DiffPathsAsync(ReviewWalk walk, CancellationToken ct)
    {
        try
        {
            return FixVerifyScope.PathsOf(await walk.WholeFilesAsync(ct));
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    /// <summary>The head of the first iteration of the round that raised the finding, before <paramref name="current"/>.</summary>
    public static (int Iteration, string Head)? RaisedAt(IEnumerable<ReviewIteration> iterations, ReviewFinding finding, int current) =>
        iterations.Where(i => i.Round == finding.RoundRaised && i.Iteration < current && i.HeadSha != null)
            .OrderBy(i => i.Iteration).Select(i => ((int, string)?)(i.Iteration, i.HeadSha!)).FirstOrDefault();

    /// <summary>
    /// GitHub #115: the reviewers' <c>outstanding</c> rows (review-findings/1), applied at collate. The round's reviewer is the
    /// escalation the fix check may leave a finding to: a <c>fixed</c> row closes an open finding the check left unverified,
    /// partly fixed or untouched (with a bot Fixed event that resolves its thread); a <c>still-present</c> row challenges this
    /// iteration's fixed verdict and reopens the finding with a reply. A row that contradicts a confident not-fixed or outdated
    /// verdict is only noted. GitHub #146: a person's unconfirmed <c>Fixed</c> counts as open here: a <c>fixed</c> row confirms it,
    /// a <c>still-present</c> row reopens it. Returns one note per row (per finding when its rows agree or disagree).
    /// GitHub #325: the rows for one finding are read together. Groups that disagree in one iteration (<c>fixed</c> and
    /// <c>still-present</c>) never close it: an open finding stays open and a fixed one is reopened, with both rows quoted on its
    /// thread. What the rows did to each finding comes back for the PR summary's fix check.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Notes, IReadOnlyList<ReviewerRowOutcome> Outcomes)> ApplyReviewerRowsAsync(ReviewWalk walk,
        IEnumerable<(string Group, ReviewerOutput? Output)> outputs, CancellationToken ct)
    {
        var rows = outputs.SelectMany(o => (o.Output?.Outstanding ?? []).Select(r => (o.Group, Row: r))).ToList();
        if (rows.Count == 0)
            return ([], []);
        var verdicts = (Report(walk)?.Verdicts ?? []).ToDictionary(v => v.Key, StringComparer.OrdinalIgnoreCase);
        var trustAuthor = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.FixVerify.TrustAuthorFixed;
        var findings = await walk.Store.TrackedFindingsWithEventsAsync(walk.Key, ct);
        var disputed = ReviewDisputes.DisputedInputs(findings);
        var head = ReviewIntake.Short(walk.Iteration.HeadSha ?? walk.HeadSha);
        var notes = new List<string>();
        var outcomes = new List<ReviewerRowOutcome>();
        foreach (var forFinding in rows.GroupBy(r => r.Row.Finding, StringComparer.OrdinalIgnoreCase))
        {
            var finding = findings.FirstOrDefault(f => string.Equals(f.Key, forFinding.Key, StringComparison.OrdinalIgnoreCase));
            if (finding is null || finding.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase))
            {
                notes.AddRange(forFinding.Select(r => $"{r.Row.Finding}: no such Antiphon finding (reviewer {r.Group})"));
                continue;
            }

            verdicts.TryGetValue(finding.Key, out var verdict);
            var fixedRows = forFinding.Where(r => r.Row.Status == "fixed").ToList();
            var presentRows = forFinding.Where(r => r.Row.Status == "still-present").ToList();
            var fixedBy = Groups(fixedRows);
            var presentBy = Groups(presentRows);
            // GitHub #146: a person's unconfirmed Fixed is confirmed (or challenged) by the round's reviewer like an open finding.
            var claim = !trustAuthor && ReviewRoundsPolicy.IsClaimedFixed(finding);
            var open = ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status) || claim;
            var closable = open && (verdict is null || verdict.Verdict is FixVerifyVerdicts.Unverified or FixVerifyVerdicts.Partly or FixVerifyVerdicts.Untouched);
            var reopenable = finding.Status == ReviewFindingStatus.Fixed && (verdict?.Verdict == FixVerifyVerdicts.Fixed || claim);
            var whose = claim ? $"{ReviewRoundsPolicy.ClaimedBy(finding)} marked this fixed, but " : "";
            if (fixedRows.Count > 0 && presentRows.Count > 0)
            {
                // GitHub #325: the groups disagree in this iteration. Neither row decides alone, whatever their order.
                if (closable || reopenable)
                {
                    var reopened = finding.Status == ReviewFindingStatus.Fixed;
                    if (reopened)
                    {
                        finding.Status = ReviewFindingStatus.Open;
                        finding.UpdatedAt = walk.Now();
                    }

                    ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Reply,
                        $"{(reopened ? "Reopened" : "Still open")} at `{head}`: {whose}the round's reviewers disagree: "
                        + string.Join("; ", fixedRows.Select(r => Says(r, "fixed")).Concat(presentRows.Select(r => Says(r, "still present")))) + ".",
                        reply: true, walk.Now(), (_, e) => walk.Store.AddFindingEvent(e));
                    outcomes.Add(new(finding.Key, ReviewerRowOutcome.Disputed, fixedBy, presentBy));
                    notes.Add($"{finding.Key} disputed: reviewer {string.Join(", ", fixedBy)} says fixed, reviewer {string.Join(", ", presentBy)} "
                        + $"says still-present; {(reopened ? "reopened" : "kept open")}");
                }
                else
                {
                    notes.Add($"{finding.Key}: reviewer {string.Join(", ", fixedBy)} says fixed, reviewer {string.Join(", ", presentBy)} says still-present; "
                        + $"status {finding.Status} kept");
                }

                continue;
            }

            if (fixedRows.Count > 0 && open)
            {
                if (closable)
                {
                    finding.Status = ReviewFindingStatus.Fixed;
                    finding.UpdatedAt = walk.Now();
                    ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Fixed,
                        $"At `{head}`, confirmed by the round's reviewer{(fixedBy.Count > 1 ? "s" : "")} ({string.Join(", ", fixedBy)}){Detail(fixedRows)}.",
                        reply: true, walk.Now(), (_, e) => walk.Store.AddFindingEvent(e));
                    outcomes.Add(new(finding.Key, ReviewerRowOutcome.Closed, fixedBy, []));
                    notes.Add($"{finding.Key} fixed: confirmed by reviewer {string.Join(", ", fixedBy)}");
                }
                else
                {
                    notes.Add($"{finding.Key}: reviewer {string.Join(", ", fixedBy)} says fixed; the fix check's {verdict!.Verdict} stands");
                }
            }
            else if (presentRows.Count > 0 && reopenable)
            {
                finding.Status = ReviewFindingStatus.Open;
                finding.UpdatedAt = walk.Now();
                ReviewFixVerifier.AddBotEvent(finding, ReviewFindingAction.Reply,
                    $"Reopened at `{head}`: {whose}the round's reviewer{(presentBy.Count > 1 ? "s" : "")} ({string.Join(", ", presentBy)}) "
                    + $"{(presentBy.Count > 1 ? "say" : "says")} it is still present{Detail(presentRows)}.", reply: true, walk.Now(),
                    (_, e) => walk.Store.AddFindingEvent(e));
                outcomes.Add(new(finding.Key, ReviewerRowOutcome.Reopened, [], presentBy));
                notes.Add($"{finding.Key} reopened: reviewer {string.Join(", ", presentBy)} challenged the " + (claim ? "person's Fixed" : "fixed verdict"));
            }
            else
            {
                notes.AddRange(forFinding.Select(r => $"{finding.Key}: reviewer {r.Group} says {r.Row.Status}; status {finding.Status} kept"));
            }
        }

        await ReviewDisputes.ReconcileCheckedAsync(walk, disputed, ct);
        return (notes, outcomes);

        static IReadOnlyList<string> Groups(IEnumerable<(string Group, AbfOutstanding Row)> rows) =>
            rows.Select(r => r.Group).Distinct(StringComparer.Ordinal).ToList();
        static string Detail(IEnumerable<(string Group, AbfOutstanding Row)> rows) =>
            rows.Select(r => r.Row.Detail).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)) is { } detail ? $": {Clip(detail.Trim())}" : "";
        static string Says((string Group, AbfOutstanding Row) row, string what) =>
            $"{row.Group} says {what}" + (string.IsNullOrWhiteSpace(row.Row.Detail) ? "" : $" ({Clip(row.Row.Detail.Trim())})");
        static string Clip(string text) => text.Length <= 300 ? text : text[..300] + " [truncated]";
    }

    /// <summary>The iteration's fix-check report, or null when the node did not run.</summary>
    public static FixVerifyReport? Report(ReviewWalk walk) =>
        walk.NodesOf(Step).Count == 0 ? null : ReviewWalk.Output<FixVerifyReport>(walk.LatestOf(Step));

    /// <summary>GitHub #115: the pack section that tells reviewers what the fix check found, so they do not re-raise it and may challenge it.</summary>
    public static string PackSection(FixVerifyReport? report)
    {
        var judged = report?.Verdicts.Where(v => v.Verdict != FixVerifyVerdicts.Untouched).ToList() ?? [];
        if (judged.Count == 0)
            return "";
        var text = new StringBuilder().AppendLine().AppendLine("## Fix check");
        foreach (var group in judged.GroupBy(v => (v.Verdict, v.RetainedStatus)).OrderBy(g => Array.IndexOf(FixVerifyVerdicts.Order, g.Key.Verdict)))
        {
            var status = group.Key.RetainedStatus ?? "open";
            text.Append(group.Key.Verdict switch
            {
                FixVerifyVerdicts.Fixed => "Verified fixed: ",
                FixVerifyVerdicts.Partly => $"Partly fixed (still {status}): ",
                FixVerifyVerdicts.NotFixed => group.Key.RetainedStatus is null ? "Still present: " : $"Still present (still {status}): ",
                FixVerifyVerdicts.Outdated => "Outdated: ",
                FixVerifyVerdicts.Exempted => $"Exempted by a change to the rule's configuration, not fixed (still {status}): ",
                _ => $"Not verified (still {status}): ",
            }).AppendLine(string.Join("; ", group.Select(Line)));
        }

        return text.AppendLine("Do not re-raise these. To challenge a verdict, or to confirm a fix the check left open, add an outstanding record: "
            + "one row per finding, `<finding-key> fixed|still-present [<detail>]`.").ToString();

        static string Line(FixVerdict v) => v.Key + (v.Commit is not null || v.Citation is not null
            ? $" ({string.Join(", ", new[] { v.Commit is { } sha ? ReviewIntake.Short(sha) : null, v.Citation }.OfType<string>())})"
            : "");
    }

    /// <summary>
    /// GitHub #115: the round summary's fix check, for the PR; null when nothing was judged. GitHub #233: a short list of its own, one
    /// line per finding (<c>- F8 not verified (leans fixed, p=0.70), still open</c>) under a <c>**Fix check**</c> heading, joined by
    /// <c>\n</c> (the summary renderer uses its own line ending).
    /// GitHub #325: the list shows each finding as collate left it. A finding the round's reviewers closed, reopened or disagreed on is
    /// named with its source and what the fix check said (<c>- F29 fixed (confirmed by reviewer A; fix check leaned fixed at p=0.60)</c>),
    /// including one the fix check did not judge.
    /// </summary>
    public static string? SummarySection(FixVerifyReport? report, IReadOnlyList<ReviewerRowOutcome>? reviewers = null)
    {
        var settled = new Dictionary<string, ReviewerRowOutcome>(StringComparer.OrdinalIgnoreCase);
        foreach (var outcome in reviewers ?? [])
            settled[outcome.Finding] = outcome;
        var judged = report?.Verdicts.Where(v => v.Verdict != FixVerifyVerdicts.Untouched || settled.ContainsKey(v.Key)).ToList() ?? [];
        var lines = judged.Select(v => settled.TryGetValue(v.Key, out var outcome) ? Settled(v.Key, outcome, v) : Line(v)).ToList();
        lines.AddRange(settled.Values.Where(o => !judged.Any(v => string.Equals(v.Key, o.Finding, StringComparison.OrdinalIgnoreCase)))
            .Select(o => Settled(o.Finding, o, null)));
        if (lines.Count == 0)
            return null;
        // The poller recognizes both legacy and tagged command summaries by this stored heading.
        return IReviewPollingStore.FixSummaryHeading + string.Join("\n- ", lines);

        static string Settled(string key, ReviewerRowOutcome outcome, FixVerdict? verdict)
        {
            var check = verdict is null ? "" : "; " + CheckSaid(verdict);
            return outcome.Outcome switch
            {
                ReviewerRowOutcome.Closed => $"{key} fixed (confirmed by {Reviewers(outcome.Fixed)}{check})",
                ReviewerRowOutcome.Reopened => $"{key} still present, reopened ({Reviewers(outcome.StillPresent)} {Say(outcome.StillPresent)} still present{check})",
                _ => $"{key} still open: the reviewers disagree ({Reviewers(outcome.Fixed)} {Say(outcome.Fixed)} fixed, "
                     + $"{Reviewers(outcome.StillPresent)} {Say(outcome.StillPresent)} still present{check})",
            };
        }

        static string Reviewers(IReadOnlyList<string> groups) => (groups.Count == 1 ? "reviewer " : "reviewers ") + string.Join(", ", groups);
        static string Say(IReadOnlyList<string> groups) => groups.Count == 1 ? "says" : "say";

        static string CheckSaid(FixVerdict v) => v.Verdict switch
        {
            FixVerifyVerdicts.Fixed => $"fix check said fixed{In(v)}",
            FixVerifyVerdicts.Partly => $"fix check said partly fixed{In(v)}",
            FixVerifyVerdicts.NotFixed => $"fix check said still present{At(v)}",
            FixVerifyVerdicts.Outdated => "fix check said outdated",
            FixVerifyVerdicts.Untouched => "fix check saw no change to it",
            FixVerifyVerdicts.Exempted => $"fix check said {v.Note}",
            _ => v.Leaning is { } l && v.Confidence is { } p
                ? $"fix check leaned {Leans(l)} at p={p.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"
                : "fix check could not verify it",
        };

        static string Line(FixVerdict v) => v.Verdict switch
        {
            FixVerifyVerdicts.Fixed => $"{v.Key} fixed{In(v)}",
            FixVerifyVerdicts.Partly => $"{v.Key} partly fixed{In(v)}, still {v.RetainedStatus ?? "open"}{Left(v)}",
            FixVerifyVerdicts.NotFixed => $"{v.Key} still present{At(v)}",
            FixVerifyVerdicts.Outdated => $"{v.Key} outdated",
            FixVerifyVerdicts.Exempted => $"{v.Key} {v.Note}, not fixed, still {v.RetainedStatus ?? "open"}",
            // GitHub #66: the way an unverified answer leaned, with its probability.
            _ => $"{v.Key} not verified{(v.Leaning is { } l && v.Confidence is { } p ? $" (leans {Leans(l)}, p={p.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)})" : "")}, still {v.RetainedStatus ?? "open"}{Left(v)}",
        };

        static string Left(FixVerdict v) => v.Remaining is { } left ? $": {left}" : "";

        static string Leans(string verdict) => verdict switch
        {
            FixVerifyVerdicts.Fixed => "fixed",
            FixVerifyVerdicts.Partly => "partly fixed",
            FixVerifyVerdicts.NotFixed => "not fixed",
            _ => verdict,
        };

        static string In(FixVerdict v) => (v.Commit is { } c ? $" in \x60{ReviewIntake.Short(c)}\x60" : "") + At(v);
        static string At(FixVerdict v) => v.Citation is { } at ? $" at \x60{at}\x60" : "";
    }
}

/// <summary>
/// GitHub #325: what the round's reviewers' outstanding rows did to one finding at collate, for the PR summary's fix check: closed
/// (<see cref="Closed"/>), reopened, or left open because the groups disagreed (<see cref="Disputed"/>). <see cref="Fixed"/> and
/// <see cref="StillPresent"/> name the groups that said so.
/// </summary>
public sealed record ReviewerRowOutcome(string Finding, string Outcome, IReadOnlyList<string> Fixed, IReadOnlyList<string> StillPresent)
{
    public const string Closed = "fixed";
    public const string Reopened = "reopened";
    public const string Disputed = "disputed";
}
