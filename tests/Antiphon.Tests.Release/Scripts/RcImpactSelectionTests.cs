using System.Text;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Scripts.ReleaseSelectionFixtures;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 17f33138 (gap 3 of docs/investigations/2026-11-30-continuous-master-rc-impact-flow.md): -SelectionMode Impact. The
/// parser accepts Impact and still refuses Incremental; an oversized selector row is split under the filter limit with every
/// class exactly once; an unproved Impact state earns no release-gate credit. Task 4996c6f8 (the executor): an Impact run
/// schedules the prior failures, then only the chunks of the selected classes (an incomplete selection: every suite whole),
/// and an Impact cut hands off that selection, never reaching the publisher.
/// </summary>
[Category("Unit")]
public sealed class RcImpactSelectionTests
{
    private const int WindowsCommandLineLimit = 32767;

    [Test]
    [Arguments("edge")]
    [Arguments("owed")]
    [Arguments("tests/Other/Base.cs")]
    public void C2753_Contract_runs_in_every_project_compiling_its_inheritors(string path)
    {
        var plan = ReleasePlan(path);
        plan.Entries.Select(e => e.Class + "/" + e.Project).ShouldBe(
            ["FirstTests/tests/Link", "FirstTests/tests/Other", "SecondTests/tests/Other"]);
        plan.Rows.Select(row => row.Filter).ShouldBe(["/*/*/(FirstTests*)/*", "/*/*/(FirstTests*)|(SecondTests*)/*"]);
    }

    [Test]
    [Arguments("edge", "AbsentTests")]
    [Arguments("owed", "AbsentTests")]
    [Arguments("edge", "OrphanTests")]
    public void C2753_Unknown_index_class_refuses_by_name(string path, string name)
    {
        var refusal = Should.Throw<NightlyRefusal>(() => ReleasePlan(path, name));
        refusal.Message.ShouldContain(name);
        refusal.Message.ShouldContain(path);
    }

    [Test]
    public void C2753_Shared_file_has_only_its_link_owners() =>
        ReleasePlan("tests/Shared/XTests.cs").Entries.Select(e => e.Project).ShouldBe(["tests/SharedLink"]);

    [Test]
    public void C2753_Backslash_link_keeps_the_directory_owner_too() =>
        ReleasePlan("tests/Other/YTests.cs").Entries.Select(e => e.Project).ShouldBe(["tests/Link", "tests/Other"]);

    [Test]
    public void C2753_Unsupported_ownership_version_is_named()
    {
        var refusal = Should.Throw<NightlyRefusal>(() => RcImpactSelection.Plan(new FakeSelector("""{"ownership":"declarations-v99"}""")));
        refusal.Message.ShouldContain("declarations-v99");
    }

    private static RcImpactPlan ReleasePlan(string path, string name = "ContractTests")
    {
        var inputs = new Dictionary<string, string>
        {
            ["tests/test-selection-policy.json"] = """{"sets":[]}""",
            ["tests/impacted-classes.json"] = """{"schema":1,"kinds":[]}""",
            ["tests/derived-impact-index.json"] = $$"""
                {"schema":1,"testProjects":["tests/Other/O.csproj","tests/SharedLink/S.csproj","tests/Link/L.csproj"],
                 "edges":[{"path":"edge","classes":["{{name}}","SampleTests"]}],
                 "cappedPaths":[{"path":"owed","reason":"cap","owed":2,"owedClasses":["{{name}}","SampleTests"]}]}
                """,
            ["tests/Other/O.csproj"] = MinimalTestProject(),
            ["tests/SharedLink/S.csproj"] = MinimalTestProject("""
                <ItemGroup>
                  <Compile Include="../Shared/XTests.cs" />
                </ItemGroup>
                """),
            ["tests/Link/L.csproj"] = MinimalTestProject("""
                <ItemGroup>
                  <Compile Include="..\Other\YTests.cs" />
                  <Compile Include="../Other/First.cs" />
                  <Compile Include="../Other/Base.cs" />
                </ItemGroup>
                """),
            ["tests/Shared/XTests.cs"] = "class XTests { [Test] public void X() {} }",
            ["tests/Other/YTests.cs"] = "class YTests { [Test] public void Y() {} }",
            ["tests/Other/Base.cs"] = "abstract class ContractTests { [Test] public void Run() {} }",
            ["tests/Other/First.cs"] = "[InheritsTests] class FirstTests : ContractTests {}",
            ["tests/Other/Second.cs"] = "[TUnit.Core.InheritsTestsAttribute] class SecondTests : ContractTests {}",
            ["tests/Other/Unmarked.cs"] = "class UnmarkedTests : ContractTests {}",
            ["tests/Other/Orphan.cs"] = "abstract class OrphanTests { [Test] public void Check() {} }",
            ["tests/Other/Fixture.cs"] = """class Fixture { const string Source = "class SampleTests {}"; }"""
        };
        var json = QualificationRestart.Impacted(Directory.GetCurrentDirectory(), "old", "new", inputs,
            (_, args) => new(0, args[1] == "--name-only" ? path : ""));
        return RcImpactSelection.Plan(new FakeSelector(json));
    }

