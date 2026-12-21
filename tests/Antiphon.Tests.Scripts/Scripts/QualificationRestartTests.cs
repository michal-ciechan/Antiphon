using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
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
public sealed class QualificationRestartTests
{
    private const string SkipEntry = """{"platform":"windows","test":"Fx.RemoteScriptContractTests.C1105_Resume_extraction_is_closed","reasonPrefix":"Linux only."}""";
    private const string Roster = """{"schema":1,"entries":[""" + SkipEntry + "]}";
    // The matching first entry must not cancel out the readable end when decoding the next entry fails.
    private const string BadEscape = """{"schema":1,"entries":[""" + SkipEntry + """,{"test":"Fx.BadTests.\uD800"}]}""";

    [Test]
    [Arguments(true, null)]
    [Arguments(false, null)]
    [Arguments(true, "[]")]
    [Arguments(false, "[]")]
    [Arguments(true, "null")]
    [Arguments(false, "null")]
    [Arguments(true, BadEscape)]
    [Arguments(false, BadEscape)]
    public void C2646_Unreadable_roster_selects_the_readable_end(bool unreadableOld, string? unreadable)
    {
        var selected = unreadableOld ? RosterImpact(unreadable, Roster) : RosterImpact(Roster, unreadable);
        var entry = selected["classes"]!.AsArray().Single()!;
        entry["class"]!.ToString().ShouldBe("RemoteScriptContractTests");
        entry["scope"]!.ToString().ShouldBe("class");
        entry["reasons"]!.AsArray().Single()!["why"]!.ToString().ShouldBe("skip-roster");
    }

    [Test]
    public void C2646_Roster_change_overrides_a_method_rule_for_the_same_class()
    {
        var selected = RosterImpact("""{"schema":1,"entries":[]}""", Roster, scriptChanged: true);
        var entry = selected["classes"]!.AsArray().Single()!;
        entry["reasons"]!.AsArray().Select(r => r!["why"]!.ToString()).ShouldBe(["skip-roster", "table"]);
        entry["scope"]!.ToString().ShouldBe("class");
        selected["filters"]!.AsArray().Single()!["treenodeFilter"]!.ToString().ShouldBe("/*/*/(RemoteScriptContractTests*)/*");
    }

    private static JsonNode RosterImpact(string? before, string? after, bool scriptChanged = false)
    {
        const string path = "tests/expected-platform-skips.json";
        var inputs = new Dictionary<string, string>
        {
            ["tests/test-selection-policy.json"] = """{"sets":[]}""",
            ["tests/derived-impact-index.json"] = """{"schema":1,"edges":[],"cappedPaths":[],"allowlist":[]}""",
            ["tests/Antiphon.Tests/Cases.cs"] = "public class RemoteScriptContractTests {}",
            ["tests/impacted-classes.json"] = """
                {"schema":1,"kinds":[{"id":"remote-scripts","globs":["scripts/c590-remote.sh"],
                    "methods":["RemoteScriptContractTests/C849_Deploy_ordering_contract_is_pinned"]}]}
                """,
        };
        NightlyGitResult Git(string _, IReadOnlyList<string> args)
        {
            if (args[0] == "diff") return new(0, scriptChanged ? path + "\nscripts/c590-remote.sh" : path);
            var text = args[^1] switch
            {
                "old:" + path => before,
                "new:" + path => after,
                _ => throw new InvalidOperationException(args[^1]),
            };
            return text is null ? new(128, "") : new(0, text);
        }
        return JsonNode.Parse(QualificationRestart.Impacted(AppContext.BaseDirectory, "old", "new", inputs, Git))!;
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
        // CARD-2607 permits a changed chunk id with identical membership. A different namespace
        // with the same simple class name and a mix of skipped and unrun classes both need work.
        object[] chunks =
        [
            Chunk("g-fail", "Fx.RedTests"), Chunk("g-hit", "Fx.HitTests"), Chunk("g-cold", "Fx.ColdTests"), Chunk("g-never", "Fx.NeverTests"),
            Chunk("g-new", "Fx.BrandNewTests"), Chunk("g-moved", "Fx.ColdTests"), Chunk("g-namesake", "Antiphon.Tests.Fx.ColdTests"),
            Chunk("g-mixed", "Fx.ColdTests", "Fx.NeverTests"),
        ];
        var kept = RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", chunks, new HashSet<string>(), "antiphon");
        kept.Select(chunk => PsValue.Str(PsValue.Prop(chunk, "id"))).ShouldBe(["g-fail", "g-hit", "g-never", "g-new", "g-namesake", "g-mixed"]);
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

        public PlanResult Plan(string run, string oldSha, string newSha, string impacted, string? carry = null)
        {
            var directory = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
            List<string> args = ["--stopped-run-directory", run, "--old-sha", oldSha, "--new-sha", newSha, "--repo", Repo, "--impacted", impacted, "--output-directory", directory];
            if (carry != null) args.AddRange(["--carry", carry]);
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
