using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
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
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class QualificationRestartTests
{
    private const string ReaderClass = "Fixture.ReaderTests";
    private const string VerdictPath = ".watch-qual-verdicts/9b71223166e443f29ab85bfd8e54b7b0";
    private static readonly DateTime FirstAttempt = new DateTime(2026, 12, 6, 0, 41, 39, DateTimeKind.Utc).AddMilliseconds(472);

    [Test]
    public void C2301_Later_nested_failure_overrides_stale_root_pass()
    {
        using var world = new World(useFakeGit: true);
        var run = world.ReaderRun("mixed", world.A);
        World.ReaderTrx(run, FirstAttempt, "Passed");
        World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Failed");
        var impact = world.Impacted();

        var direct = world.Plan(run, world.A, world.B, impact);
        direct.Code.ShouldBe(0, direct.Err);
        var replay = world.Plan(direct.SeedPath, world.A, world.B, impact, fromSeed: true);
        replay.Code.ShouldBe(0, replay.Err);

        foreach (var result in new[] { direct, replay })
            AssertReaderReruns(result, "failed", "COUNTS failed=1 unrun=0 impacted-passed=0 skipped-passed=0 carried=0");
        var failure = direct.SeedPayload()["failedTests"]!.AsArray().Single()!;
        (Field(failure, "suite"), Id(failure), Field(failure, "method"), Field(failure, "outcome"))
            .ShouldBe(("antiphon", "g-one", "Read", "Failed"));
    }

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

    // g-fail failed, g-hit and g-cold passed, g-never never started.
    private static readonly (string Chunk, string Class, string? Outcome)[] Standard =
    [
        ("g-fail", "Fx.RedTests", "Failed"), ("g-hit", "Fx.HitTests", "Passed"), ("g-cold", "Fx.ColdTests", "Passed"), ("g-never", "Fx.NeverTests", null),
    ];

    private static string Id(JsonNode? row) => row!["chunk"]!.GetValue<string>();

    private static string Field(JsonNode? row, string name) => row![name]!.GetValue<string>();

    private static void AssertReaderReruns(PlanResult result, string reason, string counts, string? variant = null)
    {
        result.Code.ShouldBe(0, result.Err);
        result.Restart("run").Select(row => (Field(row, "suite"), Id(row), Field(row, "why")))
            .ShouldBe([("antiphon", "g-one", reason)], variant ?? result.Out);
        result.Restart("skip").ShouldBeEmpty();
        result.Carry()["chunks"]!.AsArray().ShouldBeEmpty();
        result.AssertCounts(counts);
    }

    private sealed record PlanResult(int Code, string Out, string Err, string Directory)
    {
        public string SeedPath => Path.Combine(Directory, QualificationRestart.SeedFile);

        public JsonNode SeedPayload() => JsonNode.Parse(Field(JsonNode.Parse(File.ReadAllText(SeedPath)), "payload"))!;

        public void AssertCounts(string counts)
        {
            using var lines = new StringReader(Out);
            lines.ReadLine();
            lines.ReadLine().ShouldBe(counts);
            File.ReadAllLines(Path.Combine(Directory, QualificationRestart.SummaryFile))[1].ShouldBe(counts);
        }

        public JsonArray Restart(string list) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.SelectionFile)))!["restart"]![list]!.AsArray();

        public JsonObject Carry() => JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.CarryFile)))!.AsObject();
    }

    private sealed class World : IDisposable
    {
        private readonly DateTime now = DateTime.UtcNow;

        private readonly NightlyGit? plannerGit;

        public World(bool useFakeGit = false)
        {
            Root = Path.Combine(Path.GetTempPath(), "qr-" + Guid.NewGuid().ToString("N"));
            Repo = Directory.CreateDirectory(Path.Combine(Root, "repo")).FullName;
            if (useFakeGit)
            {
                A = new string('a', 40);
                B = new string('b', 40);
                C = new string('c', 40);
                D = new string('d', 40);
                plannerGit = (_, args) => args.ToArray() switch
                {
                    ["rev-parse", "--verify", "--quiet", var reference] => new NightlyGitResult(0, reference[..^9]),
                    ["merge-base", "--is-ancestor", _, _] => new NightlyGitResult(0, ""),
                    _ => throw new InvalidOperationException("Unexpected fixture Git command: " + string.Join(' ', args)),
                };
                return;
            }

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

        public string ReaderRun(string name, string sha)
        {
            var dir = StoppedRun(name, sha, ("g-one", ReaderClass, null));
            var plan = Path.Combine(dir, "groups-planned-antiphon.json");
            var doc = JsonNode.Parse(File.ReadAllText(plan))!;
            doc["attempt"] = "2";
            File.WriteAllText(plan, doc.ToJsonString());
            return dir;
        }

        public static string ReaderTrx(string directory, DateTime start, string outcome, string testId = "g-one", string? startText = null)
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "antiphon-g-one.trx");
            WriteTrx(path, start, outcome, testId, ReaderClass, "Read", startText);
            return path;
        }

        private static void WriteTrx(string path, DateTime start, string outcome, string testId, string testClass, string method,
            string? startText = null)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var trx = new XElement(ns + "TestRun",
                new XElement(ns + "Times", new XAttribute("start", startText ?? Stamp(start)), new XAttribute("finish", Stamp(start.AddMinutes(1)))),
                new XElement(ns + "ResultSummary", new XAttribute("outcome", outcome == "Failed" ? "Failed" : "Completed"),
                    new XElement(ns + "Counters", new XAttribute("total", 1), new XAttribute("executed", outcome == "NotExecuted" ? 0 : 1))),
                new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XAttribute("id", testId),
                    new XElement(ns + "TestMethod", new XAttribute("className", testClass), new XAttribute("name", method),
                        new XAttribute("codeBase", "Fixture.dll")))),
                new XElement(ns + "Results", new XElement(ns + "UnitTestResult", new XAttribute("testId", testId), new XAttribute("outcome", outcome))));
            trx.Save(path);
        }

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
                WriteTrx(Path.Combine(dir, "antiphon-" + chunk + ".trx"), start, outcome, chunk, cls, "Run");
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

        public PlanResult Plan(string source, string oldSha, string newSha, string impacted, string? carry = null, bool fromSeed = false)
        {
            var directory = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
            List<string> args = [fromSeed ? "--seed" : "--stopped-run-directory", source, "--old-sha", oldSha, "--new-sha", newSha,
                "--repo", Repo, "--impacted", impacted, "--output-directory", directory];
            if (carry != null) args.AddRange(["--carry", carry]);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = QualificationRestart.Run(args, output, error, plannerGit);
            return new PlanResult(code, output.ToString(), error.ToString(), directory);
        }

        public void Dispose()
        {
            try { ReadOnlyDirectory.Delete(Root); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Stamp(DateTime value) => value.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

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
