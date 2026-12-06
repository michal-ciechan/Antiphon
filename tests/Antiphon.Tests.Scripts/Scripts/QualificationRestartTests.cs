using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 6ea4dc38: scripts/antiphon qualification-plan-restart, the restart planner of a continuous rc run. When master moves
/// past a live run's pin, the run stops after its chunk and a recut runs only the failed chunks (first), the unrun chunks and
/// the passed chunks the old..new range impacts; a passed chunk the range does not impact is skipped and carried (with the
/// SHA it passed at) into the next restart. A new SHA that does not descend from the old one refuses. The Impact executor
/// reads the restart selection through RcImpactSelection: it runs every chunk of a selected suite except the skipped ones,
/// matched by class so a re-planned chunk id cannot skip work. Each world is a small git repository (A, B, D on master; C
/// branched from A) and hand-built stopped runs (a plan file, owner.json and one TRX per chunk that ran). The exporter uses the
/// process-wide history link cache, so the class shares the stopped-seed tests' parallel key.
/// </summary>
[Category("Integration")]
[NotInParallel("nightly-history-statics")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class QualificationRestartTests
{
    [Test]
    public void C6EA_Failed_chunks_come_first_and_are_always_included()
    {
        using var world = new World();
        var run = world.StoppedRun("run1", world.A, Standard);
        var plan = world.Plan(run, world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var runList = plan.Restart("run");
        runList[0]!["chunk"]!.GetValue<string>().ShouldBe("g-fail");
        runList[0]!["why"]!.GetValue<string>().ShouldBe("failed");
        plan.Out.ShouldContain("failed=1 unrun=1 impacted-passed=1 skipped-passed=1");
        // The prior-failures seed is the stopped run's export, its digest printed for -PriorFailuresDigest.
        var seed = Path.Combine(plan.Directory, QualificationRestart.SeedFile);
        plan.Out.ShouldContain("PRIOR-FAILURES " + seed + " SHA256 " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(seed))));
    }

    [Test]
    public void C6EA_Unrun_chunks_are_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted());

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldBe(["g-fail", "g-never"]);
        plan.Restart("run")[1]!["why"]!.GetValue<string>().ShouldBe("unrun");
    }

    [Test]
    public void C6EA_A_passed_chunk_whose_classes_the_range_impacts_is_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Antiphon.Tests.Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var hit = plan.Restart("run").Single(row => Id(row) == "g-hit");
        hit!["why"]!.GetValue<string>().ShouldBe("impacted");
        plan.Restart("skip").Select(Id).ShouldNotContain("g-hit");
    }

    [Test]
    public void C6EA_A_passed_chunk_the_range_does_not_impact_is_excluded_and_carried_with_its_pass_sha()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldNotContain("g-cold");
        plan.Restart("skip").Select(Id).ShouldBe(["g-cold"]);
        var carry = plan.Carry();
        carry["sha"]!.GetValue<string>().ShouldBe(world.B);
        var cold = carry["chunks"]!.AsArray().Single();
        (cold!["suite"]!.GetValue<string>(), Id(cold), cold["passedSha"]!.GetValue<string>()).ShouldBe(("antiphon", "g-cold", world.A));
    }

    [Test]
    public void C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded()
    {
        using var world = new World();
        var first = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        first.Code.ShouldBe(0, first.Err);
        var carryPath = Path.Combine(first.Directory, QualificationRestart.CarryFile);
        // The recut at B ran everything but g-cold (skipped), and everything it ran passed.
        var second = world.StoppedRun("run2", world.B, ("g-fail", "Fx.RedTests", "Passed"), ("g-hit", "Fx.HitTests", "Passed"),
            ("g-cold", "Fx.ColdTests", null), ("g-never", "Fx.NeverTests", "Passed"));

        var chained = world.Plan(second, world.B, world.D, world.Impacted(), carryPath);
        chained.Code.ShouldBe(0, chained.Err);
        chained.Restart("run").Count.ShouldBe(0);
        var passedAt = chained.Carry()["chunks"]!.AsArray().ToDictionary(Id, row => row!["passedSha"]!.GetValue<string>());
        passedAt.ShouldBe(new Dictionary<string, string> { ["g-fail"] = world.B, ["g-hit"] = world.B, ["g-cold"] = world.A, ["g-never"] = world.B });

        // A later change that impacts the carried chunk runs it again.
        var impacted = world.Plan(second, world.B, world.D, world.Impacted("Fx.ColdTests"), carryPath);
        impacted.Code.ShouldBe(0, impacted.Err);
        impacted.Restart("run").Select(Id).ShouldBe(["g-cold"]);
    }

    [Test]
    public void C6EA_A_new_sha_that_does_not_descend_from_the_old_sha_refuses()
    {
        using var world = new World();
        var run = world.StoppedRun("run2", world.B, Standard);
        var plan = world.Plan(run, world.B, world.C, world.Impacted());

        plan.Code.ShouldBe(1);
        plan.Err.ShouldContain("restart-not-descendant");
        File.Exists(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();

        // A directory that holds no stopped run refuses too.
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "runs", "empty")).FullName;
        var unknown = world.Plan(empty, world.B, world.D, world.Impacted());
        unknown.Code.ShouldBe(1);
        unknown.Err.ShouldContain("restart-stopped-run-unrecognised");
    }

    [Test]
    public void C6EA_The_Impact_executor_runs_every_chunk_but_the_skipped_ones_matched_by_class()
    {
        using var world = new World();
        var restart = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        restart.Code.ShouldBe(0, restart.Err);

        var plan = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(restart.Directory, QualificationRestart.SelectionFile)));
        object Chunk(string id, params string[] classes) => PsValue.Record(("id", id), ("classes", classes.Cast<object>().ToArray()));
        // The recut's plan: the stopped run's chunks, a new class, g-cold re-planned under another id, and a chunk mixing a
        // skipped class with an unrun one.
        object[] chunks =
        [
            Chunk("g-fail", "Fx.RedTests"), Chunk("g-hit", "Fx.HitTests"), Chunk("g-cold", "Fx.ColdTests"), Chunk("g-never", "Fx.NeverTests"),
            Chunk("g-new", "Fx.BrandNewTests"), Chunk("g-moved", "Antiphon.Tests.Fx.ColdTests"), Chunk("g-mixed", "Fx.ColdTests", "Fx.NeverTests"),
        ];
        var kept = RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", chunks, new HashSet<string>(), "antiphon");
        kept.Select(chunk => PsValue.Str(PsValue.Prop(chunk, "id"))).ShouldBe(["g-fail", "g-hit", "g-never", "g-new", "g-mixed"]);
        // Another suite's chunk of the same class is not skipped; a prior failure always runs.
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.SessionRunner.Tests", [Chunk("g-cold", "Fx.ColdTests")], new HashSet<string>(), "session-runner").Length.ShouldBe(1);
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", [Chunk("g-cold", "Fx.ColdTests")], new HashSet<string> { "g-cold" }, "antiphon").Length.ShouldBe(1);
    }

    [Test]
    [Arguments("timeout", "failed")]
    [Arguments("timing-only", "failed")]
    [Arguments("summary-only", "failed")]
    [Arguments("conflicting-timing-key", "unrun")]
    [Arguments("conflicting-primary-with-bound-timeout", "failed")]
    [Arguments("different-chunk-timeout", "skip")]
    [Arguments("later-pass", "skip")]
    [Arguments("fail-then-unrelated-pass", "skip")]
    [Arguments("normal-pass", "skip")]
    [Arguments("seed-replay", "failed")]
    [Arguments("sibling-timing-only", "failed")]
    [Arguments("conflicting-completed-timing", "unrun")]
    [Arguments("summary-closure-after-suites", "failed")]
    [Arguments("torn-summary-header", "failed")]
    public void C2301_Restart_uses_terminal_chunk_evidence(string scenario, string expected)
    {
        using var world = new World();
        var conflictingPrimary = scenario is "conflicting-timing-key" or "conflicting-primary-with-bound-timeout";
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var row = NightlyChunkWorld.Rows.Single();
        var node = NightlyChunkWorld.Nodes.Single();
        var otherRow = new NightlyTrxRow("uid-2", "Ns.OtherClass", "OtherMethod", "Failed");
        var otherNode = new NightlyTestNode("uid-2", "OtherClass", "OtherMethod", "Ns");
        var timedOut = false;
        var failedTest = false;
        var otherTest = false;
        using var writer = new NightlyChunkWorld(launch =>
        {
            var host = otherTest
                ? FakeTestHost.NativePass([otherRow with { Outcome = failedTest ? "Failed" : "Passed" }], [otherNode])
                : FakeTestHost.NativePass([row], [node]);
            var result = host(launch);
            var args = launch.Arguments.ToList();
            var trx = Path.Combine(args[args.IndexOf("--results-directory") + 1], args[args.IndexOf("--report-trx-filename") + 1]);
            var xml = XDocument.Load(trx);
            var began = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(2));
            xml.Root!.AddFirst(new XElement("Times", new XAttribute("start", began.ToString("o")), new XAttribute("finish", clock.GetUtcNow().ToString("o"))),
                new XElement("ResultSummary", new XAttribute("outcome", failedTest ? "Failed" : "Completed"),
                    new XElement("Counters", new XAttribute("total", 1), new XAttribute("executed", 1),
                        new XAttribute("failed", failedTest ? 1 : 0), new XAttribute("passed", failedTest ? 0 : 1), new XAttribute("notExecuted", 0))));
            xml.Save(trx);
            clock.Advance(TimeSpan.FromSeconds(1));
            if (timedOut)
            {
                result = new NightlyLaunchResult
                {
                    ExitCode = 1, TimedOut = true, Pid = 7, ChildrenExited = true, LogText = result.LogText,
                    Owner = new NativeProcessResult { ExitCode = 1, TimedOut = true, Pid = 7, CompletedButHung = true, ChildrenExited = true },
                };
            }
            return result;
        });
        var context = writer.Context();
        if (scenario == "sibling-timing-only") context.InvocationId = "abcdef21";
        var started = clock.GetUtcNow();
        var timingRoot = writer.Fixture.PathOf("timing-" + context.InvocationId);
        var scope = new TestPhasePublicationScope { QualificationTimingRoot = timingRoot };
        context.Host = writer.Fixture.Host(launcher: writer.Launcher, clock: clock);
        context.Sha = world.A;
        context.TimingRoot = timingRoot;
        context.PhaseTimingDirectory = timingRoot;
        var manifestStates = new List<bool>();
        context.PublishObservation = o =>
        {
            TestPhaseManifests.WriteExecuted(o.Verdict, o.LogRoot, o.TrxPath, o.Suite, o.Chunk, o.RunId, o.Attempt, o.HostWallSeconds, null, scope).ShouldBeTrue();
            manifestStates.Add(PsValue.IsTrue(PsValue.Prop(o.Verdict, "testsPassed")));
        };
        const string target = "g-target";
        const string other = "g-other";
        var targetChunk = NightlyChunkWorld.Chunk(target, row.ClassName);
        var otherChunk = NightlyChunkWorld.Chunk(other, otherRow.ClassName);
        var groups = new List<object> { targetChunk };
        var nodes = new List<NightlyTestNode> { node };
        if (scenario is "different-chunk-timeout" or "fail-then-unrelated-pass")
        {
            groups.Add(otherChunk);
            nodes.Add(otherNode);
        }
        TestPhaseManifests.WritePlanned(new TestPhasePlannedRequest
        {
            LogRoot = writer.LogRoot, Suite = "antiphon", RunId = context.InvocationId, Attempt = context.Attempt,
            SourceDigest = context.Sha, DiscoveryNodes = nodes.ToArray(), Groups = groups.ToArray(),
        }, conflictingPrimary || scenario is "timing-only" or "conflicting-completed-timing" or "torn-summary-header"
            ? new TestPhasePublicationScope { QualificationTimingRoot = writer.LogRoot }
            : scope);
        File.WriteAllText(writer.LogPath("owner.json"), new JsonObject
        {
            ["runId"] = context.InvocationId, ["candidateId"] = "rc-fixture", ["sha"] = world.A, ["startedAt"] = started.ToString("o"),
        }.ToJsonString());

        var results = new List<object>();
        void Run(PlainObject chunk, bool timeout = false, bool failed = false)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            timedOut = timeout;
            failedTest = failed;
            otherTest = PsValue.Str(PsValue.Prop(chunk, "id")) == other;
            var outcome = NightlyChunkRunner.Run(context, writer.Suite(), chunk);
            outcome.Error.ShouldBeNull();
            PsValue.Str(outcome.Row["result"]).ShouldBe(timeout || failed ? "FAIL" : "pass");
            results.Add(outcome.Row);
            context.TestsPassed = outcome.TestsPassed;
        }
        void CloseSummary()
        {
            var completed = clock.GetUtcNow().UtcDateTime;
            var summary = new OrderedDictionary
            {
                ["startedAt"] = started.ToString("o"), ["completedAt"] = completed.ToString("o"),
                ["runId"] = context.InvocationId, ["sha"] = world.A, ["timingRoot"] = timingRoot, ["suites"] = results.ToArray(),
            };
            NightlyRunSummary.Write(summary, results.ToArray(), null, world.A, completed, writer.LogPath("summary.json"), writer.LogRoot, timingRoot, null);
        }

        if (scenario == "fail-then-unrelated-pass") Run(otherChunk, failed: true);
        Run(targetChunk, timeout: conflictingPrimary || scenario is "timeout" or "timing-only" or "summary-only" or "later-pass"
            or "seed-replay" or "sibling-timing-only" or "summary-closure-after-suites" or "torn-summary-header");
        if (scenario == "different-chunk-timeout") Run(otherChunk, timeout: true);
        if (scenario == "fail-then-unrelated-pass") manifestStates.ShouldBe([true, false]);
        if (timedOut)
        {
            var timing = writer.Timing("antiphon", scenario == "different-chunk-timeout" ? other : target);
            NightlyChunkWorld.Field(timing, "lastPhase").ShouldBe("timeout");
            NightlyChunkWorld.Field(timing, "why").ShouldBe("completed-but-hung");
            timing.TryGetProperty("attempt", out _).ShouldBeFalse();
        }
        if (!conflictingPrimary && scenario is not ("timing-only" or "sibling-timing-only" or "conflicting-completed-timing")) CloseSummary();
        var timingName = "antiphon-g-target.timing.json";
        if (scenario is "summary-only" or "summary-closure-after-suites" or "sibling-timing-only")
        {
            File.Delete(writer.LogPath(timingName));
            var sibling = Path.Combine(timingRoot, timingName);
            if (scenario == "sibling-timing-only") File.Exists(sibling).ShouldBeTrue();
            else File.Delete(sibling);
        }
        if (scenario == "summary-closure-after-suites")
        {
            var path = writer.LogPath("summary.json");
            var summary = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            summary.Remove("completedAt", out var completedAt).ShouldBeTrue();
            summary.Add("completedAt", completedAt);
            File.WriteAllText(path, summary.ToJsonString());
        }
        if (scenario == "torn-summary-header") File.WriteAllText(writer.LogPath("summary.json"), "{\"startedAt\":\"2026-12");
        if (conflictingPrimary)
        {
            Run(otherChunk, timeout: true);
            File.Move(writer.LogPath("antiphon-g-other.timing.json"), writer.LogPath("antiphon-g-target.timing.json"), overwrite: true);
            File.Delete(writer.LogPath("antiphon-g-other.trx"));
            if (scenario == "conflicting-timing-key")
            {
                var attributable = Path.Combine(timingRoot, timingName);
                File.Exists(attributable).ShouldBeTrue();
                File.Delete(attributable);
            }
        }
        if (scenario == "later-pass")
        {
            Run(targetChunk);
            CloseSummary();
        }

        string? carry = null;
        if (scenario == "conflicting-completed-timing")
        {
            Run(otherChunk);
            File.Move(writer.LogPath("antiphon-g-other.timing.json"), writer.LogPath(timingName), overwrite: true);
            File.Delete(writer.LogPath("antiphon-g-other.trx"));
            var previous = world.StoppedRun("previous", world.A, (target, row.ClassName, "Passed"));
            var previousPlan = world.Plan(previous, world.A, world.A, world.Impacted());
            previousPlan.Code.ShouldBe(0, previousPlan.Err);
            carry = Path.Combine(previousPlan.Directory, QualificationRestart.CarryFile);
            previousPlan.Carry()["chunks"]!.AsArray().Select(Id).ShouldBe([target]);
        }

        var impact = world.Impacted();
        var runDirectory = writer.LogRoot;
        if (scenario == "sibling-timing-only")
        {
            runDirectory = writer.Fixture.PathOf("logs-abcdef21");
            Directory.Move(writer.LogRoot, runDirectory);
        }
        int AssertSelection(PlanResult plan)
        {
            plan.Code.ShouldBe(0, plan.Err);
            var selection = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)));
            var executions = RcImpactSelection.SelectChunks(selection, "tests/Antiphon.Tests", [targetChunk], new HashSet<string>(), "antiphon").Length;
            var decision = plan.Restart("run").SingleOrDefault(r => Id(r) == target)?["why"]?.GetValue<string>() ?? "skip";
            (decision, executions).ShouldBe((expected, expected == "skip" ? 0 : 1), plan.Out + $"Impact selected {executions} executions for antiphon/{target}");
            if (scenario is "conflicting-timing-key" or "conflicting-completed-timing")
                plan.Out.ShouldContain("UNRUN antiphon/g-target reason=terminal-timing-identity");
            return executions;
        }
        var directoryExecutions = AssertSelection(world.Plan(runDirectory, world.A, world.B, impact, carry, compiled: true));
        if (carry != null) AssertSelection(world.Plan(runDirectory, world.A, world.B, impact, compiled: true));
        if (scenario is "seed-replay" or "sibling-timing-only" or "conflicting-completed-timing" or "summary-closure-after-suites" or "torn-summary-header")
        {
            var seed = Path.Combine(world.Root, "exported-seed.json");
            StoppedSeedFiles.Export(runDirectory, seed, "", "", "", "");
            AssertSelection(world.Plan(null, world.A, world.B, impact, carry, compiled: true, seed: seed)).ShouldBe(directoryExecutions);
            AssertSelection(world.Plan(runDirectory, world.A, world.B, impact, carry, compiled: true, seed: seed)).ShouldBe(directoryExecutions);
            if (scenario == "seed-replay")
            {
                // Retain the original green TRX and plan while restoring neither terminal timing copy nor summary.
                File.Delete(writer.LogPath(timingName));
                File.Delete(Path.Combine(timingRoot, timingName));
                File.Delete(writer.LogPath("summary.json"));
                AssertSelection(world.Plan(runDirectory, world.A, world.B, impact, compiled: true, seed: seed)).ShouldBe(1);
            }
        }
        if (scenario == "torn-summary-header")
        {
            File.WriteAllText(writer.LogPath("summary.json"), "{\"runId\":\"foreign-run\",\"startedAt\":\"2026-12");
            var conflict = world.Plan(runDirectory, world.A, world.B, impact, compiled: true);
            conflict.Code.ShouldBe(1);
            conflict.Err.ShouldContain("seed-summary-run-mismatch");
            File.Exists(Path.Combine(conflict.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();
        }
    }

    [Test]
    [Arguments("foreign-seed", "refused")]
    [Arguments("partial-restore", "failed")]
    [Arguments("two-timing-copies", "failed")]
    [Arguments("ambiguous-summary", "unrun,unrun")]
    [Arguments("torn-foreign-summary", "refused")]
    public void C2301_Round_three_reconciles_all_restart_evidence(string scenario, string expected)
    {
        using var world = new World();
        const string target = "g-target";
        const string cls = "Fx.TargetTests";
        const string runId = "abcdef21";
        const string timeout =
            """{"suite":"antiphon","chunk":"g-target","lastPhase":"timeout","lastPhaseUtc":"2026-12-06T06:01:00Z"}""";
        var run = world.StoppedRun(runId, world.A, (target, cls, "Passed"));
        var primary = Path.Combine(run, "antiphon-g-target.timing.json");
        var summary = Path.Combine(run, "summary.json");
        var impact = world.Impacted();

        string Decision(string? seed = null)
        {
            var plan = world.Plan(run, world.A, world.B, impact, compiled: true, seed: seed);
            if (plan.Code != 0)
            {
                plan.Code.ShouldBe(1, plan.Err);
                plan.Err.ShouldContain("run-mismatch");
                (Directory.Exists(plan.Directory) && Directory.EnumerateFileSystemEntries(plan.Directory).Any()).ShouldBeFalse();
                return "refused";
            }
            var selection = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)));
            var executions = RcImpactSelection.SelectChunks(selection, "tests/Antiphon.Tests",
                [NightlyChunkWorld.Chunk(target, cls)], new HashSet<string>(), "antiphon").Length;
            var decision = plan.Restart("run").SingleOrDefault(row => Id(row) == target)?["why"]?.GetValue<string>() ?? "skip";
            executions.ShouldBe(decision == "skip" ? 0 : 1, plan.Out);
            return decision == "skip" ? $"skip (Impact selected {executions})" : decision;
        }

        string result;
        switch (scenario)
        {
            case "foreign-seed":
            case "two-timing-copies":
                var sibling = Directory.CreateDirectory(Path.Combine(world.Root, "runs", "timing-" + runId)).FullName;
                File.Move(Path.Combine(run, "groups-planned-antiphon.json"), Path.Combine(sibling, "groups-planned-antiphon.json"));
                var namedRun = Path.Combine(world.Root, "runs", "logs-" + runId);
                Directory.Move(run, namedRun);
                run = namedRun;
                File.WriteAllText(Path.Combine(sibling, Path.GetFileName(primary)), timeout);
                if (scenario == "two-timing-copies")
                {
                    File.WriteAllText(Path.Combine(run, Path.GetFileName(primary)),
                        """{"suite":"antiphon","chunk":"g-target","lastPhase":"running","lastPhaseUtc":"2026-12-06T06:00:00Z"}""");
                    result = Decision();
                }
                else
                {
                    var foreign = world.StoppedRun("babecafe", world.A, (target, cls, "Passed"));
                    File.Delete(Path.Combine(run, "owner.json"));
                    Decision().ShouldBe("failed");
                    var seed = Path.Combine(world.Root, "foreign.json");
                    StoppedSeedFiles.Export(foreign, seed, "", "", "", "");
                    var foreignTiming = Directory.CreateDirectory(Path.Combine(world.Root, "runs", "timing-babecafe")).FullName;
                    File.Move(Path.Combine(foreign, "groups-planned-antiphon.json"), Path.Combine(foreignTiming, "groups-planned-antiphon.json"));
                    result = Decision(seed);
                }
                break;
            case "partial-restore":
                File.WriteAllText(primary, timeout);
                var prior = Path.Combine(world.Root, "prior.json");
                StoppedSeedFiles.Export(run, prior, "", "", "", "");
                var replay = world.Plan(null, world.A, world.B, impact, compiled: true, seed: prior);
                replay.Code.ShouldBe(0, replay.Err);
                replay.Restart("run").Single()!["why"]!.GetValue<string>().ShouldBe("failed");
                File.Delete(primary);
                result = Decision(prior);
                break;
            case "ambiguous-summary":
                const string header = """{"startedAt":"2026-12-06T05:00:00Z",""";
                const string body = """
                    "runId":"abcdef21","suites":[{"id":"antiphon","chunk":"g-target","result":"FAIL"}],"completedAt":"2026-12-06T06:02:00Z",
                    """;
                File.WriteAllText(summary, header + header[1..] + body + "\"note\":\"ok\"}");
                var duplicate = Decision();
                File.WriteAllBytes(summary, [.. System.Text.Encoding.UTF8.GetBytes(header + body + "\"note\":\""), 0xff, (byte)'"', (byte)'}']);
                result = duplicate + "," + Decision();
                break;
            default:
                File.WriteAllText(summary, """{"startedAt":"2026-12-06T05:00:00Z","suites":[],"runId":"babecafe","trail":""");
                result = Decision();
                break;
        }
        result.ShouldBe(expected);
    }

    [Test]
    public void C2301_Evidence_reduction_covers_every_source_status_combination()
    {
        var pivot = DateTimeOffset.Parse("2026-12-06T06:00:00Z", CultureInfo.InvariantCulture);
        var observations = new (string Name, RestartObservation Value, bool Failure, bool Withholds, bool Foreign)[]
        {
            ("absent", default, false, false, false),
            ("ok-green", new(RestartEvidenceStatus.Passed, "same", StartedAt: pivot.AddMinutes(-2), EndedAt: pivot.AddMinutes(-1)), false, false, false),
            ("ok-failed", new(RestartEvidenceStatus.Failed, "same", EndedAt: pivot), true, false, false),
            ("timeout-later", new(RestartEvidenceStatus.Failed, "same", EndedAt: pivot.AddMinutes(1)), true, false, false),
            ("running-older", new(RestartEvidenceStatus.Running, "same", StartedAt: pivot.AddMinutes(-3)), false, false, false),
            ("torn", new(RestartEvidenceStatus.Torn, "same"), false, false, false),
            ("unreadable", new(RestartEvidenceStatus.Unreadable), false, true, false),
            ("ambiguous", new(RestartEvidenceStatus.Ambiguous), false, true, false),
            ("foreign-id", new(RestartEvidenceStatus.Passed, "foreign"), false, false, true),
        };

        var count = 0;
        foreach (var trx in observations)
        foreach (var primary in observations)
        foreach (var sibling in observations)
        foreach (var summary in observations)
        foreach (var seed in observations)
        {
            var expected = trx.Foreign || primary.Foreign || sibling.Foreign || summary.Foreign || seed.Foreign ? RestartDecisionKind.Refused
                : trx.Failure || primary.Failure || sibling.Failure || summary.Failure || seed.Failure ? RestartDecisionKind.Failed
                : trx.Withholds || primary.Withholds || sibling.Withholds || summary.Withholds || seed.Withholds ? RestartDecisionKind.Unrun
                : trx.Name == "ok-green" || seed.Name == "ok-green" ? RestartDecisionKind.Passed : RestartDecisionKind.Unrun;
            var evidence = new ChunkEvidence("same", trx.Value, primary.Value, sibling.Value, summary.Value, seed.Value);
            var actual = evidence.Reduce().Kind;
            if (actual != expected)
                actual.ShouldBe(expected, $"TRX={trx.Name}, primary={primary.Name}, sibling={sibling.Name}, summary={summary.Name}, seed={seed.Name}");
            count++;
        }
        count.ShouldBe(59049);

        var failure = new RestartObservation(RestartEvidenceStatus.Failed, "same", EndedAt: pivot);
        var trxPass = new RestartObservation(RestartEvidenceStatus.Passed, "same", StartedAt: pivot.AddMinutes(2), EndedAt: pivot.AddMinutes(3));
        var timingPass = trxPass with { StartedAt = pivot.AddMinutes(1), EndedAt = pivot.AddMinutes(4) };
        var closedPass = new RestartObservation(RestartEvidenceStatus.Passed, "same", EndedAt: pivot.AddMinutes(5));
        var recovered = new ChunkEvidence("same", trxPass, timingPass, failure, closedPass, failure);
        recovered.Reduce().Kind.ShouldBe(RestartDecisionKind.Passed);
        (recovered with { PrimaryTiming = default }).Reduce().Kind.ShouldBe(RestartDecisionKind.Failed);
        (recovered with { Summary = default }).Reduce().Kind.ShouldBe(RestartDecisionKind.Failed);
        (recovered with { Summary = closedPass with { EndedAt = pivot } }).Reduce().Kind.ShouldBe(RestartDecisionKind.Failed);
        (recovered with { Trx = trxPass with { StartedAt = pivot } }).Reduce().Kind.ShouldBe(RestartDecisionKind.Failed);

        var badStamp = RestartEvidenceJson.Read("""{"suites":[],"completedAt":"garbled"}"""u8, summary: true);
        badStamp.Status.ShouldBe(RestartEvidenceStatus.Ambiguous);
        (recovered with { Summary = new RestartObservation(badStamp.Status), SiblingTiming = default, Seed = default })
            .Reduce().Kind.ShouldBe(RestartDecisionKind.Unrun);
    }

    // g-fail failed, g-hit and g-cold passed, g-never never started.
    private static readonly (string Chunk, string Class, string? Outcome)[] Standard =
    [
        ("g-fail", "Fx.RedTests", "Failed"), ("g-hit", "Fx.HitTests", "Passed"), ("g-cold", "Fx.ColdTests", "Passed"), ("g-never", "Fx.NeverTests", null),
    ];

    private static string Id(JsonNode? row) => row!["chunk"]!.GetValue<string>();

    private sealed record PlanResult(int Code, string Out, string Err, string Directory)
    {
        public JsonArray Restart(string list) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.SelectionFile)))!["restart"]![list]!.AsArray();

        public JsonObject Carry() => JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.CarryFile)))!.AsObject();
    }

    private sealed class World : IDisposable
    {
        private readonly DateTime now = DateTime.UtcNow;

        public World()
        {
            Root = Path.Combine(Path.GetTempPath(), "qr-" + Guid.NewGuid().ToString("N"));
            Repo = Directory.CreateDirectory(Path.Combine(Root, "repo")).FullName;
            Git("init", "-q", "-b", "main");
            A = Commit("a");
            B = Commit("b");
            D = Commit("d");
            Git("checkout", "-q", "-b", "side", A);
            C = Commit("c");
        }

        public string Root { get; }

        public string Repo { get; }

        public string A { get; }

        public string B { get; }

        public string C { get; }

        public string D { get; }

        /// <summary>A stopped run of the antiphon suite pinned at sha: one chunk per row, a TRX when the chunk ran (Outcome).</summary>
        public string StoppedRun(string name, string sha, params (string Chunk, string Class, string? Outcome)[] chunks)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, "runs", name)).FullName;
            var started = now.AddHours(-2);
            var groups = new JsonArray(chunks.Select(c => (JsonNode)new JsonObject
            {
                ["chunk"] = c.Chunk, ["classes"] = new JsonArray(c.Class), ["plannedTestIds"] = new JsonArray(c.Chunk),
            }).ToArray());
            File.WriteAllText(Path.Combine(dir, "groups-planned-antiphon.json"),
                new JsonObject { ["version"] = 1, ["runId"] = name, ["attempt"] = "1", ["suite"] = "antiphon", ["sourceDigest"] = sha, ["groups"] = groups }.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "owner.json"),
                new JsonObject { ["runId"] = name, ["candidateId"] = "rc-fixture", ["sha"] = sha, ["startedAt"] = Stamp(started) }.ToJsonString());
            for (var i = 0; i < chunks.Length; i++)
            {
                var (chunk, cls, outcome) = chunks[i];
                if (outcome == null) continue;
                var start = started.AddMinutes(i);
                File.WriteAllText(Path.Combine(dir, "antiphon-" + chunk + ".trx"),
                    "<TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Times start=\"" + Stamp(start) + "\" finish=\""
                    + Stamp(start.AddSeconds(60)) + "\" /><ResultSummary outcome=\"Completed\"><Counters total=\"1\" executed=\"1\" /></ResultSummary>"
                    + "<TestDefinitions><UnitTest id=\"" + chunk + "\"><TestMethod className=\"" + cls + "\" name=\"Run\" /></UnitTest></TestDefinitions>"
                    + "<Results><UnitTestResult testId=\"" + chunk + "\" outcome=\"" + outcome + "\" /></Results></TestRun>");
            }
            return dir;
        }

        /// <summary>An impacted-classes --release-uncapped --json document selecting these classes of tests/Antiphon.Tests.</summary>
        public string Impacted(params string[] classes)
        {
            var path = Path.Combine(Root, "impacted-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, new JsonObject
            {
                ["ok"] = true, ["mode"] = "release-uncapped", ["schema"] = 1, ["complete"] = true,
                ["classes"] = new JsonArray(classes.Select(c => (JsonNode)new JsonObject { ["class"] = c, ["project"] = "tests/Antiphon.Tests" }).ToArray()),
                ["filters"] = new JsonArray(), ["owed"] = new JsonArray(),
            }.ToJsonString());
            return path;
        }

        public PlanResult Plan(string? run, string oldSha, string newSha, string impacted, string? carry = null, bool compiled = false, string? seed = null)
        {
            var directory = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
            List<string> args = ["--old-sha", oldSha, "--new-sha", newSha, "--repo", Repo, "--impacted", impacted, "--output-directory", directory];
            if (run != null) args.AddRange(["--stopped-run-directory", run, "--source-candidate-id", "rc-fixture"]);
            if (seed != null) args.AddRange(["--seed", seed]);
            if (carry != null) args.AddRange(["--carry", carry]);
            if (compiled)
            {
                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll"));
                start.ArgumentList.Add(QualificationRestart.Command);
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var cli = Process.Start(start)!;
                var outText = cli.StandardOutput.ReadToEndAsync();
                var errText = cli.StandardError.ReadToEndAsync();
                cli.WaitForExit();
                return new PlanResult(cli.ExitCode, outText.GetAwaiter().GetResult(), errText.GetAwaiter().GetResult(), directory);
            }
            var output = new StringWriter();
            var error = new StringWriter();
            var code = QualificationRestart.Run(args, output, error);
            return new PlanResult(code, output.ToString(), error.ToString(), directory);
        }

        public void Dispose()
        {
            try { ReadOnlyDirectory.Delete(Root); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Stamp(DateTime value) => value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        private string Commit(string name)
        {
            File.WriteAllText(Path.Combine(Repo, name + ".txt"), name);
            Git("add", ".");
            Git("-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "commit", "-q", "-m", name);
            return Git("rev-parse", "HEAD").Trim();
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(Repo);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var git = Process.Start(start)!;
            var text = git.StandardOutput.ReadToEnd();
            var err = git.StandardError.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) throw new InvalidOperationException("git " + string.Join(' ', args) + ": " + err);
            return text;
        }
    }
}