    [Test]
    public void A_current_obligation_beats_a_restart_skip_with_the_same_cases()
    {
        var group = new PlainObject(("id", "all"), ("classes", new[] { "Cases.LiveStartupIntegrationTests" }),
            ("nodes", new[] { new PlainObject(("Uid", "one")) }));
        var skip = new RcRestartChunk { Suite = "observability", Chunk = "old", Cases = RcImpactSelection.CaseDigest(["one"]) };
        var plan = new RcImpactPlan { Restart = new RcRestartSet { Skip = [skip] } };
        object[] Selected() => RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Observability.Tests", [group], [], "observability");
        Selected().ShouldBeEmpty();
        plan.Entries = [new RcImpactClass { Project = "tests/Antiphon.Observability.Tests", Class = "LiveStartupIntegrationTests" }];
        Selected().ShouldBe([group]);
    }

    [Test]
    public void A_declared_booking_missing_from_discovery_stops_before_the_first_chunk()
    {
        using var fixture = NightlyFixture.Create("c2753-missing");
        var world = new DispatchWorld(fixture);
        var plan = RcImpactSelection.Plan(new FakeSelector(TwoClassSelection));
        plan.DeclaredOwners = true;
        var refused = Should.Throw<NightlyRefusal>(() => NightlyDispatch.RunImpact(world.State, world.Steps,
            ["antiphon", "client"], plan, [], [], "", null!, ""));
        refused.Message.ShouldContain("tests/Antiphon.Tests/ATests");
        refused.Message.ShouldContain("tests/Antiphon.Tests/BTests");
        world.Started.ShouldBeEmpty();
    }

    [Test]
    public void C2200_Impact_is_an_accepted_selection_mode_and_Incremental_still_refuses()
    {
        string[] cut = ["--ref", "rc/2026-11-30"];
        ReleaseCutOptions.Parse([.. cut, "--selection-mode", "impact"], "", _ => null).SelectionMode.ShouldBe("Impact");
        NightlyRunOptions.Parse(["--selection-mode", "Impact"]).SelectionMode.ShouldBe("Impact");
        NightlyTestsOptions.Parse(["--selection-mode", "IMPACT"]).SelectionMode.ShouldBe("Impact");
        ReleaseCutOptions.Parse([.. cut, "--impact-selection-path", "/state/impact.json"], "", _ => null).ImpactSelectionPath.ShouldBe("/state/impact.json");

        Should.Throw<NightlyUsageException>(() => ReleaseCutOptions.Parse([.. cut, "--selection-mode", "Incremental"], "", _ => null))
            .Message.ShouldStartWith("--selection-mode expects ");
        Should.Throw<NightlyUsageException>(() => NightlyRunOptions.Parse(["--selection-mode", "Incremental"]));
        Should.Throw<NightlyUsageException>(() => NightlyTestsOptions.Parse(["--selection-mode", "Incremental"]));
        new ReleaseCutOptions().SelectionMode.ShouldBe("Full");
    }

