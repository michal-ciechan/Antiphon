using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class RowRunnerTests : CheckpointTestBase
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task command_row_preserves_quotes_at_the_shell_boundary(bool windows)
    {
        const string command = """echo "two words" & exit 23""";
        var directory = TempDir();
        var processes = new ScriptedBuildProcessFactory { Other = _ => 23 };
        var runner = new RowRunner(processes.Driver(), new FakePlatform { IsWindows = windows });
        var binding = new Dictionary<string, string>
        {
            [StorageCase.Worktree] = directory,
            [StorageCase.Hold] = "0",
            ["ANTIPHON_API"] = "http://127.0.0.1:1",
            ["ANTIPHON_TASK_TOKEN"] = "synthetic-task-token",
            ["ANTIPHON_SESSION_ID"] = Guid.NewGuid().ToString(),
            ["ANTIPHON_TASK_ID"] = Guid.NewGuid().ToString(),
        };

        var result = await runner.RunAsync(new RowRequest
        {
            Name = "CP-quoted",
            Command = command,
            ResultsDirectory = directory,
            WorkingDirectory = directory,
            Environment = binding,
        }, TextWriter.Null, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.FailedTests);
        var start = processes.Children.Single().StartInfo;
        foreach (var (key, value) in binding)
            start.Environment[key].ShouldBe(value, $"the command receives {key}");
        if (windows)
        {
            start.FileName.ShouldBe("cmd.exe");
            start.Arguments.ShouldBe("/d /s /c \"" + command + "\"");
            start.ArgumentList.ShouldBeEmpty();
        }
        else
        {
            start.FileName.ShouldBe("/bin/sh");
            start.ArgumentList.ShouldBe(new[] { "-lc", command });
            start.Arguments.ShouldBeEmpty();
        }
    }

    [Test]
    public async Task Attachment_refusal_keeps_the_trx_counts_and_failure_identity()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            var trx = CheckpointFixtures.TrxFile(request);
            CheckpointFixtures.WriteResults(trx, ("Antiphon.Tests.Sample.alpha", "Failed"),
                ("Antiphon.Tests.Sample.beta", "Passed"));
            using var oversized = File.Create(Path.Combine(Path.GetDirectoryName(trx)!, "oversized.log"));
            oversized.SetLength(30L << 20);
            return Task.FromResult(new DriverResult(1, "", ""));
        });

        var result = await Run(driver, passed: false, min: 1);

        result.ExitCode.ShouldBe(2);
        result.Trx.ShouldNotBeNull();
        result.Trx.Executed.ShouldBe(2);
        result.Trx.Passed.ShouldBe(1);
        result.Trx.Failed.ShouldBe(1);
        result.Trx.FailureNames.ShouldContain("Antiphon.Tests.Sample.alpha");
        result.Output.ShouldContain("evidence_file_too_large: oversized.log");
    }

    [Test]
    public async Task green_row_is_exit_0()
    {
        var result = await Run(passed: true, min: 1);
        result.ExitCode.ShouldBe(0);
        result.Line.ShouldContain("build=ok");
        result.Line.ShouldContain("executed=1");
    }

    [Test]
    public async Task red_row_is_exit_1()
    {
        var result = await Run(passed: false, min: 1);
        result.ExitCode.ShouldBe(1);
        result.Output.ShouldContain("FAILED ");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(10)]
    [Arguments(15)]
    [Arguments(42)]
    public async Task A_passing_report_cannot_hide_a_nonzero_host_exit(int code)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Ns.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(code, "first\nlast stdout", "last stderr"));
        });

        var result = await Run(driver, passed: true, min: 1, noBuild: true);

        result.ExitCode.ShouldBe(ExitCodes.Invalid, result.Output);
        result.Output.ShouldContain("runner exit " + code);
        if (code == 7)
        {
            result.Output.ShouldContain("the test host ended abnormally");
            result.Output.ShouldContain("last stdout");
            result.Output.ShouldContain("last stderr");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Abnormal_exit_with_or_without_an_empty_report_is_never_zero_tests(bool report)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            if (report) CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request));
            return Task.FromResult(new DriverResult(7, "", "last line before exit"));
        });

        var result = await Run(driver, passed: false, min: 1, noBuild: true);

        result.ExitCode.ShouldBe(ExitCodes.Invalid);
        result.Output.ShouldContain("the test host ended abnormally");
        result.Output.ShouldContain("last line before exit");
        result.Output.ShouldNotContain("reason=zero-tests-executed");
    }

    [Test]
    public async Task zero_executed_is_exit_3()
    {
        var result = await Run(passed: true, min: 1, write: true, zero: true);
        result.ExitCode.ShouldBe(3);
        result.Output.ShouldContain("MIN EXECUTED");
    }

    [Test]
    [Arguments(false, "ConPTY [requires:windows]", 2, true, 0)]
    [Arguments(true, "procfs [requires:linux]", 2, true, 0)]
    [Arguments(true, "ConPTY [requires:windows]", 2, true, 3)]
    [Arguments(false, "procfs [requires:linux]", 2, true, 3)]
    [Arguments(false, "pwsh not on PATH", 2, true, 3)]
    [Arguments(true, "pwsh not on PATH", 2, true, 3)]
    [Arguments(false, "ConPTY [requires:windows]", 3, true, 3)]
    [Arguments(false, "ConPTY [requires:windows]", 1, false, 3)]
    [Arguments(false, "ConPTY [requires:windows]", 0, false, 3)]
    public async Task Execution_floor_discounts_only_opposite_host_skips_and_never_allows_zero(
        bool windows, string reason, int minimum, bool portable, int exit)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            var count = portable ? 1 : 0;
            File.WriteAllText(CheckpointFixtures.TrxFile(request), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    {(portable ? "<UnitTestResult testId='a' testName='Portable' outcome='Passed' />" : "")}
                    <UnitTestResult testId="b" testName="Native" outcome="NotExecuted">
                      <Output><DebugTrace>Skipped: {reason}</DebugTrace></Output>
                    </UnitTestResult>
                  </Results>
                  <ResultSummary><Counters total="{count + 1}" executed="{count}" passed="{count}" failed="0" notExecuted="1" /></ResultSummary>
                </TestRun>
                """);
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var result = await Run(driver, passed: true, min: minimum, windows: windows);
        result.ExitCode.ShouldBe(exit, result.Output);
        result.Trx!.Executed.ShouldBe(portable ? 1 : 0);
        result.Trx.Skipped.ShouldBe(1);
    }

    [Test]
    public async Task roster_miss_is_exit_3()
    {
        var result = await Run(passed: true, min: 1, expect: ["MissingClass"]);
        result.ExitCode.ShouldBe(3);
        result.Output.ShouldContain("ROSTER MISS MissingClass");
    }

    [Test]
    public async Task skipped_class_still_meets_the_roster()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(
                CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.Sample.alpha", "Passed"),
                ("Antiphon.Tests.Checkpoints.DetachedLauncherTests.executor_survives_its_starter", "NotExecuted"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var result = await Run(driver, passed: true, min: 1, expect: ["Sample", "DetachedLauncherTests"]);
        result.ExitCode.ShouldBe(0);
        result.Output.ShouldNotContain("ROSTER MISS");
    }

    [Test]
    public async Task build_failed_is_exit_2()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(1, "", "")));
        var result = await Run(driver, passed: true, min: 1);
        result.ExitCode.ShouldBe(2);
        result.Output.ShouldContain("build=failed");
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(0);
    }

    [Test]
    public async Task no_trx_is_exit_2()
    {
        var result = await Run(passed: true, min: 1, write: false);
        result.ExitCode.ShouldBe(2);
        result.Output.ShouldContain("no TRX");
    }

    [Test]
    public async Task malformed_trx_is_exit_2()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            var path = CheckpointFixtures.TrxFile(request);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "not xml");
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var result = await Run(driver, passed: true, min: 1);
        result.ExitCode.ShouldBe(2);
        result.Output.ShouldContain("malformed TRX");
    }

    [Test]
    public async Task no_build_reports_reused()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var result = await Run(driver, passed: true, min: 1, noBuild: true);
        result.ExitCode.ShouldBe(0);
        result.Line.ShouldContain("build=reused");
        driver.Count(CheckpointFixtures.IsBuild).ShouldBe(0);
    }

    [Test]
    public async Task properties_are_forwarded_to_build_and_run()
    {
        var driver = DriverThatWrites();
        await Run(driver, passed: true, min: 1, properties: [new KeyValuePair<string, string>("Foo", "bar")], windows: false);
        driver.Calls.ShouldAllBe(call => call.Arguments.Contains("--property:Foo=bar"));
        driver.Calls.ShouldContain(call => call.Arguments.Contains("-nodeReuse:false"));
    }

    [Test]
    public async Task linux_defaults_use_app_host_false()
    {
        // Since 2026-12-21 (warm builds in the standard bin/ and obj/) a Linux row adds no UseAppHost default: it
        // builds as an ordinary `dotnet build` does. The name is kept for the historical case selections that list it.
        var driver = DriverThatWrites();
        await Run(driver, passed: true, min: 1, windows: false);
        driver.Calls.ShouldNotBeEmpty();
        driver.Calls.ShouldAllBe(call => !call.Arguments.Any(arg => arg.StartsWith("--property:UseAppHost=", StringComparison.Ordinal)));
    }

    [Test]
    public async Task windows_leaves_use_app_host_unset()
    {
        var driver = DriverThatWrites();
        await Run(driver, passed: true, min: 1, windows: true);
        driver.Calls.ShouldAllBe(call => !call.Arguments.Any(arg => arg.StartsWith("--property:UseAppHost", StringComparison.Ordinal)));
    }

    [Test]
    public async Task explicit_use_app_host_wins()
    {
        var driver = DriverThatWrites();
        await Run(driver, passed: true, min: 1, windows: false,
            properties: [new KeyValuePair<string, string>("UseAppHost", "true")]);
        driver.Calls.ShouldAllBe(call => call.Arguments.Contains("--property:UseAppHost=true"));
        driver.Calls.ShouldAllBe(call => !call.Arguments.Contains("--property:UseAppHost=false"));
    }

    private static FakeDriver DriverThatWrites()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        return driver;
    }

    private Task<RowRunResult> Run(bool passed, int min, bool write = true, bool zero = false, bool noBuild = false,
        List<string>? expect = null, List<KeyValuePair<string, string>>? properties = null, bool windows = false)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            if (write)
            {
                if (zero)
                    CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request));
                else if (passed)
                    CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
                else
                    CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Failed"));
            }

            return Task.FromResult(new DriverResult(0, "", ""));
        });
        return Run(driver, passed, min, noBuild, expect, properties, windows);
    }

    private Task<RowRunResult> Run(FakeDriver driver, bool passed, int min, bool noBuild = false,
        List<string>? expect = null, List<KeyValuePair<string, string>>? properties = null, bool windows = false)
    {
        var workingDirectory = TempDir();
        Directory.CreateDirectory(Path.Combine(workingDirectory, "tests/Antiphon.Tests"));
        if (noBuild)
        {
            var args = BuildStep.PropertyArguments(properties ?? []).ToList();
            CheckpointFixtures.WriteStandardBuild(workingDirectory, "tests/Antiphon.Tests", args, SourceObservation.Unknown("not_observed"));
        }
        var runner = new RowRunner(driver, new FakePlatform { IsWindows = windows });
        return runner.RunAsync(new RowRequest
        {
            Name = "CP-1",
            Project = "tests/Antiphon.Tests",
            OutputPath = "bin-ex/",
            Filter = "/*/*/Sample/*",
            ResultsDirectory = Path.Combine(TempDir(), "row"),
            WorkingDirectory = workingDirectory,
            NoBuild = noBuild,
            MinExecuted = min,
            Expect = expect ?? [],
            Properties = properties ?? [],
            Commit = new string('a', 40),
        }, TextWriter.Null, CancellationToken.None);
    }
}
