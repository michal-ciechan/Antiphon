using System.Text.Json;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

/// <summary>
/// One complete report per project of a strict run (operator, 2026-12-23): <c>projects/&lt;project&gt;/report.json</c> holds
/// the run's facts with only that project's rows and builds, so the validator judges it like any other report and a failed
/// row voids its own project instead of the whole run (CARD-2648). Anything that is not one row's own outcome (changed
/// source, lost owner, refused evidence, an exit the rows do not explain) turns every project's report red.
/// </summary>
internal static class ProjectReports
{
    internal const string Folder = "projects";

    internal sealed record Entry(string Project, string RelativePath, ReportModel Report)
    {
        internal IEnumerable<string> GreenRowIds => Report.Rows.Where(IsGreen).Select(row => row.Id);
    }

    /// <summary>The project reports of a strict run over two or more projects; empty for any other run.</summary>
    internal static IReadOnlyList<Entry> Split(ReportModel model)
    {
        if (model.Source.SourceMode != SourceEvidence.StrictMode || model.Attempts.Count > 0)
            return [];
        var groups = model.Rows.GroupBy(row => ProjectOf(model, row), StringComparer.Ordinal).ToList();
        if (groups.Count < 2)
            return [];
        var fault = RunFault(model);
        return groups.Select(group =>
        {
            var name = group.Key.Length == 0 ? "commands" : group.Key.Replace('/', '-');
            return new Entry(group.Key.Length == 0 ? "commands" : group.Key,
                Folder + "/" + name + "/report.json", Project(model, group.Select(row => row.Id).ToHashSet(StringComparer.Ordinal), fault));
        }).ToList();
    }

    internal static void Write(CheckpointCleanupContext context, string runDirectory, ReportModel model)
    {
        foreach (var entry in Split(model))
        {
            var directory = Path.Combine(runDirectory, Path.GetDirectoryName(entry.RelativePath)!);
            SafeWrite.Require(new CheckpointWrite(context).CreateDirectory(directory, new CheckpointWrite(context).Under(runDirectory)));
            entry.Report.Evidence = Path.Combine(directory, "report.md");
            ReportWriter.WriteFiles(context, directory, entry.Report);
        }
    }

    /// <summary>The folder whose rows/ holds the TRX copies of a report: the run folder for a project's report.</summary>
    internal static string PackRoot(string reportPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
        var parent = Path.GetDirectoryName(directory);
        return parent is not null && Path.GetFileName(parent) == Folder && Path.GetDirectoryName(parent) is { } run
            && File.Exists(Path.Combine(run, "report.json")) ? run : directory;
    }

    // True when the run's outcome is something other than what its rows report one by one.
    private static bool RunFault(ReportModel model)
    {
        var rows = model.Rows.Select(row => row.ExitCode).ToHashSet();
        return model.ExitCode != ExitCodes.FromRowStates(rows)
            || (model.ExitCode == ExitCodes.Green) != (model.Verdict == "GREEN")
            || rows.Any(ExitCodes.IsOwnerOutcome)
            || model.CleanupRefusals.Count > 0
            || model.Source.State != "clean" || model.Source.HasTrackedChanges
            || model.Reason is not null && model.Reason != model.Budget?.TerminalReason
                && model.Rows.All(row => row.TerminalReason != model.Reason);
    }

    private static ReportModel Project(ReportModel model, HashSet<string> ids, bool fault)
    {
        var report = JsonSerializer.Deserialize<ReportModel>(ReportWriter.JsonText(model), ReportWriter.Json)!;
        report.Rows = report.Rows.Where(row => ids.Contains(row.Id)).ToList();
        var builds = report.Rows.Where(row => row.Command is null).Select(row => row.Build).ToHashSet(StringComparer.Ordinal);
        report.Builds = report.Builds.Where(build => builds.Contains(build.Id)).ToList();
        report.SchemaVersion = report.Rows.Any(row => row.Repeat is not null) ? 3 : 2;
        report.SequentialEquivalentSeconds = report.Rows.Sum(row => row.Seconds);
        report.Source.BuildSource = BuildSourceOf(report.Rows);
        // The failure texts stay in the run's own report and rows/<id>/failures.md.
        foreach (var failure in report.Rows.SelectMany(row => row.Failures))
            failure.Message = failure.StackTrace = failure.StdOut = "";
        if (fault)
        {
            report.ExitCode = model.ExitCode == ExitCodes.Green ? ExitCodes.Invalid : model.ExitCode;
            report.Reason = model.Reason ?? "run-failed";
        }
        else
        {
            report.ExitCode = ExitCodes.FromRowStates(report.Rows.Select(row => row.ExitCode));
            // A row can be closed without its own success or failure exit; only a green one certifies.
            if (report.ExitCode == ExitCodes.Green && !report.Rows.All(IsGreen))
                report.ExitCode = ExitCodes.Invalid;
            report.Reason = report.ExitCode == ExitCodes.Green ? null
                : report.Rows.FirstOrDefault(row => row.TerminalReason is not null)?.TerminalReason;
        }
        report.Verdict = report.ExitCode == ExitCodes.Green ? "GREEN" : "RED";
        return report;
    }

    /// <summary>The build binding a report's test rows share: verified only when every one of them is.</summary>
    private static string BuildSourceOf(IEnumerable<ReportRow> rows)
    {
        var tests = rows.Where(row => row.Command is null).ToList();
        return tests.Count == 0 ? "notApplicable"
            : tests.All(row => row.Source.BuildSource == "verified") ? "verified" : "unknown";
    }

    private static bool IsGreen(ReportRow row) => row.State == "green" && row.ExitCode == ExitCodes.Green;

    private static string ProjectOf(ReportModel model, ReportRow row) => row.Command is not null ? ""
        : RunScheduler.NormalizeProject(model.Builds.FirstOrDefault(build => build.Id == row.Build)?.Project ?? "");
}
