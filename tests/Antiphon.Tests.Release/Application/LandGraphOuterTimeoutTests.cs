using System.Diagnostics;
using System.IO.Abstractions;
using System.IO.Pipes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandGraphOuterTimeoutTests
{
    [Test]
    [Arguments("different-run")]
    [Arguments("different-parent")]
    [Arguments("wrong-id")]
    [Arguments("legacy")]
    [Arguments("wrong-owner")]
    [Arguments("missing-lock")]
    [Arguments("dot-segment")]
    [Arguments("link")]
    [Arguments("file")]
    public void RecoveryRefusesUnownedCopies(string variant)
    {
        using var fixture = NightlyFixture.Create("c2898");
        var repo = Directory.CreateDirectory(fixture.PathOf("repo")).FullName;
        var id = Guid.NewGuid().ToString("N");
        var name = "antiphon-landgraph-canary-" + id;
        var target = Directory.CreateDirectory(fixture.PathOf("target")).FullName;
        var sentinel = Path.Combine(target, "keep");
        File.WriteAllText(sentinel, "keep");
        var path = variant switch
        {
            "different-parent" => Path.Combine(target, name),
            "different-run" => fixture.PathOf("antiphon-landgraph-canary-" + Guid.NewGuid().ToString("N")),
            _ => fixture.PathOf(name),
        };
        using var link = variant == "link" ? DirectoryLink.TryCreate(path, target).ShouldNotBeNull() : null;
        if (variant == "file") File.WriteAllText(path, "keep");
        else if (link is null) Directory.CreateDirectory(path);
        var record = fixture.PathOf(name + ".txt");
        var recordedPath = variant == "dot-segment" ? Path.Combine(target, "..", name) : path;
        var recordedId = variant == "wrong-id" ? Guid.NewGuid().ToString("N") : id;
        var owner = Guid.NewGuid().ToString("N");
        File.WriteAllText(record, variant == "legacy" ? path : $"{repo}\n{recordedId}\n{recordedPath}\n{owner}");
        if (variant != "missing-lock")
            File.WriteAllText(fixture.PathOf(name + ".lock"), variant == "wrong-owner" ? Guid.NewGuid().ToString("N") : owner);

        var environment = LandGraphCommandHost.Environment(new Dictionary<string, string?>
        {
            ["TMPDIR"] = fixture.Root, ["TMP"] = fixture.Root, ["TEMP"] = fixture.Root,
        });
        var result = new WatchedLauncher().Run(new NightlyLaunch("dotnet",
            [LandGraphEvaluationTests.ToolDll(), "recover-canary", repo, id], repo,
            TimeoutMilliseconds: 30_000, Environment: environment, CaptureOutput: true));
        result.TimedOut.ShouldBeFalse();
        result.ExitCode.ShouldBe(1, result.LogText);
        result.StandardErrorText.ShouldContain("canary recovery refused");
        File.Exists(record).ShouldBeTrue();
        Path.Exists(path).ShouldBeTrue();
        if (link is not null) DirectoryLink.IsLink(path).ShouldBeTrue();
        File.ReadAllText(sentinel).ShouldBe("keep");
    }

    [Test]
    public void FailedRecoveryPreservesTheTimeoutAndTheOriginalRecord()
    {
        using var fixture = NightlyFixture.Create("c2898");
        var repo = Directory.CreateDirectory(fixture.PathOf("repo")).FullName;
        var options = new LandGraphAuditRunOptions
        {
            RepoRoot = repo, ToolPath = LandGraphEvaluationTests.ToolDll(), Check = true,
            CaptureOutput = true, TimeoutMilliseconds = LandGraphLandRefresh.AuditTimeoutMilliseconds,
            Environment = LandGraphCommandHost.Environment(new Dictionary<string, string?>
            {
                ["TMPDIR"] = fixture.Root, ["TMP"] = fixture.Root, ["TEMP"] = fixture.Root,
            }),
        };
        string? copy = null;
        var launcher = new RecordingLauncher(launch =>
        {
            if (launch.Arguments[1] != "audit") return new WatchedLauncher().Run(launch);
            var id = launch.Arguments.SkipWhile(arg => arg != "--canary-record").Skip(1).First();
            copy = Directory.CreateDirectory(fixture.PathOf("antiphon-landgraph-canary-" + id)).FullName;
            File.WriteAllText(copy + ".txt", copy); // A path-only record cannot prove ownership.
            return new NightlyLaunchResult { TimedOut = true, ExitCode = 1 };
        });
        var host = fixture.Host(launcher: launcher);
        LandGraphAuditRun.Run(options, host, new FileSystem()).ShouldBe(new LandGraphAuditResult(1, true));
        fixture.Error.ToString().ShouldContain("could not evaluate (time), graph not judged:");
        Directory.Exists(copy).ShouldBeTrue();
        File.ReadAllText(copy + ".txt").ShouldBe(copy);
        fixture.Out.ToString().ShouldContain("canary recovery failed");
    }

    [Test]
    public Task OuterTimeoutRemovesOnlyTheCopyAlreadyInPassTwo() => ExerciseTimeout();

    [Test]
    public Task AnotherRepositoryCannotRecoverALiveOrAbandonedCopy() => ExerciseTimeout(otherRepository: true);

    [Test]
    public Task DuplicateIdIsRefusedBeforeTheFirstEvaluatorCreatesItsCopy() => ExerciseTimeout(duplicate: true);

    [Test]
    public Task LateEvaluatorKeepsCopyAndRecordWithoutChangingTimeout() => ExerciseTimeout(lateExit: true);

    private static async Task ExerciseTimeout(bool otherRepository = false, bool duplicate = false, bool lateExit = false)
    {
        using var fixture = NightlyFixture.Create("c2898");
        await using var source = await LandGraphEvaluationTests.AuditRepo.CreateAsync(new()
        {
            [LandGraphAuditRun.PinsRelative] = "",
            ["App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>""",
        });
        var repo = fixture.PathOf("repo");
        Directory.Move(source.Root, repo);
        var sibling = Directory.CreateDirectory(fixture.PathOf("antiphon-landgraph-canary-" + Guid.NewGuid().ToString("N")));
        var sentinel = Path.Combine(sibling.FullName, "keep");
        File.WriteAllText(sentinel, "another run");
        // Unix resolves a relative pipe name under TMPDIR, which the children override.
        var name = OperatingSystem.IsWindows() ? "c2898-" + Guid.NewGuid().ToString("N") : fixture.PathOf("pass2");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var startupName = OperatingSystem.IsWindows() ? "start-" + Guid.NewGuid().ToString("N") : fixture.PathOf("start");
        using var startup = duplicate
            ? new NamedPipeServerStream(startupName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)
            : null;
        var options = new LandGraphAuditRunOptions
        {
            RepoRoot = repo, ToolPath = LandGraphEvaluationTests.ToolDll(), Update = true, LandRefresh = true,
            CaptureOutput = true, TimeoutMilliseconds = LandGraphLandRefresh.AuditTimeoutMilliseconds,
            Environment = LandGraphCommandHost.Environment(new Dictionary<string, string?>
            {
                ["DOTNET_STARTUP_HOOKS"] = TestHelperOutput.PathOf("Antiphon.CustodyTestChild"),
                ["ANTIPHON_TEST_EVALUATOR_PIPE"] = duplicate ? startupName : null,
                ["ANTIPHON_TEST_HOLD_PASS2"] = "1", ["ANTIPHON_TEST_PASS2_PIPE"] = name,
                ["TMPDIR"] = fixture.Root, ["TMP"] = fixture.Root, ["TEMP"] = fixture.Root,
            }),
        };

        string? record = null;
        string? copy = null;
        string? id = null;
        Process? evaluator = null;
        NightlyLaunchResult Recover(string root) => new WatchedLauncher().Run(new NightlyLaunch("dotnet",
            [options.ToolPath, "recover-canary", root, id!], root,
            TimeoutMilliseconds: 15_000, Environment: options.Environment, CaptureOutput: true));

        var launcher = new RecordingLauncher(launch =>
        {
            if (launch.Arguments[1] != "audit") return new WatchedLauncher().Run(launch);

            // Trigger the launcher's tree kill at the pass-two signal instead of waiting for its wall clock.
            var start = new ProcessStartInfo(launch.FileName) { WorkingDirectory = repo, UseShellExecute = false };
            foreach (var arg in launch.Arguments) start.ArgumentList.Add(arg);
            WatchedLauncher.ApplyEnvironment(start, launch.Environment);
            using var gate = Process.Start(start)!;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                id = launch.Arguments.SkipWhile(arg => arg != "--canary-record").Skip(1).First();
                copy = fixture.PathOf("antiphon-landgraph-canary-" + id);
                if (startup is not null)
                {
                    // The first gate has launched its evaluator, but no copy exists yet.
                    startup.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
                    Directory.Exists(copy).ShouldBeFalse();
                    var environment = new Dictionary<string, string>(launch.Environment);
                    environment.Remove("DOTNET_STARTUP_HOOKS");
                    var loser = new WatchedLauncher().Run(launch with { Environment = environment, TimeoutMilliseconds = 30_000 });
                    loser.TimedOut.ShouldBeFalse();
                    loser.ExitCode.ShouldBe(1, loser.LogText);
                    loser.StandardErrorText.ShouldContain("canary");
                    startup.WriteByte(1);
                }
                var connected = pipe.WaitForConnectionAsync(deadline.Token);
                Task.WhenAny(connected, gate.WaitForExitAsync(deadline.Token)).GetAwaiter().GetResult().ShouldBeSameAs(connected);
                connected.GetAwaiter().GetResult();
                using var reader = new StreamReader(pipe, leaveOpen: true);
                record = reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult().ShouldNotBeNull();
                var pid = reader.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult().ShouldNotBeNull();
                evaluator = Process.GetProcessById(int.Parse(pid));
                File.Exists(record).ShouldBeTrue();
                File.Exists(Path.Combine(copy, "App", "App.csproj")).ShouldBeTrue(copy);
                gate.HasExited.ShouldBeFalse();
                if (otherRepository)
                {
                    var other = Directory.CreateDirectory(fixture.PathOf("other")).FullName;
                    var refused = Recover(other);
                    refused.TimedOut.ShouldBeFalse();
                    refused.ExitCode.ShouldBe(1, refused.LogText);
                    File.Exists(Path.Combine(copy, "App", "App.csproj")).ShouldBeTrue();
                    File.Exists(record).ShouldBeTrue();
                }
            }
            finally
            {
                if (!gate.HasExited) gate.Kill(entireProcessTree: !lateExit || evaluator is null);
                gate.WaitForExit();
            }
            Directory.Exists(copy).ShouldBeTrue("the kill must leave a copy for the supervisor");
            if (otherRepository)
            {
                evaluator!.WaitForExit(10_000).ShouldBeTrue();
                var refused = Recover(fixture.PathOf("other"));
                refused.TimedOut.ShouldBeFalse();
                refused.ExitCode.ShouldBe(1, refused.LogText);
                File.Exists(Path.Combine(copy!, "App", "App.csproj")).ShouldBeTrue();
                File.Exists(record).ShouldBeTrue();
            }
            return new NightlyLaunchResult { TimedOut = true, ExitCode = 1 };
        });
        var host = fixture.Host(launcher: launcher, processes: new NightlyProcessTable());
        try
        {
            LandGraphAuditRun.Run(options, host, new FileSystem()).ShouldBe(new LandGraphAuditResult(1, true));
            fixture.Error.ToString().ShouldContain("could not evaluate (time), graph not judged:");
            if (lateExit)
            {
                evaluator!.HasExited.ShouldBeFalse();
                File.Exists(Path.Combine(copy!, "App", "App.csproj")).ShouldBeTrue("the evaluator still owns the copy");
                var fields = File.ReadAllLines(record!);
                fields.Take(3).ShouldBe(new[] { repo, id, copy });
                Guid.TryParseExact(fields[3], "N", out _).ShouldBeTrue();
                var line = fixture.Out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldHaveSingleItem();
                line.ShouldContain("canary recovery failed");
                line.ShouldContain("retained");
                line.ShouldContain(copy!);
            }
        }
        finally
        {
            if (evaluator is not null)
            {
                using (evaluator)
                {
                    if (!evaluator.HasExited) evaluator.Kill(entireProcessTree: true);
                    evaluator.WaitForExit(10_000).ShouldBeTrue();
                }
            }
        }
        if (lateExit)
        {
            var recovered = Recover(repo);
            recovered.TimedOut.ShouldBeFalse();
            recovered.ExitCode.ShouldBe(0, recovered.LogText);
        }
        copy.ShouldNotBeNull();
        Directory.Exists(copy).ShouldBeFalse(copy);
        File.Exists(record).ShouldBeFalse(record);
        File.Exists(copy + ".lock").ShouldBeFalse();
        File.ReadAllText(sentinel).ShouldBe("another run");
        File.Exists(Path.Combine(repo, "App", "App.csproj")).ShouldBeTrue();
    }
}
