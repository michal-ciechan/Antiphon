namespace Antiphon.Checkpoints;

public static class ReportMerger
{
    public static ReportModel Merge(IReadOnlyList<ReportModel> runs)
    {
        if (runs.Count == 0)
            throw new InvalidOperationException("no runs to merge");
        var ordered = ByEnd(runs);
        var latest = ordered[^1];
        // Every attempt contributes to the merged run's provenance, including a row later
        // replaced by the same checkpoint ID. Validate before replacement can hide it.
        if (ordered.Any(run => FailsSourceEligibility(run, latest)))
            throw new InvalidOperationException("cannot merge incompatible or unknown checkpoint source evidence");
        var byId = new Dictionary<string, (ReportRow Row, int Earlier)>(StringComparer.Ordinal);
        foreach (var run in ordered)
        {
            foreach (var row in run.Rows)
            {
                if (byId.TryGetValue(row.Id, out var existing))
                {
                    if (existing.Row.Repeat?.Requested != row.Repeat?.Requested || existing.Row.Build != row.Build)
                        throw new InvalidOperationException("cannot merge incompatible repeat or build binding for row " + row.Id);
                    byId[row.Id] = (Clone(row, existing.Earlier + 1), existing.Earlier + 1);
                }
                else
                    byId[row.Id] = (Clone(row, 0), 0);
            }
        }

        // A final owner check can close a run even when every row finished green.
        var ownerOutcomes = ordered.Where(run => ExitCodes.IsOwnerOutcome(run.ExitCode)).ToList();
        var exit = ExitCodes.FromRowStates(byId.Values.Select(item => item.Row.ExitCode)
            .Concat(ownerOutcomes.Select(run => run.ExitCode)));
        var redirects = RowRedirects.Merge(ordered, byId.Values.Select(item => item.Row).ToList());
        var shortfall = exit != ExitCodes.Green ? null
            : RowRedirects.Shortfall(redirects, id => byId.TryGetValue(id, out var item) ? item.Row.Executed : null,
                id => byId.TryGetValue(id, out var item) ? ReceiptQualification.OtherHostSkips(latest.Host, item.Row) : 0);
        if (shortfall is not null)
            exit = ExitCodes.RosterOrMin;
        var merged = new ReportModel
        {
            SchemaVersion = byId.Values.Any(item => item.Row.Repeat is not null) ? 3 : 2,
            Source = latest.Source,
            RunId = latest.RunId,
            ManifestPath = latest.ManifestPath,
            ManifestHash = latest.ManifestHash,
            Commit = latest.Commit,
            Branch = latest.Branch,
            Worktree = latest.Worktree,
            // Any analyzer-free attempt makes the merged receipt analyzer-free.
            Analyzers = ordered.Any(run => run.Analyzers == AnalyzerPolicy.Off) ? AnalyzerPolicy.Off : latest.Analyzers,
            Host = latest.Host,
            StartedAt = ordered[0].StartedAt,
            EndedAt = latest.EndedAt,
            WallSeconds = (latest.EndedAt - ordered[0].StartedAt).TotalSeconds,
            MaxConcurrentRows = ordered.Max(run => run.MaxConcurrentRows),
            MaxConcurrentBuilds = ordered.Max(run => run.MaxConcurrentBuilds),
            ExitCode = exit,
            Reason = shortfall ?? ownerOutcomes.FindLast(run => run.ExitCode == exit)?.Reason,
            Redirects = redirects,
            Unlisted = latest.Unlisted,
            Evidence = latest.Evidence,
            Builds = latest.Builds,
            Budget = latest.Budget,
            Attempts = ordered,
            Rows = byId.Values.Select(item => item.Row).ToList(),
        };
        merged.SequentialEquivalentSeconds = merged.Rows.Sum(row => row.Seconds);
        merged.Verdict = merged.ExitCode == 0 ? "GREEN" : "RED";
        return merged;
    }

    internal static IEnumerable<string> RefusedRuns(IReadOnlyList<ReportModel> runs)
    {
        if (runs.Count == 0) yield break;
        var latest = ByEnd(runs)[^1];
        foreach (var run in runs)
            if (Refusal(run, latest) is { } name) yield return name;
    }

    private static List<ReportModel> ByEnd(IReadOnlyList<ReportModel> runs) =>
        runs.OrderBy(run => run.EndedAt).ToList();

    private static string? Refusal(ReportModel run, ReportModel latest)
    {
        if (!FailsSourceEligibility(run, latest)) return null;
        if (run.SchemaVersion is not (2 or 3)) return run.RunId + "=legacy";
        if (Unclean(run)) return run.RunId + "=dirty";
        return run.RunId + "=ineligible";
    }

    private static bool Unclean(ReportModel run) =>
        Unclean(run.Source) || run.Rows.Any(row => Unclean(row.Source));

    private static bool Unclean(SourceEvidence source) =>
        source.State != "clean" || source.HasTrackedChanges;

    private static bool FailsSourceEligibility(ReportModel run, ReportModel latest) =>
        run.SchemaVersion is not (2 or 3) || run.Commit != latest.Commit ||
        !ReportValidator.IsSourceEligible(run.Source, latest.Commit) ||
        run.Source.Mode != latest.Source.Mode ||
        run.Source.Start.Fingerprint != latest.Source.Start.Fingerprint ||
        run.Source.CleanSource != latest.Source.CleanSource ||
        run.Source.ExternalInputs?.Digest != latest.Source.ExternalInputs?.Digest ||
        run.Rows.Any(row => !ReportValidator.IsSourceEligible(row.Source, latest.Commit) ||
            row.Source.Mode != latest.Source.Mode ||
            row.Source.Start.Fingerprint != latest.Source.Start.Fingerprint ||
            row.Source.CleanSource != latest.Source.CleanSource ||
            row.Source.ExternalInputs?.Digest != latest.Source.ExternalInputs?.Digest ||
            (row.Command is null ? row.Source.BuildSource != latest.Source.BuildSource
                : row.Source.BuildSource != "notApplicable"));

    private static ReportRow Clone(ReportRow row, int earlierAttempts)
    {
        var copy = new ReportRow
        {
            Id = row.Id,
            Group = row.Group,
            Filter = row.Filter,
            Command = row.Command,
            Build = row.Build,
            State = row.State,
            ExitCode = row.ExitCode,
            Slot = row.Slot,
            SlotReason = row.SlotReason,
            WaitedSeconds = row.WaitedSeconds,
            Executed = row.Executed,
            Passed = row.Passed,
            Failed = row.Failed,
            Skipped = row.Skipped,
            Reruns = row.Reruns + (row.Repeat is null ? earlierAttempts : 0),
            Trx = row.Trx,
            Seconds = row.Seconds,
            ExecutedSeconds = row.ExecutedSeconds,
            WallSeconds = row.WallSeconds,
            TerminalReason = row.TerminalReason,
            Line = row.Line,
            Failures = row.Failures,
            RerunLines = row.RerunLines.ToList(),
            SlowClasses = row.SlowClasses,
            Source = row.Source,
            Repeat = row.Repeat,
            Timings = row.Timings,
            JournalDiagnostic = row.JournalDiagnostic,
            Attempt = earlierAttempts + 1,
        };
        if (row.Repeat is null && earlierAttempts > 0 && copy.Line is not null && !copy.Line.Contains("reruns=", StringComparison.Ordinal))
            copy.Line += " reruns=" + copy.Reruns;
        return copy;
    }
}
