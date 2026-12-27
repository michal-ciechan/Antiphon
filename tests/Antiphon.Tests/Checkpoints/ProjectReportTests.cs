using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// A strict run over several projects writes projects/&lt;project&gt;/report.json beside its own report, so a failed row
/// voids the receipts of its own project only. Anything that is not one row's own outcome voids every project.
/// </summary>
[Category("Unit")]
public sealed class ProjectReportTests : CheckpointTestBase
{
    private static readonly string Sha = CheckpointReportFixture.Sha;
    private const string Alpha = "projects/samples-alpha/report.json";
    private const string Beta = "projects/samples-beta/report.json";

    [Test]
    [Arguments("red")]
    [Arguments("build-failed")]
    public async Task A_failed_project_leaves_the_other_projects_receipt_valid(string failure)
    {
        var (run, exit) = await Execute(failure);

        exit.ShouldNotBe(ExitCodes.Green);
        // The run's own report still certifies nothing, not even its green row.
        (await Validate(Path.Combine(run, "report.json"), "CP-alpha")).ShouldContain("INVALID reason=report_failed");
        (await Validate(Path.Combine(run, Alpha), "CP-alpha")).ShouldContain("CHECKPOINT SOURCE VALID");
        (await Validate(Path.Combine(run, Beta), "CP-beta")).ShouldContain("INVALID reason=report_failed");
        // Neither report answers for the other project's row.
        (await Validate(Path.Combine(run, Alpha), "CP-beta")).ShouldContain("INVALID reason=selected_rows_missing");

        var alpha = Read(run, Alpha);
        alpha.Builds.Select(build => build.Id).ShouldBe(["bin-alpha"]);
        alpha.Rows.Single().Trx.ShouldBe(Path.Combine(run, "rows", "CP-alpha", "run.trx"));
        var text = File.ReadAllText(Path.Combine(run, "report.md"));
        text.ShouldContain("PROJECT samples/alpha verdict=GREEN exit=0 rows=1 receipt=" + Alpha);
        text.ShouldContain("PROJECT samples/beta verdict=RED exit=");
        text.ShouldNotContain("leaves these green rows uncovered");
        (await Pack(run)).ShouldBe(0, "the project reports are ordinary evidence files");
    }

    [Test]
    public async Task A_green_run_certifies_each_project()
    {
        var (run, exit) = await Execute("none");

        exit.ShouldBe(ExitCodes.Green);
        (await Validate(Path.Combine(run, "report.json"), "CP-alpha,CP-beta")).ShouldContain("CHECKPOINT SOURCE VALID");
        (await Validate(Path.Combine(run, Alpha), "CP-alpha")).ShouldContain("CHECKPOINT SOURCE VALID");
        (await Validate(Path.Combine(run, Beta), "CP-beta")).ShouldContain("CHECKPOINT SOURCE VALID");
    }

    [Test]
    public async Task A_source_change_during_the_run_voids_the_project_that_had_passed()
    {
        var (run, _) = await Execute("source");

        Read(run, "report.json").Rows.Single(row => row.Id == "CP-alpha").State.ShouldBe("green");
        (await Validate(Path.Combine(run, Alpha), "CP-alpha")).ShouldContain("INVALID reason=report_failed");
    }

    [Test]
    public async Task A_run_whose_terminal_state_is_not_published_writes_no_project_report()
    {
        var (run, exit) = await Execute("none", new CheckpointCleanupContext(new NoTerminalState(), new CheckpointNativeGitRunner()));

        exit.ShouldBe(ExitCodes.Invalid);
        Directory.Exists(Path.Combine(run, ProjectReports.Folder)).ShouldBeFalse();
    }

    [Test]
    public async Task A_head_mode_run_and_a_single_project_run_write_no_project_reports()
    {
        var (head, _) = await Execute("red", mode: "head");
        Directory.Exists(Path.Combine(head, ProjectReports.Folder)).ShouldBeFalse();

        var single = Report();
        single.Rows.RemoveAt(1);
        ProjectReports.Split(single).ShouldBeEmpty();
        ReportWriter.Markdown(single).ShouldNotContain("PROJECT ");
    }

