using System.Text;
using System.Text.Json;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public static class ReportWriter
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    public static string Markdown(ReportModel model) => Markdown(CheckpointCleanupDefaults.Context, model);

    public static string Markdown(CheckpointCleanupContext context, ReportModel model)
    {
        var text = new StringBuilder();
        text.AppendLine(SafeWrite.Marker + " " + model.RunId);
        text.AppendLine("--- checkpoint report ---");
        text.AppendLine($"run: {model.RunId}   manifest: {model.ManifestPath}");
        text.AppendLine($"commit: {model.Commit}  branch: {model.Branch}  worktree: {model.Worktree}  host: {model.Host.Os} cores={model.Host.Cores}");
        text.AppendLine($"source: {SourceEvidence.Token(model.Source.Start)} state={model.Source.State} buildSource={model.Source.BuildSource} sourceMode={model.Source.Mode}");
        foreach (var row in model.Rows)
        {
            if (!string.IsNullOrWhiteSpace(row.Line))
                text.AppendLine(row.Line);
            if (!string.IsNullOrWhiteSpace(row.JournalDiagnostic))
                text.AppendLine(row.JournalDiagnostic);
            if (row.ExecutedSeconds is double execution && row.WallSeconds is double wall)
                text.AppendLine(FormattableString.Invariant($"CHECKPOINT-TIMING {row.Id} waited={row.WaitedSeconds}s executed={execution:F3}s wall={wall:F3}s")
                    + (row.TerminalReason is null ? "" : " reason=" + row.TerminalReason));
            if (row.Repeat is { } repeat)
            {
                foreach (var ordinal in repeat.Repetitions)
                    text.AppendLine($"REPETITION {ordinal.Ordinal + 1}/{repeat.Requested} executed={ordinal.Executed} passed={ordinal.Passed} failed={ordinal.Failed} skipped={ordinal.Skipped} ({row.Id})");
            }
            if (row.Timings is { } phases)
                text.AppendLine($"PHASES {row.Id} slotWait={phases.SlotWaitSeconds?.ToString() ?? "unavailable"}s build={phases.BuildSeconds?.ToString() ?? "unavailable"}s startup={phases.StartupSeconds?.ToString() ?? "unavailable"}s testsWall={phases.TestsWallSeconds?.ToString() ?? "unavailable"}s teardown={phases.TeardownSeconds?.ToString() ?? "unavailable"}s hostWall={phases.TestHostWallSeconds?.ToString() ?? "unavailable"}s" + (phases.UnavailableReason is null ? "" : " reason=" + phases.UnavailableReason));
            foreach (var rerun in row.RerunLines)
                text.AppendLine(rerun);
            foreach (var failure in row.Failures)
            {
                var baseline = string.IsNullOrWhiteSpace(failure.Baseline) ? "" : " " + failure.Baseline + ":";
                var message = string.IsNullOrWhiteSpace(failure.Message) ? "" : " " + failure.Message.Replace('\n', ' ').Trim();
                text.AppendLine($"FAILED {failure.Name} ({row.Id}){baseline}{message} -> rows/{row.Id}/failures.md");
            }

            foreach (var slow in row.SlowClasses.Where(item => item.Seconds >= 60))
                text.AppendLine($"SLOW CLASS {slow.ClassName} {(int)slow.Seconds}s tests={slow.Tests} ({row.Id})");
        }

        foreach (var line in (model.Redirects ?? []).SelectMany(RowRedirects.Lines))
            text.AppendLine(line);
        if (model.Budget is { } budget)
            text.AppendLine(FormattableString.Invariant($"BUDGET wall={budget.BudgetWallSeconds:F3}s execution={budget.ExecutionSeconds:F3}s admissionOnly={budget.AdmissionOnlySeconds:F3}s")
                + (budget.TerminalReason is null ? "" : " reason=" + budget.TerminalReason));
        text.AppendLine(model.Unlisted.Count == 0
            ? "unlisted: none (the tool ran no other build or test command)"
            : "unlisted: " + string.Join("; ", model.Unlisted));
        var green = model.Rows.Count(row => row.ExitCode == ExitCodes.Green);
        var skipped = model.Rows.Count(row => row.State is "skipped");
        var red = model.Rows.Count - green - skipped;
        var builds = model.Builds.Count(build => build.State != "unused");
        text.AppendLine(
            $"wall: {Format(model.WallSeconds)}  sequential-equivalent: {Format(model.SequentialEquivalentSeconds)}  builds: {builds}  max-concurrent-builds: {model.MaxConcurrentBuilds}  rows: {green} green {red} red {skipped} skipped");
        var projects = ProjectReports.Split(model);
        foreach (var entry in projects)
            text.AppendLine($"PROJECT {entry.Project} verdict={entry.Report.Verdict} exit={entry.Report.ExitCode} rows={entry.Report.Rows.Count} receipt={entry.RelativePath}");
        if (model.Source.SourceMode == SourceEvidence.StrictMode && model.ExitCode != ExitCodes.Green)
        {
            // A green project's own report still certifies its rows; only the other green rows are left without proof.
            var ids = (projects.Count == 0
                ? model.Rows.Where(row => row.State == "green" && row.ExitCode == ExitCodes.Green).Select(row => row.Id)
                : projects.Where(entry => entry.Report.ExitCode != ExitCodes.Green).SelectMany(entry => entry.GreenRowIds)).ToArray();
            if (ids.Length > 0)
                text.AppendLine("This failed strict report supplies no valid receipts. " +
                    $"Retrying failed rows alone leaves these green rows uncovered [{string.Join(", ", ids)}].");
        }
        if (model.CleanupRefusals.Count > 0)
        {
            foreach (var reason in model.CleanupRefusals)
                text.AppendLine("refused: " + reason);
        }

        if (model.OutputNames.Count == 0 && model.OutputPaths.Count == 0)
            text.AppendLine("outputs: none");
        else
            text.AppendLine(new CheckpointWrite(context).FormatOutputs(model.OutputNames, model.OutputPaths));
        text.AppendLine("evidence: " + model.Evidence);
        text.AppendLine($"verdict: {model.Verdict} exit={model.ExitCode}" + (model.Reason is null ? "" : " reason=" + model.Reason));
        return text.ToString();
    }

    public static string JsonText(ReportModel model) => JsonSerializer.Serialize(model, Json);

    private static IEnumerable<ReportRow> RowsIncludingAttempts(ReportModel report) =>
        report.Rows.Concat(report.Attempts.SelectMany(RowsIncludingAttempts));

    public static void WriteFiles(string runDirectory, ReportModel model) =>
        WriteFiles(CheckpointCleanupDefaults.Context, runDirectory, model);

    public static void WriteFiles(CheckpointCleanupContext context, string runDirectory, ReportModel model)
    {
        var markdown = Markdown(context, model);
        model.MarkdownSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));
        var json = JsonText(model);
        try { EvidenceContentPolicy.RequireReceiptPair(markdown, json); }
        catch (EvidenceContentPolicy.ReceiptSizeRefusal refusal)
        {
            model.CleanupRefusals.Add(refusal.Message);
            foreach (var row in RowsIncludingAttempts(model))
            {
                row.Failures = row.Failures.Take(50).Select(failure => new ReportFailure
                {
                    Name = failure.Name,
                    Baseline = failure.Baseline,
                    DurationSeconds = failure.DurationSeconds,
                }).ToList();
                row.SlowClasses.Clear();
                row.JournalDiagnostic = null;
            }
            markdown = Markdown(context, model);
            model.MarkdownSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));
            json = JsonText(model);
            EvidenceContentPolicy.RequireReceiptPair(markdown, json);
        }
        var write = new CheckpointWrite(context);
        var ownership = write.Under(runDirectory, model.RunId, WriteKind.ToolOwnedReplaceable);
        // Refuse either foreign destination before replacing either half.
        // Name the refused file: the pre-check and the write refusal share one message shape.
        foreach (var path in new[] { Path.Combine(runDirectory, "report.md"), Path.Combine(runDirectory, "report.json") })
            if (write.Refusal(path, ownership) is string refusal)
                throw new IOException("refused: required " + Path.GetFileName(path) + " receipt-write-failed: " + refusal);
        // Publishing the markdown leaves the separately admitted JSON destination untouched.
        var markdownRefusal = write.Text(Path.Combine(runDirectory, "report.md"), markdown, ownership, firstCheckMade: true);
        var jsonRefusal = write.Text(Path.Combine(runDirectory, "report.json"), json, ownership, firstCheckMade: true);
        if (markdownRefusal is not null || jsonRefusal is not null)
            throw new IOException("refused: required " + (markdownRefusal is not null ? "report.md" : "report.json") + " receipt-write-failed: " + (markdownRefusal ?? jsonRefusal));
        if (ReceiptFile.ReadText(context, Path.Combine(runDirectory, "report.md")) != markdown
            || ReceiptFile.ReadText(context, Path.Combine(runDirectory, "report.json")) != json)
            throw new IOException("refused: required report receipt readback mismatching");
    }

    public static string? RequiredReceiptRefusal(string runDirectory, RunState state) =>
        RequiredReceiptRefusal(CheckpointCleanupDefaults.Context, runDirectory, state);

    public static string? RequiredReceiptRefusal(CheckpointCleanupContext context, string runDirectory, RunState state,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (state.Source?.Start is null) return "state-receipt-source-unreadable";
            ReceiptJson.Validate(state);
            if (state.ToolOwner != SafeWrite.Marker || state.RunId != Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory))))
                return "receipt-run-directory-mismatching";
            var markdownPath = Path.Combine(runDirectory, "report.md");
            var jsonPath = Path.Combine(runDirectory, "report.json");
            foreach (var path in new[] { markdownPath, jsonPath })
                if (!context.Io.FileExists(path)) return "receipt-missing: " + path;
            var report = ReceiptJson.Read<ReportModel>(context, jsonPath, Json, cancellationToken);
            if (report is null || state.ExitCode is null) return "receipt-unreadable-or-terminal-exit-missing";
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ReceiptFile.ReadBytes(context, markdownPath, cancellationToken)));
            if (report.MarkdownSha256 != hash) return "receipt-mismatching: report.md";
            if (report.RunId != state.RunId || report.ExitCode != state.ExitCode
                || report.Commit != (state.Source.Start.Commit ?? "")
                || JsonSerializer.Serialize(report.Source, Json) != JsonSerializer.Serialize(state.Source, Json))
                return "receipt-stale-or-source-mismatching: report.json";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return "receipt-unreadable: " + ex.GetType().Name + ": " + ex.Message; }
    }

    private static string Format(double seconds)
    {
        if (seconds < 0)
            seconds = 0;
        var whole = (int)seconds;
        return $"{whole / 60}m{whole % 60:00}s";
    }
}