    [Test]
    public void C2200_Batch_splits_a_37974_character_selection_under_the_limit_with_each_class_once()
    {
        var classes = new List<string>();
        var operands = new StringBuilder();
        const int target = 37974;
        // /*/*/ + (Name*)|(Name*)... + /*: exactly the 37,974 characters of the Antiphon.Tests filter the note measured.
        for (var i = 0; ; i++)
        {
            var name = "C2200ImpactFixture" + i.ToString("D4") + "Tests";
            var sep = operands.Length > 0 ? 1 : 0;
            var room = target - 7 - operands.Length - sep - 3;
            var last = room < name.Length * 2 + 4;
            if (last) name = name.PadRight(room, 'X');
            if (sep == 1) operands.Append('|');
            operands.Append('(').Append(name).Append("*)");
            classes.Add(name);
            if (last) break;
        }
        var big = "/*/*/" + operands + "/*";
        big.Length.ShouldBe(target);
        var method = "/*/*/SmallTests/(One*)|(Two*)";
        var rows = new[]
        {
            new RcImpactRow { Project = "tests/Antiphon.Tests", Filter = big },
            new RcImpactRow { Project = "tests/Antiphon.Tests", Filter = method },
            new RcImpactRow { Project = "tests/Antiphon.SessionRunner.Tests", Filter = "/*/*/(RunnerTests*)/*" },
        };

        var batched = RcImpactSelection.Batch(rows);

        var antiphon = batched.Where(r => r.Project == "tests/Antiphon.Tests" && r.Filter.EndsWith("/*", StringComparison.Ordinal)).ToList();
        antiphon.Count.ShouldBeGreaterThan(1);
        batched.ShouldAllBe(r => r.Filter.Length <= RcImpactSelection.FilterLimit && r.Filter.Length < WindowsCommandLineLimit);
        antiphon.ShouldAllBe(r => r.Filter.StartsWith("/*/*/(", StringComparison.Ordinal));
        var selected = antiphon.SelectMany(r => r.Filter[5..^2].Split('|')).Select(op => op[1..^2]).ToList();
        selected.Count.ShouldBe(classes.Count, "no class lost or duplicated");
        selected.ShouldBe(classes, "every class once, in order");
        batched.Count(r => r.Filter == method).ShouldBe(1);
        batched.Last().Filter.ShouldBe("/*/*/(RunnerTests*)/*");

        Should.Throw<NightlyRefusal>(() => RcImpactSelection.Batch([new RcImpactRow { Project = "p", Filter = "/*/*/Bad Filter/*" }]))
            .Message.ShouldBe(RcImpactSelection.SelectionInvalid);
    }

    [Test]
    public void C2200_An_unproved_Impact_state_earns_no_release_gate_credit()
    {
        var sha = new string('a', 40);
        Dictionary<string, object?> GreenRc() => new(StringComparer.Ordinal)
        {
            ["profile"] = "rc", ["trigger"] = "rc", ["ref"] = "rc/2026-11-30", ["sha"] = sha, ["expectedSha"] = sha,
            ["candidateId"] = "rc-2026-11-30-aaaaaaaaaaaa", ["coverageComplete"] = true, ["testsPassed"] = true, ["reportDelivered"] = true,
            ["exitCode"] = 0, ["runId"] = "impact-run", ["policyHash"] = "ab", ["coverageScope"] = "Full",
        };
        var full = GreenRc();
        RcImpactSelection.Mark(full, "Full");
        ReleaseGateCredit.Verdict(full!).Ok.ShouldBeTrue("control: the same green Full rc state is credited");

        var impact = GreenRc();
        RcImpactSelection.Mark(impact, "Impact");
        impact["coverageScope"].ShouldBe("Impact");
        impact["gateCredit"].ShouldBe(false);
        impact["gateCredit"] = true;
        var verdict = ReleaseGateCredit.Verdict(impact!);
        verdict.Ok.ShouldBeFalse("bare-marker");
        verdict.CreditKind.ShouldBe("");
        verdict.Reasons.ShouldContain("full-credit-scope-required");
    }