    [Test]
    [Arguments("source-state")]
    [Arguments("dirty")]
    [Arguments("cleanup")]
    [Arguments("owner-exit")]
    [Arguments("owner-row")]
    [Arguments("reason")]
    [Arguments("late-budget")]
    [Arguments("verdict")]
    public void A_fault_of_the_whole_run_voids_every_project(string fault)
    {
        var report = Report();
        ProjectReports.Split(report).ShouldAllBe(entry => ReportValidator.Validate(entry.Report, Sha, null, 1, null) == null, "control");
        switch (fault)
        {
            case "source-state": report.Source.State = "changed"; break;
            case "dirty": report.Source.End = report.Source.End! with { DirtyFiles = 1 }; break;
            case "cleanup": report.CleanupRefusals.Add("evidence_link: x"); break;
            case "owner-exit": Fail(report, ExitCodes.OwnerEnded, "owner-ended"); break;
            case "owner-row": Fail(report, ExitCodes.OwnerEnded, "owner-ended"); FailRow(report.Rows[1], "owner-ended", ExitCodes.OwnerEnded); break;
            case "reason": Fail(report, ExitCodes.FailedTests, "receipt write failed"); FailRow(report.Rows[1], "red", ExitCodes.FailedTests); break;
            // The allowance ran out after the last row, so no row explains the timeout.
            case "late-budget":
                Fail(report, ExitCodes.Timeout, "execution-timeout");
                report.Budget = new RunBudgetEvidence { TerminalReason = "execution-timeout" };
                break;
            case "verdict": report.Verdict = "RED"; break;
        }

        var entries = ProjectReports.Split(report);

        entries.Count.ShouldBe(2);
        entries.ShouldAllBe(entry => entry.Report.ExitCode != ExitCodes.Green && entry.Report.Verdict == "RED");
        foreach (var entry in entries)
            ReportValidator.Validate(entry.Report, Sha).ShouldNotBeNull();
    }

    [Test]
    public void A_run_that_timed_out_keeps_the_projects_that_had_finished()
    {
        var report = Report();
        Fail(report, ExitCodes.Timeout, "execution-timeout");
        report.Budget = new RunBudgetEvidence { TerminalReason = "execution-timeout" };
        FailRow(report.Rows[1], "timeout", ExitCodes.Timeout);

        var entries = ProjectReports.Split(report);

        ReportValidator.Validate(entries[0].Report, Sha).ShouldBeNull();
        entries[1].Report.ExitCode.ShouldBe(ExitCodes.Timeout);
        ReportValidator.Validate(entries[1].Report, Sha).ShouldBe("report_failed");
    }

    [Test]
    public void The_run_report_names_only_the_green_rows_left_without_proof()
    {
        var report = Report();
        report.Rows.Add(Row("CP-beta-green", "bin-beta", report.Source));
        Fail(report, ExitCodes.FailedTests, null);
        FailRow(report.Rows[1], "red", ExitCodes.FailedTests);
        report.Rows[1].Failures.Add(new ReportFailure { Name = "Sample.fails", Message = "long text", StackTrace = "at x", StdOut = "out" });

        var text = ReportWriter.Markdown(report);

        text.ShouldContain("leaves these green rows uncovered [CP-beta-green].");
        var failure = ProjectReports.Split(report)[1].Report.Rows[0].Failures.Single();
        failure.Name.ShouldBe("Sample.fails");
        (failure.Message + failure.StackTrace + failure.StdOut).ShouldBeEmpty("the text stays in the run's report");
        report.Rows[1].Failures.Single().Message.ShouldBe("long text", "splitting leaves the run's report alone");
    }

    [Test]
    public void A_project_report_uses_the_runs_folder_as_its_pack()
    {
        var run = TempDir();
        var project = Path.Combine(run, "projects", "samples-alpha", "report.json");
        ProjectReports.PackRoot(project).ShouldBe(Path.GetDirectoryName(project), "no run report above it");
        File.WriteAllText(Path.Combine(run, "report.json"), "{}");
        ProjectReports.PackRoot(project).ShouldBe(run);
        ProjectReports.PackRoot(Path.Combine(run, "report.json")).ShouldBe(run);
    }

