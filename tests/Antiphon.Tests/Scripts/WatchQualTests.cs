using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The watch-qual command (WatchQual.Run), in-process. It replaced scripts/orchestration/watch-qual.ps1 (plan
/// 2026-11-22-remaining-ps1-to-csharp.md, unit 6). These cases replaced the CARD-1842 S5 driver
/// scripts/test-watch-qual-eta.ps1 (the ETA line) and the watch-qual rows of the C487 smoke
/// scripts/test-orchestration-watchers.ps1 (failures, partial TRX, re-arm, completion, heartbeat, the sleep clamp); its other
/// rows (trx-failures, watch-tasks, watch-master) moved to OrchestrationWatcherTests in unit 25, and the driver is deleted. The log directory, state file, heartbeat and timing root are in a MockFileSystem;
/// the clock is a FakeTimeProvider and the host's Sleep advances it, so no case waits.
/// Not ported: the status object's property and parameter lists and the rc-qualification-status.ps1 wrapper's AST
/// (PowerShell mechanics; the status is C# since unit 7, and StatusReadersDoNotReadEta keeps the ETA out of it), and the
/// helpers' 5.1 parse and $PSScriptRoot-in-param-defaults checks for watch-qual (PowerShell mechanics; the ASCII check
/// stays).
/// </summary>
[Category("Unit")]
public sealed class WatchQualTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    private static readonly string Synthetic = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="synthetic-failed" testName="Synthetic.WindowsInputFails" duration="00:00:01.2500000" outcome="OUTCOME" />
            <UnitTestResult testId="synthetic-passed" testName="Synthetic.Passes" duration="00:00:00.1000000" outcome="Passed" />
          </Results>
          <TestDefinitions>
            <UnitTest id="synthetic-failed"><TestMethod className="Synthetic.WindowsInputTests" name="WindowsInputFails" /></UnitTest>
            <UnitTest id="synthetic-passed"><TestMethod className="Synthetic.WindowsInputTests" name="Passes" /></UnitTest>
          </TestDefinitions>
          <ResultSummary outcome="Failed"><Counters total="2" executed="2" passed="1" failed="1" /></ResultSummary>
        </TestRun>
        """;

    // The synthetic TRX of the C487 smoke (orchestration-synthetic.trx) with this outcome on its failing result.
    private static string Trx(string outcome = "Failed")
    {
        var trx = Synthetic.Replace("OUTCOME", outcome, StringComparison.Ordinal);
        return outcome == "Passed"
            ? trx.Replace("""outcome="Failed"><Counters total="2" executed="2" passed="1" failed="1" """,
                """outcome="Completed"><Counters total="2" executed="2" passed="2" failed="0" """, StringComparison.Ordinal)
            : trx;
    }

    private sealed class FlushedLines(Action<string>? onFlush) : StringWriter
    {
        public List<string> Lines { get; } = [];

        public override void Flush()
        {
            if (GetStringBuilder().Length > 0)
            {
                var line = base.ToString().TrimEnd('\r', '\n');
                onFlush?.Invoke(line);
                Lines.Add(line);
            }
            GetStringBuilder().Clear();
        }

        public override string ToString() => string.Join('\n', Lines.Append(base.ToString()));
    }

    /// <summary>One watcher's world: the files, the clock, the writers and the sleeps it was asked for.</summary>
    private sealed class World
    {
        public World(MockFileSystem? files = null)
        {
            Files = files ?? new MockFileSystem();
            var temp = Files.Path.GetTempPath();
            Logs = Files.Path.Combine(temp, "logs");
            Files.Directory.CreateDirectory(Logs);
            var scratch = Files.Path.Combine(temp, "scratch");
            Files.Directory.CreateDirectory(scratch);
            State = Files.Path.Combine(scratch, "qual.seen.txt");
            Heartbeat = Files.Path.Combine(scratch, "heartbeat.json");
        }

        public MockFileSystem Files { get; }

        public FakeTimeProvider Clock { get; } = new(Start);

        public StringWriter Out { get; private set; } = new();

        public StringWriter Error { get; private set; } = new();

        public List<TimeSpan> Sleeps { get; } = [];

        /// <summary>Called with the sleep's number (from 1) before the clock moves on by the sleep.</summary>
        public Action<int>? OnSleep { get; set; }

        public Action<string>? OnFlush { get; set; }

        public string Logs { get; }

        public string State { get; }

        public string Heartbeat { get; }

        public DateTimeOffset Now => Clock.GetUtcNow();

        public void WriteTrx(string name, string text, int ageSeconds = 60)
        {
            var path = Files.Path.Combine(Logs, name);
            Files.File.WriteAllText(path, text);
            Files.File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddSeconds(-ageSeconds));
        }

        /// <summary>A heartbeat whose utc is this many minutes old.</summary>
        public void Beat(int minutesOld, bool hang, string extra = "") =>
            Files.File.WriteAllText(Heartbeat, "{\"utc\":\"" + Now.AddMinutes(-minutesOld).ToString("o") + "\",\"hangSuspected\":" + (hang ? "true" : "false") + extra + "}");

        public WatchQualOptions Options(bool once = true, string timingRoot = "", int maxMinutes = 28, int pollSeconds = 60, int minFileAgeSeconds = 0,
            string? logDir = null) => new()
        {
            LogDir = logDir ?? Logs,
            StateFile = State,
            Heartbeat = Heartbeat,
            Once = once,
            TimingRoot = timingRoot,
            MaxMinutes = maxMinutes,
            PollSeconds = pollSeconds,
            MinFileAgeSeconds = minFileAgeSeconds,
        };

        /// <summary>One watch (a re-arm when called again): its exit code and stdout lines. Error keeps its stderr.</summary>
        public (int Exit, string[] Lines) Run(WatchQualOptions options)
        {
            Out = options.Follow ? new FlushedLines(OnFlush) : new StringWriter();
            Error = new StringWriter();
            var host = QualificationEtaTests.Host(Out, Error, Clock, span =>
            {
                Sleeps.Add(span);
                OnSleep?.Invoke(Sleeps.Count);
                Clock.Advance(span);
            });
            var exit = WatchQual.Run(options, host, Files);
            return (exit, Lines(Out));
        }

        public string[] StateLines() =>
            Files.File.Exists(State) ? Files.File.ReadAllLines(State).Where(line => line.Length > 0).ToArray() : [];

        public string PrepareFollow(params string[] chunks)
        {
            var timing = Files.Path.Combine(Logs, "timing-fixture");
            Files.Directory.CreateDirectory(timing);
            Files.File.WriteAllText(Files.Path.Combine(Logs, "dispatch-schedule.json"), JsonSerializer.Serialize(new
            {
                format = "antiphon-nightly-dispatch-v1",
                runId = "fixture",
                attempt = "1",
                preparationComplete = true,
                entries = chunks.Select(chunk => new { suite = "server", chunk }),
            }));
            Files.File.WriteAllText(Files.Path.Combine(timing, "active-chunk.json"),
                """{"format":"antiphon-qualification-active-chunk-v1","state":"Idle","generation":1,"runId":"fixture","attempt":"1"}""");
            Beat(0, hang: false, extra: ",\"runId\":\"fixture\"");
            return timing;
        }

        public string[] FollowArgs(string timing, params string[] extra) =>
            ["--follow", "--log-dir", Logs, "--state-file", State, "--heartbeat", Heartbeat, "--timing-root", timing, .. extra];

        public (int Exit, string[] Lines) Follow(string timing, params string[] extra) =>
            Run(WatchQualOptions.Parse(FollowArgs(timing, extra)));

        public void WriteOwnerState(string text)
        {
            var path = Files.Path.Combine(Files.Path.GetDirectoryName(Heartbeat)!, "own-last-run.json");
            Files.File.WriteAllText(path, text);
        }

        public void WriteSummary(string text) =>
            Files.File.WriteAllText(Files.Path.Combine(Logs, "summary.json"), text);

        public string TaskDir => Files.Path.GetDirectoryName(Heartbeat)!;

        public string TrxDigest(string id) => DigestTrx(Files, Logs, "server", id);

        public void PublishChunk(string id, string disposition, string? reason = null) =>
            WriteReceipt(Files, Logs, "chunk", "server", id, disposition, digest: TrxDigest(id), reason: reason);

        public void LegacySuiteSnapshot(params (string Chunk, string Result, string? Detail)[] rows)
        {
            Files.File.WriteAllText(Files.Path.Combine(TaskDir, "supervisor-identity.json"), """{"runId":"fixture"}""");
            var summary = JsonSerializer.Serialize(new
            {
                runId = "fixture", attempt = 1, completedAt = Now,
                suites = rows.Select(row => new
                {
                    id = "server", chunk = row.Chunk, result = row.Result, detail = row.Detail,
                    trxDigest = TrxDigest(row.Chunk), exitCode = row.Result == "pass" ? 0 : 1, timedOut = false,
                }),
            });
            Files.File.WriteAllText(Files.Path.Combine(Logs, "summary.json"), summary);
        }
    }

    private static string[] Lines(StringWriter writer) =>
        writer.ToString().Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToArray();

    [Test]
    [Arguments("server-one", "timeout", "timeout", false)]
    [Arguments("server-one", "timeout", "timeout", true)]
    [Arguments("server-one", "timeout", "completed-but-hung", true)]
    [Arguments("server-one", "timeout", "idle-hang", false)]
    [Arguments("server-one", "launch", "launch-failed", false)]
    [Arguments("server-one", "complete", "missing-trx", false)]
    [Arguments("client-all", "complete", "missing-client-json", false)]
    [Arguments("scripts-all", "complete", "script-failed", false)]
    [Arguments("server-one", "complete", "future-producer-failure", false)]
    public void FollowReportsTerminalTimingFailures(string chunk, string phase, string reason, bool writeTrx)
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var (suite, id) = (chunk.Split('-')[0], chunk.Split('-')[1]);
        world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "dispatch-schedule.json"), JsonSerializer.Serialize(new
        {
            format = "antiphon-nightly-dispatch-v1", runId = "fixture", attempt = "1", preparationComplete = true,
            entries = new[] { new { suite, chunk = id } },
        }));
        var sidecar = JsonSerializer.Serialize(new
        {
            suite, chunk = id, timingRoot = timing, runId = "fixture", attempt = 1, why = reason,
            lastPhase = phase,
            startedAt = Start.AddMinutes(-1),
            completedAt = phase == "complete" ? Start.ToString("o") : "",
        });
        world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, chunk + ".timing.json"), sidecar);
        if (writeTrx) world.WriteTrx(chunk + ".trx", Trx("Passed"));

        var (exit, lines) = world.Follow(timing, "--until", "any-failure", "--timeout-minutes", "1");

        lines.ShouldContain($"FAIL chunk={chunk} reason={reason}");
        exit.ShouldBe(1);
        world.Sleeps.ShouldBeEmpty();
        world.Follow(timing, "--once").Lines.ShouldNotContain(line => line.StartsWith("FAIL ", StringComparison.Ordinal));
    }

    private static string AllSkipTrx(string identity, string reason) => $$"""
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results><UnitTestResult testId="uid-1" testName="{{identity}}" outcome="NotExecuted">
            <Output><DebugTrace>Skipped: {{reason}}</DebugTrace></Output>
          </UnitTestResult></Results>
          <TestDefinitions><UnitTest id="uid-1"><TestMethod className="Ns.SampleClass" name="SampleMethod" /></UnitTest></TestDefinitions>
          <ResultSummary outcome="Failed"><Counters total="1" executed="0" passed="0" failed="0" notExecuted="1" /></ResultSummary>
        </TestRun>
        """;

    private static Func<string, WatchQualOptions> PrepareChunkFollow(NightlyChunkWorld world, string suite, bool once = true)
    {
        var run = NightlyChunkWorld.InvocationId;
        var heartbeat = world.Fixture.PathOf("heartbeat.json");
        Directory.CreateDirectory(world.TimingRoot);
        File.WriteAllText(world.LogPath("dispatch-schedule.json"), $$"""
            {"format":"antiphon-nightly-dispatch-v1","runId":"{{run}}","attempt":"1","entries":[{"suite":"{{suite}}","chunk":"all"}]}
            """);
        File.WriteAllText(world.Fixture.PathOf("timing-root", "active-chunk.json"), $$"""
            {"state":"Idle","generation":1,"runId":"{{run}}","attempt":"1"}
            """);
        File.WriteAllText(heartbeat, $$"""{"utc":"2026-11-10T12:00:00Z","runId":"{{run}}"}""");
        return state => WatchQualOptions.Parse([
            "--follow", .. (once ? new[] { "--once" } : []), "--until", "any-failure", "--log-dir", world.LogRoot,
            "--timing-root", world.TimingRoot, "--heartbeat", heartbeat, "--state-file", state]);
    }

    private static (int Exit, string[] Lines) WatchChunkFollow(WatchQualOptions options)
    {
        var writer = new FlushedLines(null);
        var host = QualificationEtaTests.Host(writer, new StringWriter(), new FakeTimeProvider(Start));
        return (WatchQual.Run(options, host, new FileSystem()), Lines(writer));
    }

    [Test]
    [NotInParallel("QualificationTimingTests")]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    [Arguments(7)]
    [Arguments(8)]
    [Arguments(9)]
    [Arguments(10)]
    [Arguments(11)]
    [Arguments(12)]
    [Arguments(13)]
    [Arguments(14)]
    [Arguments(15)]
    [Arguments(16)]
    [Arguments(17)]
    [Arguments(18)]
    [Arguments(19)]
    [Arguments(20)]
    [Arguments(21)]
    [Arguments(22)]
    [Arguments(23)]
    [Arguments(24)]
    [Arguments(25)]
    [Arguments(26)]
    [Arguments(27)]
    [Arguments(28)]
    public void FollowTerminalEvidenceIsAttemptBound(int scenario)
    {
        if (scenario <= 12)
            CheckChunkPublisher(scenario);
        else if (scenario is 22 or 24 or 25 or 26)
            CheckWrapperPublisher(scenario);
        else
            CheckLegacyInterleaving(scenario);
    }

    [Test]
    [NotInParallel("QualificationTimingTests")]
    [Arguments("I-29")]
    [Arguments("I-30")]
    [Arguments("I-31")]
    [Arguments("I-32")]
    [Arguments("I-33")]
    public void FollowRejectsFalseSuccessAtTerminalBoundary(string scenario)
    {
        if (scenario == "I-32")
        {
            CompetingRunCannotWriteLegacyChunkOutputs();
            return;
        }

        var (exits, lines) = scenario switch
        {
            "I-29" => ObserveSupervisorCopyWithoutWrapper(),
            "I-30" => ObserveLateWrapperExit(),
            "I-31" => ObserveContradictoryGeneration(),
            "I-33" => ObserveScheduleDroppingFailedChunk(),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        lines.ShouldNotContain(line => line.StartsWith("COMPLETED exit=0 ", StringComparison.Ordinal),
            scenario + ": " + string.Join("\n", lines));
        exits.ShouldAllBe(exit => exit == 1, scenario);
    }

    [Test]
    [Arguments("I-34", true)]
    [Arguments("I-35", false)]
    public void FollowRejectsSupersededSupervisorOrReplacedLegacyOutput(string scenario, bool replaceSupervisor)
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        world.WriteTrx("server-one.trx", Trx("Passed"));
        world.PublishChunk("one", "passed");
        WriteReceipt(world.Files, world.TaskDir, "run", disposition: "completed", logDir: world.Logs);
        var identityPath = world.Files.Path.Combine(world.TaskDir, "supervisor-identity.json");
        var claimPath = VerdictPath(world.Files, world.TaskDir, "fixture", "1", "run", "", "", ".claim");
        var claim = world.Files.File.ReadAllText(claimPath);
        world.Follow(timing, "--once").Exit.ShouldBe(0, scenario + ": original seal");

        if (replaceSupervisor)
        {
            // A second generation publishes its identity before it loses the original claim.
            var owner = JsonNode.Parse(world.Files.File.ReadAllText(identityPath))!.AsObject();
            owner["processStartedAt"] = Start.AddSeconds(1).ToString("o");
            world.Files.File.WriteAllText(identityPath, owner.ToJsonString());
            world.Files.File.ReadAllText(claimPath).ShouldBe(claim);
        }
        else
        {
            // The legacy path has been replaced after a matching chunk receipt and run seal.
            world.WriteTrx("server-one.trx", Trx());
        }

        var (exit, lines) = world.Follow(timing, "--once");

        exit.ShouldBe(1, scenario + ": " + string.Join("\n", lines));
        lines.ShouldContain("UNVERIFIED scope=run reason="
            + (replaceSupervisor ? "unbound-supervisor-identity" : "unverified-chunk-artifact"), scenario);
        lines.ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal), scenario);
    }

    private static (int[] Exits, string[] Lines) ObserveSupervisorCopyWithoutWrapper()
    {
        var world = new World();
        var timing = world.PrepareFollow();
        world.WriteOwnerState(LegacySummary(""", "attempt":1"""));
        var observed = world.Follow(timing, "--once");
        return ([observed.Exit], observed.Lines);
    }

    [Test]
    public void SupervisorWithholdsSealWhenLegacyTrxChangesBeforeChildExit()
    {
        var (exits, lines) = ObserveLateWrapperExit(replaceTrxBeforeSeal: true);
        exits.ShouldBe([1]);
        lines.ShouldContain("UNVERIFIED scope=run reason=unverified-chunk-artifact");
        lines.ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal));
    }

    private static (int[] Exits, string[] Lines) ObserveLateWrapperExit(bool replaceTrxBeforeSeal = false)
    {
        using var world = QualificationWorld.Create("watch-late-wrapper");
        world.Processes.Set(world.Processes.CurrentPid, "alive");
        var logs = world.Directory("logs");
        var task = world.Directory("task");
        var timing = world.Directory("timing");
        var state = world.Directory("state");
        var config = Path.Combine(task, "launch-record.json");
        var heartbeat = Path.Combine(task, "supervisor-heartbeat.json");
        var trx = Path.Combine(logs, "server-one.trx");
        File.WriteAllText(heartbeat, """{"runId":"fixture","utc":"2026-11-10T12:00:00Z"}""");
        File.WriteAllText(Path.Combine(logs, "dispatch-schedule.json"),
            """{"format":"antiphon-nightly-dispatch-v1","runId":"fixture","attempt":"1","preparationComplete":true,"entries":["""
            + (replaceTrxBeforeSeal ? """{"suite":"server","chunk":"one"}""" : "") + "]}");
        File.WriteAllText(Path.Combine(timing, "active-chunk.json"), """{"runId":"fixture","attempt":"1","state":"Idle"}""");
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            checkoutRoot = world.Fixture.Root, expectedSha = FakeGit.DefaultSha,
            nightlyArguments = new[] { "-RunId", "fixture", "-StateRoot", state },
        }));
        var watch = WatchQualOptions.Parse(["--follow", "--once", "--log-dir", logs, "--timing-root", timing,
            "--heartbeat", heartbeat, "--state-file", world.Fixture.PathOf("follow.json")]);
        var supervisor = new QualificationSuperviseOptions
        {
            TaskRoot = task, LaunchRecord = config, LogRoot = logs, StateRoot = state, RunId = "fixture", PowerShellPath = "pwsh-fake",
        };
        var launch = QualificationLaunchOptions.Parse(["--config", config], "fixture", "pwsh-fake");
        string[] interim = [];
        world.Seams.OnStart = start =>
        {
            var host = new NightlyHost
            {
                Git = world.Git.Run, Clock = world.Clock, Probe = world.Probe, Error = world.Fixture.Error,
                Launcher = world.Launcher, Processes = world.Processes, Trace = world.Fixture.Trace,
                Out = new FailingExitWriter(), Variables = name => start.Environment!.GetValueOrDefault(name)!,
            };
            Should.Throw<IOException>(() => QualificationLaunch.Run(launch, host, world.Files, (slot, _) =>
            {
                var nonce = slot.Environment["ANTIPHON_WATCH_QUAL_LAUNCH_NONCE"];
                StampSchedule(world.Files, logs, nonce);
                if (replaceTrxBeforeSeal)
                {
                    File.WriteAllText(trx, Trx("Passed"));
                    WriteReceipt(world.Files, logs, "chunk", "server", "one", digest: DigestTrx(world.Files, logs, "server", "one"),
                        launchGeneration: nonce);
                }
                File.WriteAllText(Path.Combine(state, "last-run.json"), JsonSerializer.Serialize(new
                {
                    runId = "fixture", attempt = 1, watchQualLaunchNonce = nonce,
                    completedAt = Start, exitCode = 0, testsPassed = true, coverageComplete = true, logDir = logs,
                }));
                return 0;
            })).Message.ShouldBe("wrapper final output failed");
            return new QualificationFakeChild(5200, Start.UtcDateTime)
            {
                Exit = replaceTrxBeforeSeal ? 0 : 7,
                OnWait = _ =>
                {
                    interim = WatchChunkFollow(watch).Lines;
                    if (replaceTrxBeforeSeal) File.WriteAllText(trx, Trx());
                    return true;
                },
            };
        };

        QualificationSupervise.Run(supervisor, world.Host(), world.Files).ShouldBe(0, world.Error);
        File.ReadAllText(Path.Combine(task, "commission-exit.txt")).Trim().ShouldBe(replaceTrxBeforeSeal ? "0" : "7");
        if (replaceTrxBeforeSeal)
        {
            var receipt = File.ReadAllText(VerdictPath(world.Files, task, "fixture", "1", "run", "", "", ".json"));
            JsonNode.Parse(receipt)!["disposition"]!.GetValue<string>().ShouldBe("unverified");
            // Restoring the producer's bytes cannot make a refused seal authoritative later.
            File.WriteAllText(trx, Trx("Passed"));
        }
        var final = WatchChunkFollow(watch);
        if (!replaceTrxBeforeSeal)
            final.Lines.ShouldContain(line => line.StartsWith("COMPLETED exit=7 ", StringComparison.Ordinal));
        return ([final.Exit], [.. interim, .. final.Lines]);
    }

    private sealed class FailingExitWriter : StringWriter
    {
        public override void WriteLine(string? value)
        {
            if (value?.Contains(" exit ", StringComparison.Ordinal) == true)
                throw new IOException("wrapper final output failed");
            base.WriteLine(value);
        }
    }

    private static (int[] Exits, string[] Lines) ObserveContradictoryGeneration()
    {
        var restored = new World();
        var timing = restored.PrepareFollow();
        WriteReceipt(restored.Files, restored.TaskDir, "run", disposition: "completed", logDir: restored.Logs);
        var claim = VerdictPath(restored.Files, restored.TaskDir, "fixture", "1", "run", "", "", ".claim");
        restored.Files.File.WriteAllText(claim,
            """{"runId":"fixture","attempt":"1","scope":"run","nonce":"1ff83df0b21e46f7ac1f869032a5c0fa"}""");
        var stale = restored.Follow(timing, "--once");

        var legacy = new World();
        timing = legacy.PrepareFollow();
        legacy.Files.File.WriteAllText(legacy.Files.Path.Combine(legacy.Logs, "summary.json"),
            LegacySummary(""", "selection":{"runId":"foreign","attempt":1}"""));
        var contradictory = legacy.Follow(timing, "--once");
        stale.Lines.ShouldContain("UNVERIFIED scope=run reason=invalid-verdict");
        contradictory.Lines.ShouldContain("UNVERIFIED scope=run reason=unbound-run-verdict");
        return ([stale.Exit, contradictory.Exit], [.. stale.Lines, .. contradictory.Lines]);
    }

    private static void CompetingRunCannotWriteLegacyChunkOutputs()
    {
        foreach (var suite in new[] { "client", "antiphon" })
        {
            var native = suite == "antiphon";
            var fake = NightlyTestsWorld.C487NativePass(NightlyChunkWorld.Rows, NightlyChunkWorld.Nodes);
            using var winner = new NightlyTestsWorld("watch-output-winner");
            using var loser = new NightlyTestsWorld("watch-output-loser");
            var competitors = new List<NightlyTestsResult>();
            winner.Behaviour = launch =>
            {
                if (launch.Arguments.Contains(native ? "--report-trx-filename" : "--json-result-path"))
                {
                    competitors.Add(loser.Run(options =>
                    {
                        options.LogRoot = winner.Logs;
                        options.Suites = [suite];
                        options.RunId = "competing-run";
                        options.Attempt = 2;
                    }));
                }
                return fake(launch);
            };
            var result = winner.Run(options =>
            {
                options.Suites = [suite];
                options.RunId = "owning-run";
            });
            competitors.ShouldNotBeEmpty(suite + ": winner reached the real chunk launch");
            foreach (var competitor in competitors)
            {
                competitor.ExitCode.ShouldBe(2);
                competitor.Error.ShouldBe("log-root-writer-unavailable");
            }
            loser.Launcher.Launches.ShouldBeEmpty();
            var schedule = File.ReadAllText(Path.Combine(winner.Logs, "dispatch-schedule.json"));
            JsonNode.Parse(schedule)!["runId"]!.GetValue<string>().ShouldBe("owning-run");
            result.Error.ShouldBeNullOrEmpty();
            Directory.EnumerateFiles(winner.Logs, suite + "-*" + (native ? ".trx" : ".json")).ShouldNotBeEmpty();
        }
    }

    private static (int[] Exits, string[] Lines) ObserveScheduleDroppingFailedChunk()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        world.WriteTrx("server-one.trx", Trx());
        world.PublishChunk("one", "failed", "trx-row-failure");
        world.OnSleep = _ =>
        {
            world.PrepareFollow();
            world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "summary.json"), LegacySummary(""", "attempt":1"""));
        };

        var during = world.Follow(timing, "--until", "completed", "--timeout-minutes", "3");
        during.Lines.ShouldContain(line => line.StartsWith("FAIL chunk=server-one ", StringComparison.Ordinal));
        var rearm = world.Follow(timing, "--once");
        during.Lines.ShouldContain("FAIL scope=run reason=chunk-failure exit=0");
        rearm.Lines.ShouldContain("FAIL scope=run reason=chunk-failure exit=0");
        return ([during.Exit, rearm.Exit], [.. during.Lines, .. rearm.Lines]);
    }

    private static void CheckChunkPublisher(int scenario)
    {
        const string skipReason = "requires a different platform";
        const string identity = "Ns.SampleClass.SampleMethod";
        var label = $"I-{scenario:00}";
        var client = scenario <= 3;
        var allSkip = scenario is >= 4 and <= 8;
        var suite = client ? "client" : "antiphon";
        var chunk = suite + "-all";
        var nativeExit = scenario switch { 2 or 9 or 12 => 1, 7 or 8 => 2, 5 or 6 => 8, _ => 0 };
        var rows = allSkip
            ? new[] { new NightlyTrxRow("uid-1", "Ns.SampleClass", "SampleMethod", "Skipped") }
            : NightlyChunkWorld.Rows;
        var fake = FakeTestHost.NativePass(rows, NightlyChunkWorld.Nodes);
        WatchQualOptions options = null!;
        string trxPath = null!;
        (int Exit, string[] Lines)? early = null;
        using var world = new NightlyChunkWorld(launch =>
        {
            if (scenario == 10) throw new InvalidOperationException("synthetic launch refusal");
            var directory = Path.GetDirectoryName(launch.LogPath)!;
            var resultsIndex = launch.Arguments.ToList().IndexOf("--results-directory");
            var trx = Path.Combine(resultsIndex < 0 ? directory : launch.Arguments[resultsIndex + 1], chunk + ".trx");
            if (!client) trxPath = trx;
            if (scenario == 8)
            {
                File.WriteAllText(trx, AllSkipTrx(identity, skipReason));
                File.SetLastWriteTimeUtc(trx, DateTime.UtcNow.AddHours(-2));
                var diagnostics = launch.Arguments.ToList().IndexOf("--diagnostic-output-directory");
                NightlyFixture.WriteExecution(Path.Combine(launch.Arguments[diagnostics + 1], "log.diag"),
                    [new NightlyTestNode("uid-1", "SampleClass", "SampleMethod", "Ns", "Skipped", "Ns.SampleClass")]);
            }
            else if (scenario != 3)
            {
                fake(launch);
                if (allSkip) File.WriteAllText(trx, AllSkipTrx(identity, skipReason));
                if (scenario is 9 or 11)
                    File.WriteAllText(trx, AllSkipTrx(identity, skipReason)
                        .Replace("outcome=\"NotExecuted\"", "outcome=\"Passed\"", StringComparison.Ordinal)
                        .Replace("""outcome="Failed"><Counters total="1" executed="0" passed="0" failed="0" notExecuted="1" """,
                            """outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" notExecuted="0" """, StringComparison.Ordinal));
                if (scenario == 12) File.WriteAllText(trx, Trx());
            }
            if (scenario == 4) early = WatchChunkFollow(options);
            return new NightlyLaunchResult
            {
                ExitCode = nativeExit, Pid = 2, ChildrenExited = true, LogText = FakeTestHost.InvocationLog,
                TimedOut = scenario == 9,
                Owner = scenario == 9 ? new NativeProcessResult
                {
                    ExitCode = nativeExit, Pid = 2, TimedOut = true, CompletedButHung = true,
                    ChildrenExited = true, OutputDrained = true
                } : null,
            };
        }, "watch-qual-matrix");
        var state = world.Fixture.PathOf("follow.json");
        options = PrepareChunkFollow(world, suite, once: scenario != 2)(state);

        var context = world.Context();
        if (allSkip && scenario != 6)
            context.ExpectedSkipRoster = new[] {ExpectedPlatformSkipRosterTests.Entry("windows", identity, skipReason) };
        var outcome = NightlyChunkRunner.Run(context, world.Suite(suite, native: !client), NightlyChunkWorld.Chunk());
        var passesQualification = scenario is 1 or 4 or 5 or 11;
        if (scenario == 10)
        {
            outcome.Error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("synthetic launch refusal", label);
            outcome.Row.ShouldBeNull(label);
        }
        else
        {
            outcome.Error.ShouldBeNull(label);
            outcome.OverallFailed.ShouldBe(!passesQualification, label + " qualification: " + string.Join(", ", outcome.Reasons));
        }
        if (scenario == 5) outcome.Row!["exitCode"].ShouldBe(8, label);
        if (scenario == 8) outcome.Reasons.ShouldContain("stale-timestamp", label);

        if (early is { } before)
        {
            before.Exit.ShouldBe(0, label);
            before.Lines.ShouldContain("HEARTBEAT done=0 outstanding=1 running=none etaLowerBoundSeconds=0 unpriced=1", label);
        }
        if (scenario == 11)
        {
            WatchChunkFollow(options).Exit.ShouldBe(0, label + " before TRX replacement");
            SavedStatus(File.ReadAllText(state), chunk).ShouldBe("passed", label);
            File.WriteAllText(trxPath, Trx().Replace("WindowsInputFails", "ForeignTest", StringComparison.Ordinal));
        }

        var (exit, lines) = WatchChunkFollow(options);
        var expected = scenario switch
        {
            1 or 4 or 5 => "completed",
            11 => "unverified",
            _ => "failed"
        };
        exit.ShouldBe(expected == "completed" ? 0 : 1, label + ": " + string.Join("\n", lines));
        var reason = scenario switch
        {
            2 => "client-failed", 3 => "missing-client-json", 8 => "stale-timestamp",
            9 => "completed-but-hung", 10 => "launch-failed", _ => null
        };
        if (reason != null) lines.ShouldContain($"FAIL chunk={chunk} reason={reason}", label);
        if (expected == "failed") lines.ShouldContain(line => line.StartsWith($"FAIL chunk={chunk}", StringComparison.Ordinal), label);
        if (scenario == 11)
        {
            lines.ShouldContain(line => line.StartsWith($"UNVERIFIED chunk={chunk}", StringComparison.Ordinal), label);
            lines.ShouldNotContain(line => line.Contains("ForeignTest", StringComparison.Ordinal), label);
        }
        SavedStatus(File.ReadAllText(state), chunk).ShouldBe(expected, label);

        if (scenario != 12) return;
        lines.ShouldContain(line => line.StartsWith("TEST ", StringComparison.Ordinal), label);
        var saved = File.ReadAllText(state);
        using (File.Open(trxPath, FileMode.Open, FileAccess.Read, FileShare.None))
            WatchChunkFollow(options).Lines.ShouldNotContain(line => line.StartsWith("FAIL ", StringComparison.Ordinal), label);
        WatchChunkFollow(options).Lines.ShouldNotContain(line => line.StartsWith("FAIL ", StringComparison.Ordinal)
            || line.StartsWith("TEST ", StringComparison.Ordinal), label);
        File.ReadAllText(state).ShouldBe(saved, label);
    }

    private static void CheckWrapperPublisher(int scenario)
    {
        var label = $"I-{scenario:00}";
        using var world = QualificationWorld.Create("watch-qual-wrapper");
        var fixture = world.Fixture;
        var logs = fixture.PathOf("logs");
        var task = fixture.PathOf("task");
        var timing = fixture.PathOf("timing");
        var state = fixture.PathOf("state");
        foreach (var directory in new[] { logs, task, timing, state }) Directory.CreateDirectory(directory);
        var heartbeat = fixture.PathOf("task", "supervisor-heartbeat.json");
        var config = fixture.PathOf("task", "launch-record.json");
        File.WriteAllText(heartbeat, """{"runId":"fixture","utc":"2026-11-10T12:00:00Z"}""");
        File.WriteAllText(fixture.PathOf("logs", "dispatch-schedule.json"),
            """{"format":"antiphon-nightly-dispatch-v1","runId":"fixture","attempt":"1","preparationComplete":true,"entries":[]}""");
        File.WriteAllText(fixture.PathOf("timing", "active-chunk.json"), """{"runId":"fixture","attempt":"1","state":"Idle"}""");
        File.WriteAllText(fixture.PathOf("logs", "summary.json"), LegacySummary(""", "attempt":1"""));
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            checkoutRoot = fixture.Root, expectedSha = FakeGit.DefaultSha,
            nightlyArguments = new[] { "-RunId", "fixture", "-StateRoot", state },
        }));
        var watch = WatchQualOptions.Parse(["--follow", "--once", "--log-dir", logs, "--timing-root", timing,
            "--heartbeat", heartbeat, "--state-file", fixture.PathOf("follow.json")]);
        var launch = QualificationLaunchOptions.Parse(["--config", config], "fixture", "pwsh-fake");
        var files = world.Files;
        var supervisor = new QualificationSuperviseOptions
        {
            TaskRoot = task, LaunchRecord = config, LogRoot = logs, StateRoot = state, RunId = "fixture", PowerShellPath = "pwsh-fake",
        };
        var wrapperExit = scenario == 24 ? 7 : 0;
        world.Seams.OnStart = start =>
        {
            var nonce = start.Environment!.GetValueOrDefault("ANTIPHON_WATCH_QUAL_LAUNCH_NONCE");
            if (string.IsNullOrEmpty(nonce))
                return new QualificationFakeChild(5300, Start.UtcDateTime) { Exit = 99 };

            var host = new NightlyHost
            {
                Git = world.Git.Run, Clock = world.Clock, Probe = world.Probe, Error = fixture.Error,
                Launcher = world.Launcher, Processes = world.Processes, Trace = fixture.Trace,
                Out = fixture.Out, Variables = name => start.Environment.GetValueOrDefault(name)!,
            };
            var result = QualificationLaunch.Run(launch, host, files, (slot, _) =>
            {
                if (scenario == 22)
                {
                    var claim = VerdictPath(files, task, "fixture", "1", "run", "", "", ".claim");
                    File.WriteAllText(claim + ".torn.tmp", "{");
                    var originalClaim = File.ReadAllText(claim);
                    var identity = Path.Combine(task, "supervisor-identity.json");
                    var originalIdentity = File.ReadAllText(identity);
                    var competing = new QualificationProcessWorld { CurrentPid = world.Processes.CurrentPid + 1 };
                    competing.Set(competing.CurrentPid, "alive");
                    QualificationSupervise.Run(supervisor, world.Host(competing), files).ShouldBe(1, label);
                    File.Exists(Path.Combine(task, "commission-exit.txt")).ShouldBeFalse(label);
                    File.ReadAllText(identity).ShouldBe(originalIdentity);
                    File.ReadAllText(claim).ShouldBe(originalClaim);
                    world.Seams.Starts.Count.ShouldBe(1);
                    WatchChunkFollow(watch).Lines.ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal), label);
                }
                if (scenario == 24) File.WriteAllText(fixture.PathOf("task", "commission-exit.txt"), "0");
                slot.Environment["ANTIPHON_WATCH_QUAL_LAUNCH_NONCE"].ShouldBe(nonce, label);
                StampSchedule(files, logs, nonce);
                File.WriteAllText(fixture.PathOf("state", "last-run.json"), JsonSerializer.Serialize(new
                {
                    runId = scenario == 25 ? "foreign" : "fixture", attempt = 1,
                    watchQualLaunchNonce = scenario == 26 ? Guid.NewGuid().ToString("N") : nonce,
                    completedAt = Start, exitCode = 0, testsPassed = true, coverageComplete = true, logDir = logs,
                }));
                return wrapperExit;
            });
            result.ShouldBe(wrapperExit, label + " qualification exit");
            return new QualificationFakeChild(5200, Start.UtcDateTime) { Exit = result };
        };

        world.Processes.Set(world.Processes.CurrentPid, "alive");
        QualificationSupervise.Run(supervisor, world.Host(), files).ShouldBe(0, world.Error);
        var (exit, lines) = WatchChunkFollow(watch);
        exit.ShouldBe(scenario == 22 ? 0 : 1, label + ": " + string.Join("\n", lines));
        if (scenario is 22 or 24)
        {
            lines.ShouldContain(line => line.StartsWith($"COMPLETED exit={wrapperExit} ", StringComparison.Ordinal), label);
            var path = Path.Combine(logs, "dispatch-schedule.json");
            var replaced = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            replaced["historyDigest"] = "replacement-schedule";
            File.WriteAllText(path, replaced.ToJsonString());
            var afterReplacement = WatchChunkFollow(watch);
            afterReplacement.Exit.ShouldBe(1, label);
            afterReplacement.Lines.ShouldContain("UNVERIFIED scope=run reason=unbound-wrapper-seal", label);
        }
        else
        {
            lines.ShouldContain(line => line.StartsWith("UNVERIFIED scope=run", StringComparison.Ordinal), label);
            lines.ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal), label);
        }
    }

    private static void CheckLegacyInterleaving(int scenario)
    {
        var label = $"I-{scenario:00}";
        var intercept = new ReadInterceptFileSystem();
        var world = new World(intercept);
        var withChunk = scenario is not (16 or 17 or 21);
        var timing = withChunk ? world.PrepareFollow("one") : world.PrepareFollow();
        var summary = world.Files.Path.Combine(world.Logs, "summary.json");
        var task = world.Files.Path.GetDirectoryName(world.Heartbeat)!;
        var header = scenario switch
        {
            13 or 19 or 20 or 23 or 28 => """, "selection":{"attempt":1}""",
            16 or 17 or 27 => """, "selection":{"attempt":2}""",
            18 => """, "attempt":1,"selection":{"attempt":2}""",
            21 => """, "attempt":null,"selection":{"attempt":1}""",
            _ => "",
        };
        var row = scenario switch
        {
            14 => """, "runId":"fixture","attempt":"1" """,
            19 => """, "attempt":"2" """,
            20 => """, "runId":"foreign" """,
            _ => "",
        };
        var skip = AllSkipTrx("Ns.SampleClass.SampleMethod", "requires a different platform");
        if (withChunk)
            world.WriteTrx("server-one.trx", skip);

        world.Files.File.WriteAllText(summary, LegacySummary(header, withChunk ? row : null));
        if (scenario == 17)
            world.OnSleep = _ => world.Files.File.WriteAllText(summary, LegacySummary(""", "attempt":1""", exit: 7));
        if (scenario == 23)
        {
            WriteClaim(world.Files, world.Logs, "chunk", "server", "one");
            WriteReceipt(world.Files, task, "run", disposition: "completed", logDir: world.Logs);
        }
        if (scenario == 27)
        {
            var trx = world.Files.Path.Combine(world.Logs, "server-one.trx");
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(world.Files.File.ReadAllBytes(trx)));
            WriteReceipt(world.Files, world.Logs, "chunk", "server", "one", "approved-skip", digest: digest);
            WriteReceipt(world.Files, task, "run", disposition: "completed", logDir: world.Logs);
            world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "server-one.timing.json"),
                """{"suite":"server","chunk":"one","runId":"fixture","attempt":"2","lastPhase":"timeout","why":"timeout"}""");
        }
        if (scenario == 28)
        {
            intercept.SnapshotPath = summary;
            intercept.AfterSnapshot = () =>
            {
                world.Files.File.WriteAllText(summary, LegacySummary(""", "attempt":2""", ""));
                WriteClaim(world.Files, world.Logs, "chunk", "server", "one");
                WriteClaim(world.Files, task, "run");
            };
        }

        var args = scenario is 16 or 17 ? new[] { "--until", "completed", "--timeout-minutes", "3" } : ["--once"];
        var (exit, lines) = world.Follow(timing, args);
        var expectedExit = scenario switch { 13 or 27 or 28 => 0, 16 => 124, _ => 1 };
        exit.ShouldBe(expectedExit, label + ": " + string.Join("\n", lines));
        if (scenario is 13 or 17 or 27)
        {
            var expected = scenario == 17 ? 7 : 0;
            lines.Where(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal)).ShouldHaveSingleItem()
                .ShouldStartWith($"COMPLETED exit={expected} ", Case.Sensitive, label);
        }
        else lines.ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal), label);
        if (scenario is not (13 or 27 or 28))
            lines.ShouldContain(line => line.StartsWith("UNVERIFIED ", StringComparison.Ordinal), label);
        if (scenario is 13 or 14 or 27)
            SavedStatus(world.Files.File.ReadAllText(world.State), "server-one").ShouldBe("completed", label);
        if (scenario is 19 or 20 or 23)
            SavedStatus(world.Files.File.ReadAllText(world.State), "server-one").ShouldBe("unverified", label);
        if (scenario == 28)
        {
            intercept.AfterSnapshot.ShouldBeNull(label + " the summary changed immediately after its stable read");
            lines.ShouldContain("HEARTBEAT done=0 outstanding=1 running=none etaLowerBoundSeconds=0 unpriced=1", label);
        }
    }

    private static string LegacySummary(string header, string? row = null, int exit = 0) =>
        $$"""{"runId":"fixture","completedAt":"2026-11-10T12:00:00Z","exitCode":{{exit}},"testsPassed":true,"coverageComplete":true{{header}}"""
        + (row == null ? "}" :
            $$""","suites":[{"id":"server","chunk":"one","result":"pass","exitCode":8,"timedOut":false,"processExitTolerated":true{{row}}}]}""");

    private static string? SavedStatus(string json, string chunk)
    {
        using var saved = JsonDocument.Parse(json);
        return saved.RootElement.GetProperty("chunks").GetProperty(chunk).GetProperty("status").GetString();
    }

    private static string DigestTrx(IFileSystem files, string root, string suite, string chunk) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(files.File.ReadAllBytes(files.Path.Combine(root, suite + "-" + chunk + ".trx"))));

    private static string VerdictPath(IFileSystem files, string root, string run, string attempt, string scope,
        string suite, string chunk, string extension)
    {
        var key = System.Text.Encoding.UTF8.GetBytes(string.Join('\0', run, attempt, scope, suite, chunk));
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key)).ToLowerInvariant();
        return files.Path.Combine(root, ".watch-qual-verdicts", digest + extension);
    }

    private const string FixtureNonce = "29ea0d17fca2427b930af3ddce678ca0";

    private static string SnapshotDigest(string json) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));

    private static JsonObject StampSchedule(IFileSystem files, string logDir, string nonce)
    {
        var path = files.Path.Combine(logDir, "dispatch-schedule.json");
        var schedule = JsonNode.Parse(files.File.ReadAllText(path))!.AsObject();
        schedule["watchQualLaunchNonce"] = nonce;
        files.File.WriteAllText(path, schedule.ToJsonString());
        return schedule;
    }

    private static void WriteClaim(IFileSystem files, string root, string scope, string suite = "", string chunk = "")
    {
        var claim = VerdictPath(files, root, "fixture", "1", scope, suite, chunk, ".claim");
        files.Directory.CreateDirectory(files.Path.GetDirectoryName(claim)!);
        if (files.File.Exists(claim)) return;
        var body = new JsonObject
        {
            ["runId"] = "fixture", ["attempt"] = "1", ["scope"] = scope, ["nonce"] = FixtureNonce,
        };
        if (scope == "chunk")
        {
            body["suite"] = suite;
            body["chunk"] = chunk;
        }
        else
        {
            var identityPath = files.Path.Combine(root, "supervisor-identity.json");
            var identity = files.File.Exists(identityPath) ? JsonNode.Parse(files.File.ReadAllText(identityPath))!.AsObject() : new JsonObject();
            identity["runId"] = "fixture";
            identity["pid"] ??= 701;
            identity["processStartedAt"] ??= Start.ToString("o");
            body["pid"] = identity["pid"]!.DeepClone();
            body["processStartedAt"] = identity["processStartedAt"]!.DeepClone();
            files.File.WriteAllText(identityPath, identity.ToJsonString());
        }
        files.File.WriteAllText(claim, body.ToJsonString());
    }

    private static void WriteReceipt(IFileSystem files, string root, string scope, string suite = "", string chunk = "",
        string disposition = "passed", string? logDir = null, string? digest = null, int exit = 0, string? reason = null,
        bool coverageComplete = true, string launchGeneration = FixtureNonce)
    {
        WriteClaim(files, root, scope, suite, chunk);
        var receipt = VerdictPath(files, root, "fixture", "1", scope, suite, chunk, ".json");
        var body = new JsonObject
        {
            ["format"] = "antiphon-watch-qual-verdict-v3", ["runId"] = "fixture", ["attempt"] = "1", ["scope"] = scope,
            ["nonce"] = FixtureNonce, ["terminalAtUtc"] = Start.ToString("o"),
            ["disposition"] = disposition, ["reason"] = reason ?? disposition, ["exitCode"] = exit,
        };
        if (scope == "run")
        {
            var schedule = StampSchedule(files, logDir!, FixtureNonce);
            body["scheduleSha256"] = SnapshotDigest(schedule.ToJsonString());
            var entries = schedule["entries"]!.AsArray();
            var receipts = entries.Select(entry =>
            {
                var path = VerdictPath(files, logDir!, "fixture", "1", "chunk", entry!["suite"]!.GetValue<string>(),
                    entry["chunk"]!.GetValue<string>(), ".json");
                return files.File.Exists(path) ? files.File.ReadAllText(path) : null;
            }).ToArray();
            body["chunkReceiptsSha256"] = SnapshotDigest(string.Join('\n', receipts.Select(json => json == null ? "-" : SnapshotDigest(json))));
            body["chunkArtifactsSha256"] = SnapshotDigest(string.Join('\n', entries.Select(entry =>
            {
                var scheduledSuite = entry!["suite"]!.GetValue<string>();
                var scheduledChunk = entry["chunk"]!.GetValue<string>();
                return files.File.Exists(files.Path.Combine(logDir!, scheduledSuite + "-" + scheduledChunk + ".trx"))
                    ? DigestTrx(files, logDir!, scheduledSuite, scheduledChunk) : "-";
            })));
            body["logDir"] = logDir;
            body["wrapperExit"] = exit;
            body["testsPassed"] = true;
            body["coverageComplete"] = coverageComplete;
        }
        else
        {
            body["suite"] = suite;
            body["chunk"] = chunk;
            body["launchGeneration"] = launchGeneration;
            if (digest != null) body["trxSha256"] = digest;
        }
        files.File.WriteAllText(receipt, body.ToJsonString());
    }

    private sealed class ReadInterceptFileSystem : MockFileSystem, IFileSystem
    {
        private int _stamps;

        public string? SnapshotPath { get; set; }
        public Action? AfterSnapshot { get; set; }

        IFileInfoFactory IFileSystem.FileInfo => Forward<IFileInfoFactory>(FileInfo, (method, args, result) =>
        {
            if (method != "New" || args is not [string path] || path != SnapshotPath || ++_stamps != 2)
                return result;
            return Forward((IFileInfo)result!, (getter, _, value) =>
            {
                if (getter == "get_LastWriteTimeUtc" && AfterSnapshot is { } replace)
                {
                    AfterSnapshot = null;
                    replace();
                }
                return value;
            });
        });

        private static T Forward<T>(T target, Func<string, object?[]?, object?, object?> after) where T : class
        {
            var proxy = System.Reflection.DispatchProxy.Create<T, ReadIntercept>();
            var intercept = (ReadIntercept)(object)proxy;
            intercept.Target = target;
            intercept.After = after;
            return proxy;
        }
    }

    [Test]
    [Arguments("""outcome="Failed"><Counters total="2" executed="2" passed="2" failed="0" />""", "trx-summary-failed")]
    [Arguments("""outcome="Completed"><Counters total="2" executed="2" passed="2" failed="1" />""", "trx-summary-failed")]
    [Arguments("""outcome="Completed"><Counters total="2" executed="0" passed="2" failed="0" />""", "no-tests-executed")]
    [Arguments("""outcome="Completed"><Counters total="2" executed="2" passed="2" failed="0" error="1" />""", "trx-summary-failed")]
    public void FollowReportsTrxSummaryFailuresEvenWithPassingRows(string summary, string reason)
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var trx = Trx("Passed").Replace("""outcome="Completed"><Counters total="2" executed="2" passed="2" failed="0" />""",
            summary, StringComparison.Ordinal);
        world.WriteTrx("server-one.trx", trx);
        world.PublishChunk("one", "passed");

        var (exit, lines) = world.Follow(timing, "--once", "--until", "any-failure");

        lines.ShouldContain($"FAIL chunk=server-one reason={reason}");
        lines.ShouldNotContain(line => line.StartsWith("TEST ", StringComparison.Ordinal));
        exit.ShouldBe(1);
        using var saved = JsonDocument.Parse(world.Files.File.ReadAllText(world.State));
        saved.RootElement.GetProperty("chunks").GetProperty("server-one").GetProperty("status").GetString().ShouldBe("failed");
    }

    [Test]
    public void FollowRearmsAfterUnreadableTrxAndFlushesTheSavedTransitionBeforeWritingState()
    {
        var world = new World();
        var timing = world.PrepareFollow("one", "two");
        world.Follow(timing, "--once").Exit.ShouldBe(0);
        var baseline = world.Files.File.ReadAllText(world.State);
        var path = world.Files.Path.Combine(world.Logs, "server-one.trx");
        world.Files.Directory.CreateDirectory(path);
        world.WriteTrx("server-two.trx", Trx("Passed"));
        world.PublishChunk("two", "passed");
        var duringFlush = new List<string>();
        world.OnFlush = line =>
        {
            if (line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal))
                duringFlush.Add(world.Files.File.ReadAllText(world.State));
        };
        world.OnSleep = poll =>
        {
            if (poll == 1)
            {
                world.Files.Directory.Delete(path);
                world.WriteTrx("server-one.trx", Trx("Passed"));
                world.PublishChunk("one", "passed");
            }
            else
                world.WriteSummary(
                    """{"runId":"fixture","attempt":1,"completedAt":"2026-11-10T12:00:00Z","exitCode":0,"testsPassed":true,"coverageComplete":true}""");
        };

        var (exit, lines) = world.Follow(timing, "--timeout-minutes", "3");

        exit.ShouldBe(0);
        lines.Where(line => line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal)).ShouldBe([
            "CHANGED-SINCE-LAST-WATCH server-two pending -> passed",
            "CHANGED-SINCE-LAST-WATCH server-one pending -> passed",
        ]);
        lines.Single(line => line.StartsWith("POLLERR ", StringComparison.Ordinal)).ShouldContain("server-one.trx");
        duringFlush.Count.ShouldBe(2);
        duringFlush[0].ShouldBe(baseline);
        duringFlush[1].ShouldNotContain("server-one");
        duringFlush[1].ShouldContain("server-two");
        world.Follow(timing, "--once").Lines.ShouldNotContain(line => line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal));
    }

    [Test]
    public void FollowKeepsReportedTimeoutAndTrxDigestAcrossReadErrorAndRecovery()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var path = world.Files.Path.Combine(world.Logs, "server-one.trx");
        world.WriteTrx("server-one.trx", Trx());
        world.PublishChunk("one", "failed", "timeout");
        var first = world.Follow(timing, "--until", "any-failure");
        first.Exit.ShouldBe(1);
        first.Lines.ShouldContain("FAIL chunk=server-one failed=1 trxDone=1 reason=timeout");
        var baseline = world.Files.File.ReadAllText(world.State);

        world.Files.File.Delete(path);
        world.Files.Directory.CreateDirectory(path);
        var unreadable = world.Follow(timing, "--once", "--until", "any-failure");
        unreadable.Exit.ShouldBe(0, string.Join("\n", unreadable.Lines));
        unreadable.Lines.Single(line => line.StartsWith("POLLERR ", StringComparison.Ordinal)).ShouldContain("server-one.trx");
        unreadable.Lines.ShouldNotContain(line => line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal)
            || line.StartsWith("FAIL ", StringComparison.Ordinal));
        world.Files.File.ReadAllText(world.State).ShouldBe(baseline);

        world.Files.Directory.Delete(path);
        world.Files.File.WriteAllText(path, Trx());
        var recovered = world.Follow(timing, "--once", "--until", "any-failure");
        recovered.Exit.ShouldBe(0);
        recovered.Lines.ShouldNotContain(line => line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal)
            || line.StartsWith("FAIL ", StringComparison.Ordinal) || line.StartsWith("POLLERR ", StringComparison.Ordinal));
        world.Files.File.ReadAllText(world.State).ShouldBe(baseline);
    }

    [Test]
    public void FollowRefusesTheLogDirectoryAsATimingRoot()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var (exit, lines) = world.Follow(world.Logs, "--once");

        exit.ShouldBe(2);
        lines.Single().ShouldStartWith("POLLERR ");
        lines[0].ShouldContain("timing");
        world.Files.File.Exists(world.State).ShouldBeFalse();
        world.Follow(timing, "--once").Exit.ShouldBe(0);
    }

    [Test]
    [Arguments(0, true, 0)]
    [Arguments(7, false, 1)]
    public void FollowCompletesAValidEmptyImpactSchedule(int rawExit, bool testsPassed, int expectedExit)
    {
        using var fixture = Nightly.NightlyFixture.Create("watch-qual-empty-impact");
        var logs = fixture.PathOf("logs");
        var timing = fixture.PathOf("timing");
        var task = fixture.PathOf("task");
        var heartbeat = fixture.PathOf("task", "heartbeat.json");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(task);
        var publication = TestPhasePublication.Open(logs, timing, "fixture", "1", "", "unknown", "", false, false, null);
        TestPhasePublication.Close(publication);
        publication.Refused.ShouldBeFalse();
        File.WriteAllText(fixture.PathOf("logs", "dispatch-schedule.json"),
            """{"format":"antiphon-nightly-dispatch-v1","runId":"fixture","attempt":"1","preparationComplete":true,"entries":[],"impact":{"whole":false,"classes":0,"suites":[]}}""");
        File.WriteAllText(heartbeat, """{"utc":"2026-11-10T12:00:00Z","runId":"fixture"}""");
        File.WriteAllText(fixture.PathOf("logs", "summary.json"), JsonSerializer.Serialize(new
        {
            runId = "fixture", attempt = 1, completedAt = Start, exitCode = rawExit, testsPassed, coverageComplete = true,
        }));
        var options = WatchQualOptions.Parse([
            "--follow", "--log-dir", logs, "--timing-root", timing, "--heartbeat", heartbeat, "--state-file", fixture.PathOf("follow.json"), "--once",
        ]);

        var exit = WatchQual.Run(options, fixture.Host(clock: new FakeTimeProvider(Start)), new FileSystem());

        exit.ShouldBe(expectedExit);
        Lines(fixture.Out).ShouldBe([$"COMPLETED exit={rawExit} testsPassed={testsPassed.ToString().ToLowerInvariant()} coverageComplete=true trx=0 scheduled=0"]);
    }

    [Test]
    public void FollowBoundsEncodedTestNamesAndLinksToTheFullTrxResult()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var name = "line&#10;tab&#9;next&#x85;" + string.Concat(Enumerable.Repeat("😀&quot;", 250));
        var message = "line\nnext " + new string('m', 590) + "😀outside";
        var trx = Trx("Passed").Replace("Synthetic.Passes", name, StringComparison.Ordinal)
            .Replace("""duration="00:00:00.1000000" outcome="Passed" />""",
                """duration="00:00:00.1000000" outcome="Failed">""" + "<Output><ErrorInfo><Message>" + message
                + "</Message></ErrorInfo></Output></UnitTestResult>", StringComparison.Ordinal);
        world.WriteTrx("server-one.trx", trx);
        world.PublishChunk("one", "failed", "trx-row-failure");

        var (exit, lines) = world.Follow(timing, "--until", "any-failure", "--once");

        exit.ShouldBe(1);
        var test = lines.Single(line => line.StartsWith("TEST ", StringComparison.Ordinal));
        var fields = test.Split([" name=", " message=", " trx="], StringSplitOptions.None);
        fields[1].Length.ShouldBeLessThanOrEqualTo(200);
        JsonSerializer.Deserialize<string>(fields[1])!.ShouldStartWith("line\ntab\tnext\u0085😀\"");
        JsonSerializer.Deserialize<string>(fields[2]).ShouldBe("line\nnext " + new string('m', 590));
        fields[3].ShouldBe("\"server-one.trx\" resultIndex=2");
        test.Any(char.IsControl).ShouldBeFalse();
    }

    [Test]
    public void FollowRefusesAHeartbeatFromAnotherRun()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        world.Beat(0, hang: false, extra: ",\"runId\":\"foreign\"");
        var (exit, lines) = world.Follow(timing, "--once");
        exit.ShouldBe(2);
        lines.Single().ShouldStartWith("POLLERR ");
        lines[0].ShouldContain("runId");
        lines[0].ShouldContain("foreign");
        world.Sleeps.ShouldBeEmpty();
        world.Files.File.Exists(world.State).ShouldBeFalse();
    }

    [Test]
    public void FollowValidatesFlagsAndQualifiesPathsBeforeWritingState()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        foreach (var (flag, value) in new[]
        {
            ("--until", "pass"), ("--timeout-minutes", "0"), ("--heartbeat-minutes", ""),
            ("--hang-factor", "NaN"), ("--poll-seconds", "1.2"), ("--surprise", "yes"),
        })
            Should.Throw<NightlyUsageException>(() => WatchQualOptions.Parse(world.FollowArgs(timing, flag, value)))
                .Message.ShouldContain(flag);
        Should.Throw<NightlyUsageException>(() => WatchQualOptions.Parse(world.FollowArgs(timing, "--timeout-minutes", "--surprise")))
            .Message.ShouldContain("--surprise");

        var bad = world.Files.Path.Combine(world.Logs, "missing");
        var foreignTiming = world.Files.Path.Combine(world.Logs, "timing-other");
        world.Files.Directory.CreateDirectory(foreignTiming);
        world.Files.File.WriteAllText(world.Files.Path.Combine(foreignTiming, "active-chunk.json"),
            """{"format":"antiphon-qualification-active-chunk-v1","state":"Idle","generation":1,"runId":"other","attempt":"1"}""");
        foreach (var (flag, replacement, problem) in new[]
        {
            ("--log-dir", bad, "--log-dir"),
            ("--state-file", world.Files.Path.Combine(bad, "state.json"), "--state-file parent"),
            ("--state-file", world.Files.Path.Combine(timing, "watch.json"), "outside observed qualification inputs"),
            ("--heartbeat", bad, "not-found"),
            ("--timing-root", bad, "--timing-root"),
            ("--timing-root", foreignTiming, "expected runId fixture, got other"),
        })
        {
            var args = world.FollowArgs(timing, "--once");
            args[Array.IndexOf(args, flag) + 1] = replacement;
            var (exit, lines) = world.Run(WatchQualOptions.Parse(args));
            exit.ShouldBe(2);
            lines.Single().ShouldStartWith("POLLERR ");
            lines.Single().ShouldContain(problem);
        }

        world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "dispatch-schedule.json"), """{"runId":"fixture"}""");
        var (scheduleExit, scheduleLines) = world.Follow(timing, "--once");
        scheduleExit.ShouldBe(2);
        scheduleLines.Single().ShouldContain("invalid qualification dispatch schedule");
        world.Sleeps.ShouldBeEmpty();
        world.Files.File.Exists(world.State).ShouldBeFalse();
    }

    [Test]
    public void FollowRearmsWithChangedChunksAndFlushesCompleteFailureLines()
    {
        var world = new World();
        var timing = world.PrepareFollow("one", "two");
        world.WriteTrx("server-one.trx", Trx("Passed"));
        world.LegacySuiteSnapshot(("one", "pass", null));
        world.Follow(timing, "--once").Exit.ShouldBe(0);

        var prefix = "first line\n" + new string('z', 587) + "😀!";
        var details = "<Output><ErrorInfo><Message>" + prefix + "outside the prefix</Message></ErrorInfo></Output>";
        var failed = Trx().Replace("outcome=\"Failed\" />", "outcome=\"Failed\">" + details + "</UnitTestResult>", StringComparison.Ordinal)
            .Replace("duration=\"00:00:00.1000000\" outcome=\"Passed\"", "duration=\"00:00:00.1000000\" outcome=\"Error\"", StringComparison.Ordinal);
        world.WriteTrx("server-one.trx", failed);
        world.WriteTrx("server-two.trx", Trx("Passed"), ageSeconds: 0);
        world.LegacySuiteSnapshot(("one", "FAIL", "trx-row-failure"), ("two", "pass", null));
        var (exit, lines) = world.Follow(timing, "--until", "any-failure");
        exit.ShouldBe(1);
        var flushed = ((FlushedLines)world.Out).Lines;
        flushed.ShouldBe(lines);
        flushed.Take(3).ShouldBe([
            "CHANGED-SINCE-LAST-WATCH server-one passed -> failed",
            "CHANGED-SINCE-LAST-WATCH server-two pending -> passed",
            "FAIL chunk=server-one failed=2 trxDone=2 reason=trx-row-failure",
        ]);
        var tests = flushed.Where(line => line.StartsWith("TEST ", StringComparison.Ordinal)).ToArray();
        tests.Length.ShouldBe(2);
        tests[0].ShouldStartWith("TEST chunk=server-one name=\"Synthetic.WindowsInputFails\" message=");
        var detailsAndLocator = tests[0].Split([" message=", " trx="], StringSplitOptions.None);
        JsonSerializer.Deserialize<string>(detailsAndLocator[1]).ShouldBe(prefix);
        detailsAndLocator.Length.ShouldBe(3, "the shortened message needs the TRX result locator");
        detailsAndLocator[2].ShouldBe("\"server-one.trx\" resultIndex=1");
        tests[1].ShouldBe("TEST chunk=server-one name=\"Synthetic.Passes\" message=\"\"");
        world.Sleeps.ShouldBeEmpty();

        var rearm = world.Follow(timing, "--once");
        rearm.Lines.Count(line => line.StartsWith("FAIL ", StringComparison.Ordinal)
            || line.StartsWith("CHANGED-SINCE-LAST-WATCH ", StringComparison.Ordinal)).ShouldBe(0);
        using var saved = JsonDocument.Parse(world.Files.File.ReadAllText(world.State));
        saved.RootElement.GetProperty("chunks").GetProperty("server-one").GetProperty("status").GetString().ShouldBe("failed");
    }

    [Test]
    public void FollowReportsUnreadableTrxAndRetriesIncompleteTrx()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        var path = world.Files.Path.Combine(world.Logs, "server-one.trx");
        world.Files.Directory.CreateDirectory(path);
        world.OnSleep = poll =>
        {
            world.Files.File.Exists(world.State).ShouldBeTrue();
            if (poll == 1)
            {
                world.Files.Directory.Delete(path);
                world.WriteTrx("server-one.trx", "<TestRun");
            }
            else
            {
                world.WriteTrx("server-one.trx", Trx());
                world.PublishChunk("one", "failed", "trx-row-failure");
            }
        };
        var (exit, lines) = world.Follow(timing, "--until", "any-failure", "--timeout-minutes", "3");
        exit.ShouldBe(1);
        var errors = lines.Where(line => line.StartsWith("POLLERR ", StringComparison.Ordinal)).ToArray();
        errors.Length.ShouldBe(2);
        errors[0].ShouldContain("server-one.trx");
        errors[0].ShouldContain("unsupported-path");
        errors[1].ShouldContain("server-one.trx");
        lines.ShouldContain("FAIL chunk=server-one failed=1 trxDone=1 reason=trx-row-failure");
        world.Sleeps.Count.ShouldBe(2);
    }

    [Test]
    public void FollowReportsStaleHeartbeatAndChunkOverItsConfiguredBudget()
    {
        var world = new World();
        var timing = world.PrepareFollow("one", "two", "unpriced");
        world.Beat(6, hang: false, extra: ",\"runId\":\"fixture\"");
        var active = world.Files.Path.Combine(timing, "active-chunk.json");
        world.Files.File.WriteAllText(active,
            """{"state":"Active","generation":2,"runId":"fixture","attempt":"1","suite":"server","chunk":"one"}""");
        world.Files.File.SetLastWriteTimeUtc(active, Start.UtcDateTime.AddSeconds(-180));
        world.Files.File.WriteAllText(world.Files.Path.Combine(timing, "groups-planned-server.json"),
            """{"runId":"fixture","attempt":"1","suite":"server","groups":[{"chunk":"one","plannedSeconds":100},{"chunk":"two","plannedSeconds":50}]}""");
        var (exit, lines) = world.Follow(timing, "--poll-seconds", "300", "--hang-factor", "2.5",
            "--heartbeat-minutes", "1", "--timeout-minutes", "3");
        exit.ShouldBe(124);
        lines.Count(line => line.StartsWith("STALE ", StringComparison.Ordinal)).ShouldBe(1);
        lines.ShouldContain("STALE heartbeat ageMinutes=6");
        lines.Count(line => line.StartsWith("HANG ", StringComparison.Ordinal)).ShouldBe(1);
        lines.ShouldContain("HANG chunk=server-one runningSeconds=300");
        lines.Count(line => line == "HEARTBEAT done=0 outstanding=3 running=server-one etaLowerBoundSeconds=50 unpriced=1").ShouldBe(3);
        lines.Last().ShouldStartWith("TIMEOUT ");
        world.Sleeps.ToArray().ShouldBe(Enumerable.Repeat(TimeSpan.FromMinutes(1), 3).ToArray());
        world.Files.File.Exists(world.State).ShouldBeTrue();
    }

    [Test]
    public void FollowWaitsForDurableRunVerdict()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        world.WriteTrx("server-one.trx", Trx("Passed"));
        world.PublishChunk("one", "passed");
        world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "summary.json"),
            """{"runId":"fixture","completedAt":"2026-11-10T12:00:00Z","testsPassed":true,"coverageComplete":true,"reasons":[]}""");
        var supervisor = world.Files.Path.GetDirectoryName(world.Heartbeat)!;
        world.Files.File.WriteAllText(world.Files.Path.Combine(supervisor, "supervisor-identity.json"),
            """{"runId":"fixture","pid":12345,"processStartedAt":"2026-11-10T11:00:00Z"}""");
        WriteClaim(world.Files, supervisor, "run");
        world.OnSleep = poll =>
        {
            if (poll == 1)
                world.WriteOwnerState(
                    """{"runId":"fixture","completedAt":"2026-11-10T12:01:00Z","exitCode":0,"testsPassed":true,"coverageComplete":true,"reasons":[]}""");
            else
            {
                world.Files.File.WriteAllText(world.Files.Path.Combine(supervisor, "commission-exit.txt"), "7");
                WriteReceipt(world.Files, supervisor, "run", disposition: "completed", logDir: world.Logs, exit: 7);
            }
        };
        var (exit, lines) = world.Follow(timing, "--timeout-minutes", "3");
        exit.ShouldBe(1);
        world.Sleeps.Count.ShouldBe(2);
        lines.Last().ShouldBe("COMPLETED exit=7 testsPassed=true coverageComplete=true trx=1 scheduled=1");
        world.Files.File.Exists(world.State).ShouldBeTrue();
    }

    [Test]
    public void FollowReadsPinnedSupervisorRecordsAndTrxOnTheRealFileSystem()
    {
        using var fixture = Nightly.NightlyFixture.Create("watch-qual-follow");
        var logs = fixture.PathOf("logs");
        var timing = fixture.PathOf("logs", "timing-fixture");
        var task = fixture.PathOf("task");
        var heartbeat = fixture.PathOf("task", "supervisor-heartbeat.json");
        var state = fixture.PathOf("follow.json");
        Directory.CreateDirectory(timing);
        Directory.CreateDirectory(task);
        File.WriteAllText(fixture.PathOf("logs", "dispatch-schedule.json"),
            """{"format":"antiphon-nightly-dispatch-v1","runId":"fixture","attempt":1,"entries":[{"suite":"server","chunk":"one"}]}""");
        File.WriteAllText(fixture.PathOf("logs", "timing-fixture", "active-chunk.json"),
            """{"format":"antiphon-qualification-active-chunk-v1","state":"Idle","generation":1,"runId":"fixture"}""");
        File.WriteAllText(heartbeat, """{"observedAtUtc":"2026-11-10T12:00:00Z"}""");
        File.WriteAllText(fixture.PathOf("task", "supervisor-identity.json"), """{"runId":"fixture"}""");
        File.WriteAllText(fixture.PathOf("task", "commission-exit.txt"), "0");
        File.WriteAllText(fixture.PathOf("logs", "summary.json"),
            """{"runId":"fixture","attempt":1,"completedAt":"2026-11-10T12:00:00Z","exitCode":0,"testsPassed":true,"coverageComplete":false,"reasons":[]}""");
        File.WriteAllText(fixture.PathOf("logs", "server-one.trx"), Trx("Passed"));
        var options = WatchQualOptions.Parse(["--follow", "--once", "--log-dir", logs, "--timing-root", timing, "--heartbeat", heartbeat, "--state-file", state]);
        var files = new FileSystem();

        WatchQual.Run(options, fixture.Host(clock: new FakeTimeProvider(Start)), files).ShouldBe(1);
        Lines(fixture.Out).ShouldContain("UNVERIFIED scope=run reason=missing-wrapper-verdict");
        Lines(fixture.Out).ShouldNotContain(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal));
        fixture.Out.GetStringBuilder().Clear();

        WriteReceipt(files, logs, "chunk", "server", "one", digest: DigestTrx(files, logs, "server", "one"));
        WriteReceipt(files, task, "run", disposition: "completed", logDir: logs, coverageComplete: false);
        var exit = WatchQual.Run(options, fixture.Host(clock: new FakeTimeProvider(Start)), files);
        exit.ShouldBe(0);
        Lines(fixture.Out).Last().ShouldBe("COMPLETED exit=0 testsPassed=true coverageComplete=false trx=1 scheduled=1");
        using var saved = JsonDocument.Parse(File.ReadAllText(state));
        saved.RootElement.GetProperty("runId").GetString().ShouldBe("fixture");
        saved.RootElement.GetProperty("chunks").GetProperty("server-one").GetProperty("status").GetString().ShouldBe("passed");

        var chunkReceipt = VerdictPath(files, logs, "fixture", "1", "chunk", "server", "one", ".json");
        var original = File.ReadAllText(chunkReceipt);
        var replaced = JsonNode.Parse(original)!.AsObject();
        replaced["reason"] = "replacement-chunk-receipt";
        File.WriteAllText(chunkReceipt, replaced.ToJsonString());
        fixture.Out.GetStringBuilder().Clear();
        WatchQual.Run(options, fixture.Host(clock: new FakeTimeProvider(Start)), files).ShouldBe(1);
        Lines(fixture.Out).ShouldContain("UNVERIFIED scope=run reason=unbound-wrapper-seal");
        File.WriteAllText(chunkReceipt, original);

        File.Delete(fixture.PathOf("task", "commission-exit.txt"));
        File.Delete(fixture.PathOf("logs", "summary.json"));
        File.Delete(VerdictPath(files, task, "fixture", "1", "run", "", "", ".json"));
        File.WriteAllText(fixture.PathOf("task", "supervisor-identity.json"),
            """{"runId":"fixture","pid":12345,"processStartedAt":"2026-11-10T11:00:00Z"}""");
        fixture.Out.GetStringBuilder().Clear();
        var exited = new Nightly.FakeProcessTable().Exit(12345);
        WatchQual.Run(options, fixture.Host(processes: exited, clock: new FakeTimeProvider(Start)), files).ShouldBe(0);
        Lines(fixture.Out).ShouldBe(["HEARTBEAT done=1 outstanding=0 running=none etaLowerBoundSeconds=0 unpriced=0"]);
    }

    [Test]
    public void FollowReportsInvariantAbortAndStoppedSupervisor()
    {
        var invariant = new World();
        var timing = invariant.PrepareFollow("one");
        invariant.WriteSummary("""
            {"runId":"fixture","attempt":1,"completedAt":"2026-11-10T12:00:00Z","exitCode":1,"testsPassed":false,"coverageComplete":false,
             "reasons":["repository-invariant-prefix-incomplete:server/one"]}
            """);
        var abort = invariant.Follow(timing);
        abort.Exit.ShouldBe(3);
        abort.Lines.ShouldBe(["ABORTED reason=repository-invariant-prefix-incomplete:server/one"]);
        invariant.Files.File.Exists(invariant.State).ShouldBeTrue();

        var stopped = new World();
        timing = stopped.PrepareFollow("one");
        stopped.Files.File.WriteAllText(stopped.Files.Path.Combine(stopped.Files.Path.GetDirectoryName(stopped.Heartbeat)!, "commission-exit.txt"), "9");
        var result = stopped.Follow(timing, "--once");
        result.Exit.ShouldBe(1);
        result.Lines.ShouldContain("UNVERIFIED scope=run reason=missing-wrapper-verdict");
        stopped.Files.File.Exists(stopped.State).ShouldBeTrue();
    }

    [Test]
    public void FollowNeverKeepsItsWindowAfterOneTerminalEventAndRejectsForeignState()
    {
        var world = new World();
        var timing = world.PrepareFollow("one");
        world.WriteSummary(
            """{"runId":"foreign","completedAt":"2026-11-10T12:00:00Z","exitCode":0,"testsPassed":true,"coverageComplete":true}""");
        var foreign = world.Follow(timing, "--once");
        foreign.Lines.Any(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal)).ShouldBeFalse();
        foreign.Exit.ShouldBe(1);
        foreign.Lines.ShouldContain("UNVERIFIED scope=run reason=unbound-run-verdict");
        world.WriteSummary(
            """{"runId":"fixture","attempt":1,"completedAt":"2026-11-10T12:00:00Z","exitCode":7,"testsPassed":false,"coverageComplete":true}""");
        var (exit, lines) = world.Follow(timing, "--until", "never", "--heartbeat-minutes", "1", "--timeout-minutes", "3");
        exit.ShouldBe(124);
        lines.Count(line => line.StartsWith("COMPLETED ", StringComparison.Ordinal)).ShouldBe(1);
        lines.Count(line => line == "HEARTBEAT done=0 outstanding=1 running=none etaLowerBoundSeconds=0 unpriced=1").ShouldBe(2);
        world.Sleeps.Count.ShouldBe(3);
        world.Files.File.Exists(world.State).ShouldBeTrue();
    }

    [Test]
    public void Well_formed_trx_stays_unfinished_in_eta_until_the_result_summary_arrives()
    {
        var world = new World();
        var (timing, live) = PrepareEta(world);
        var path = world.Files.Path.Combine(live, "suite-c.trx");
        var complete = world.Files.File.ReadAllText(path);
        world.Files.File.WriteAllText(path, complete.Replace("<ResultSummary outcome=\"Completed\" />", "", StringComparison.Ordinal));
        world.Files.File.SetLastWriteTimeUtc(path, Start.UtcDateTime.AddMinutes(-1));
        var options = world.Options(timingRoot: timing, logDir: live);

        var (_, partial) = world.Run(options);
        partial.ShouldContain(line => line.StartsWith("TRX-PARSE-ERROR suite-c.trx:", StringComparison.Ordinal));
        partial.ShouldContain(line => line.StartsWith("ETA outstanding=3 running=0 completed=0 unpriced=0 pointSeconds=350 ", StringComparison.Ordinal));

        world.Files.File.WriteAllText(path, complete);
        world.Files.File.SetLastWriteTimeUtc(path, Start.UtcDateTime.AddMinutes(-1));
        var (_, terminal) = world.Run(options);
        terminal.ShouldNotContain(line => line.StartsWith("TRX-PARSE-ERROR", StringComparison.Ordinal));
        terminal.ShouldContain(line => line.StartsWith("ETA outstanding=2 running=0 completed=1 unpriced=0 pointSeconds=300 ", StringComparison.Ordinal));
    }

    private static (string Timing, string Live) PrepareEta(World world)
    {
        var files = world.Files;
        var root = QualificationEtaTests.NewRoot(files);
        var logs = files.Path.Combine(root, "candidates", "rc-2026-11-10-0123456789ab", "logs");
        var live = files.Path.Combine(logs, "2026-11-10-1100-fixture");
        var prior = files.Path.Combine(logs, "2026-11-09-1100-previous");
        var timing = files.Path.Combine(logs, "timing-fixture");
        files.Directory.CreateDirectory(timing);
        QualificationEtaTests.WriteFixtureSchedule(files, live, "fixture", ["a", "b", "c"]);
        QualificationEtaTests.WriteFixtureSchedule(files, prior, "previous", ["a", "b", "c"]);
        QualificationEtaTests.WriteFixtureTrx(files, prior, "a", 100);
        QualificationEtaTests.WriteFixtureTrx(files, prior, "b", 200);
        QualificationEtaTests.WriteFixtureTrx(files, prior, "c", 50);
        QualificationEtaTests.WriteFixtureTrx(files, live, "c", 50);
        files.File.SetLastWriteTimeUtc(files.Path.Combine(live, "suite-c.trx"), Start.UtcDateTime.AddMinutes(-1));
        return (timing, live);
    }

    private static string Repo(params string[] parts) => Path.Combine(new[] { DelegateScriptRunner.RepoRoot }.Concat(parts).ToArray());

    [Test]
    public void OncePrintsOneEtaLine()
    {
        var world = new World();
        var (root, live) = PrepareEta(world);
        world.Beat(0, hang: false);
        var before = QualificationEtaTests.TreeStamp(world.Files, root);
        var (exit, lines) = world.Run(world.Options(timingRoot: root, logDir: live));
        exit.ShouldBe(0);
        lines.ShouldBe([
            "ETA outstanding=2 running=0 completed=1 unpriced=0 pointSeconds=300 p50=2026-11-10T12:05:00.000Z p95=unavailable confidence=provisional lowerBound=false"
                + QualificationEtaTests.SequentialNote,
            "watch-qual window ended; re-arm",
        ]);
        QualificationEtaTests.TreeStamp(world.Files, root).ShouldBe(before, "timing root changed");
    }

    [Test]
    public void OmittedTimingRootStaysSilent()
    {
        var world = new World();
        var (root, live) = PrepareEta(world);
        world.Beat(0, hang: false);
        // Control: the same watcher prints the line when the root is passed, so silence below is not a missing feature.
        world.Run(world.Options(timingRoot: root, logDir: live)).Lines.Count(line => line.StartsWith("ETA ", StringComparison.Ordinal)).ShouldBe(1, "control eta lines");
        var (_, lines) = world.Run(world.Options(logDir: live));
        lines.Where(line => line.Contains("ETA", StringComparison.Ordinal)).ShouldBeEmpty("eta without a root");
        lines.Count(line => line.StartsWith("watch-qual window ended", StringComparison.Ordinal)).ShouldBe(1, "window line");
    }

    [Test]
    public void EtaErrorKeepsWatching()
    {
        var world = new World();
        world.Beat(0, hang: false);
        var (exit, lines) = world.Run(world.Options(timingRoot: world.Files.Path.Combine(world.Logs, "no-timing-root")));
        exit.ShouldBe(0);
        lines.ShouldBe(new[] { "ETA-ERROR timing-root-missing " + world.Files.Path.Combine(world.Logs, "no-timing-root"), "watch-qual window ended; re-arm" });
    }

    // StatusObjectHasNoEta: the status readers (RcQualificationStatus and its record reader, unit 7; they replaced
    // rc-qualification-status.ps1) and the heartbeat neither name the ETA command nor carry an eta field.
    [Test]
    public void StatusReadersDoNotReadEta()
    {
        foreach (var path in new[] { "scripts/lib/Antiphon.Nightly/RcQualificationStatus.cs", "scripts/lib/Antiphon.Nightly/RcQualificationRecords.cs",
                     "scripts/lib/Antiphon.Scripts/RcQualificationStatusCommand.cs", "scripts/lib/Antiphon.Nightly/QualificationHeartbeat.cs" })
        {
            var text = File.ReadAllText(Repo(path.Split('/')));
            text.Contains("qualification-eta", StringComparison.Ordinal).ShouldBeFalse(path + " reads the ETA");
            text.Contains("QualificationEta", StringComparison.Ordinal).ShouldBeFalse(path + " reads the ETA");
        }
        Regex.IsMatch(File.ReadAllText(Repo("scripts", "lib", "Antiphon.Nightly", "RcQualificationStatus.cs")), @"(?i)\[""eta""\]").ShouldBeFalse("the status object has an eta field");
        using var fixture = Nightly.NightlyFixture.Create("eta-status");
        var status = RcQualificationStatus.Observe(new RcQualificationStatusOptions
        {
            CandidateId = "rc-eta", RunId = "run-eta", StateRoot = fixture.PathOf("state"), CoordinationRoot = fixture.PathOf("coord"),
        }, fixture.Host(), new System.IO.Abstractions.FileSystem());
        status.ContainsKey("eta").ShouldBeFalse("the status object has an eta field");
        status["state"]!.AsObject().ContainsKey("eta").ShouldBeFalse("the status state has an eta field");
    }

    [Test]
    public void ReleaseGatesKeepsLastActivityRefusal()
    {
        var flat = Regex.Replace(File.ReadAllText(Repo("docs", "release-gates.md")), @"\s+", " ");
        const string refusal = "`lastActivityAt` is a recorded transition, **not a continuous heartbeat**; its age does not prove a hang or supply an ETA.";
        const string sentence = "The batch ETA is the one line from `scripts/antiphon watch-qual` when `--timing-root` is passed (`scripts/antiphon qualification-eta"
            + " --timing-root <dir>` prints it once). This status reader does not walk a timing root, and lastActivityAt does not supply an ETA.";
        flat.ShouldContain(refusal, customMessage: "lastActivityAt refusal is missing");
        flat.ShouldContain(sentence, customMessage: "watch-qual ETA sentence is missing");
        flat.ShouldContain(refusal + " " + sentence, customMessage: "watch-qual ETA sentence does not follow the refusal");
    }

    [Test]
    public void ReportsTimeoutAbortedAndErrorAsFailures()
    {
        foreach (var outcome in new[] { "Timeout", "Aborted", "Error" })
        {
            var world = new World();
            world.Beat(0, hang: false);
            world.WriteTrx(outcome + ".trx", Trx(outcome));
            world.Run(world.Options()).Lines.ShouldContain("FAILURES " + outcome + ".trx: 1 failed :: WindowsInputTests 1",
                "qualification reports " + outcome + " as a failure");
        }
        var passed = new World();
        passed.Beat(0, hang: false);
        passed.WriteTrx("green.trx", Trx("Passed"));
        var (_, lines) = passed.Run(passed.Options());
        lines.Where(line => line.StartsWith("FAILURES", StringComparison.Ordinal)).ShouldBeEmpty("a green TRX has no failure line");
        passed.StateLines().ShouldBe(new[] { passed.Files.Path.Combine(passed.Logs, "green.trx") }, "a green TRX is still recorded");
    }

    [Test]
    public void ReportsFailuresPartialTrxStaleAndHang()
    {
        var world = new World();
        world.WriteTrx("synthetic.trx", Trx(), ageSeconds: 60);
        world.WriteTrx("incomplete.trx", "<TestRun", ageSeconds: 30);
        var stamp = Start.AddMinutes(-10).ToString("o");
        world.Files.File.WriteAllText(world.Heartbeat, "{\"utc\":\"" + stamp + "\",\"runId\":\"synthetic\",\"supervisorPid\":1,\"trx\":1,\"hangSuspected\":true,\"idleMinutes\":10}");
        var (exit, lines) = world.Run(world.Options());
        exit.ShouldBe(0);
        lines.Length.ShouldBe(5, string.Join(" | ", lines));
        lines[0].ShouldBe("FAILURES synthetic.trx: 1 failed :: WindowsInputTests 1", "qualification reports failures");
        lines[1].ShouldStartWith("TRX-PARSE-ERROR incomplete.trx: ", customMessage: "qualification reports partial TRX");
        lines[2].ShouldBe("HANG-SUSPECTED heartbeat " + stamp + " runId=synthetic idleMinutes=10", "qualification reports suspected hang");
        lines[3].ShouldBe("HEARTBEAT-STALE " + stamp + " runId=synthetic supervisorPid=1 trx=1", "qualification reports stale heartbeat");
        lines[4].ShouldBe("watch-qual window ended; re-arm");
        world.StateLines().ShouldBe(new[] { world.Files.Path.Combine(world.Logs, "synthetic.trx") }, "only the complete TRX is recorded");
    }

    [Test]
    public void RearmDeduplicatesCompletedTrxAndRetriesPartial()
    {
        var world = new World();
        world.Beat(0, hang: false);
        world.WriteTrx("synthetic.trx", Trx(), ageSeconds: 60);
        world.WriteTrx("incomplete.trx", "<TestRun", ageSeconds: 30);
        world.Run(world.Options()).Lines.ShouldContain("FAILURES synthetic.trx: 1 failed :: WindowsInputTests 1");
        var (_, rearm) = world.Run(world.Options());
        rearm.Where(line => line.StartsWith("FAILURES synthetic.trx", StringComparison.Ordinal)).ShouldBeEmpty("re-arm reports a completed TRX again");
        rearm.Count(line => line.StartsWith("TRX-PARSE-ERROR incomplete.trx", StringComparison.Ordinal)).ShouldBe(1, "re-arm retries the partial TRX");
        world.WriteTrx("incomplete.trx", Trx(), ageSeconds: 1);
        var (_, repaired) = world.Run(world.Options());
        repaired.ShouldContain("FAILURES incomplete.trx: 1 failed :: WindowsInputTests 1", "reports repaired partial TRX on next poll");
        repaired.Where(line => line.StartsWith("TRX-PARSE-ERROR", StringComparison.Ordinal)).ShouldBeEmpty();
        world.StateLines().ShouldBe(new[] { world.Files.Path.Combine(world.Logs, "synthetic.trx"), world.Files.Path.Combine(world.Logs, "incomplete.trx") });
    }

    [Test]
    public void ObservesCompletionWithoutWritingHeartbeat()
    {
        var world = new World();
        world.Beat(10, hang: true);
        world.WriteTrx("synthetic.trx", Trx());
        world.Files.File.WriteAllText(world.Files.Path.Combine(world.Logs, "summary.json"), "{}");
        string Others() => string.Join("\n", world.Files.AllFiles.Where(path => path != world.State).OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => path + "=" + Convert.ToHexString(world.Files.File.ReadAllBytes(path)) + ":" + world.Files.File.GetLastWriteTimeUtc(path).Ticks));
        var before = Others();
        var (exit, lines) = world.Run(world.Options(once: false, maxMinutes: 5));
        exit.ShouldBe(0);
        lines.ShouldBe(new[] { "FAILURES synthetic.trx: 1 failed :: WindowsInputTests 1", "RUN-ENDED summary.json present in " + world.Logs },
            "completion ends the watch before the heartbeat is read and without the window line");
        world.Sleeps.ShouldBeEmpty("completion does not wait for the next poll");
        Others().ShouldBe(before, "only the state file is written");
    }

    [Test]
    public void AcceptsRepositoryObservedAtUtcHeartbeat()
    {
        var world = new World();
        world.Files.File.WriteAllText(world.Heartbeat, "{\"observedAtUtc\":\"" + Start.ToString("o") + "\",\"hangSuspected\":false}");
        var (_, lines) = world.Run(world.Options());
        lines.ShouldBe(new[] { "watch-qual window ended; re-arm" }, "qualification accepts repository observedAtUtc heartbeat");
    }

    [Test]
    public void ClampsSleepToRemainingWindow()
    {
        var world = new World();
        world.Beat(0, hang: false);
        var (_, lines) = world.Run(world.Options(once: false, maxMinutes: 1, pollSeconds: 300));
        world.Sleeps.ToArray().ShouldBe(new[] { TimeSpan.FromMinutes(1) }, "watch-qual clamps sleep to remaining window");
        lines.Last().ShouldBe("watch-qual window ended; re-arm");

        var polls = new World();
        polls.Beat(0, hang: false);
        polls.Run(polls.Options(once: false, maxMinutes: 1, pollSeconds: 25));
        polls.Sleeps.ToArray().ShouldBe(new[] { TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(10) }, "polls every PollSeconds, the last sleep clamped");
    }

    [Test]
    public void HeartbeatAlertsReemitAfterRecovery()
    {
        var world = new World();
        world.Beat(10, hang: true);
        world.OnSleep = number =>
        {
            if (number == 2) world.Beat(0, hang: false);
            else if (number == 3) world.Beat(10, hang: true);
        };
        var (_, lines) = world.Run(world.Options(once: false, maxMinutes: 5));
        world.Sleeps.Count.ShouldBe(5, "five polls in a five-minute window");
        lines.Count(line => line.StartsWith("HEARTBEAT-STALE ", StringComparison.Ordinal)).ShouldBe(2, string.Join(" | ", lines));
        lines.Count(line => line.StartsWith("HANG-SUSPECTED ", StringComparison.Ordinal)).ShouldBe(2, string.Join(" | ", lines));
    }

    [Test]
    public void HeartbeatIssuesPrintOncePerChange()
    {
        var world = new World();
        var missingLogs = world.Files.Path.Combine(world.Logs, "not-yet");
        world.OnSleep = number =>
        {
            if (number == 2) world.Files.File.WriteAllText(world.Heartbeat, "{not json");
            else if (number == 4) world.Beat(0, hang: false);
            else if (number == 5) world.Files.File.Delete(world.Heartbeat);
        };
        var (_, lines) = world.Run(world.Options(once: false, maxMinutes: 6, logDir: missingLogs));
        lines.Count(line => line == "LOG-DIR-MISSING " + missingLogs).ShouldBe(6, "every poll names a missing log directory");
        lines.Count(line => line == "HEARTBEAT-MISSING " + world.Heartbeat).ShouldBe(2, "missing once, and again after a good read");
        lines.Count(line => line.StartsWith("HEARTBEAT-ERROR ", StringComparison.Ordinal)).ShouldBe(1, "the same error once");
    }

    [Test]
    public void YoungTrxWaitsForMinFileAge()
    {
        var world = new World();
        world.Beat(0, hang: false);
        world.WriteTrx("young.trx", Trx(), ageSeconds: 2);
        var firstPoll = "";
        world.OnSleep = number => { if (number == 1) firstPoll = world.Out.ToString(); };
        var (_, lines) = world.Run(world.Options(once: false, maxMinutes: 2, minFileAgeSeconds: 5));
        firstPoll.ShouldNotContain("FAILURES", customMessage: "a TRX younger than the minimum age waits");
        lines.Count(line => line == "FAILURES young.trx: 1 failed :: WindowsInputTests 1").ShouldBe(1, "the next poll reports it once");
    }

    [Test]
    public void OptionsAndUnreadableStateFile()
    {
        var options = WatchQualOptions.Parse(["--log-dir", "logs", "--state-file", "seen.txt", "--heartbeat", "beat.json"]);
        (options.PollSeconds, options.MaxMinutes, options.MinFileAgeSeconds, options.HeartbeatStaleMinutes, options.TimingRoot, options.Once)
            .ShouldBe((60, 28, 5, 5, "", false));
        Should.Throw<NightlyUsageException>(() => WatchQualOptions.Parse(["--log-dir", "logs", "--state-file", "seen.txt"])).Message.ShouldBe("missing --heartbeat");
        foreach (var (flag, value) in new[] { ("--poll-seconds", "0"), ("--poll-seconds", "301"), ("--max-minutes", "30"), ("--min-file-age-seconds", "-1"),
                     ("--min-file-age-seconds", "301"), ("--heartbeat-stale-minutes", "0"), ("--heartbeat-stale-minutes", "61") })
            Should.Throw<NightlyUsageException>(() => WatchQualOptions.Parse(["--log-dir", "l", "--state-file", "s", "--heartbeat", "h", flag, value]))
                .Message.ShouldStartWith(flag + " expects ");

        var world = new World();
        // Another process holds the state file without read sharing.
        world.Files.AddFile(world.State, new MockFileData("seen\n") { AllowedFileShare = FileShare.None });
        var (exit, lines) = world.Run(world.Options());
        exit.ShouldBe(1, "a state file that cannot be read stops the watch");
        lines.ShouldBeEmpty();
        Lines(world.Error).ShouldHaveSingleItem().ShouldStartWith("watch-qual: state-file-unreadable ");
    }

    // The helpers' ASCII rule, for the ported sources; and no PowerShell twin comes back.
    [Test]
    public void PortedSourcesAreAsciiAndHaveNoTwin()
    {
        foreach (var path in new[] { "scripts/lib/Antiphon.Nightly/QualificationEta.cs", "scripts/lib/Antiphon.Nightly/WatchQual.cs",
                     "scripts/lib/Antiphon.Scripts/QualificationEtaCommand.cs", "scripts/lib/Antiphon.Scripts/WatchQualCommand.cs" })
            File.ReadAllBytes(Repo(path.Split('/'))).Count(b => b > 127).ShouldBe(0, path + " is ASCII-only");
        foreach (var path in new[] { "scripts/qualification-eta.ps1", "scripts/orchestration/watch-qual.ps1" })
            File.Exists(Repo(path.Split('/'))).ShouldBeFalse(path + " is ported to C#");
    }

    public class ReadIntercept : System.Reflection.DispatchProxy
    {
        public object Target { get; set; } = null!;
        public Func<string, object?[]?, object?, object?> After { get; set; } = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(Target, args); }
            catch (System.Reflection.TargetInvocationException error) when (error.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerException);
                throw;
            }
            return After(method!.Name, args, result);
        }
    }
}
