using System.Diagnostics;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.CheckpointReportFixture;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[Category("C835")]
// Group-110 round 26: no limiter and no [SharedCheckoutChild]. Since unit 20 (3937ffdb7f) the receipt validators run in
// process (Program.RunAsync), and every executor run uses a FakeDriver, a fixed slot client and a fixture source capture.
// The three cases' fixture `git init` runs in process (FixtureGitInProcess, round 28); the remaining children are the
// tool's own git in the case's own temp root, as in the unlimited OutputCleanupTests and CheckpointTaskOwnershipTests; no
// child starts in the shared checkout, and no case changes the environment, the current directory or a file of the checkout.
public sealed class CheckpointSourceExecutionTests : CheckpointTestBase
{
    // Custody's tracked-path question for the fixture repositories (freshly initialised, nothing tracked) comes from the
    // shared in-memory model (group-110 round 37); the real index cache's answers are pinned in the contracts
    // (CheckpointGitFidelityTests.tracked_path_answers_alike, SafeDeleteTrackedPathDifferentialTests). The repositories
    // stay real for the tool's own git (git.txt).
    private CustodyCheckouts? _custody;

    private CustodyCheckouts Custody => _custody ??= CustodyCheckouts.Answer();

    [After(Test)]
    public void DisposeCustody() => _custody?.Dispose();