    private async Task<(string Run, int Exit)> Execute(string failure, CheckpointCleanupContext? context = null, string mode = "strict")
    {
        var source = CheckpointReportFixture.Observe(Sha, 0);
        var changed = source with { Commit = new string('b', 40) };
        var repo = TempDir();
        foreach (var name in new[] { "alpha", "beta" })
        {
            Directory.CreateDirectory(Path.Combine(repo, "samples", name));
            File.WriteAllText(Path.Combine(repo, "samples", name, name + ".csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }
        var manifest = new CheckpointManifest
        {
            Builds = [Build("alpha"), Build("beta")],
            Checkpoints = [Spec("alpha"), Spec("beta")],
        };
        var current = source;
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off", Source = new SourceEvidence { SourceMode = mode },
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (request, _) => Task.FromResult(new DriverResult(
            failure == "build-failed" && request.Arguments.Any(arg => arg.Contains("beta", StringComparison.Ordinal)) ? 1 : 0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            var beta = request.Arguments.Any(arg => arg.Contains("betaTests", StringComparison.Ordinal));
            var red = failure == "red" && beta;
            if (failure == "source" && beta) current = changed;
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Samples." + (beta ? "betaTests" : "alphaTests") + ".case", red ? "Failed" : "Passed"));
            return Task.FromResult(new DriverResult(red ? 2 : 0, "", ""));
        });
        var runtime = new CheckpointApp.Runtime
        {
            Driver = driver, Slots = new FixedSlotClient("off"), SourceCapture = _ => current,
            EnvironmentLookup = _ => null, // The simulated run has no assignment from the enclosing task.
            HostSnapshotText = "fixture", GitSnapshotText = "fixture", Output = TextWriter.Null,
            CleanupContext = context ?? CheckpointCleanupDefaults.Context,
        };
        return (run, await CheckpointApp.ExecuteAsync(run, CancellationToken.None, runtime));

        static BuildSpec Build(string name) => new() { Id = "bin-" + name, Project = "samples/" + name, OutputPath = "bin-" + name + "/" };
        static CheckpointSpec Spec(string name) => new()
        {
            Id = "CP-" + name, After = ["all"], Build = "bin-" + name, Filter = "/*/*/" + name + "Tests/*",
            MinExecuted = 1, Expect = [name + "Tests"], EstimatedMinutes = 1, Serial = true,
        };
    }

    // Fails the publication of the terminal state only, with an error the store does not retry.
    private sealed class NoTerminalState : ForwardingNativeIo
    {
        public override void Move(string source, string destination, bool overwrite)
        {
            if (Path.GetFileName(destination) == "state.json"
                && JsonSerializer.Deserialize<RunState>(File.ReadAllText(source), RunStateStore.Json)!.Phase == "done")
                throw new IOException("disk full", unchecked((int)0x80070070));
            base.Move(source, destination, overwrite);
        }
    }

    private static ReportModel Report()
    {
        var report = CheckpointReportFixture.CountReport();
        report.Source.SourceMode = "strict";
        report.Builds =
        [
            new ReportBuild { Id = "bin-alpha", Project = "samples/alpha", State = "ok", Source = report.Source },
            new ReportBuild { Id = "bin-beta", Project = "samples/beta", State = "ok", Source = report.Source },
        ];
        report.Rows = [Row("CP-alpha", "bin-alpha", report.Source), Row("CP-beta", "bin-beta", report.Source)];
        return report;
    }

    private static ReportRow Row(string id, string build, SourceEvidence source)
    {
        var row = new ReportRow
        {
            Id = id, Build = build, Filter = "/*/*/" + id + "/*", State = "green", Source = source, Executed = 3, Passed = 3, Failed = 0, Skipped = 0,
        };
        row.Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = id, Commit = Sha, Filter = row.Filter, Source = source, Build = "ok", Executed = "3", Passed = "3", Failed = "0", Skipped = "0",
        });
        return row;
    }

    private static void Fail(ReportModel report, int exit, string? reason) =>
        (report.ExitCode, report.Verdict, report.Reason) = (exit, "RED", reason);

    private static void FailRow(ReportRow row, string state, int exit) => (row.State, row.ExitCode) = (state, exit);

    private static ReportModel Read(string run, string report) =>
        JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, report)), ReportWriter.Json)!;

    private static async Task<string> Validate(string evidence, string rows)
    {
        var output = new StringWriter();
        await Antiphon.Checkpoints.Program.RunAsync(["validate", "--evidence", evidence, "--expected-source-sha", Sha, "--rows", rows, "--verify-pack"],
            new CheckpointApp.Runtime { Output = output });
        return output.ToString();
    }

    private static Task<int> Pack(string run) => Antiphon.Checkpoints.Program.RunAsync(["guard-evidence", "--evidence", run],
        new CheckpointApp.Runtime { Output = TextWriter.Null });
}