    [Test]
    public void C2200_An_Impact_cut_hands_off_without_publishing()
    {
        using var world = ReleaseCutWorld.Fake("c2200-impact-cut");
        var required = world.Cut(o => o.SelectionMode = "Impact");
        (required.Refusal, required.ExitCode, required.CoverageScope).ShouldBe((RcImpactSelection.SelectionRequired, 3, "Impact"));
        world.Runs.ShouldBeEmpty();

        // Task 4996c6f8: the executor is wired, so a valid selection runs (WhatIf here: no journal) and carries its path to
        // the run and the tests hop; the cut still hands off and never reaches the publisher.
        const string path = "/state/impact.json";
        var cut = ReleaseCut.Run(world.Options(o => { o.SelectionMode = "Impact"; o.ImpactSelectionPath = path; o.WhatIf = true; o.RunId = "impact-run"; }),
            world.Host(new FakeSelector(TwoClassSelection)));
        (cut.Refusal, cut.ExitCode, cut.Tested, cut.Published, cut.RequestedMode, cut.CoverageScope).ShouldBe(("", 0, true, false, "Impact", "Impact"));
        var run = world.Runs.ShouldHaveSingleItem();
        (run.SelectionMode, run.ImpactSelectionPath).ShouldBe(("Impact", path));
        NightlyRunOptions.Parse(run.ToArguments()).ImpactSelectionPath.ShouldBe(path);
        var hop = NightlyRun.TestsHopOptions(run, "checkout", "logs", new string('a', 40), "rc", "impact-run", "", "", "", "attempt.json", "", "", "", "", "", "");
        (hop.SelectionMode, hop.ImpactSelectionPath).ShouldBe(("Impact", path));
        NightlyTestsOptions.Parse(hop.ToArguments()).ImpactSelectionPath.ShouldBe(path);
        world.Lines.ShouldContain(l => l.Contains("Human handoff: publish-release", StringComparison.Ordinal));
        world.Lines.ShouldNotContain(l => l.StartsWith("[publish-release]", StringComparison.Ordinal));

        // The run marker the run applies to its final state: no gate credit, so the release gate refuses it.
        var sha = new string('a', 40);
        var state = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["profile"] = "rc", ["trigger"] = "rc", ["ref"] = "rc/2026-11-30", ["sha"] = sha, ["expectedSha"] = sha,
            ["candidateId"] = "rc-2026-11-30-aaaaaaaaaaaa", ["coverageComplete"] = true, ["testsPassed"] = true, ["reportDelivered"] = true,
            ["exitCode"] = 0, ["runId"] = "impact-run", ["policyHash"] = "ab", ["coverageScope"] = "Full",
        };
        RcImpactSelection.Mark(state, run.SelectionMode);
        (state["coverageScope"], state["gateCredit"]).ShouldBe(("Impact", false));
        ReleaseGateCredit.Verdict(state!).Reasons.ShouldContain("full-credit-scope-required");
    }

    [Test]
    public void C2200_Impact_runs_prior_failures_selected_chunks_and_both_process_groups()
    {
        using var fixture = NightlyFixture.Create("c2200-impact-run");
        var world = new DispatchWorld(fixture);
        var plan = RcImpactSelection.Plan(new FakeSelector(TwoClassSelection));

        NightlyDispatch.RunImpact(world.State, world.Steps, ["antiphon", "session-runner", "client", "scripts"], plan,
            [new PlainObject(("suite", "antiphon"), ("chunks", new object[] { "p4" }))], [], "", null!, "");

        world.Started.ShouldBe(["antiphon/p4", "antiphon/g1", "antiphon/p3", "client/all", "scripts/all"], "process-starts");
        world.Completed.ShouldBe(["client", "scripts"], "process-completion");
        var entries = world.ScheduleEntries();
        entries.ShouldBe(["antiphon/p4:True", "antiphon/g1:False", "antiphon/p3:False", "client/all:False", "scripts/all:False"]);
    }

    [Test]
    public void C2200_An_incomplete_Impact_selection_schedules_every_selected_suite_whole()
    {
        using var fixture = NightlyFixture.Create("c2200-impact-whole");
        var world = new DispatchWorld(fixture);
        const string incomplete = """
            {"ok":true,"mode":"release-uncapped","schema":1,"complete":false,"incompleteReasons":["allowlisted:Antiphon.sln"],
             "classes":[{"class":"ATests","project":"tests/Antiphon.Tests","assembly":"Antiphon.Tests","lanes":["portable"],"scope":"class","methods":null,"owedOnly":true,
               "reasons":[{"why":"owed","path":"server/Infrastructure/Data/AppDbContext.cs","kind":null}]}],
             "owed":[{"path":"server/Infrastructure/Data/AppDbContext.cs","count":1,"listed":true,"classes":["ATests"]}],
             "filters":[{"project":"tests/Antiphon.Tests","treenodeFilter":"/*/*/(ATests*)/*"}],"windowsFilters":[]}
            """;

        var plan = Should.NotThrow(() => RcImpactSelection.Plan(new FakeSelector(incomplete)), "a release-uncapped selection lists its owed classes; complete false runs whole");
        (plan.Whole, plan.IncompleteReasons.Single()).ShouldBe((true, "allowlisted:Antiphon.sln"), "whole-selection");
        NightlyDispatch.RunImpact(world.State, world.Steps, ["antiphon", "session-runner", "client"], plan, [], [], "", null!, "");

        world.Started.ShouldBe(["antiphon/g1", "antiphon/g2", "antiphon/p3", "antiphon/p4", "session-runner/s1", "session-runner/s2", "client/all"]);
        world.Completed.ShouldBe(["antiphon", "session-runner", "client"], "a whole suite keeps its union check");
        // A pre-land (capped) selection that owes classes it does not list still refuses.
        Should.Throw<NightlyRefusal>(() => RcImpactSelection.Plan(new FakeSelector("{\"classes\":[\"ATests\"],\"owed\":[{\"path\":\"x.cs\",\"count\":3}],\"filters\":[]}")))
            .Message.ShouldBe(RcImpactSelection.SelectionOwed);
    }

    // Two classes of tests/Antiphon.Tests, as impacted-classes --release-uncapped --json writes them (gap 2's shape).
    private const string TwoClassSelection = """
        {"ok":true,"mode":"release-uncapped","schema":1,"complete":true,"incompleteReasons":[],
         "classes":[
           {"class":"ATests","project":"tests/Antiphon.Tests","assembly":"Antiphon.Tests","lanes":["portable"],"scope":"class","methods":null,"owedOnly":false,
            "reasons":[{"why":"declared","path":"tests/Antiphon.Tests/Scripts/ATests.cs","kind":null}]},
           {"class":"BTests","project":"tests/Antiphon.Tests","assembly":"Antiphon.Tests","lanes":["portable"],"scope":"methods","methods":["One"],"owedOnly":false,
            "reasons":[{"why":"derived","path":"server/Application/B.cs","kind":null}]}],
         "owed":[],
         "filters":[{"project":"tests/Antiphon.Tests","treenodeFilter":"/*/*/(ATests*)/*"},{"project":"tests/Antiphon.Tests","treenodeFilter":"/*/*/BTests/(One*)"}],
         "windowsFilters":[]}
        """;

    // Three suites as the runner prepares them: antiphon (g1 holds ATests, p3 BTests, p4 the prior failure), session-runner (its own
    // ATests: another project, never selected by a tests/Antiphon.Tests entry) and client (no test project).
    private sealed class DispatchWorld
    {
        private readonly NightlyFixture _fixture;

        public DispatchWorld(NightlyFixture fixture)
        {
            _fixture = fixture;
            State = new NightlyRunState { Platform = "linux", Profile = "rc", LogRoot = fixture.Root, Sha = new string('e', 40), InvocationId = "impact", Attempt = "1" };
            static object Chunk(string id, params string[] classes) => new PlainObject(("id", id), ("classes", classes.Cast<object>().ToArray()));
            var suites = new Dictionary<string, object>
            {
                ["antiphon"] = new PlainObject(("id", "antiphon"), ("project", "tests/Antiphon.Tests/Antiphon.Tests.csproj"), ("chunks", new[]
                {
                    Chunk("g1", "Antiphon.Tests.Scripts.ATests", "Antiphon.Tests.Other.OtherTests"), Chunk("g2", "Antiphon.Tests.Y.UnrelatedTests"),
                    Chunk("p3", "Antiphon.Tests.Z.BTests"), Chunk("p4", "Antiphon.Tests.Q.FailedBeforeTests"),
                })),
                ["session-runner"] = new PlainObject(("id", "session-runner"), ("project", "tests/Antiphon.SessionRunner.Tests/Antiphon.SessionRunner.Tests.csproj"),
                    ("chunks", new[] { Chunk("s1", "Antiphon.SessionRunner.Tests.ATests"), Chunk("s2", "Antiphon.SessionRunner.Tests.CTests") })),
                ["scripts"] = new PlainObject(("id", "scripts"), ("chunks", new[] { new PlainObject(("id", "all")) })),
                ["client"] = new PlainObject(("id", "client"), ("chunks", new[] { new PlainObject(("id", "all")) })),
            };
            Steps = new NightlyDispatchSteps
            {
                Prepare = (id, _) => suites[id],
                RunChunk = (suite, chunk) => Started.Add(Str(suite, "id") + "/" + Str(chunk, "id")),
                Complete = suite => Completed.Add(Str(suite, "id")),
            };
        }

        public NightlyRunState State { get; }
        public NightlyDispatchSteps Steps { get; }
        public List<string> Started { get; } = [];
        public List<string> Completed { get; } = [];

        public string[] ScheduleEntries()
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_fixture.PathOf("dispatch-schedule.json")));
            return document.RootElement.GetProperty("entries").EnumerateArray()
                .Select(e => e.GetProperty("suite").GetString() + "/" + e.GetProperty("chunk").GetString() + ":" + e.GetProperty("priorFailure").GetBoolean()).ToArray();
        }

        private static string Str(object o, string name) => PsValue.Str(PsValue.Prop(o, name));
    }

    private sealed class FakeSelector(string json) : IRcImpactSelector
    {
        public string Read() => json;
    }
}