    private static readonly string OtherSha = new('b', 40);
    [Test]
    public async Task host_written_entries_under_the_row_output_are_adopted_and_cleaned_on_green()
    {
        var source = Observe(Sha, 0);
        var repo = TempDir();
        _ = FixtureGitInProcess.TryRun(repo, ["init", "-b", "card1368"]) ?? CheckpointFixtureProcess.Git(repo, "init", "-b", "card1368");
        Custody.Model(repo);
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        // The test host writes under the project's standard output (operator, 2026-12-21: the run owns no build output
        // and deletes none), so its report stays there after a green run. The method name is historical.
        var output = Path.Combine(repo, "sample", "bin");
        var html = Path.Combine(output, "Debug", "net9.0", "TestResults", "sample_report.html");
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c1368", Project = "sample", OutputPath = "bin-c1368/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c1368",
                Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1,
                Expect = ["ExampleSurfaceTests"], EstimatedMinutes = 1,
            }],
        };
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.ExampleSurfaceTests.case", "Passed"));
            Directory.CreateDirectory(Path.GetDirectoryName(html)!);
            File.WriteAllText(html, "<html>host</html>");
            return Task.FromResult(new DriverResult(0, "", "")
            {
                Exited = CheckpointFixtures.AfterFileClock(html),
            });
        });

        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => source, realSnapshots: true));
        var report = Read(run);
        // The one case here that writes host.txt and git.txt for real: git answers the unborn fixture HEAD (git children).
        // HEAD fails as it would without a repository, but only a real git status lists the untracked fixture project
        // (GitSnapshot's no-repository shortcut writes "git-failed 128" there).
        var gitText = File.ReadAllText(Path.Combine(run, "git.txt"));
        gitText.ShouldStartWith("HEAD=git-failed 128");
        gitText.ShouldContain("?? sample/");
        var hostText = File.ReadAllText(Path.Combine(run, "host.txt"));
        hostText.ShouldNotBe("fixture");
        hostText.ShouldContain("dotnet=");
        // Preserve the nested receipt in the outer TRX before the fixture removes its scratch root.
        Console.WriteLine("W-1 nested receipt: " + ReportWriter.JsonText(report));
        exit.ShouldBe(0, "host-output-cleanup");
        report.Verdict.ShouldBe("GREEN");
        report.ExitCode.ShouldBe(0);
        report.CleanedOutputs.ShouldBeFalse();
        report.CleanupRefusals.ShouldBeEmpty();
        File.Exists(html).ShouldBeTrue("the run keeps the standard build output");
        var evidence = Path.Combine(run, "report.json");
        (await Antiphon.Checkpoints.Program.RunAsync(["validate", "--repo-root", repo,
            "--evidence", evidence, "--expected-source-sha", Sha])).ShouldBe(0);
        var script = await ValidateFileWithVerbAsync(evidence);
        script.Exit.ShouldBe(0, script.Output);
    }

    [Test]
    public async Task C2191_bin_output_row_publishes_green_with_its_retained_build_log()
    {
        // red: the publication guard refuses the run's own builds/bin-c2191 log folder as evidence_forbidden_path.
        var source = Observe(Sha, 0);
        var repo = TempDir();
        _ = FixtureGitInProcess.TryRun(repo, ["init", "-b", "card2191"]) ?? CheckpointFixtureProcess.Git(repo, "init", "-b", "card2191");
        Custody.Model(repo);
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c2191", Project = "sample", OutputPath = "bin-c2191/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c2191",
                Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1,
                Expect = ["ExampleSurfaceTests"], EstimatedMinutes = 1,
            }],
        };
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (request, _) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request.LogPath!)!);
            File.WriteAllText(request.LogPath!, "Build succeeded.\n");
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.ExampleSurfaceTests.case", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });

        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => source));
        var report = Read(run);
        Console.WriteLine("C2191 nested receipt: " + ReportWriter.JsonText(report));
        exit.ShouldBe(0, report.Reason);
        report.Verdict.ShouldBe("GREEN");
        report.CleanupRefusals.ShouldBeEmpty();
        File.ReadAllText(Path.Combine(run, "builds", "bin-c2191", "build.log")).ShouldBe("Build succeeded.\n");
        var guard = new StringWriter();
        (await Antiphon.Checkpoints.Program.RunAsync(["guard-evidence", "--evidence", run, "--repo-root", repo],
            new CheckpointApp.Runtime { Output = guard })).ShouldBe(0, guard.ToString());
    }

    [Test]
    public async Task clean_and_dirty_runs_publish_bound_source()
    {
        foreach (var dirty in new[] { false, true })
        {
            var source = Observe(Sha, dirty ? 1 : 0);
            var driver = new FakeDriver();
            var manifest = CommandManifest();
            var run = NewRun(manifest, source);
            var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None,
                Runtime(driver, _ => source));
            exit.ShouldBe(0, "diagnostic-command-run");
            var report = Read(run);
            report.Source.State.ShouldBe(dirty ? "dirty" : "clean");
            report.Rows.Single().Source.State.ShouldBe(dirty ? "dirty" : "clean", "dirty-row-preserved");
            report.Rows.Single().Line.ShouldContain("source=" + SourceEvidence.Token(source));
            File.ReadAllText(Path.Combine(run, "report.md")).ShouldContain("source=" + SourceEvidence.Token(source));
            File.ReadAllText(Path.Combine(run, "git.txt")).ShouldContain("source=" + SourceEvidence.Token(source));
            // Both source modes read tracked state since 2026-12-21, so a dirty tracked tree fails the receipt.
            ReportValidator.Validate(report, Sha).ShouldBe(dirty ? "report_failed" : null);

            var repo = TempDir();
            Directory.CreateDirectory(Path.Combine(repo, "sample"));
            File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var built = new CheckpointManifest
            {
                Builds = [new BuildSpec { Id = "bin-c835", Project = "sample", OutputPath = "bin-c835/" }],
                Checkpoints = [new CheckpointSpec
                {
                    Id = "CP-1", After = ["all"], Build = "bin-c835",
                    Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1,
                    Expect = ["ExampleSurfaceTests"], EstimatedMinutes = 1,
                }],
            };
            var builtRun = CheckpointApp.CreateRun(built, new RunRequest
            {
                Commit = Sha, Branch = "fixture", Slots = "off",
            }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
            var builtDriver = new FakeDriver();
            builtDriver.When(CheckpointFixtures.IsRun, (request, _) =>
            {
                CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                    ("Antiphon.Tests.ExampleSurfaceTests.case", "Passed"));
                return Task.FromResult(new DriverResult(0, "", ""));
            });
            (await CheckpointApp.ExecuteAsync(builtRun, CancellationToken.None,
                Runtime(builtDriver, _ => source))).ShouldBe(0, "diagnostic-tunit-run");
            var builtReport = Read(builtRun);
            builtReport.Source.BuildSource.ShouldBe("verified");
            builtReport.Rows.Single().Source.State.ShouldBe(dirty ? "dirty" : "clean");
            builtReport.Rows.Single().Source.Start.Fingerprint.ShouldBe(source.Fingerprint);
            builtReport.Rows.Single().Line.ShouldContain("source=" + SourceEvidence.Token(source));
            File.ReadAllText(Path.Combine(builtRun, "git.txt"))
                .ShouldContain("source=" + SourceEvidence.Token(source));
            ReportValidator.Validate(builtReport, Sha).ShouldBe(dirty ? "report_failed" : null);
        }
    }

    [Test]
    public async Task changed_admission_and_driver_boundaries_refuse()
    {
        var before = Observe(Sha, 0);
        var after = Observe(OtherSha, 0);
        var driver = new FakeDriver();
        var run = NewRun(CommandManifest(), before);
        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => after));
        exit.ShouldBe(ExitCodes.Invalid, "queued-source-not-readmitted");
        driver.Calls.ShouldBeEmpty("changed-admission-precedes-driver");
        var report = Read(run);
        report.Source.State.ShouldBe("changed");
        report.Rows.Single().State.ShouldBe("source_changed");
        report.Source.Start.Commit.ShouldBe(Sha, "original-identity-retained");
        report.Source.End!.Commit.ShouldBe(OtherSha);

        var observations = 0;
        var during = new FakeDriver();
        var rowRun = NewRun(CommandManifest(), before);
        var rowExit = await CheckpointApp.ExecuteAsync(rowRun, CancellationToken.None,
            Runtime(during, _ => ++observations <= 2 ? before : after));
        rowExit.ShouldBe(ExitCodes.Invalid, "driver-boundary-drift");
        Read(rowRun).Source.State.ShouldBe("changed");

        var sameCountAfter = new SourceObservation(Sha, 0, new string('3', 64),
            DateTimeOffset.UtcNow, "known");
        var sameCountObservations = 0;
        var sameCountRun = NewRun(CommandManifest(), before);
        (await CheckpointApp.ExecuteAsync(sameCountRun, CancellationToken.None,
            Runtime(new FakeDriver(), _ => ++sameCountObservations <= 2 ? before : sameCountAfter)))
            .ShouldBe(ExitCodes.Invalid, "driver-same-count-fingerprint-drift");
        var sameCountReport = Read(sameCountRun);
        sameCountReport.Source.Start.Commit.ShouldBe(sameCountReport.Source.End!.Commit);
        sameCountReport.Source.Start.DirtyFiles.ShouldBe(sameCountReport.Source.End.DirtyFiles);
        sameCountReport.Source.Start.Fingerprint.ShouldNotBe(sameCountReport.Source.End.Fingerprint);
        sameCountReport.Source.State.ShouldBe("changed");

        var slotRepo = TempDir();
        Directory.CreateDirectory(Path.Combine(slotRepo, "sample"));
        File.WriteAllText(Path.Combine(slotRepo, "sample", "sample.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var slotManifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c835", Project = "sample", OutputPath = "bin-c835/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c835",
                Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1, EstimatedMinutes = 1,
            }],
        };
        var slotRun = CheckpointApp.CreateRun(slotManifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, slotRepo, new CheckpointApp.Runtime { SourceCapture = _ => before });
        var slotSource = before;
        var slotDriver = new FakeDriver();
        var slotClient = new DriftingSlotClient(() => slotSource = sameCountAfter);
        (await CheckpointApp.ExecuteAsync(slotRun, CancellationToken.None,
            Runtime(slotDriver, _ => slotSource, slots: slotClient))).ShouldBe(ExitCodes.Invalid, "slot-wait-fingerprint-drift");
        slotClient.Acquires.ShouldBe(1, "slot-wait-acquired-once");
        slotDriver.Calls.ShouldBeEmpty("slot-wait-no-driver");
        Read(slotRun).Source.State.ShouldBe("changed");

        var queuedManifest = CommandManifest();
        queuedManifest.Checkpoints[0].Serial = true;
        queuedManifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-2", After = ["all"], Command = "true", Serial = true, EstimatedMinutes = 1,
        });
        var queuedSource = before;
        var queuedDriver = new FakeDriver();
        queuedDriver.When(_ => true, (_, _) =>
        {
            queuedSource = after;
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var queuedRun = NewRun(queuedManifest, before);
        (await CheckpointApp.ExecuteAsync(queuedRun, CancellationToken.None,
            Runtime(queuedDriver, _ => queuedSource))).ShouldBe(ExitCodes.Invalid);
        queuedDriver.Calls.Count.ShouldBe(1, "driver-drift-stops-next-row");
        Read(queuedRun).Source.Start.Commit.ShouldBe(Sha);

        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var flaky = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c835", Project = "sample", OutputPath = "bin-c835/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c835", Filter = "/*/*/ExampleSurfaceTests/*",
                MinExecuted = 1, EstimatedMinutes = 1,
            }],
        };
        var rerun = CheckpointApp.CreateRun(flaky, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
            KnownFlaky = ["Antiphon.Tests.ExampleSurfaceTests.case"],
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => before });
        var rerunSource = before;
        var runCount = 0;
        var flakyDriver = new FakeDriver();
        flakyDriver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            runCount++;
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.ExampleSurfaceTests.case", runCount == 1 ? "Failed" : "Passed"));
            if (runCount == 2) rerunSource = after;
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        (await CheckpointApp.ExecuteAsync(rerun, CancellationToken.None,
            Runtime(flakyDriver, _ => rerunSource))).ShouldBe(ExitCodes.Invalid,
            "rerun-cannot-certify-drift");
        runCount.ShouldBe(2, "known-flaky-rerun-reached");
        Read(rerun).Source.Start.Commit.ShouldBe(Sha, "rerun-retains-original-source");
        Read(rerun).Source.State.ShouldBe("changed");
    }

    [Test]
    public async Task strict_cli_and_reuse_require_clean_binding()
    {
        var source = Observe(Sha, 0);
        var manifest = CommandManifest();
        Should.Throw<ManifestValidationException>(() => CheckpointApp.CreateRun(manifest,
            new RunRequest { Commit = Sha, Branch = "test", ExpectedSourceSha = OtherSha }, TempDir(),
            new CheckpointApp.Runtime { SourceCapture = _ => source }));
        Should.Throw<ManifestValidationException>(() => CheckpointApp.CreateRun(manifest,
            new RunRequest { Commit = Sha, Branch = "test", ExpectedSourceSha = Sha }, TempDir(),
            new CheckpointApp.Runtime { SourceCapture = _ => Observe(Sha, 1) }));
        var root = TempDir();
        var expected = CheckpointFixtures.WriteStandardBuild(root, "sample", ["--property:RunAnalyzers=false"], source);
        expected.Check().ShouldBe("verified");
        CheckpointBuildBinding.Expected(root, "sample",
            ["--property:RunAnalyzers=true"], source).Check().ShouldBe("mismatch", "property-mismatch-no-tests");
        CheckpointBuildBinding.Expected(root, "sample",
            ["--property:RunAnalyzers=false"], Observe(OtherSha, 0)).Check().ShouldBe("mismatch");
        File.Delete(expected.PathName);
        expected.Check().ShouldBe("unknown", "missing-stamp-refuses-strict-reuse");

        var cliRepo = TempDir();
        var yaml = Path.Combine(cliRepo, "manifest.yaml");
        File.WriteAllText(yaml, ManifestLoader.ToYaml(CommandManifest()));
        var launched = 0;
        var driver = new FakeDriver();
        using var output = new StringWriter();
        var runtime = new CheckpointApp.Runtime
        {
            SourceCapture = _ => source, EnvironmentLookup = _ => null, Driver = driver,
            LaunchWithOutcome = _ => { launched++; return new LaunchOutcome(LaunchKind.NotStarted); },
            Output = output,
        };
        foreach (var verb in new[] { "run", "start" })
        {
            await Should.ThrowAsync<ManifestValidationException>(() =>
                Antiphon.Checkpoints.Program.RunAsync([verb, "--repo-root", cliRepo, yaml,
                    "--expected-source-sha", OtherSha], runtime), verb + "-strict-cli-refuses-wrong-sha");
        }
        launched.ShouldBe(0, "run-and-start-refuse-before-launch");
        var rowExit = await Antiphon.Checkpoints.Program.RunAsync(["row", "--repo-root", cliRepo,
            "--name", "CP-1", "--project", "sample", "--output-path", "bin-c835/",
            "--filter", "/*/*/ExampleSurfaceTests/*", "--expected-source-sha", OtherSha], runtime);
        rowExit.ShouldBe(ExitCodes.Invalid, "row-strict-cli-refuses-wrong-sha");
        driver.Calls.ShouldBeEmpty("wrong-sha-no-driver-for-all-verbs");
        output.ToString().ShouldContain("source_mismatch", Case.Sensitive);
    }

    [Test]
    public async Task terminal_paths_do_not_invent_clean_evidence()
    {
        var source = Observe(Sha, 0);
        var run = NewRun(CommandManifest(), source);
        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None,
            Runtime(new FakeDriver(), _ => throw new IOException("capture failure")));
        exit.ShouldBe(ExitCodes.ExecutorCrashed);
        var report = Read(run);
        report.Source.End.ShouldBeNull("executor-error-has-no-observed-end");
        ReportValidator.Validate(report, Sha).ShouldBe("report_failed");
        report.ExitCode.ShouldBe(ExitCodes.ExecutorCrashed);
        // Even a forged green verdict cannot make the missing source observation eligible.
        report.ExitCode = ExitCodes.Green;
        report.Verdict = "GREEN";
        ReportValidator.Validate(report, Sha).ShouldBe("report_source_ineligible");

        foreach (var terminal in new[] { "build-failed", "missing-trx" })
        {
            var repo = TempDir();
            Directory.CreateDirectory(Path.Combine(repo, "sample"));
            File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var manifest = new CheckpointManifest
            {
                Builds = [new BuildSpec { Id = "bin-c835", Project = "sample", OutputPath = "bin-c835/" }],
                Checkpoints = [new CheckpointSpec
                {
                    Id = "CP-1", After = ["all"], Build = "bin-c835",
                    Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1, EstimatedMinutes = 1,
                }],
            };
            var terminalRun = CheckpointApp.CreateRun(manifest, new RunRequest
            {
                Commit = Sha, Branch = "fixture", Slots = "off",
            }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
            var driver = new FakeDriver();
            if (terminal == "build-failed")
                driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(37, "", "")));
            (await CheckpointApp.ExecuteAsync(terminalRun, CancellationToken.None,
                Runtime(driver, _ => source))).ShouldBe(ExitCodes.Invalid, terminal);
            var terminalReport = Read(terminalRun);
            terminalReport.Source.State.ShouldBe("clean", terminal + "-source-remains-observed");
            terminalReport.Source.End.ShouldNotBeNull(terminal);
            terminalReport.ExitCode.ShouldBe(ExitCodes.Invalid);
            ReportValidator.Validate(terminalReport, Sha).ShouldNotBeNull(terminal);
        }
    }

    [Test]
    [Arguments("changed")]
    [Arguments("unknown")]
    [Timeout(30_000)]
    public async Task C1734_Failure_receipt_preserves_observed_source_history(string history)
    {
        var original = Observe(Sha, 0);
        var interrupted = history == "changed" ? Observe(OtherSha, 0) : SourceObservation.Unknown("fixture-observation-failed");
        var observations = 0;
        var run = NewRun(CommandManifest(), original);
        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, new CheckpointApp.Runtime
        {
            EnvironmentLookup = _ => null, Driver = new FakeDriver(), Slots = new FixedSlotClient("off"),
            SourceCapture = _ => ++observations == 1 ? interrupted : original,
            LogSinkFactory = _ => new C1734FailingFlush(), Output = TextWriter.Null,
        });
        exit.ShouldBe(ExitCodes.ExecutorCrashed);
        observations.ShouldBeGreaterThanOrEqualTo(3, "the terminal fallback observed restored source after the earlier refusal");
        var report = Read(run);
        report.Source.State.ShouldBe(history, "terminal recovery must retain the earlier observation");
        report.Source.End!.Commit.ShouldBe(Sha, "the latest observation is restored, not an invented drift");
        ReportWriter.RequiredReceiptRefusal(run, new RunStateStore().TryRead(Path.Combine(run, "state.json"))!).ShouldBeNull();
        report.ExitCode = 0; report.Verdict = "GREEN";
        ReportValidator.Validate(report, Sha).ShouldBe("report_source_ineligible");
    }

    private sealed class C1734FailingFlush : IExecutorLogSink
    {
        public Task AppendAsync(string line, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task FlushAsync(CancellationToken cancellationToken) => Task.FromException(new IOException("C1734 terminal flush failure"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public void merge_cannot_launder_source_identity()
    {
        var clean = ValidReport();
        var earlier = ValidReport();
        earlier.EndedAt = clean.EndedAt.AddMinutes(-1);
        ReportMerger.Merge([earlier, clean]).Rows.Count.ShouldBe(1);
        earlier.Rows.Single().Source = Evidence(Observe(Sha, 1), "dirty", "notApplicable");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([earlier, clean]),
            "old-dirty-row-not-relabeled");
        earlier.Rows.Single().Source = Evidence(Observe(OtherSha, 0), "clean", "notApplicable");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([earlier, clean]), "different-sha");
        earlier.Rows.Single().Source = Evidence(
            new SourceObservation(Sha, 0, new string('f', 64), DateTimeOffset.UtcNow, "known"),
            "clean", "notApplicable");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([earlier, clean]),
            "different-clean-fingerprint");
        earlier.Rows.Single().Source = Evidence(Observe(Sha, 0), "clean", "unknown");
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([earlier, clean]),
            "incompatible-build-binding");
        earlier.Rows.Single().Source = new SourceEvidence();
        Should.Throw<InvalidOperationException>(() => ReportMerger.Merge([earlier, clean]), "legacy-row");
    }

    [Test]
    public async Task C2103_project_row_requires_verified_build_source()
    {
        var source = Observe(Sha, 0);
        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        const string build = "bin-c2103-source";
        const string test = "Antiphon.Tests.ExampleSurfaceTests.case";
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = build, Project = "sample", OutputPath = build + "/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = build,
                Filter = "/*/*/ExampleSurfaceTests/case", MinExecuted = 1, EstimatedMinutes = 1,
            }],
        };
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), (test, "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        (await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => source))).ShouldBe(0);
        (await ValidateFileWithVerbAsync(Path.Combine(run, "report.json"))).Exit.ShouldBe(0, "verified-project");

        var report = Read(run);
        var row = report.Rows.Single();
        row.Source.BuildSource.ShouldBe("verified");
        report.Source.BuildSource = row.Source.BuildSource = "notApplicable";
        row.Line = row.Line!.Replace("buildSource=verified", "buildSource=notApplicable", StringComparison.Ordinal);
        var refusal = await ValidateWithVerbAsync(report);
        refusal.Exit.ShouldBe(2, "project-not-applicable");
        refusal.Output.ShouldContain("reason=row_source_ineligible", Case.Sensitive, "project-not-applicable");
        (await ValidateWithVerbAsync(ValidReport())).Exit.ShouldBe(0, "command-not-applicable");
    }

    [Test]
    public async Task validators_refuse_changed_count_tokens()
    {
        var report = CountReport();
        var line = report.Rows.Single().Line!;
        ReportValidator.Validate(report, Sha).ShouldBeNull("C# valid count control");
        var cases = new List<(string Key, string Raw)> { ("valid", ReportWriter.JsonText(report)) };
        foreach (var (token, value) in new[] { ("passed", "3"), ("failed", "0"), ("skipped", "0"), ("executed", "3") })
        foreach (var replacement in new[] { token + "=99", "", token + "=0" + value })
        {
            report.Rows.Single().Line = line.Replace(token + "=" + value, replacement, StringComparison.Ordinal);
            cases.Add((token + ":" + replacement, ReportWriter.JsonText(report)));
        }
        var root = TempDir();
        // Group-110 round 28: the validate verb, in process, for the valid control and the first refusal of each token (the
        // wiring and its output lines); every case through the verb's verdict after its file read (Qualify).
        var verbRows = cases.Select((item, index) => (Token: item.Key.Split(':')[0], index))
            .GroupBy(item => item.Token).Select(group => group.First().index).ToHashSet();
        var corpus = verbRows.Order().Select(index => new { key = cases[index].Key, path = Path.Combine(root, index + ".json"), index }).ToArray();
        foreach (var item in corpus) File.WriteAllText(item.path, cases[item.index].Raw);
        var records = await ValidateCorpusAsync(corpus);
        records.Select(r => r.GetProperty("key").GetString()).ShouldBe(corpus.Select(c => c.key));
        var verb = records.ToDictionary(record => record.GetProperty("key").GetString()!, record => record);
        var repository = Antiphon.Checkpoints.RepoPaths.FindRoot();
        for (var i = 0; i < cases.Count; i++)
        {
            var expected = i == 0 ? 0 : 2;
            var label = "preserved:B-4:" + cases[i].Key;
            var verdict = Qualify(cases[i].Raw, 1, repository);
            verdict.Exit.ShouldBe(expected, label + ":C:verdict");
            if (verb.TryGetValue(cases[i].Key, out var record))
            {
                record.GetProperty("exit").GetInt32().ShouldBe(expected, label + ": " + record);
                if (i > 0)
                {
                    record.GetProperty("output").GetString()!.ShouldContain("reason=receipt_counts", Case.Sensitive);
                    record.GetProperty("output").GetString()!.ShouldNotContain("CHECKPOINT SOURCE VALID", Case.Sensitive);
                }
                File.ReadAllText(Path.Combine(root, i + ".json")).ShouldBe(cases[i].Raw, label + ":input unchanged");
            }
            if (i > 0)
            {
                verdict.Reason.ShouldBe("receipt_counts", label + ":verb reason");
                verdict.Line.ShouldContain("reason=receipt_counts", Case.Sensitive, label + ":verb line");
                ReportValidator.Validate(ReceiptJson.Parse<ReportModel>(cases[i].Raw, ReportWriter.Json), Sha)
                    .ShouldBe("receipt_counts", label + ":C:reason");
            }
        }
    }

    // Each corpus case through the validate verb: one record of its key, exit code and output, in corpus order.
    private static async Task<JsonElement[]> ValidateCorpusAsync(object corpus, int expectedRepeat = 1)
    {
        var records = new List<JsonElement>();
        foreach (var item in JsonSerializer.SerializeToElement(corpus).EnumerateArray())
        {
            var (exit, output) = await ValidateFileWithVerbAsync(item.GetProperty("path").GetString()!, expectedRepeat: expectedRepeat);
            records.Add(JsonSerializer.SerializeToElement(new { key = item.GetProperty("key").GetString(), exit, output }));
        }
        return records.ToArray();
    }

    [Test]
    public async Task validators_agree_on_xml_character_references()
    {
        var root = TempDir();
        var template = File.ReadAllText(CheckpointRepeatFixture.WriteTemplate(root, 2, methods: ["alpha"]))
            .Replace("__NONCE__", "xml-parity", StringComparison.Ordinal)
            .Replace("failed=\"0\"", "failed=\"0\" notExecuted=\"0\"", StringComparison.Ordinal)
            .Replace("<Output>", "<Output><DebugTrace>Skipped: fixture capability unavailable</DebugTrace>", StringComparison.Ordinal)
            .Replace("testName=\"display collision\"", "testName=\"same display\"", StringComparison.Ordinal);
        var cases = new List<(string Key, string Xml, int Expected)> { ("ordinary", template, 0) };
        foreach (var (reference, value) in C1217ConditionalSkipFixture.CharacterReferences())
        foreach (var context in new[] { "text", "attribute", "reason" })
            cases.Add((context + ":" + reference, C1217ConditionalSkipFixture.WithReference(template, reference, context), value is null ? 2 : 0));

        cases.AddRange(C1217ConditionalSkipFixture.DtdCases(template));

        // Bind independently to the intact native-repeat control, never the altered input (the same evidence every case).
        var control = Path.Combine(root, "control.trx");
        File.WriteAllText(control, template);
        var repeat = RepeatEvidenceValidator.Validate(TrxReport.Parse(control), 2, "xml-parity", 1, []);
        repeat.Ok.ShouldBeTrue(repeat.Error);
        var raws = new string[cases.Count];
        for (var i = 0; i < cases.Count; i++)
        {
            var path = Path.Combine(root, i + ".trx");
            File.WriteAllText(path, cases[i].Xml);
            var report = CountReport();
            report.SchemaVersion = 3;
            var row = report.Rows.Single();
            row.Trx = path;
            row.Executed = row.Passed = 2;
            row.Repeat = repeat.Evidence;
            row.Line = row.Line!.Replace("executed=3", "executed=2", StringComparison.Ordinal)
                .Replace("passed=3", "passed=2", StringComparison.Ordinal) + " repeat=2 repetitions=2/2 hostInvocations=1";
            raws[i] = ReportWriter.JsonText(report);
        }
        // Group-110 round 28: every case through the verb's verdict after its file read (Qualify: Program.ValidateVerdict, its
        // qualification and exception mapping); the validate verb itself, in process, for the first case of each context and verdict.
        var verbRows = cases.Select((item, index) => (Family: item.Key.Split(':')[0], item.Expected, index))
            .GroupBy(item => (item.Family, item.Expected)).Select(group => group.First().index).ToHashSet();
        var corpus = verbRows.Order().Select(index => new { key = cases[index].Key, path = Path.Combine(root, index + ".json") }).ToArray();
        foreach (var index in verbRows) File.WriteAllText(Path.Combine(root, index + ".json"), raws[index]);
        var records = await ValidateCorpusAsync(corpus, 2);
        records.Select(record => record.GetProperty("key").GetString()).ShouldBe(corpus.Select(item => item.key));
        var verbExits = records.ToDictionary(record => record.GetProperty("key").GetString()!, record => record);
        var repository = Antiphon.Checkpoints.RepoPaths.FindRoot();
        var disagreements = new List<string>();
        for (var i = 0; i < cases.Count; i++)
        {
            var label = "preserved:R2-1:parity:" + cases[i].Key;
            if (verbRows.Contains(i))
                verbExits[cases[i].Key].GetProperty("exit").GetInt32().ShouldBe(cases[i].Expected, label + ":P:" + verbExits[cases[i].Key]);
            var path = Path.Combine(root, i + ".trx");
            StrictTrxReport.ParseText(cases[i].Xml, 2).ExitCode.ShouldBe(cases[i].Expected, label + ":strict-text");
            TrxReport.ParseStrict(path, 2).ExitCode.ShouldBe(cases[i].Expected, label + ":strict-file");
            var tool = Qualify(raws[i], 2, repository).Exit;
            if (tool != cases[i].Expected) disagreements.Add(label + ":C expected=" + cases[i].Expected + " actual=" + tool);
            File.ReadAllText(path).ShouldBe(cases[i].Xml, label + ":input unchanged");
        }
        disagreements.ShouldBeEmpty("preserved:R3-1:real-validator-parity");
    }

    // The validate verb's verdict for receipt text without its file read: Program.ValidateVerdict, the verb's own
    // qualification and exception mapping, fed the text in memory. Each table using it keeps the verb itself for some rows.
    private static Antiphon.Checkpoints.Program.ValidateResult Qualify(string raw, int expectedRepeat, string repository) =>
        Antiphon.Checkpoints.Program.ValidateVerdict(() => new Antiphon.Checkpoints.Program.ValidateInput(raw, expectedRepeat, null, null),
            Sha, [], repository, requireWindowsHost: false, git: null, CancellationToken.None);

    [Test]
    public async Task validators_refuse_malformed_receipt_encoding()
    {
        var report = CountReport();
        report.Branch = "BADBYTE";
        var root = TempDir();
        var raw = ReportWriter.JsonText(report);
        var cases = new List<(string Key, byte[] Bytes, int Exit)>();
        foreach (var encoding in new System.Text.Encoding[]
        {
            new System.Text.UTF8Encoding(false, true), new System.Text.UTF8Encoding(true, true),
            new System.Text.UnicodeEncoding(false, true, true), new System.Text.UnicodeEncoding(true, true, true),
            new System.Text.UTF32Encoding(false, true, true), new System.Text.UTF32Encoding(true, true, true),
        })
            cases.Add((encoding.WebName + ":" + encoding.GetPreamble().Length,
                encoding.GetPreamble().Concat(encoding.GetBytes(raw)).ToArray(), 0));
        var bytes = System.Text.Encoding.UTF8.GetBytes(raw);
        var offset = bytes.AsSpan().IndexOf("BADBYTE"u8);
        offset.ShouldBeGreaterThan(0);
        bytes[offset] = 0xff;
        cases.Add(("malformed-utf8", bytes, 2));
        var corpus = cases.Select((item, index) => new { key = item.Key, path = Path.Combine(root, index + ".json") }).ToArray();
        for (var i = 0; i < cases.Count; i++) File.WriteAllBytes(corpus[i].path, cases[i].Bytes);
        var records = await ValidateCorpusAsync(corpus);
        records.Select(r => r.GetProperty("key").GetString()).ShouldBe(cases.Select(c => c.Key));
        for (var i = 0; i < cases.Count; i++)
        {
            // The former second, identical validate call ("C") is gone (group-110 round 28): both legs have been the one
            // in-process verb since unit 20, and the encoding is decided by its file read, so every case stays on the verb.
            records[i].GetProperty("exit").GetInt32().ShouldBe(cases[i].Exit, "preserved:B-1:P:" + cases[i].Key + ":" + records[i]);
            if (cases[i].Exit != 0)
                records[i].GetProperty("output").GetString()!.ShouldNotContain("CHECKPOINT SOURCE VALID", Case.Sensitive);
            File.ReadAllBytes(corpus[i].path).ShouldBe(cases[i].Bytes, "validation is read-only");
        }
    }

    [Test]
    public async Task validation_requires_complete_consistent_source()
    {
        var valid = ValidReport();
        async Task CheckScriptAsync(int expected, string label)
        {
            var result = await ValidateWithVerbAsync(valid);
            result.Exit.ShouldBe(expected, label + ": " + result.Output);
        }
        ReportValidator.Validate(valid, Sha).ShouldBeNull();
        await CheckScriptAsync(0, "script-tool-valid-parity");
        valid.SchemaVersion = 1;
        ReportValidator.Validate(valid, Sha).ShouldBe("report_source_ineligible", "legacy-report-ineligible");
        var legacyScript = await ValidateWithVerbAsync(valid);
        legacyScript.Output.ShouldContain("reason=report_source_ineligible", Case.Sensitive, "verb-legacy-report");
        legacyScript.Exit.ShouldBe(2, "script-tool-legacy-parity");
        valid.SchemaVersion = 2;
        valid.Rows.Single().Source = Evidence(
            new SourceObservation(Sha, 0, new string('f', 64), DateTimeOffset.UtcNow, "known"),
            "clean", "notApplicable");
        valid.Rows.Single().Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = "CP-1", Commit = Sha, Build = "n/a", Filter = "true", Command = true,
            ExitCode = 0, Source = valid.Rows.Single().Source,
        });
        ReportValidator.IsSourceEligible(valid.Rows.Single().Source, Sha).ShouldBeTrue("fingerprint-row-valid-alone");
        ReportValidator.Validate(valid, Sha).ShouldBe("row_source_disagreement", "fingerprint-row-heading-disagreement");
        var fingerprintScript = await ValidateWithVerbAsync(valid);
        fingerprintScript.Output.ShouldContain("reason=row_source_disagreement", Case.Sensitive,
            "script-fingerprint-row-heading-parity");
        fingerprintScript.Exit.ShouldBe(2, "script-fingerprint-row-heading-parity");
        valid.Rows.Single().Source = Evidence(Observe(Sha, 0), "clean", "verified");
        valid.Rows.Single().Command = null;
        valid.Rows.Single().Executed = 1;
        valid.Rows.Single().Passed = 1;
        valid.Rows.Single().Failed = 0;
        valid.Rows.Single().Skipped = 0;
        valid.Source = Evidence(Observe(Sha, 0), "clean", "notApplicable");
        valid.Rows.Single().Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = "CP-1", Commit = Sha, Build = "built", Filter = "true", Command = false,
            ExitCode = 0, Executed = "1", Passed = "1", Source = valid.Rows.Single().Source,
        });
        ReportValidator.IsSourceEligible(valid.Rows.Single().Source, Sha).ShouldBeTrue("build-row-valid-alone");
        ReportValidator.Validate(valid, Sha).ShouldBe("row_source_disagreement", "build-row-heading-disagreement");
        var bindingScript = await ValidateWithVerbAsync(valid);
        bindingScript.Output.ShouldContain("reason=row_source_disagreement", Case.Sensitive,
            "script-build-row-heading-parity");
        bindingScript.Exit.ShouldBe(2, "script-build-row-heading-parity");
        valid.Source.BuildSource = "verified";
        valid.Rows.Single().Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = "CP-1", Commit = Sha, Build = "built", Filter = "true", Command = false,
            ExitCode = 0, Executed = "1", Passed = "1", Source = valid.Rows.Single().Source,
        });
        valid.Rows.Single().Line += " dirty=0";
        ReportValidator.Validate(valid, Sha).ShouldBe("duplicate_receipt_token", "tool-duplicate-receipt-token");
        valid.Rows.Single().Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = "CP-1", Commit = Sha, Build = "built", Filter = "true", Command = false,
            ExitCode = 0, Executed = "1", Passed = "1", Source = valid.Rows.Single().Source,
        });
        valid.Rows.Single().ExitCode = ExitCodes.FailedTests;
        ReportValidator.Validate(valid, Sha).ShouldBe("row_failed", "tool-row-failed");
        var failedScript = await ValidateWithVerbAsync(valid);
        failedScript.Exit.ShouldBe(2, "script-tool-failed-verdict-parity: " + failedScript.Output);
        failedScript.Output.ShouldContain("reason=row_failed", Case.Sensitive, "script-tool-failed-verdict-parity");

        async Task RefusesAsync(string label, string toolReason, string scriptReason,
            Action<ReportModel> change)
        {
            var report = ValidReport();
            change(report);
            ReportValidator.Validate(report, Sha).ShouldBe(toolReason, label + " tool");
            // The verb, as the server's validator runs it, answers the library's reason (scriptReason was the deleted
            // script's own wording for the same refusal).
            var verb = await ValidateWithVerbAsync(report);
            verb.Exit.ShouldBe(2, label + " verb: " + verb.Output);
            verb.Output.ShouldContain("reason=" + toolReason, Case.Sensitive, label + " verb reason");
            _ = scriptReason;
        }
        await RefusesAsync("report-heading-source", "report_source_ineligible", "source_ineligible",
            report => report.Source = Evidence(Observe(Sha, 0), "dirty", "notApplicable"));
        var wrongReportCommit = ValidReport();
        wrongReportCommit.Commit = OtherSha;
        ReportValidator.Validate(wrongReportCommit, Sha).ShouldBe("report_source_ineligible", "tool-report-commit");
        await RefusesAsync("row-source-ineligible", "row_source_disagreement", "row_source_ineligible",
            report => report.Rows.Single().Source = Evidence(Observe(Sha, 0), "dirty", "notApplicable"));
        await RefusesAsync("row-receipt-missing", "row_receipt_missing", "receipt_disagreement",
            report => report.Rows.Single().Line = null);
        await RefusesAsync("row-receipt-source", "receipt_source_disagreement", "receipt_disagreement",
            report => report.Rows.Single().Line = report.Rows.Single().Line!
                .Replace("source=" + Sha, "source=" + OtherSha, StringComparison.Ordinal));

        var missing = ValidReport();
        ReportValidator.Validate(missing, Sha, ["CP-2"]).ShouldBe("selected_rows_missing", "tool-selected-rows-missing");
        var missingScript = await ValidateWithVerbAsync(missing, "CP-2");
        missingScript.Exit.ShouldBe(2, "script-selected-rows-missing: " + missingScript.Output);
        missingScript.Output.ShouldContain("reason=selected_rows_missing", Case.Sensitive, "script-selected-rows-missing");
        var empty = ValidReport();
        empty.Rows = [];
        ReportValidator.Validate(empty, Sha).ShouldBe("selected_rows_missing", "tool-empty-rows-missing");
        var emptyScript = await ValidateWithVerbAsync(empty);
        emptyScript.Output.ShouldContain("reason=selected_rows_missing", Case.Sensitive, "script-empty-rows-missing");
        emptyScript.Exit.ShouldBe(2, "script-empty-rows-missing");

        var counts = ValidReport();
        counts.Rows.Single().Command = null;
        counts.Rows.Single().Executed = 1;
        counts.Rows.Single().Passed = 1;
        counts.Rows.Single().Failed = 0;
        counts.Rows.Single().Skipped = 0;
        counts.Source.BuildSource = "verified";
        counts.Rows.Single().Source.BuildSource = "verified";
        counts.Rows.Single().Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = "CP-1", Commit = Sha, Build = "built", Filter = "true", Command = false,
            ExitCode = 0, Executed = "1", Passed = "1", Source = counts.Rows.Single().Source,
        });
        ReportValidator.Validate(counts, Sha).ShouldBeNull("tool-count-control");
        counts.Rows.Single().Line = counts.Rows.Single().Line!.Replace("executed=1", "executed=2", StringComparison.Ordinal);
        ReportValidator.Validate(counts, Sha).ShouldBe("receipt_counts", "tool-receipt-count-disagreement");
        var countScript = await ValidateWithVerbAsync(counts);
        countScript.Exit.ShouldBe(2, "script-receipt-count-disagreement: " + countScript.Output);
        countScript.Output.ShouldContain("reason=receipt_counts", Case.Sensitive, "script-receipt-count-disagreement");

        var badCounts = ValidReport();
        badCounts.Rows.Single().Command = null;
        badCounts.Rows.Single().Executed = 1;
        badCounts.Rows.Single().Passed = 0;
        badCounts.Rows.Single().Failed = 1;
        ReportValidator.Validate(badCounts, Sha).ShouldBe("row_failed", "tool-tunit-failed-counts");
        var badCountsScript = await ValidateWithVerbAsync(badCounts);
        badCountsScript.Output.ShouldContain("reason=row_failed", Case.Sensitive, "script-tunit-failed-counts");
        badCountsScript.Exit.ShouldBe(2, "script-tunit-failed-counts");

        void SourceRefuses(string label, Action<SourceEvidence> change)
        {
            var evidence = Evidence(Observe(Sha, 0), "clean", "verified");
            change(evidence);
            ReportValidator.IsSourceEligible(evidence, Sha).ShouldBeFalse(label);
        }
        ReportValidator.IsSourceEligible(null, Sha).ShouldBeFalse("tool-null-source");
        ReportValidator.IsSourceEligible(Evidence(Observe("bad", 0), "clean", "verified"), "bad")
            .ShouldBeFalse("tool-invalid-expected-sha");
        SourceRefuses("tool-source-version", source => source.Version = 0);
        SourceRefuses("tool-source-end-missing", source => source.End = null);
        SourceRefuses("tool-source-state", source => source.State = "dirty");
        SourceRefuses("tool-source-build-binding", source => source.BuildSource = "unknown");
        SourceRefuses("tool-source-start-capture", source => source.Start = source.Start with { CaptureStatus = "unknown" });
        SourceRefuses("tool-source-end-capture", source => source.End = source.End! with { CaptureStatus = "unknown" });
        SourceRefuses("tool-source-start-commit", source => source.Start = source.Start with { Commit = OtherSha });
        SourceRefuses("tool-source-end-commit", source => source.End = source.End! with { Commit = OtherSha });
        SourceRefuses("tool-source-start-dirty", source => source.Start = source.Start with { DirtyFiles = 1 });
        SourceRefuses("tool-source-end-dirty", source => source.End = source.End! with { DirtyFiles = 1 });
        SourceRefuses("tool-source-fingerprint-shape", source => source.Start = source.Start with { Fingerprint = "bad" });
        SourceRefuses("tool-source-fingerprint-match", source => source.End = source.End! with { Fingerprint = new string('f', 64) });
    }

    [Test]
    public void receipt_selection_refuses_when_only_one_requested_row_is_present()
    {
        var report = ValidReport();
        ReportValidator.Validate(report, Sha, ["CP-1"]).ShouldBeNull();
        ReportValidator.Validate(report, Sha, ["CP-1", "CP-2"]).ShouldBe("selected_rows_missing");
    }

    [Test]
    public void receipt_source_refuses_matching_but_malformed_fingerprints()
    {
        var report = ValidReport();
        report.Source.Start = report.Source.Start with { Fingerprint = "malformed" };
        report.Source.End = report.Source.End! with { Fingerprint = "malformed" };

        ReportValidator.Validate(report, Sha).ShouldBe("report_source_ineligible");
    }

    [Test]
    public void receipt_command_row_refuses_a_verified_build_binding()
    {
        var report = ValidReport();
        var row = report.Rows.Single();
        row.Source = Evidence(Observe(Sha, 0), "clean", "verified");
        row.Line = row.Line!.Replace("buildSource=notApplicable", "buildSource=verified", StringComparison.Ordinal);

        ReportValidator.Validate(report, Sha).ShouldBe("row_source_disagreement");
    }

    [Test]
    [Arguments("commit", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [Arguments("source", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [Arguments("dirty", "1")]
    [Arguments("sourceState", "dirty")]
    [Arguments("buildSource", "verified")]
    [Arguments("sourceMode", "strict")]
    public void receipt_refuses_each_conflicting_source_coordinate(string coordinate, string value)
    {
        var report = ValidReport();
        report.Source.SourceMode = "head";
        var row = report.Rows.Single();
        row.Line += " sourceMode=head";
        ReportValidator.Validate(report, Sha).ShouldBeNull();

        var fields = row.Line.Split(' ');
        var index = Array.FindIndex(fields, field => field.StartsWith(coordinate + "=", StringComparison.Ordinal));
        fields[index] = coordinate + "=" + value;
        row.Line = string.Join(' ', fields);

        ReportValidator.Validate(report, Sha).ShouldBe("receipt_source_disagreement", coordinate);
    }

    [Test]
    public async Task command_only_selection_beside_built_row_receipt_passes_both_validators()
    {
        var source = Observe(Sha, 0);
        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c1240", Project = "sample", OutputPath = "bin-c1240/" }],
            Checkpoints =
            [
                new CheckpointSpec { Id = "CP-1", After = ["all"], Command = "true", EstimatedMinutes = 1 },
                new CheckpointSpec
                {
                    Id = "CP-2", After = ["all"], Build = "bin-c1240", Filter = "/*/*/ExampleSurfaceTests/*",
                    MinExecuted = 1, Expect = ["ExampleSurfaceTests"], EstimatedMinutes = 1,
                },
            ],
        };
        string Start(List<string> rows) => CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off", Rows = rows,
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        string? Required(string run) =>
            ReportWriter.RequiredReceiptRefusal(run, new RunStateStore().TryRead(Path.Combine(run, "state.json"))!);
        async Task<int> ToolValidateAsync(string evidence) => await Antiphon.Checkpoints.Program.RunAsync(
            ["validate", "--repo-root", repo, "--evidence", evidence, "--expected-source-sha", Sha]);

        var commandRun = Start(["CP-1"]);
        var commandDriver = new FakeDriver();
        (await CheckpointApp.ExecuteAsync(commandRun, CancellationToken.None, Runtime(commandDriver, _ => source)))
            .ShouldBe(0, "command-only-run");
        commandDriver.Calls.ShouldNotContain(call => CheckpointFixtures.IsBuild(call), "unselected-build-not-run");
        var commandReport = Read(commandRun);
        commandReport.Builds.Single().State.ShouldBe("unused");
        commandReport.OutputNames.ShouldBeEmpty("unused-build-names-no-output");
        File.ReadAllText(Path.Combine(commandRun, "report.md")).ShouldContain("outputs: none");
        Required(commandRun).ShouldBeNull("command-only-receipt-readable");
        var commandEvidence = Path.Combine(commandRun, "report.json");
        (await ToolValidateAsync(commandEvidence)).ShouldBe(0, "tool-validates-command-only");
        var commandScript = await ValidateFileWithVerbAsync(commandEvidence);
        commandScript.Exit.ShouldBe(0, "script-validates-command-only: " + commandScript.Output);

        var builtRun = Start(["CP-1", "CP-2"]);
        var builtDriver = new FakeDriver();
        builtDriver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.ExampleSurfaceTests.case", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        (await CheckpointApp.ExecuteAsync(builtRun, CancellationToken.None, Runtime(builtDriver, _ => source)))
            .ShouldBe(0, "two-row-run");
        var builtReport = Read(builtRun);
        // The build wrote the project's standard bin/ and obj/: the run owns no output (operator, 2026-12-21).
        builtReport.OutputNames.ShouldBeEmpty("built-row-owns-no-output");
        builtReport.OutputPaths.ShouldBeEmpty("built-row-owns-no-output");
        Required(builtRun).ShouldBeNull("two-row-receipt-readable");
        var builtEvidence = Path.Combine(builtRun, "report.json");
        (await ToolValidateAsync(builtEvidence)).ShouldBe(0, "tool-validates-two-rows");
        var builtScript = await ValidateFileWithVerbAsync(builtEvidence);
        builtScript.Exit.ShouldBe(0, "script-validates-two-rows: " + builtScript.Output);

        // An older receipt that declared run-owned outputs must still carry their paths.
        builtReport.OutputNames = ["bin-c1240/"];
        builtReport.OutputPaths = [];
        File.WriteAllText(builtEvidence, ReportWriter.JsonText(builtReport));
        Required(builtRun).ShouldBe("receipt-unreadable: JsonException: receipt-shape: outputPaths required for outputNames",
            "declared-outputs-without-paths-still-refused");
        (await ToolValidateAsync(builtEvidence)).ShouldBe(ExitCodes.Invalid, "tool-refuses-declared-outputs-without-paths");
    }

    // The validate verb is scripts/validate-checkpoint-receipt.ps1's body since unit 20, and that script read a report.json
    // as any tool version wrote it. A retained receipt from before 2026-10-23 has no budget or attempts, one from before
    // 2026-10-13 no markdownSha256, and the review evidence correction imports such packs (integration found the strict
    // reader refusing them: C1281_ReceiptCorrection, C1281_B1*). A missing member takes its default; a present one is
    // still checked.
    [Test]
    public async Task validate_admits_the_report_shapes_older_tool_versions_wrote()
    {
        var older = System.Text.Json.Nodes.JsonNode.Parse(ReportWriter.JsonText(ValidReport()))!.AsObject();
        foreach (var name in new[] { "budget", "attempts", "markdownSha256", "host", "builds", "evidence", "outputNames", "outputPaths" })
            older.Remove(name).ShouldBeTrue(name);
        async Task<(int Exit, string Output)> ValidateAsync(System.Text.Json.Nodes.JsonObject report)
        {
            var evidence = Path.Combine(TempDir(), "report.json");
            File.WriteAllText(evidence, report.ToJsonString());
            return await ValidateFileWithVerbAsync(evidence);
        }

        var admitted = await ValidateAsync(older);
        admitted.Exit.ShouldBe(0, "older-shape-admitted: " + admitted.Output);

        var nulled = older.DeepClone().AsObject();
        nulled["source"] = null;
        var nullSource = await ValidateAsync(nulled);
        nullSource.Exit.ShouldBe(2, "present-null-source-refused");
        nullSource.Output.ShouldContain("reason=JsonException");

        var noCleanup = older.DeepClone().AsObject();
        noCleanup.Remove("cleanupRefusals");
        var cleanupMissing = await ValidateAsync(noCleanup);
        cleanupMissing.Exit.ShouldBe(2, "cleanup-refusals-required");
        cleanupMissing.Output.ShouldContain("reason=cleanup_refusals_invalid");

        var undeclared = older.DeepClone().AsObject();
        undeclared["outputNames"] = new System.Text.Json.Nodes.JsonArray("bin-c1240/");
        undeclared["outputPaths"] = new System.Text.Json.Nodes.JsonArray();
        var pathsMissing = await ValidateAsync(undeclared);
        pathsMissing.Exit.ShouldBe(2, "recorded-empty-output-paths-refused");
        pathsMissing.Output.ShouldContain("reason=output_paths_missing");
    }

    [Test]
    public async Task cleanup_refusals_disqualify_green_rows_in_both_validators()
    {
        foreach (var selection in new string?[] { null, "CP-1" })
        {
            var report = ValidReport();
            ReportValidator.Validate(report, Sha).ShouldBeNull();
            (await ValidateWithVerbAsync(report, selection)).Exit.ShouldBe(0);
            report.CleanupRefusals = ["output-ledger-mismatch: late-user.txt"];
            ReportValidator.Validate(report, Sha, selection is null ? null : [selection]).ShouldBe("cleanup_refused");
            var refused = await ValidateWithVerbAsync(report, selection);
            refused.Exit.ShouldBe(2, refused.Output);
            refused.Output.ShouldContain("reason=cleanup_refused");
        }
    }

    // CARD-1570 S1 W-1: output kept because the run is red is evidence, not a cleanup refusal.
    [Test]
    public async Task red_run_kept_outputs_are_not_recorded_as_cleanup_refusals()
    {
        var (repo, output, run, driver, source) = RedRunFixture();

        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => source));
        var report = Read(run);
        Console.WriteLine("C1570 W-1 receipt: " + ReportWriter.JsonText(report));
        exit.ShouldBe(1, "red-row-run");
        report.ExitCode.ShouldBe(1);
        report.Verdict.ShouldBe("RED");
        report.Rows.Single(row => row.Id == "CP-1").State.ShouldBe("green");
        report.Rows.Single(row => row.Id == "CP-2").State.ShouldNotBe("green");
        report.CleanupRefusals.ShouldBeEmpty();
        report.CleanedOutputs.ShouldBeFalse();
        Directory.Exists(output).ShouldBeTrue("kept-because-red");
        File.ReadAllText(Path.Combine(run, "report.md")).ShouldNotContain("refused: still-present");
        var evidence = Path.Combine(run, "report.json");
        foreach (var selection in new string?[] { null, "CP-1" })
        {
            ReportValidator.Validate(report, Sha, selection is null ? null : [selection]).ShouldBe("report_failed");
            var script = await ValidateFileWithVerbAsync(evidence, selection);
            script.Exit.ShouldBe(2, script.Output);
            script.Output.ShouldContain("reason=report_failed");
        }
    }

    // CARD-1570 S1 W-1b: output the run did not create is not the run's. Since 2026-12-21 the run owns no build output at
    // all (builds write the project's standard bin/ and obj/), so a foreign output folder is neither cleaned nor
    // reported as a cleanup refusal; the red run fails as red. The method name is historical.
    [Test]
    public async Task red_run_still_refuses_output_it_did_not_create()
    {
        var (repo, output, run, driver, source) = RedRunFixture();
        var foreign = Path.Combine(repo, "other", "bin-c1570");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "foreign.txt"), "not this run");

        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, Runtime(driver, _ => source));
        var report = Read(run);
        Console.WriteLine("C1570 W-1b receipt: " + ReportWriter.JsonText(report));
        exit.ShouldBe(1, "red-row-run");
        report.CleanupRefusals.ShouldBeEmpty();
        report.CleanedOutputs.ShouldBeFalse();
        Directory.Exists(output).ShouldBeTrue("standard-output-kept");
        File.ReadAllText(Path.Combine(foreign, "foreign.txt")).ShouldBe("not this run");
        var evidence = Path.Combine(run, "report.json");
        foreach (var selection in new string?[] { null, "CP-1" })
        {
            ReportValidator.Validate(report, Sha, selection is null ? null : [selection]).ShouldBe("report_failed");
            var script = await ValidateFileWithVerbAsync(evidence, selection);
            script.Exit.ShouldBe(2, script.Output);
            script.Output.ShouldContain("reason=report_failed");
        }
    }

    private (string Repo, string Output, string Run, FakeDriver Driver, SourceObservation Source) RedRunFixture()
    {
        var source = Observe(Sha, 0);
        var repo = TempDir();
        _ = FixtureGitInProcess.TryRun(repo, ["init", "-b", "card1570"]) ?? CheckpointFixtureProcess.Git(repo, "init", "-b", "card1570");
        Custody.Model(repo);
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var output = Path.Combine(repo, "sample", "bin");
        var manifest = new CheckpointManifest
        {
            Builds = [new BuildSpec { Id = "bin-c1570", Project = "sample", OutputPath = "bin-c1570/" }],
            Checkpoints =
            [
                new CheckpointSpec
                {
                    Id = "CP-1", After = ["all"], Build = "bin-c1570",
                    Filter = "/*/*/GreenSurfaceTests/*", MinExecuted = 1,
                    Expect = ["GreenSurfaceTests"], EstimatedMinutes = 1,
                },
                new CheckpointSpec
                {
                    Id = "CP-2", After = ["all"], Build = "bin-c1570",
                    Filter = "/*/*/RedSurfaceTests/*", MinExecuted = 1,
                    Expect = ["RedSurfaceTests"], EstimatedMinutes = 1,
                },
            ],
        };
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, repo, new CheckpointApp.Runtime { SourceCapture = _ => source });
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) =>
        {
            var built = Path.Combine(output, "Debug", "net9.0", "sample.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(built)!);
            File.WriteAllText(built, "built");
            // The receipt seal adopts build output only inside an observed build exit (CARD-1242).
            return Task.FromResult(new DriverResult(0, "", "") { Exited = CheckpointFixtures.AfterFileClock(built) });
        });
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            var green = request.Arguments.Any(arg => arg.Contains("GreenSurfaceTests", StringComparison.Ordinal));
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), green
                ? ("Antiphon.Tests.GreenSurfaceTests.case", "Passed")
                : ("Antiphon.Tests.RedSurfaceTests.case", "Failed"));
            return Task.FromResult(new DriverResult(green ? 0 : 2, "", ""));
        });
        return (repo, output, run, driver, source);
    }

    // The validate verb (validate-checkpoint-receipt.ps1's body since unit 20 of the remaining-ps1 plan), in process.
    private async Task<(int Exit, string Output)> ValidateWithVerbAsync(ReportModel report, string? rows = null)
    {
        var evidence = Path.Combine(TempDir(), "report.json");
        // A written report always names its report.md digest; the verb reads the receipt's strict shape.
        if (string.IsNullOrWhiteSpace(report.MarkdownSha256)) report.MarkdownSha256 = new string('0', 64);
        File.WriteAllText(evidence, ReportWriter.JsonText(report));
        return await ValidateFileWithVerbAsync(evidence, rows);
    }

    private static async Task<(int Exit, string Output)> ValidateFileWithVerbAsync(string evidence, string? rows = null, int expectedRepeat = 1)
    {
        var output = new StringWriter();
        var arguments = new List<string> { "validate", "--evidence", evidence, "--expected-source-sha", Sha, "--expected-repeat", expectedRepeat.ToString() };
        if (rows is not null) arguments.AddRange(["--rows", rows]);
        var exit = await Antiphon.Checkpoints.Program.RunAsync(arguments.ToArray(), new CheckpointApp.Runtime { Output = output });
        return (exit, output.ToString());
    }
    private string NewRun(CheckpointManifest manifest, SourceObservation source) =>
        CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", Slots = "off",
        }, TempDir(), new CheckpointApp.Runtime { SourceCapture = _ => source });

    private static CheckpointManifest CommandManifest() => new()
    {
        Checkpoints = [new CheckpointSpec { Id = "CP-1", After = ["all"], Command = "true", EstimatedMinutes = 1 }],
    };

    // Group-110 round 33: host.txt and git.txt are fixture text (as in CheckpointAdmissionContractTests and
    // CheckpointTaskOwnershipTests); no case here reads them beyond the appended source line. Real snapshots (dotnet
    // --version, and five git children in an unborn fixture repository) stay in
    // host_written_entries_under_the_row_output_are_adopted_and_cleaned_on_green; GitSnapshot itself is pinned by
    // EvidenceFolderTests and EvidenceFolderGitContractTests.
    private static CheckpointApp.Runtime Runtime(FakeDriver driver, Func<string, SourceObservation> capture,
        bool realSnapshots = false, IBuildSlotClient? slots = null) => new()
    {
        // The fixture has no task owner. Inheriting the enclosing delegate's identity can refuse
        // admission before the first source observation, even with a fake driver and slots off.
        EnvironmentLookup = _ => null,
        Driver = driver, Slots = slots ?? new FixedSlotClient("off"), SourceCapture = capture,
        HostSnapshotText = realSnapshots ? null : "fixture", GitSnapshotText = realSnapshots ? null : "fixture",
    };

    private static ReportModel Read(string run) => JsonSerializer.Deserialize<ReportModel>(
        File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;

    private sealed class DriftingSlotClient(Action onAcquire) : IBuildSlotClient
    {
        public int Acquires { get; private set; }
        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SlotSession("off", 4));
        public Task<SlotLease> AcquireAsync(SlotSession session, string label,
            CancellationToken cancellationToken)
        {
            Acquires++;
            onAcquire();
            return Task.FromResult(new SlotLease { State = "skipped", MaxCpuCount = 4 });
        }
    }

}
