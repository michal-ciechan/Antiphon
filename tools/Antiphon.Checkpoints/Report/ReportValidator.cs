using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

public static class ReportValidator
{
    private static readonly Regex FullOid = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.Compiled);
    private static readonly Regex Field = new(@"(?:^|\s)([A-Za-z][A-Za-z0-9]*)=([^\s]*)", RegexOptions.Compiled);
    // The removed --strict-source detached mode ran rows in <temp>/antiphon-clean-source-<32 hex>/source. Older receipts
    // can still carry that worktree with cleanSource and externalInputs, so the validator keeps reading them.
    private static readonly Regex LegacyCheckoutDirectory = new("^antiphon-clean-source-[a-f0-9]{32}$", RegexOptions.CultureInvariant);

    private static bool IsLegacyDetachedPath(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries) is [.., var parent, "source"]
        && LegacyCheckoutDirectory.IsMatch(parent);

    public static bool IsSourceEligible(SourceEvidence? source, string expectedSha)
    {
        if (!FullOid.IsMatch(expectedSha) || source is null || source.Version != 1 || source.End is null)
            return false;
        var start = source.Start;
        var end = source.End;
        return (source.Mode is SourceEvidence.HeadMode or SourceEvidence.StrictMode)
            && (!source.UsesHead || !source.CleanSource && source.ExternalInputs is null)
            && (!source.CleanSource || source.ExternalInputs?.IsComplete() == true)
            && source.State == "clean" && (source.BuildSource is "verified" or "notApplicable")
            && start.CaptureStatus == "known" && end.CaptureStatus == "known"
            && start.Commit == expectedSha && end.Commit == expectedSha
            && start.DirtyFiles == 0 && end.DirtyFiles == 0
            && start.Fingerprint is not null && Regex.IsMatch(start.Fingerprint, "^[0-9a-f]{64}$")
            && start.Fingerprint == end.Fingerprint;
    }

    // skippedRow: a non-command row whose only shortfall is skipped results (every executed one passed) is refused
    // row_failed unless this admits it (ReceiptQualification.PlacementSkips: Windows-only skips on a non-Windows host)
    // by answering null; otherwise its answer is the refusal.
    public static string? Validate(ReportModel report, string expectedSha, IReadOnlyList<string>? selectedIds = null, int expectedRepeat = 1,
        Func<ReportRow, string?>? skippedRow = null)
    {
        static bool Invalid(double? seconds) => seconds is double value && (!double.IsFinite(value) || value < 0);
        if (report.Rows.Any(row => Invalid(row.ExecutedSeconds) || Invalid(row.WallSeconds))
            || report.Builds.Any(build => Invalid(build.ExecutedSeconds) || Invalid(build.WallSeconds))
            || report.Budget is { } budget && (Invalid(budget.BudgetWallSeconds) || Invalid(budget.ExecutionSeconds)
                || Invalid(budget.AdmissionOnlySeconds) || Invalid(budget.RemainingExecutionSeconds)
                || Invalid(budget.ExecutionLimitSeconds) || Invalid(budget.HardWallLimitSeconds)
                || Invalid(budget.AdmissionLimitSeconds) || Invalid(budget.FinalizationSeconds)))
            return "invalid_timing";
        if (report.CleanupRefusals.Count > 0)
            return "cleanup_refused";
        if (report.ExitCode != ExitCodes.Green || report.Verdict != "GREEN" || report.Source.HasTrackedChanges)
            return "report_failed";
        if (expectedRepeat < 1 || report.SchemaVersion is not (2 or 3)
            || report.SchemaVersion == 2 && report.Rows.Any(row => row.Repeat is not null)
            || report.SchemaVersion == 3 && report.Rows.All(row => row.Repeat is null)
            || !IsSourceEligible(report.Source, expectedSha) || report.Commit != expectedSha)
            return "report_source_ineligible";
        if (!string.IsNullOrWhiteSpace(report.Reason))
            return "report_failed";
        if (IsLegacyDetachedPath(report.Worktree) != report.Source.CleanSource
            || report.Source.CleanSource && report.Source.ExternalInputs?.MatchesDisk() != true)
            return "receipt_external_inputs_unverified";
        // The scheduler assigns one seal per build. Selecting a subset must not hide conflicting siblings.
        var producerSeals = new Dictionary<string, BuildSeal?>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            if (row.Build is { } id && !producerSeals.TryAdd(id, row.BuildReuse) && producerSeals[id] != row.BuildReuse)
                return "receipt_reuse_disagreement";
        }
        var rows = selectedIds is { Count: > 0 }
            ? report.Rows.Where(row => selectedIds.Contains(row.Id, StringComparer.Ordinal)).ToList()
            : report.Rows;
        if (rows.Count == 0 || selectedIds is { Count: > 0 } && rows.Count != selectedIds.Distinct(StringComparer.Ordinal).Count())
            return "selected_rows_missing";
        foreach (var row in rows)
        {
            if (row.Source.HasTrackedChanges)
                return "report_failed";
            if (row.ExitCode != 0 || row.State != "green")
                return "row_failed";
            if (row.Command is null && (row.Executed is not > 0 || row.Passed != row.Executed || row.Failed != 0 || row.Skipped != 0))
            {
                if (skippedRow is null || row.Executed is not >= 0 || row.Passed != row.Executed || row.Failed != 0 || row.Skipped is not > 0)
                    return "row_failed";
                if (skippedRow(row) is string skipRefusal)
                    return skipRefusal;
            }
            // A test row's build must be verified; notApplicable belongs to a command row only.
            if (row.Command is null && row.Source.BuildSource != "verified")
                return "row_source_ineligible";
            if (!IsSourceEligible(row.Source, expectedSha) || row.Source.Start.Fingerprint != report.Source.Start.Fingerprint ||
                row.Source.Mode != report.Source.Mode ||
                (row.Command is null ? row.Source.BuildSource != report.Source.BuildSource
                    : row.Source.BuildSource != "notApplicable"))
                return "row_source_disagreement";
            if (row.Line is null || !row.Line.StartsWith("CHECKPOINT " + row.Id + " ", StringComparison.Ordinal))
                return "row_receipt_missing";
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match match in Field.Matches(row.Line))
            {
                if (!fields.TryAdd(match.Groups[1].Value, match.Groups[2].Value)) return "duplicate_receipt_token";
            }
            if (!fields.TryGetValue("source", out var token) || token != expectedSha ||
                !fields.TryGetValue("dirty", out var dirty) || dirty != "0" ||
                !fields.TryGetValue("sourceState", out var state) || state != "clean" ||
                !fields.TryGetValue("buildSource", out var build) || build != row.Source.BuildSource ||
                !fields.TryGetValue("commit", out var commit) || commit != expectedSha)
                return "receipt_source_disagreement";
            if (fields.TryGetValue("sourceMode", out var sourceMode) ? sourceMode != row.Source.Mode : row.Source.SourceMode is not null)
                return "receipt_source_disagreement";
            // An explicit --no-build or a second row of an ordinary group can also print build=reused.
            // Only a scheduled producer in state "reused" requires a seal for every consuming row.
            if (row.Build is not null && report.Builds.Any(item => item.Id == row.Build && item.State == "reused") != (row.BuildReuse is not null)
                || row.BuildReuse is { } seal && (!seal.IsConsistent() || !row.Source.UsesHead
                    || SealedBuildPolicy.IsFinalRow(row.Id) || row.Command is not null || row.ReuseRefused is not null
                    || !fields.TryGetValue("build", out var operation) || operation != "reused"))
                return "receipt_reuse_disagreement";
            if (report.Source.CleanSource != row.Source.CleanSource
                || row.Source.CleanSource && (row.Command is not null
                    || row.Source.ExternalInputs?.Digest != report.Source.ExternalInputs?.Digest
                    || !fields.TryGetValue("cleanSource", out var mode) || mode != "true"
                    || !fields.TryGetValue("externalInputs", out var inputs) || inputs != report.Source.ExternalInputs?.Digest)
                || !row.Source.CleanSource && (fields.ContainsKey("cleanSource") || fields.ContainsKey("externalInputs")))
                return "receipt_external_inputs_disagreement";
            if (expectedRepeat == 1 && row.Command is null)
            {
                foreach (var (key, actual) in new[]
                {
                    ("executed", row.Executed), ("passed", row.Passed), ("failed", row.Failed), ("skipped", row.Skipped),
                })
                    if (!fields.TryGetValue(key, out var written) || written != actual?.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        return "receipt_counts";
            }
            else if (row.Executed is int count &&
                (!fields.TryGetValue("executed", out var executed) || executed != count.ToString()))
                return "receipt_count_disagreement";
            // A row with skips names the TRX its skips were qualified from.
            if (row.Skipped is > 0 && (row.Trx is null || !row.Line.Contains(" trx=" + row.Trx + " slot=", StringComparison.Ordinal)))
                return "receipt_trx_disagreement";
            if (expectedRepeat > 1)
            {
                if (row.Repeat is null || row.Repeat.Requested != expectedRepeat
                    || row.Repeat.HostInvocations != 1 || row.Repeat.Passed != expectedRepeat
                    || row.Repeat.Completed != expectedRepeat || row.Reruns != 0)
                    return "repeat_missing_or_incomplete";
                if (!fields.TryGetValue("repeat", out var repeatToken) || repeatToken != expectedRepeat.ToString()
                    || !fields.TryGetValue("repetitions", out var rounds) || rounds != $"{expectedRepeat}/{expectedRepeat}"
                    || !fields.TryGetValue("hostInvocations", out var invocations) || invocations != "1")
                    return "repeat_receipt_disagreement";
                foreach (var (key, actual) in new[]
                {
                    ("passed", row.Passed), ("failed", row.Failed), ("skipped", row.Skipped),
                })
                    if (!fields.TryGetValue(key, out var written) || written != actual?.ToString())
                        return "repeat_receipt_count_disagreement";
                if (row.Trx is null || !File.Exists(row.Trx)) return "repeat_trx_missing";
                var trx = TrxReport.Parse(row.Trx);
                var checkedRepeat = RepeatEvidenceValidator.Validate(trx, expectedRepeat, row.Repeat.Nonce, 1, []);
                if (!checkedRepeat.Ok || !SameRepeat(checkedRepeat.Evidence, row.Repeat)
                    || row.Executed != trx.Executed || row.Passed != trx.Passed
                    || row.Failed != trx.Failed || row.Skipped != trx.Skipped)
                    return "repeat_trx_disagreement";
            }
            else if (row.Repeat is not null)
                return "repeat_requires_expected_repeat";
        }
        return null;
    }

    private static bool SameRepeat(RepeatEvidence actual, RepeatEvidence stored) =>
        System.Text.Json.JsonSerializer.Serialize(actual) == System.Text.Json.JsonSerializer.Serialize(stored);
}
