using System.Text;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 17f33138 (gap 3 of docs/investigations/2026-11-30-continuous-master-rc-impact-flow.md): -SelectionMode Impact. The
/// parser accepts Impact and still refuses Incremental; an oversized selector row is split under the filter limit with every
/// class exactly once; an Impact run's state earns no release-gate credit; an Impact cut never runs or publishes until the
/// executor is wired.
/// </summary>
public sealed class RcImpactSelectionTests
{
    private const int WindowsCommandLineLimit = 32767;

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
    public void C2200_An_Impact_run_state_earns_no_release_gate_credit()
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
        var verdict = ReleaseGateCredit.Verdict(impact!);
        verdict.Ok.ShouldBeFalse();
        verdict.CreditKind.ShouldBe("");
        verdict.Reasons.ShouldContain("full-credit-scope-required");
    }

    [Test]
    public void C2200_An_Impact_cut_validates_its_selection_and_never_runs_or_publishes()
    {
        using var world = ReleaseCutWorld.Fake("c2200-impact-cut");
        var required = world.Cut(o => o.SelectionMode = "Impact");
        (required.Refusal, required.ExitCode, required.CoverageScope).ShouldBe((RcImpactSelection.SelectionRequired, 3, "Impact"));

        var incomplete = ReleaseCut.Run(world.Options(o => { o.SelectionMode = "Impact"; o.ImpactSelectionPath = "fixture"; }),
            world.Host(new FakeSelector("{\"complete\":false,\"fallback\":\"Full\",\"classes\":[]}")));
        incomplete.Refusal.ShouldBe(RcImpactSelection.SelectionIncomplete);

        var valid = ReleaseCut.Run(world.Options(o => { o.SelectionMode = "Impact"; o.ImpactSelectionPath = "fixture"; }),
            world.Host(new FakeSelector("{\"classes\":[\"ATests\"],\"owed\":[],\"filters\":[{\"project\":\"tests/Antiphon.Tests\",\"treenodeFilter\":\"/*/*/(ATests*)/*\"}]}")));
        (valid.Refusal, valid.ExitCode, valid.Tested, valid.Published, valid.RequestedMode).ShouldBe((RcImpactSelection.ExecutorUnavailable, 3, false, false, "Impact"));
        world.Runs.ShouldBeEmpty();
        world.Lines.ShouldNotContain(l => l.StartsWith("[publish-release]", StringComparison.Ordinal));
    }

    private sealed class FakeSelector(string json) : IRcImpactSelector
    {
        public string Read() => json;
    }
}
