using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class ReportWriterTests
{
    [Test]
    public void summary_line_and_json_carry_max_concurrent_builds()
    {
        var model = Sample();
        model.MaxConcurrentBuilds = 1;
        var summary = ReportWriter.Markdown(model).Split('\n').Single(line => line.StartsWith("wall:"));
        summary.ShouldContain("builds: 1  max-concurrent-builds: 1");
        using var doc = JsonDocument.Parse(ReportWriter.JsonText(model));
        doc.RootElement.GetProperty("maxConcurrentBuilds").GetInt32().ShouldBe(1);
    }

    [Test]
    public void block_layout_matches_d10()
    {
        var text = ReportWriter.Markdown(Sample());
        text.ShouldContain("--- checkpoint report ---");
        text.ShouldContain("run: 20260925-190102-ab12");
        text.ShouldContain("commit: " + new string('a', 40));
        text.ShouldContain("branch: feat/card-task-xxxx");
        text.ShouldContain("CHECKPOINT CP-1");
        text.ShouldContain("verdict: RED exit=1");
        text.ShouldContain("wall:");
        text.ShouldContain("sequential-equivalent:");
    }

    [Test]
    public void unlisted_is_none()
    {
        ReportWriter.Markdown(Sample()).ShouldContain("unlisted: none (the tool ran no other build or test command)");
    }

    [Test]
    public void tool_runs_are_not_reported_as_unlisted_none()
    {
        var model = Sample();
        model.Unlisted = ["tool-run: baseline git fetch origin/master", "tool-run: baseline build bin-c723a"];
        var text = ReportWriter.Markdown(model);
        text.ShouldContain("tool-run: baseline git fetch origin/master");
        text.ShouldContain("tool-run: baseline build bin-c723a");
        text.ShouldNotContain("unlisted: none");
    }

    [Test]
    public void empty_outputs_say_none()
    {
        var model = Sample();
        model.ExitCode = 0;
        model.Verdict = "GREEN";
        model.OutputNames = [];
        var text = ReportWriter.Markdown(model);
        text.ShouldContain("outputs: none");
        text.ShouldNotContain("outputs: deleted ");
        text.ShouldNotContain("outputs: deleted\n");
    }

    [Test]
    public void unused_builds_do_not_count_toward_the_summary()
    {
        var model = Sample();
        model.Builds.Add(new ReportBuild { Id = "unselected", State = "unused" });
        var summary = ReportWriter.Markdown(model).Split('\n').Single(line => line.StartsWith("wall:"));
        summary.ShouldContain("builds: 1  max-concurrent-builds:");

        model.Builds.RemoveAt(0);
        summary = ReportWriter.Markdown(model).Split('\n').Single(line => line.StartsWith("wall:"));
        summary.ShouldContain("builds: 0  max-concurrent-builds:");
    }

    [Test]
    public void json_carries_every_row_field()
    {
        using var doc = JsonDocument.Parse(ReportWriter.JsonText(Sample()));
        var root = doc.RootElement;
        foreach (var name in new[]
                 {
                     "schemaVersion", "runId", "commit", "branch", "worktree", "host", "startedAt", "endedAt",
                     "wallSeconds", "sequentialEquivalentSeconds", "exitCode", "verdict", "builds", "rows", "unlisted", "evidence",
                 })
            root.TryGetProperty(name, out _).ShouldBeTrue(name);
        var row = root.GetProperty("rows")[0];
        foreach (var name in new[]
                 {
                     "id", "group", "filter", "command", "build", "state", "exitCode", "executed", "passed", "failed",
                     "skipped", "reruns", "trx", "seconds", "failures", "rerunLines", "slowClasses",
                 })
            row.TryGetProperty(name, out _).ShouldBeTrue(name);
        root.GetProperty("host").GetProperty("cores").GetInt32().ShouldBeGreaterThan(0);
    }

    private const string Gap = "This failed strict report supplies no valid receipts. " +
        "Retrying failed rows alone leaves these green rows uncovered";

    [Test]
    public void C2648_MixedStrictReportNamesUnprovedGreenRows()
    {
        const string invariant = "CP-invariants-portable";
        const string ordinary = "CP-checks";
        const string failed = "CP-failed";
        var report = CutReport(invariant);
        report.Rows.Add(CutReport(ordinary).Rows.Single());
        ReportValidator.Validate(report, report.Commit).ShouldBeNull();

        var retry = CutReport(failed);
        ReportValidator.Validate(retry, retry.Commit, [failed]).ShouldBeNull();
        ReportValidator.Validate(retry, retry.Commit, [invariant]).ShouldBe("selected_rows_missing");

        var failure = CutReport(failed);
        var row = failure.Rows.Single();
        row.State = "red";
        row.ExitCode = failure.ExitCode = ExitCodes.Invalid;
        row.Passed = 2;
        row.Failed = 1;
        row.Line = FormatLine(row);
        failure.Verdict = "RED";
        var skipped = new ReportRow
        {
            Id = "CP-never-ran", State = "skipped", ExitCode = ExitCodes.Timeout, Source = failure.Source,
            Filter = "/*/*/NeverRanTests/*", Build = row.Build,
        };
        skipped.Line = FormatLine(skipped);
        failure.Rows.Add(skipped);
        ReportWriter.Markdown(failure).ShouldNotContain(Gap);

        report.Rows.AddRange(failure.Rows);
        report.Attempts.Add(CutReport("CP-previous"));
        report.Verdict = "RED";
        report.ExitCode = ExitCodes.Invalid;
        ReportValidator.Validate(report, report.Commit, [invariant]).ShouldBe("report_failed");
        var before = ReportWriter.JsonText(report);
        var text = ReportWriter.Markdown(report);
        ReportWriter.JsonText(report).ShouldBe(before);
        ReportValidator.Validate(report, report.Commit, [invariant]).ShouldBe("report_failed");
        var lines = text.Split(Environment.NewLine);
        lines.Where(line => line.StartsWith("CHECKPOINT ")).ShouldBe(report.Rows.Select(r => r.Line!));
        text.TrimEnd().ShouldEndWith("verdict: RED exit=2");
        lines.Where(line => line.StartsWith(Gap)).ShouldBe(new[] { $"{Gap} [{invariant}, {ordinary}]." });
    }

    [Test]
    public void C2648_FinalFailureInvalidatesGreenWindowsRow()
    {
        const string id = "CP-invariants-windows-native";
        var report = CutReport(id);
        ReportValidator.Validate(report, report.Commit, [id]).ShouldBeNull();
        ReportWriter.Markdown(report).ShouldNotContain(Gap);

        static string OwnerEnded(ReportModel model)
        {
            model.Verdict = "RED";
            model.ExitCode = ExitCodes.OwnerEnded;
            model.Reason = "owner-ended";
            return ReportWriter.Markdown(model);
        }

        OwnerEnded(CutReport(id, "head")).ShouldNotContain(Gap);
        OwnerEnded(CutReport(id, null)).ShouldNotContain(Gap);
        var text = OwnerEnded(report);
        ReportValidator.Validate(report, report.Commit, [id]).ShouldBe("report_failed");
        text.ShouldContain("rows: 1 green 0 red 0 skipped");
        text.TrimEnd().ShouldEndWith("verdict: RED exit=7 reason=owner-ended");
        text.Split(Environment.NewLine).Where(line => line.StartsWith(Gap)).ShouldBe(new[] { $"{Gap} [{id}]." });
    }

    private static ReportModel CutReport(string id, string? mode = "strict")
    {
        var report = CheckpointReportFixture.CountReport();
        var row = report.Rows.Single();
        report.Source.SourceMode = row.Source.SourceMode = mode;
        row.Id = id;
        row.Build = "build-1";
        row.Filter = id.StartsWith("CP-invariants-") ? "/*/*.Invariants/*/*" : $"/*/*/{id}/*";
        row.Line = FormatLine(row);
        report.Builds = [new ReportBuild { Id = row.Build, Project = "tests/Antiphon.Tests", State = "ok", Source = report.Source }];
        return report;
    }

    private static string FormatLine(ReportRow row) => CheckpointLine.Format(new CheckpointLineModel
    {
        Name = row.Id, Commit = CheckpointReportFixture.Sha, Filter = row.Filter!, Source = row.Source,
        Build = row.Executed.HasValue ? "ok" : "n/a",
        Executed = row.Executed?.ToString() ?? "n/a", Passed = row.Passed?.ToString() ?? "n/a",
        Failed = row.Failed?.ToString() ?? "n/a", Skipped = row.Skipped?.ToString() ?? "n/a",
    });

    private static ReportModel Sample() => new()
    {
        RunId = "20260925-190102-ab12",
        ManifestPath = ".antiphon/checkpoints/20260925-190102-ab12/manifest.resolved.yaml",
        Commit = new string('a', 40),
        Branch = "feat/card-task-xxxx",
        Worktree = "/work/worktrees/task-xxxx",
        Host = new ReportHost { Os = "linux", Cores = 24, MemAvailableMb = 1024, LoadAvg = "1.0" },
        StartedAt = DateTimeOffset.Parse("2026-09-25T19:01:02Z"),
        EndedAt = DateTimeOffset.Parse("2026-09-25T19:15:05Z"),
        WallSeconds = 843,
        SequentialEquivalentSeconds = 1330,
        ExitCode = 1,
        Verdict = "RED",
        Builds = [new ReportBuild { Id = "bin-c723a", Project = "tests/Antiphon.Tests", State = "ok" }],
        Rows =
        [
            new ReportRow
            {
                Id = "CP-1",
                Group = "tool-core",
                Filter = "/*/*/ExampleSurfaceTests/*",
                Build = "bin-c723a",
                State = "red",
                ExitCode = 1,
                Executed = 3,
                Passed = 2,
                Failed = 1,
                Skipped = 0,
                Reruns = 0,
                Trx = "/tmp/run.trx",
                Seconds = 98,
                Line = "CHECKPOINT CP-1 commit=" + new string('a', 40) + " build=ok filter=/*/*/ExampleSurfaceTests/* executed=3 passed=2 failed=1 skipped=0 trx=/tmp/run.trx slot=unavailable waited=0s",
                Failures = [new ReportFailure { Name = "Antiphon.Tests.Sample.alpha", Message = "no" }],
            },
        ],
        Evidence = "/tmp/report.md",
        OutputNames = ["bin-c723a/"],
    };
}
