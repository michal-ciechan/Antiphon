using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2810: scripts/antiphon test-linux on a machine without processes. The fake machine gives the compiled tests and
/// writes the files a real test host writes (a TRX, or the diagnostic log of a host that was stopped), so the list, the
/// groups, the comparison, the summary and the resume are the real ones.
/// </summary>
[Category("Unit")]
public sealed class LinuxTestsRunTests
{
    private const string Alpha = "Antiphon.Alpha.Tests";
    private const string Beta = "Antiphon.Beta.Tests";
    private const string ManualTests = "Antiphon.Manual.Tests";

    // ---- the list -------------------------------------------------------------------------------------------------

    [Test]
    public void The_group_reports_the_abnormal_exit_and_its_last_output()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Exit = group => group.Assembly == Beta ? 7 : 0;
        world.Machine.LastLine = "last controller line";

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Output.ShouldContain("the test host ended abnormally");
        world.Output.ShouldContain("last controller line");
    }

    [Test]
    public void The_list_is_the_policy_rows_and_the_integration_tests_of_the_compiled_assemblies()
    {
        using var world = World.WithTwoSuites();

        var list = world.List();

        list.Tests.Select(test => test.Key()).ShouldBe([
            $"{Alpha}:Ns.Database.Reads", $"{Alpha}:Ns.Mixed.Only_linux", $"{Alpha}:Ns.Signals.First", $"{Alpha}:Ns.Signals.Second",
            $"{Beta}:Ns.Paths.Integration_and_linux",
        ]);
        list.Tests.Single(test => test.Method == "Reads").Cases.ShouldBe(3);
        list.Tests.Single(test => test.Method == "Reads").LinuxOnly.ShouldBeFalse();
        list.Tests.Single(test => test.Method == "Integration_and_linux").ShouldSatisfyAllConditions(
            test => test.LinuxOnly.ShouldBeTrue(), test => test.Integration.ShouldBeTrue());
        list.Problems.ShouldBeEmpty();
    }

    [Test]
    public void The_list_can_be_the_linux_only_or_the_integration_tests()
    {
        using var world = World.WithTwoSuites();

        world.List(LinuxTestsList.LinuxOnly).Tests.Select(test => test.Method)
            .ShouldBe(["Only_linux", "First", "Second", "Integration_and_linux"]);
        world.List(LinuxTestsList.Integration).Tests.Select(test => test.Method).ShouldBe(["Reads", "Integration_and_linux"]);
    }

    [Test]
    public void Excluded_and_browser_tests_are_left_out_by_name_and_number()
    {
        using var world = World.WithTwoSuites();
        world.Compiled[Alpha].AddRange(Tests("Ns.Provider", "Signs_in", 1, "Integration"));
        world.Exclusions.Add("""{ "suite": "alpha", "class": "Provider", "reason": "a real account", "owner": "CARD-1" }""");
        world.AddSuite("e2e", "Antiphon.E2E", [.. Tests("Ns.Page", "Opens", 2, "Integration"), .. Tests("Ns.Page", "Closes", 1, "E2E")]);

        var list = world.List();

        list.Tests.ShouldNotContain(test => test.Class == "Ns.Provider" || test.Class == "Ns.Page");
        list.LeftOut.Select(row => (row.Suite, row.Reason, row.Tests)).ShouldBe([
            ("alpha", "a real account", 1), ("e2e", "browser tests are not part of this command", 2)], ignoreOrder: true);
    }

    [Test]
    public void Linux_only_tests_that_this_run_leaves_out_are_named()
    {
        using var world = World.WithTwoSuites();
        world.Manual.Add("manual-lane");
        world.Exclusions.Add(LinuxRow("manual-lane", "Mutex", "Reads_on_unix"));
        world.Exclusions.Add(LinuxRow("no-such-suite", "Mutex"));
        world.MarkedLinux[ManualTests] = ["Ns.Locks.Holds", "Ns.Mutex.Reads_on_unix"];
        world.Compiled[Alpha].AddRange(Tests("Ns.Mixed", "By_hand", 1));
        world.Exclusions.Add(LinuxRow("alpha", "Mixed", "By_hand"));
        world.Exclusions.Add("""{ "suite": "alpha", "class": "Mixed", "methods": ["By_hand"], "reason": "run by hand", "owner": "CARD-1" }""");
        world.AddSuite("e2e", "Antiphon.E2E", [.. Tests("Ns.Page", "Opens", 2, "Integration"), .. Tests("Ns.Page", "On_linux", 1, "E2E")]);
        world.MarkedLinux["Antiphon.E2E"] = ["Ns.Page.On_linux"];

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().LeftOut.Select(row => (row.Suite, row.Reason, row.Tests, string.Join(",", row.LinuxOnly))).ShouldBe([
            ("alpha", "run by hand", (int?)1, "Ns.Mixed.By_hand"),
            ("e2e", "browser tests are not part of this command", 2, "Ns.Page.On_linux"),
            ("manual-lane", "not in the policy's rc profile", null, "Mutex.Reads_on_unix,Ns.Locks.Holds")], ignoreOrder: true);
        world.Summary().Problems.ShouldBe(["policy rows of suite no-such-suite: it has no test assembly"]);
        world.Markdown().ShouldContain("Linux-only among them: Ns.Mixed.By_hand");
    }

    [Test]
    public void A_linux_only_marker_without_a_policy_row_runs_and_is_a_red_with_its_name()
    {
        using var world = World.WithTwoSuites();
        world.MarkedLinux[Alpha] = ["Ns.Mixed.Only_linux", "Ns.Plain.Adds", "Ns.Signals.First", "Ns.Hidden.Never_listed"];

        world.Run("--only", "linux-only").ShouldBe(LinuxTestsSummary.RedExit);

        world.Machine.LaunchedTests.ShouldContain("Ns.Plain.Adds");
        world.List(LinuxTestsList.LinuxOnly).Tests.Single(test => test.Method == "Adds").LinuxOnlyBy.ShouldBe(LinuxTestsList.ByMarker);
        world.Summary().Problems.ShouldBe([
            "marker without a test: alpha/Ns.Hidden.Never_listed is marked Linux-only and the test host does not list it",
            "marker without a policy row: alpha/Ns.Plain: Adds"]);
    }

    [Test]
    public void A_test_that_the_roster_lets_windows_skip_is_linux_only()
    {
        using var world = World.WithTwoSuites();
        world.Roster("Ns.Plain.Adds", "needs mkfifo", "windows");
        world.Roster("Ns.Mixed.Everywhere", "only here", "linux");
        world.Roster("Ns.Gone.Away", "needs mkfifo", "windows");

        var list = world.List(LinuxTestsList.LinuxOnly);

        list.Tests.Select(test => (test.Method, test.LinuxOnlyBy)).ShouldBe([
            ("Only_linux", LinuxTestsList.ByPolicy), ("Adds", LinuxTestsList.ByRoster), ("First", LinuxTestsList.ByPolicy), ("Second", LinuxTestsList.ByPolicy),
            ("Integration_and_linux", LinuxTestsList.ByPolicy)]);
        list.Problems.ShouldBe(["skip roster: windows skips Ns.Gone.Away, which no listed assembly has"]);
        world.Run("--only", "linux-only");
        world.Markdown().ShouldContain("(5 Linux-only: 4 by a policy row, 1 by the roster of Windows skips; 1 Integration");
    }

    [Test]
    public void A_windows_only_marker_is_explained_and_not_owed()
    {
        using var world = World.WithTwoSuites();
        world.Compiled[Alpha].AddRange(Tests("Ns.Console", "Allocates", 2, "Integration"));
        world.MarkedWindows[Alpha] = ["Ns.Console.Allocates"];

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        world.Machine.LaunchedTests.ShouldNotContain("Ns.Console.Allocates");
        var row = world.Summary().LeftOut.ShouldHaveSingleItem();
        (row.Reason, row.Tests).ShouldBe(("explained: Windows-only marker", 1));
    }

    [Test]
    public void A_linux_only_test_with_a_windows_marker_runs_nowhere_and_is_a_red()
    {
        using var world = World.WithTwoSuites();
        world.MarkedWindows[Alpha] = ["Ns.Mixed.Only_linux"];

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldBe(["runs nowhere: alpha/Ns.Mixed.Only_linux is Linux-only by a policy row and has a Windows-only marker"]);
    }

    [Test]
    public void The_windows_gate_does_not_explain_the_skip_of_a_linux_only_test()
    {
        using var world = World.WithTwoSuites();
        var gate = Should.Throw<TUnit.Core.Exceptions.SkipTestException>(() => Antiphon.TestSupport.NativeWindowsGate.Require("needs a console", isWindows: false)).Message;
        world.Machine.Outcomes["Ns.Mixed.Only_linux"] = Outcome.Skipped(gate);

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().UnexplainedSkips.ShouldBeEmpty();
        world.Summary().Problems.ShouldBe(["runs nowhere: alpha/Ns.Mixed.Only_linux is Linux-only by a policy row and has a Windows-only marker: needs a console"]);
        world.Summary().Passed.ShouldBe(world.Summary().Listed - 1);
    }

    [Test]
    public void A_policy_row_without_a_compiled_test_is_a_red_with_its_name()
    {
        using var world = World.WithTwoSuites();
        world.Exclusions.Add(LinuxRow("alpha", "Gone"));
        world.Exclusions.Add(LinuxRow("beta", "Paths", "Renamed_away"));

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldBe([
            "policy row alpha/Gone names no compiled test class", "policy row beta/Paths.Renamed_away names no compiled test"]);
    }

    // ---- the groups -----------------------------------------------------------------------------------------------

    [Test]
    public void The_groups_hold_every_owed_test_once_and_keep_to_the_target()
    {
        using var world = new World();
        // 30 classes of 40 cases at 3 s: an hour of work.
        var tests = Enumerable.Range(0, 30).SelectMany(i => Tests($"Ns.Class{i:00}Tests", "Works", 40, "Integration")).ToArray();
        world.AddSuite("alpha", Alpha, tests);
        foreach (var i in Enumerable.Range(0, 30)) world.Costs[$"Ns.Class{i:00}Tests"] = 3.0;

        var list = world.List();
        var groups = list.Groups(world.Suites(), new HashSet<string>(), world.CostTable, "p1-");

        groups.Length.ShouldBeGreaterThanOrEqualTo(4);
        groups.ShouldAllBe(group => group.EstimatedSeconds <= 900);
        groups.SelectMany(group => group.Tests).Select(test => test.Key()).ShouldBe(list.Tests.Select(test => test.Key()), ignoreOrder: true);
        groups.Select(group => group.Id).ShouldBe(groups.Select((_, i) => "p1-" + (i + 1).ToString("000", CultureInfo.InvariantCulture)));
    }

    [Test]
    public void A_class_over_thirty_minutes_is_split_by_method()
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, Enumerable.Range(0, 8).SelectMany(i => Tests("Ns.Huge", $"Method_{i}_ends", 10, "Integration")).ToArray());
        world.Costs["Ns.Huge"] = 30.0; // 80 cases: 40 minutes.

        var groups = world.List().Groups(world.Suites(), new HashSet<string>(), world.CostTable, "p1-");

        groups.Length.ShouldBeGreaterThan(1);
        groups.ShouldAllBe(group => group.EstimatedSeconds <= 900 && (group.MethodFilter + group.ExactFilter).Length > 0);
        groups.Sum(group => group.Tests.Length).ShouldBe(8);
    }

    [Test]
    public void One_method_over_thirty_minutes_gets_twice_its_plan_and_is_named()
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, [.. Tests("Ns.Huge", "Never_split", 40, "Integration"), .. Tests("Ns.Small", "Adds", 1, "Integration")]);
        world.Costs["Ns.Huge"] = 60.0; // 40 cases: 40 minutes, and no method to split off.

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        world.Machine.Launched.Select(group => (group.Tests[0].Method, group.LimitSeconds)).ShouldBe([("Never_split", 4800.0), ("Adds", 1800.0)], ignoreOrder: true);
        var slow = world.Summary().Over30Minutes.ShouldHaveSingleItem();
        (slow.Group, slow.EstimatedSeconds, slow.LimitSeconds).ShouldBe(("p1-001", 2400.0, 4800.0));
        var text = world.Markdown();
        text.ShouldContain("## Over 30 minutes (1)");
        text.ShouldContain("Ns.Huge.Never_split");
        text.IndexOf("## Over 30 minutes", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("## Groups", StringComparison.Ordinal));
    }

    [Test]
    public void A_group_that_took_over_thirty_minutes_is_named_too()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Seconds = group => group.Assembly == Beta ? 1900 : 12;

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        world.Summary().Over30Minutes.ShouldHaveSingleItem().Assembly.ShouldBe(Beta);
    }

    [Test]
    public void A_group_selects_only_owed_methods()
    {
        using var world = World.WithTwoSuites();

        var groups = world.List().Groups(world.Suites(), new HashSet<string> { $"{Alpha}:Ns.Signals.First" }, world.CostTable, "p2-");

        groups.SelectMany(group => group.Tests).Select(test => test.Method).ShouldBe(["Reads", "Only_linux", "Second", "Integration_and_linux"], ignoreOrder: true);
        groups.Single(group => group.Tests.Any(test => test.Method == "Only_linux")).ExactFilter.ShouldBe("/*/Ns/Mixed/Only_linux");
        groups.Single(group => group.Tests.Any(test => test.Method == "Second")).ExactFilter.ShouldBe("/*/Ns/Signals/Second");
    }

    // ---- the comparison and the summary ---------------------------------------------------------------------------

    [Test]
    public void A_run_with_every_result_is_green()
    {
        using var world = World.WithTwoSuites();

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        var summary = world.Summary();
        summary.Status.ShouldBe("green");
        summary.Sha.ShouldBe(World.Sha);
        summary.Passed.ShouldBe(5);
        summary.ListedCases.ShouldBe(7);
        summary.Resumed.ShouldBe(0);
        world.Markdown().ShouldStartWith("# test-linux: GREEN");
        world.Machine.Builds.ShouldBe(1);
    }

    [Test]
    public void A_failed_test_is_red_and_named_with_its_message_before_the_skips()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("[Test Failure] no database\n  at line 3");
        world.Machine.Outcomes["Ns.Signals.First"] = Outcome.Skipped("needs a tty");

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        var failed = world.Summary().Failed.ShouldHaveSingleItem();
        failed.Test.ShouldBe("Ns.Database.Reads");
        failed.Detail.ShouldBe("3 of 3 cases: [Test Failure] no database; again red alone (p1-again-01): 3 of 3 cases: [Test Failure] no database");
        failed.Group.ShouldStartWith("p1-");
        var text = world.Markdown();
        text.ShouldStartWith("# test-linux: RED");
        text.IndexOf("## Failed", StringComparison.Ordinal).ShouldBeInRange(0, text.IndexOf("## Unexplained skips", StringComparison.Ordinal));
        text.IndexOf("## Unexplained skips", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("## Groups", StringComparison.Ordinal));
    }

    [Test]
    public void A_listed_test_without_a_result_or_with_too_few_cases_is_red_with_its_name()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Signals.Second"] = Outcome.Missing;
        world.Machine.Outcomes["Ns.Database.Reads"] = new Outcome("Passed", "", "", 2);

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().NoResult.Select(row => row.Test).ShouldBe(["Ns.Database.Reads", "Ns.Signals.Second"]);
        world.Summary().NoResult[0].Detail.ShouldStartWith("2 of 3 cases; ");
        world.Summary().Failed.ShouldBeEmpty();
    }

    [Test]
    public void Skips_are_grouped_by_reason_and_only_the_rosters_reasons_are_no_red()
    {
        using var world = World.WithTwoSuites();
        world.Roster("Ns.Mixed.Only_linux", "needs systemd");
        world.Machine.Outcomes["Ns.Mixed.Only_linux"] = Outcome.Skipped("needs systemd");

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        world.Summary().ExplainedSkips.ShouldHaveSingleItem().Reason.ShouldBe("needs systemd");

        world.NewRun();
        world.Machine.Outcomes["Ns.Mixed.Only_linux"] = Outcome.Skipped("needs a printer");
        world.Machine.Outcomes["Ns.Signals.First"] = Outcome.Skipped("needs a printer");
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        var skip = world.Summary().UnexplainedSkips.ShouldHaveSingleItem();
        skip.Reason.ShouldBe("needs a printer");
        skip.Tests.ShouldBe(["Ns.Mixed.Only_linux", "Ns.Signals.First"]);
    }

    [Test]
    [Arguments("", true)]
    [Arguments(" and more", false)]
    [Arguments(null, false)]
    public void Only_the_windows_gates_own_marker_explains_a_skip(string? after, bool explained)
    {
        const string text = "Requires Windows";
        var gate = Should.Throw<TUnit.Core.Exceptions.SkipTestException>(() => Antiphon.TestSupport.NativeWindowsGate.Require(text, isWindows: false)).Message;
        gate.ShouldNotBe(text);
        var reason = after == null ? text : gate + after;
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Skipped(reason);

        world.Run().ShouldBe(explained ? LinuxTestsSummary.GreenExit : LinuxTestsSummary.RedExit, world.Output);

        var skip = (explained ? world.Summary().ExplainedSkips : world.Summary().UnexplainedSkips).ShouldHaveSingleItem();
        skip.Reason.ShouldBe(explained ? "Windows-only marker: " + text : reason);
        skip.Tests.ShouldBe(["Ns.Database.Reads"]);
    }

    [Test]
    public void A_group_out_of_time_names_its_open_tests_and_the_other_groups_still_run()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Stop = (group, finished) => group.Assembly == Alpha && finished == Math.Min(1, group.Tests.Length - 1) ? LinuxGroupEnd.OutOfTime : null;

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        var summary = world.Summary();
        summary.NoResult.ShouldNotBeEmpty();
        summary.NoResult.ShouldAllBe(row => row.Assembly == Alpha && row.Detail.Contains("out of time"));
        summary.Groups.ShouldContain(group => group.Assembly == Beta && group.Ended == LinuxGroupEnd.Ended);
        summary.NoResult.Length.ShouldBe(summary.Listed - summary.Passed);
        world.Machine.Launched.Count.ShouldBe(summary.Groups.Length);
    }

    [Test]
    public void A_test_stopped_between_its_cases_has_no_result_but_a_hang_after_the_last_one_is_a_problem()
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, Tests("Ns.Database", "Reads", 3, "Integration"));
        world.Machine.Stop = (_, _) => LinuxGroupEnd.OutOfTime;
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Summary().NoResult.ShouldHaveSingleItem().Detail.ShouldBe($"1 of 3 cases; group p1-001 ({Alpha}) out of time; no result alone (p1-again-01): out of time");
        world.Summary().Problems.ShouldBeEmpty();

        world.Machine.Stop = null;
        world.Machine.HangsAtTheEnd = true;
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Summary().NoResult.ShouldBeEmpty();
        world.Summary().Problems.ShouldHaveSingleItem().ShouldContain("gave every result and then did not end");
    }

    [Test]
    public void A_host_that_ends_badly_without_a_failed_test_is_red()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Exit = group => group.Assembly == Beta ? 134 : 0;

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldHaveSingleItem().ShouldContain("(" + Beta + ") ended with exit code 134 and no failed test");
    }

    [Test]
    public void Classes_without_a_price_are_marked()
    {
        using var world = World.WithTwoSuites();
        world.Costs["Ns.Database"] = 2.0;

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        var summary = world.Summary();
        summary.SlowestClasses.Single(time => time.Class == "Ns.Database").DefaultPrice.ShouldBeFalse();
        summary.SlowestClasses.Single(time => time.Class == "Ns.Signals").DefaultPrice.ShouldBeTrue();
    }

    // ---- second tries ---------------------------------------------------------------------------------------------

    [Test]
    public void A_red_that_is_green_alone_is_said_so_and_is_no_green_run()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("the port was taken");
        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Passed;

        world.Run().ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        LinuxTestsSummary.UnstableExit.ShouldNotBeOneOf(0, LinuxTestsSummary.RedExit, LinuxTestsSummary.RefusedExit, LinuxTestsSummary.NotCompleteExit, BuildSlot.SlotTimeout);
        var again = world.Machine.Launched[^1];
        (again.Id, again.SecondTry, again.Tests.Single().Method).ShouldBe(("p1-again-01", true, "Reads"));
        world.Machine.Launched.Count(group => group.SecondTry).ShouldBe(1);
        var summary = world.Summary();
        (summary.Status, summary.Passed, summary.Failed.Length).ShouldBe(("unstable", summary.Listed - 1, 0));
        var row = summary.RedOnce.ShouldHaveSingleItem();
        row.Test.ShouldBe("Ns.Database.Reads");
        row.Detail.ShouldBe("3 of 3 cases: the port was taken; green alone (p1-again-01)");
        var text = world.Markdown();
        text.ShouldStartWith("# test-linux: UNSTABLE");
        text.ShouldContain("## Red once, then green (1)\n\nA real race in the product looks the same; file a card.\n\n- Ns.Database.Reads");
        text.ShouldContain("the port was taken");
        world.Output.ShouldContain("UNSTABLE (exit 5)");
        world.Output.ShouldContain("1 red once and then green");
    }

    [Test]
    public void A_group_out_of_time_gives_its_open_tests_a_second_try_one_after_the_other()
    {
        using var world = World.WithTwoSuites();
        var running = 0;
        world.Machine.Launching = group => { if (group.SecondTry) running++; };
        world.Machine.Stop = (group, finished) => !group.SecondTry && group.Assembly == Alpha && finished == Math.Min(1, group.Tests.Length - 1) ? LinuxGroupEnd.OutOfTime : null;

        world.Run().ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        var summary = world.Summary();
        running.ShouldBeGreaterThan(0);
        summary.RedOnce.Length.ShouldBe(running);
        summary.RedOnce.ShouldAllBe(row => row.Detail.Contains("out of time; green alone (p1-again-"));
        world.Machine.Launched.TakeLast(running).ShouldAllBe(group => group.SecondTry && group.Tests.Length == 1);
        summary.Parts.Single().SecondTries.ShouldBe(running + " tests alone, " + (running * 12 / 60.0).ToString("0.0", CultureInfo.InvariantCulture) + " min");
        (summary.Passed + summary.RedOnce.Length).ShouldBe(summary.Listed);
    }

    [Test]
    public void A_second_try_that_skips_or_ends_badly_makes_no_green()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("boom");
        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Skipped("not today");
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Summary().Failed.ShouldHaveSingleItem().Detail.ShouldBe("3 of 3 cases: boom; skipped alone (p1-again-01)");

        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Passed;
        world.Machine.Exit = group => group.SecondTry ? 134 : null;
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Summary().Problems.ShouldHaveSingleItem().ShouldContain("p1-again-01");
    }

    [Test]
    [Arguments(134)]
    [Arguments(7)]
    public void A_host_that_ends_badly_beside_a_failed_test_stays_a_red_after_a_green_second_try(int exit)
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("boom");
        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Passed;
        world.Machine.Exit = group => !group.SecondTry && group.Tests.Any(test => test.Method == "Reads") ? exit : null;

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().RedOnce.ShouldHaveSingleItem().Test.ShouldBe("Ns.Database.Reads");
        world.Summary().Problems.ShouldHaveSingleItem().ShouldEndWith($"({Alpha}) ended with exit code {exit}: see its output.log");
    }

    [Test]
    [Arguments(25, 25)]
    [Arguments(26, 0)]
    public void Many_reds_get_no_second_try(int reds, int tries)
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, Enumerable.Range(0, 30).SelectMany(i => Tests("Ns.Many", $"Method_{i:00}", 1, "Integration")).ToArray());
        foreach (var i in Enumerable.Range(0, reds))
        {
            world.Machine.Outcomes[$"Ns.Many.Method_{i:00}"] = Outcome.Failed("broken");
            world.Machine.Alone[$"Ns.Many.Method_{i:00}"] = Outcome.Passed;
        }

        world.Run().ShouldBe(tries > 0 ? LinuxTestsSummary.UnstableExit : LinuxTestsSummary.RedExit, world.Output);

        world.Machine.Launched.Count(group => group.SecondTry).ShouldBe(tries);
        if (tries == 0) world.Markdown().ShouldContain("second tries: none: 26 tests are red or have no result, more than 25");
    }

    [Test]
    public void The_second_tries_share_one_hour()
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, Enumerable.Range(0, 4).SelectMany(i => Tests("Ns.Many", $"Method_{i}", 1, "Integration")).ToArray());
        foreach (var i in Enumerable.Range(0, 4)) world.Machine.Outcomes[$"Ns.Many.Method_{i}"] = Outcome.Failed("broken");
        world.Machine.Seconds = group => group.SecondTry ? 1500 : 12;

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Machine.Launched.Where(group => group.SecondTry).Select(group => group.LimitSeconds).ShouldBe([1800.0, 1800.0, 600.0]);
        world.Markdown().ShouldContain("3 of 4 tests alone, then the 60 minutes for second tries were used up");
        world.Summary().Failed.Length.ShouldBe(4);
    }

    [Test]
    public void An_interrupted_second_try_is_made_up_for_by_a_resume_and_a_finished_one_is_not_repeated()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("first");
        world.Machine.Outcomes["Ns.Signals.First"] = Outcome.Failed("first");
        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Passed;
        world.Machine.Alone["Ns.Signals.First"] = Outcome.Passed;
        world.Machine.Stop = (group, _) =>
        {
            if (!group.SecondTry || group.Id == "p1-again-01") return null;
            world.Cancel.Cancel();
            return LinuxGroupEnd.Interrupted;
        };
        world.Run().ShouldBe(LinuxTestsSummary.NotCompleteExit);
        var open = world.Machine.Launched[^1].Tests.Single().Method;
        world.Machine.Stop = null;
        world.Machine.Launched.Clear();
        world.Cancel = new CancellationTokenSource();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        world.Machine.LaunchedTests.ShouldHaveSingleItem().ShouldEndWith("." + open);
        world.Machine.Launched.Single().Id.ShouldBe("p2-again-01");
        world.Summary().RedOnce.Length.ShouldBe(2);
        world.Machine.Launched.Clear();
        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.UnstableExit);
        world.Machine.Launched.ShouldBeEmpty();
    }

    // ---- the times --------------------------------------------------------------------------------------------------

    [Test]
    public void A_run_writes_its_times_as_class_costs_beside_the_summary()
    {
        using var world = World.WithTwoSuites();
        world.Machine.HostId = "linux-host";
        world.Machine.Outcomes["Ns.Signals.Second"] = Outcome.Missing;
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("slow once");
        world.Machine.Alone["Ns.Database.Reads"] = Outcome.Passed;
        world.Machine.Outcomes["Ns.Paths.Integration_and_linux"] = Outcome.Failed("breaks at once");

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        var file = Path.Combine(world.Folder, LinuxTestsCosts.RunFileName);
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        json.RootElement.GetProperty("platform").GetString().ShouldBe("linux");
        var row = json.RootElement.GetProperty("classes").GetProperty("Ns.Database");
        (row.GetProperty("nodes").GetInt32(), row.GetProperty("seconds").GetDouble(), row.GetProperty("os").GetString(), row.GetProperty("hostId").GetString(), row.GetProperty("measuredRunId").GetString())
            .ShouldBe((3, 4.5, "linux", "linux-host", Path.GetFileName(world.Folder)));
        // Ns.Signals has a method without a time and Ns.Paths one that never passed, so their prices would be too low.
        var table = NightlyTestsPlan.ClassCostTable(file);
        table.Keys.Cast<string>().ShouldBe(["Ns.Database", "Ns.Mixed"], ignoreOrder: true);
        world.Summary().PartlyMeasured.ShouldBe(["Ns.Paths", "Ns.Signals"], ignoreOrder: true);
        Convert.ToDouble(table["Ns.Database"], CultureInfo.InvariantCulture).ShouldBe(1.5);
        world.Markdown().ShouldContain("--take-costs " + file);
    }

    [Test]
    public void A_class_whose_group_was_stopped_is_measured_from_the_log_and_the_second_tries()
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, [.. Tests("Ns.Long", "First", 2, "Integration"), .. Tests("Ns.Long", "Last", 1, "Integration")]);
        world.Machine.Stop = (group, finished) => !group.SecondTry && finished == 1 ? LinuxGroupEnd.OutOfTime : null;

        world.Run().ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        var row = LinuxTestsFolder.Read<LinuxTestsCosts>(Path.Combine(world.Folder, LinuxTestsCosts.RunFileName)).Classes.ShouldHaveSingleItem();
        // Two cases of 2.5 s in the log of the stopped host, one of 1.5 s in the second try's result file.
        (row.Key, row.Value.Nodes, row.Value.Seconds).ShouldBe(("Ns.Long", 3, 6.5));
    }

    [Test]
    public void Only_the_take_over_changes_the_linux_prices_and_the_windows_prices_never()
    {
        using var world = World.WithTwoSuites();
        var checkout = Path.Combine(world.Root, "checkout");
        var windows = Path.Combine(checkout, "scripts", "lib", "nightly-class-costs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(windows)!);
        const string text = """{ "format": "antiphon-nightly-class-costs-v1", "platform": "windows", "classes": { "Ns.Database": { "nodes": 1, "seconds": 90 }, "Ns.Other": { "nodes": 2, "seconds": 8 } } }""";
        File.WriteAllText(windows, text);
        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        File.Exists(LinuxTestsCosts.PathIn(checkout)).ShouldBeFalse();
        Price(LinuxTestsCosts.Prices(checkout), "Ns.Database").ShouldBe(90);

        LinuxTestsFolder.WriteText(LinuxTestsCosts.PathIn(checkout), """{ "format": "antiphon-nightly-class-costs-v1", "platform": "linux", "classes": { "Ns.Database": { "nodes": 1, "seconds": 7 }, "Ns.Kept": { "nodes": 1, "seconds": 3 } } }""");
        var output = new StringWriter();
        LinuxTestsCosts.Take(world.Folder, checkout, output).ShouldBe(0);

        output.ToString().ShouldContain("4 classes");
        var prices = LinuxTestsCosts.Prices(checkout);
        (Price(prices, "Ns.Database"), Price(prices, "Ns.Kept"), Price(prices, "Ns.Other")).ShouldBe((1.5, 3.0, 4.0));
        File.ReadAllText(windows).ShouldBe(text);
        // The file alone does too: it can come from another machine.
        File.Delete(LinuxTestsCosts.PathIn(checkout));
        LinuxTestsCosts.Take(Path.Combine(world.Folder, LinuxTestsCosts.RunFileName), checkout, output).ShouldBe(0);
        Price(LinuxTestsCosts.Prices(checkout), "Ns.Database").ShouldBe(1.5);
        Should.Throw<NightlyRefusal>(() => LinuxTestsCosts.Take(windows, checkout, output)).Message.ShouldContain("linux");
        Should.Throw<NightlyRefusal>(() => LinuxTestsCosts.Take(world.Root, checkout, output)).Message.ShouldContain("no run folder");

        // Older times do not replace newer ones.
        var newer = File.ReadAllText(LinuxTestsCosts.PathIn(checkout)).Replace("\"measuredRunId\": \"2026", "\"measuredRunId\": \"2027");
        File.WriteAllText(LinuxTestsCosts.PathIn(checkout), newer);
        Should.Throw<NightlyRefusal>(() => LinuxTestsCosts.Take(world.Folder, checkout, output)).Message.ShouldContain("newer");
        File.ReadAllText(LinuxTestsCosts.PathIn(checkout)).ShouldBe(newer);

        static double Price(NightlyClassCosts costs, string name) => Convert.ToDouble(costs.Table[name], CultureInfo.InvariantCulture);
    }

    // ---- a run that does not reach its end ------------------------------------------------------------------------

    [Test]
    public void The_folder_says_not_complete_while_the_run_goes_on()
    {
        using var world = World.WithTwoSuites();
        var during = "";
        world.Machine.Launching = _ => during = world.Markdown() + world.Summary().ExitCode;

        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        during.ShouldStartWith("# test-linux: NOT COMPLETE");
        during.ShouldEndWith("3");
    }

    [Test]
    public void An_interrupted_run_is_not_complete_and_starts_no_other_group()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Stop = (_, finished) => { world.Cancel.Cancel(); return finished == 1 ? LinuxGroupEnd.Interrupted : null; };

        world.Run("--lanes", "1").ShouldBe(LinuxTestsSummary.NotCompleteExit);

        world.Machine.Launched.Count.ShouldBe(1);
        world.Summary().NotComplete.ShouldBe(["it was interrupted"]);
        world.Markdown().ShouldContain("--resume " + world.Folder);
    }

    [Test]
    public void A_failed_build_or_listing_is_not_complete()
    {
        using var world = World.WithTwoSuites();
        world.Machine.BuildExit = 1;
        world.Run().ShouldBe(LinuxTestsSummary.NotCompleteExit);
        world.Machine.Launched.ShouldBeEmpty();
        world.Summary().NotComplete.ShouldHaveSingleItem().ShouldContain("build ended with exit code 1");

        world.NewRun();
        world.Machine.BuildExit = 0;
        world.Compiled.Remove(Beta);
        world.Run().ShouldBe(LinuxTestsSummary.NotCompleteExit);
        world.Summary().NotComplete.ShouldHaveSingleItem().ShouldContain(Beta);
    }

    // ---- resume ---------------------------------------------------------------------------------------------------

    [Test]
    public void A_run_killed_during_a_group_resumes_with_only_what_has_no_result()
    {
        using var world = World.WithTwoSuites();
        world.Costs["Ns.Paths"] = 1500.0; // Beta goes first.
        world.Machine.Copy = (group, finished) => group.Assembly == Alpha && finished == 1;
        world.Run("--lanes", "1").ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        var before = world.UseCopy();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        // The groups before the kill are kept. Nobody saw the checkout at the end of the killed one, so it runs again whole.
        before.ShouldNotBeEmpty();
        world.Machine.LaunchedTests.Intersect(before).ShouldBeEmpty();
        world.Machine.LaunchedTests.Concat(before).ShouldBe(world.List().Tests.Select(test => test.Class + "." + test.Method), ignoreOrder: true);
        var summary = world.Summary();
        summary.Resumed.ShouldBe(1);
        summary.Parts.Select(part => (part.Part, part.Ended)).ShouldBe([(1, ""), (2, "ran to its end")]);
        summary.Groups.ShouldContain(group => group.Part == 1 && group.Ended == LinuxGroupEnd.Killed);
        summary.Groups.ShouldContain(group => group.Part == 2 && group.Group.StartsWith("p2-"));
        world.Markdown().ShouldContain("Resumed 1 time");
    }

    [Test]
    public void A_failure_that_the_killed_group_had_reported_never_turns_green()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("before the kill");
        world.Machine.Copy = (group, finished) => finished > 0 && group.Tests[finished - 1].Method == "Reads";
        world.Run("--lanes", "1").ShouldBe(LinuxTestsSummary.RedExit, world.Output);
        world.UseCopy();
        world.Machine.Outcomes.Clear();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        world.Summary().RedOnce.ShouldHaveSingleItem().ShouldSatisfyAllConditions(row => row.Test.ShouldBe("Ns.Database.Reads"), row => row.Part.ShouldBe(1));
        world.Summary().Passed.ShouldBe(world.Summary().Listed - 1);
    }

    [Test]
    public void A_file_cut_off_by_the_kill_is_no_result()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Copy = (group, finished) => group.Assembly == Alpha && finished == 1;
        world.Run("--lanes", "1");
        var before = world.UseCopy();
        var folder = Directory.GetDirectories(Path.Combine(world.Folder, "parts", "1", "groups")).Single(path => !File.Exists(Path.Combine(path, "result.json")));
        // Killed while the host wrote its TRX, and while the command wrote a result.
        var whole = Trx(world.List().Tests.Where(test => test.Assembly == Alpha).Select(test => (test.Class, test.Method, test.Cases, Outcome.Passed)));
        File.WriteAllText(Path.Combine(folder, "tests.trx"), whole[..(whole.Length - 40)]);
        File.WriteAllText(Path.Combine(folder, "result.json.tmp"), """{ "part": 1, "results": [ { "class": "Ns.Signals",""");

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        // Neither file counts, so the killed group runs again.
        world.Machine.LaunchedTests.Concat(before).ShouldBe(world.List().Tests.Select(test => test.Class + "." + test.Method), ignoreOrder: true);
    }

    [Test]
    public void A_red_of_the_first_part_stays_red_and_is_not_run_again()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("first run");
        world.Machine.Outcomes["Ns.Signals.Second"] = Outcome.Missing;
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Machine.Forget();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.RedExit);

        world.Machine.LaunchedTests.ShouldBe(["Ns.Signals.Second"]);
        world.Summary().NoResult.ShouldBeEmpty();
        // It had its chance in part 1, so its result in part 2 is no plain green.
        world.Summary().RedOnce.ShouldHaveSingleItem().Detail.ShouldMatch(@"^group p1-\d+ \(.+\) ended without it; green in p2-001$");
        var red = world.Summary().Failed.ShouldHaveSingleItem();
        red.Test.ShouldBe("Ns.Database.Reads");
        red.Part.ShouldBe(1);
        red.Detail.ShouldContain("first run");
    }

    [Test]
    public void A_failure_in_the_log_of_a_killed_group_is_kept_from_the_first_part()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Database.Reads"] = Outcome.Failed("before the kill");
        // Killed after the first of three cases, which had failed.
        world.Machine.Copy = (group, finished) => finished == 0 && group.Tests[0].Method == "Reads";
        world.Run("--lanes", "1");
        world.UseCopy();
        world.Machine.Outcomes.Clear();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        world.Machine.Launched.Where(group => !group.SecondTry).SelectMany(group => group.Tests).ShouldNotContain(test => test.Method == "Reads");
        var red = world.Summary().RedOnce.ShouldHaveSingleItem();
        red.Test.ShouldBe("Ns.Database.Reads");
        red.Detail.ShouldBe("before the kill; green alone (p2-again-01)");
    }

    [Test]
    public void Resume_is_refused_for_another_commit_a_changed_checkout_another_scope_or_another_list()
    {
        using var world = World.WithTwoSuites();
        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        world.Machine.Forget();

        world.Machine.HeadSha = new string('b', 40);
        Refused(["--resume", world.Folder], new string('b', 40), World.Sha);
        world.Machine.HeadSha = World.Sha;
        world.Machine.Changed = ["server/Program.cs"];
        Refused(["--resume", world.Folder], "server/Program.cs");
        world.Machine.Changed = [];
        Refused(["--resume", world.Folder, "--only", "linux-only"], "--only linux-only", "no --only");
        Refused(["--resume", world.Folder, "--suites", "alpha"], "--suites alpha", "no --suites");
        Refused(["--resume", world.Root], "is no run folder");
        world.Machine.Builds.ShouldBe(0, "none of these needs a build to be seen");
        world.Compiled[Alpha].AddRange(Tests("Ns.Database", "Writes", 1, "Integration"));
        Refused(["--resume", world.Folder], "Ns.Database.Writes (1 cases)");

        void Refused(string[] arguments, params string[] named)
        {
            world.Run(arguments).ShouldBe(LinuxTestsSummary.RefusedExit);
            foreach (var text in named) world.Errors.ShouldContain(text);
            world.Machine.Launched.ShouldBeEmpty();
        }
    }

    // ---- the checkout and the parts ---------------------------------------------------------------------------------

    [Test]
    public void A_checkout_that_changed_during_a_part_stays_a_red_after_a_resume()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Launching = _ => world.Machine.Changed = ["server/Program.cs"];
        world.Run().ShouldBe(LinuxTestsSummary.RedExit);
        world.Summary().Problems.ShouldHaveSingleItem().ShouldContain("the checkout has changes: server/Program.cs (at the end of p1-0");
        world.Machine.Launching = null;
        world.Machine.Changed = [];
        world.Machine.Forget();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.RedExit);

        world.Machine.Launched.ShouldBeEmpty();
        world.Summary().Problems.ShouldHaveSingleItem().ShouldContain("server/Program.cs");
    }

    [Test]
    [Arguments(true, "after the build")]
    [Arguments(false, "before the first group")]
    public void A_change_that_is_gone_before_the_first_group_ends_is_a_red(bool built, string seen)
    {
        using var world = World.WithTwoSuites();
        world.Machine.Building = () => { if (built) world.Machine.Changed = ["server/Program.cs"]; };
        world.Machine.Listing = () => world.Machine.Changed = built ? [] : ["server/Program.cs"];
        world.Machine.Launching = _ => world.Machine.Changed = [];

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldBe(["the checkout has changes: server/Program.cs (" + seen + ")"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void A_checkout_that_changed_or_moved_during_an_interrupted_part_is_said_and_stays_red(bool moved)
    {
        using var world = World.WithTwoSuites();
        world.Machine.Stop = (_, finished) =>
        {
            if (finished == 0) return null;
            if (moved) world.Machine.HeadSha = new string('b', 40);
            else world.Machine.Changed = ["server/Program.cs"];
            world.Cancel.Cancel();
            return LinuxGroupEnd.Interrupted;
        };
        world.Run("--lanes", "1").ShouldBe(LinuxTestsSummary.NotCompleteExit);
        var said = moved ? "the checkout moved to bbbb" : "the checkout has changes: server/Program.cs";
        world.Summary().Problems.ShouldHaveSingleItem().ShouldStartWith(said);
        world.Machine.Stop = null;
        world.Machine.HeadSha = World.Sha;
        world.Machine.Changed = [];
        world.Machine.Forget();
        world.Cancel = new CancellationTokenSource();

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldHaveSingleItem().ShouldStartWith(said);
    }

    [Test]
    public void The_host_of_every_part_is_recorded_and_a_resume_on_another_one_is_shown()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Outcomes["Ns.Signals.Second"] = Outcome.Missing;
        world.Run();
        world.Markdown().ShouldContain("on fixture");
        world.Markdown().ShouldNotContain("different hosts");
        world.Machine.Forget();
        world.Machine.HostId = "elsewhere";

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.UnstableExit, world.Output);

        world.Summary().Parts.Select(part => part.Host).ShouldBe(["fixture", "elsewhere"]);
        world.Markdown().ShouldContain("The parts ran on different hosts: fixture, elsewhere");
    }

    [Test]
    public void A_resume_refused_for_another_list_leaves_the_summary_as_it_was()
    {
        using var world = World.WithTwoSuites();
        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        var before = world.Markdown();
        world.Compiled[Alpha].AddRange(Tests("Ns.Database", "Writes", 1, "Integration"));

        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.RefusedExit);

        world.Markdown().ShouldBe(before);
        world.Summary().Status.ShouldBe("green");
        world.Compiled[Alpha].RemoveAt(world.Compiled[Alpha].Count - 1);
        world.Run("--resume", world.Folder).ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        world.Summary().Resumed.ShouldBe(1);
    }

    [Test]
    public void The_verdict_says_the_scope()
    {
        using var world = World.WithTwoSuites();
        world.Run().ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        world.Output.ShouldContain("test-linux: GREEN (exit 0)");

        world.Run("--only", "linux-only", "--suites", "alpha").ShouldBe(LinuxTestsSummary.GreenExit, world.Output);
        world.Output.ShouldContain("test-linux: GREEN for --only linux-only --suites alpha (exit 0)");
        world.Markdown().ShouldStartWith("# test-linux: GREEN for --only linux-only --suites alpha\n");
    }

    // ---- the machine and its slots ----------------------------------------------------------------------------------

    [Test]
    public void Only_the_commands_own_stop_is_an_interruption()
    {
        using var world = World.WithTwoSuites();
        using var cancel = new CancellationTokenSource();
        var exit = BuildSlot.Interrupted;
        var policy = world.Policy();
        var machine = new LinuxTestsMachine(world.Root, policy, (options, _) => { options.Starting?.Invoke(); return exit; }, TextWriter.Null, false, cancel.Token, FakeHolders.None);
        var group = world.List().Groups(world.Suites(), new HashSet<string>(), world.CostTable, "p1-")[0];

        Should.Throw<NightlyRefusal>(() => machine.List(policy.Suites["beta"], Path.Combine(world.Root, "list"))).Message.ShouldContain("exit code 130");
        machine.Run(group, Path.Combine(world.Root, "group"), noSlot: true).ShouldSatisfyAllConditions(
            run => run.Ended.ShouldBe(LinuxGroupEnd.Ended), run => run.Exit.ShouldBe(130));
        // A host's own 124 is no time limit either.
        exit = BuildSlot.TimedOut;
        machine.Run(group, Path.Combine(world.Root, "group"), noSlot: true).Exit.ShouldBe(124);
        cancel.Cancel();
        exit = BuildSlot.Interrupted;
        machine.List(policy.Suites["beta"], Path.Combine(world.Root, "list")).ShouldBeEmpty();
        machine.Run(group, Path.Combine(world.Root, "group"), noSlot: true).Ended.ShouldBe(LinuxGroupEnd.Interrupted);
    }

    [Test]
    public void The_wait_for_a_build_slot_does_not_count_towards_a_groups_time()
    {
        using var world = World.WithTwoSuites();
        TimeSpan? limit = null;
        var machine = new LinuxTestsMachine(world.Root, world.Policy(), (options, _) =>
        {
            limit = options.Timeout;
            Thread.Sleep(1000); // The queue for a slot.
            options.Starting.Invoke();
            return BuildSlot.TimedOut;
        }, TextWriter.Null, false, CancellationToken.None, () => new LinuxSlotHolder(4242, () => { }));
        var group = world.List().Groups(world.Suites(), new HashSet<string>(), world.CostTable, "p1-")[0];
        group.LimitSeconds = 0.9;

        var run = machine.Run(group, Path.Combine(world.Root, "group"), noSlot: false);

        limit.ShouldBe(TimeSpan.FromSeconds(0.9));
        run.Seconds.ShouldBeLessThan(0.9);
        run.Ended.ShouldBe(LinuxGroupEnd.Ended);
    }

    [Test]
    public void An_assembly_without_a_compiled_test_is_a_red()
    {
        using var world = World.WithTwoSuites();
        world.Exclusions.RemoveAt(2); // Beta's only policy row.
        world.Compiled[Beta] = [];

        world.Run().ShouldBe(LinuxTestsSummary.RedExit);

        world.Summary().Problems.ShouldBe([$"suite beta: {Beta} lists no test"]);
    }

    [Test]
    [Arguments(1, 1)]
    [Arguments(2, 2)]
    [Arguments(4, 2)]
    public void Every_lane_holds_its_own_slot_of_the_real_broker(int lanes, int slots)
    {
        using var world = new World();
        world.AddSuite("alpha", Alpha, Enumerable.Range(0, 6).SelectMany(i => Tests($"Ns.Class{i:00}Tests", "Works", 40, "Integration")).ToArray());
        foreach (var i in Enumerable.Range(0, 6)) world.Costs[$"Ns.Class{i:00}Tests"] = 20.0;
        var broker = new RealBroker(slots: 2);
        var slotted = new SlottedMachine(world, broker);

        world.RunOn(slotted, "--lanes", lanes.ToString(CultureInfo.InvariantCulture)).ShouldBe(LinuxTestsSummary.GreenExit, world.Output);

        broker.MostHosts.ShouldBe(slots);
        broker.EveryHostHadItsOwnLease.ShouldBeTrue();
        broker.Leases.ShouldBe(0);
        broker.Holders.Started.ShouldBe(6);
        broker.Holders.Alive.ShouldBeEmpty();
    }

    // ---- the command line and the checks --------------------------------------------------------------------------

    [Test]
    public void What_the_host_lacks_is_said_and_nothing_starts()
    {
        using var world = World.WithTwoSuites();
        world.Machine.Lacks = ["it runs as root", "no access to Docker"];

        world.Run().ShouldBe(LinuxTestsSummary.RefusedExit);

        world.Errors.ShouldContain("refused: it runs as root");
        world.Errors.ShouldContain("refused: no access to Docker");
        world.Machine.Builds.ShouldBe(0);
        Directory.Exists(world.Runs).ShouldBeFalse();
    }

    [Test]
    public void A_plan_lists_the_groups_and_runs_none()
    {
        using var world = World.WithTwoSuites();

        world.Run("--plan").ShouldBe(LinuxTestsSummary.NotCompleteExit);

        world.Machine.Launched.ShouldBeEmpty();
        world.Machine.AskedForDocker.ShouldBeFalse();
        world.Output.ShouldContain("p1-001");
        world.Output.ShouldContain("Signals");
    }

    [Test]
    [Arguments("--only", "unit")]
    [Arguments("--lanes", "0")]
    [Arguments("--resume")]
    [Arguments("--suites", "--plan")]
    [Arguments("--plan", "--plan")]
    [Arguments("--what")]
    [Arguments("--take-costs")]
    [Arguments("--take-costs", "folder", "--plan")]
    public void Wrong_arguments_are_a_usage_error(params string[] arguments) =>
        Should.Throw<NightlyUsageException>(() => LinuxTestsOptions.Parse(arguments));

    [Test]
    public void An_unknown_suite_is_a_usage_error()
    {
        using var world = World.WithTwoSuites();
        Should.Throw<NightlyUsageException>(() => world.Run("--suites", "alpha,gamma")).Message.ShouldContain("gamma");
        world.Machine.Builds.ShouldBe(0);
    }

    [Test]
    public void The_markers_are_read_from_a_compiled_assembly()
    {
        var markers = LinuxTestsMarkers.Read(typeof(LinuxTestsRunTests).Assembly.Location);

        // One marks its methods, one its class.
        markers.LinuxOnly.ShouldContain(typeof(LinuxBuildSlotPhaseTests).FullName + "." + nameof(LinuxBuildSlotPhaseTests.Phases_side_by_side_keep_their_output_and_exit_codes));
        markers.WindowsOnly.ShouldContain(typeof(DesktopAppHostProcessLifetimeTests).FullName + "." + nameof(DesktopAppHostProcessLifetimeTests.Windows_AppHost_starts_and_stops_the_native_client_tree_with_long_path));
        markers.LinuxOnly.ShouldAllBe(name => !name.StartsWith(typeof(LinuxTestsRunTests).FullName!));
        Should.Throw<NightlyRefusal>(() => LinuxTestsMarkers.Read(Path.Combine(Path.GetTempPath(), "no-such-assembly.dll"))).Message.ShouldContain("no-such-assembly.dll");
    }

    [Test]
    public void Only_the_marker_that_skips_on_windows_is_a_linux_only_marker()
    {
        // [LinuxOnly] is a property for filters: its test runs on Windows too. LinuxOnlyCensus reads this source, so the
        // skipping marker's name is not written out.
        var plain = typeof(Antiphon.TestSupport.LinuxOnlyAttribute);
        var skipping = plain.Assembly.GetType(plain.Namespace + ".Native" + plain.Name, throwOnError: true)!;
        using var world = new World();
        var assembly = new System.Reflection.Emit.PersistedAssemblyBuilder(new System.Reflection.AssemblyName("Marked"), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("Marked").DefineType("Ns.Marked", System.Reflection.TypeAttributes.Public);
        foreach (var marker in new[] { skipping, plain })
        {
            var method = type.DefineMethod(marker.Name, System.Reflection.MethodAttributes.Public);
            method.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
            var test = typeof(TestAttribute).GetConstructors()[0];
            method.SetCustomAttribute(new(test, test.GetParameters().Select(parameter => parameter.DefaultValue).ToArray()));
            method.SetCustomAttribute(new(marker.GetConstructor([typeof(string)])!, ["why"]));
        }
        type.CreateType();
        var path = Path.Combine(world.Root, "Marked.dll");
        assembly.Save(path);

        LinuxTestsMarkers.Read(path).LinuxOnly.ShouldBe(["Ns.Marked." + skipping.Name]);
    }

    [Test]
    public void A_shell_that_ignores_the_hangup_signal_is_seen()
    {
        LinuxTestsMachine.HangupIgnored("Name:\tdotnet\nSigIgn:\t0000000000001001\nSigCgt:\t0000000000000000\n").ShouldBeTrue();
        LinuxTestsMachine.HangupIgnored("Name:\tdotnet\nSigIgn:\t0000000000001000\nSigCgt:\t0000000000000001\n").ShouldBeFalse();
    }

    // ---- the fake world -------------------------------------------------------------------------------------------

    private static object[] Tests(string className, string method, int cases, params string[] categories) =>
        Enumerable.Range(0, cases).Select(i => PsValue.Record(("Uid", $"{className}.{method}.{i}"), ("Namespace", className[..className.LastIndexOf('.')]),
            ("Type", className[(className.LastIndexOf('.') + 1)..]), ("ClassName", className), ("Method", method),
            ("Categories", categories.Cast<object>().ToArray()))).ToArray();

    private static string LinuxRow(string suite, string className, params string[] methods) => JsonSerializer.Serialize(new
    {
        suite, @class = className, methods, platform = "windows", reason = "Linux-only by construction: a fixture.", owner = "CARD-2810",
    });

    /// <summary>Cases: null for as many as the test has.</summary>
    private sealed record Outcome(string Word, string Skip, string Message, int? Cases)
    {
        internal static Outcome Passed { get; } = new("Passed", "", "", null);
        internal static Outcome Missing { get; } = new("Passed", "", "", 0);
        internal static Outcome Failed(string message) => new("Failed", "", message, null);
        internal static Outcome Skipped(string reason) => new("NotExecuted", "Skipped: " + reason, "", null);
    }

    // The TRX of the listed methods, 1.5 s a case.
    private static string Trx(IEnumerable<(string Class, string Method, int Cases, Outcome Outcome)> methods)
    {
        var results = new StringBuilder();
        var definitions = new StringBuilder();
        foreach (var (className, method, cases, outcome) in methods)
            for (var i = 0; i < (outcome.Cases ?? cases); i++)
            {
                var id = Guid.NewGuid();
                var output = outcome.Skip.Length > 0 ? $"<Output><DebugTrace>{outcome.Skip}</DebugTrace></Output>"
                    : outcome.Message.Length > 0 ? $"<Output><ErrorInfo><Message>{outcome.Message}</Message></ErrorInfo></Output>" : "";
                results.Append($"""<UnitTestResult testId="{id}" testName="{method}" outcome="{outcome.Word}" duration="00:00:01.5000000">{output}</UnitTestResult>""");
                definitions.Append($"""<UnitTest id="{id}" name="{method}"><TestMethod className="{className}" name="{method}" /></UnitTest>""");
            }
        return $"""<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>{results}</Results><TestDefinitions>{definitions}</TestDefinitions></TestRun>""";
    }

    // One record of the pinned diagnostic log, as a host writes it when a case changes its state.
    private static string LogRecord(string className, string method, int index, string state, string explanation)
    {
        var dot = className.LastIndexOf('.');
        return "TestNodeUpdateMessage { DisplayName = TestNode update, Description = This data is used to report a TestNode state change., Properties = [], ParentTestNodeUid = <null>, TestNode = "
            + $"TestNode {{ Uid = TestNodeUid {{ Value = {className}.{method}.{index} }}, DisplayName = {method}, Properties = [ TimingProperty {{ GlobalTiming = TimingInfo {{ StartTime = 12/28/2026 06:00:00 +00:00, EndTime = 12/28/2026 06:00:02 +00:00, Duration = 00:00:02.5000000 }}, StepTimings = [] }}, TestMethodIdentifierProperty {{ AssemblyFullName = Fixture, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null, "
            + $"Namespace = {className[..dot]}, TypeName = {className[(dot + 1)..]}, MethodName = {method}, MethodArity = 0, ParameterTypeFullNames = [], ReturnTypeFullName = System.Void }}, "
            + $"TestFileLocationProperty {{ FilePath = /src/Fixture.cs, LineSpan = LinePositionSpan {{ Start = LinePosition {{ Line = 1, Column = 0 }}, End = LinePosition {{ Line = 1, Column = 0 }} }} }}, "
            + $"{state}TestNodeStateProperty {{ Explanation = {explanation}{(state == "Failed" ? ", Exception = <null>" : "")} }} ] }} }}\n";
    }

    private sealed class World : IDisposable
    {
        internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private readonly List<(string Id, string Assembly)> _suites = [];
        private readonly List<object> _roster = [];
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));
        private StringWriter _output = new();
        private StringWriter _errors = new();

        internal World() => Machine = new FakeMachine(this);

        internal static World WithTwoSuites()
        {
            var world = new World();
            world.AddSuite("alpha", Alpha, [
                .. Tests("Ns.Database", "Reads", 3, "Integration"), .. Tests("Ns.Mixed", "Only_linux", 1), .. Tests("Ns.Mixed", "Everywhere", 1),
                .. Tests("Ns.Signals", "First", 1, "Unit"), .. Tests("Ns.Signals", "Second", 1, "Unit"), .. Tests("Ns.Plain", "Adds", 1, "Unit")]);
            world.AddSuite("beta", Beta, Tests("Ns.Paths", "Integration_and_linux", 1, "Integration"));
            world.Exclusions.AddRange([LinuxRow("alpha", "Signals"), LinuxRow("alpha", "Mixed", "Only_linux"), LinuxRow("beta", "Paths", "Integration_and_linux")]);
            return world;
        }

        internal string Root { get; } = Directory.CreateTempSubdirectory("linux-tests-").FullName;
        internal string Runs => Path.Combine(Root, "runs");
        internal string Folder { get; private set; } = "";
        internal string? Copied { get; set; }
        internal FakeMachine Machine { get; }
        internal CancellationTokenSource Cancel { get; set; } = new();
        internal List<string> Exclusions { get; } = [];

        /// <summary>Suites of the policy that its rc profile does not have.</summary>
        internal List<string> Manual { get; } = [];
        internal Dictionary<string, List<object>> Compiled { get; } = [];
        internal Dictionary<string, string[]> MarkedLinux { get; } = [];
        internal Dictionary<string, string[]> MarkedWindows { get; } = [];
        internal Hashtable Costs { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal NightlyClassCosts CostTable => NightlyClassCosts.Of(Costs);
        internal string Output => _output.ToString() + _errors;
        internal string Errors => _errors.ToString();

        internal void AddSuite(string id, string assembly, object[] tests)
        {
            _suites.Add((id, assembly));
            Compiled[assembly] = [.. tests];
        }

        internal void Roster(string test, string reason, string platform = "linux") =>
            _roster.Add(PsValue.Record(("platform", platform), ("test", test), ("reasonPrefix", reason)));

        internal ExecutionPolicy Policy() => ExecutionPolicy.Parse($$"""
            {
              "schemaVersion": 4,
              "suites": { {{string.Join(",", _suites.Concat(Manual.Select(id => (Id: id, Assembly: ManualTests))).Select(suite => $$"""  "{{suite.Id}}": { "name": "{{suite.Assembly}}", "assembly": "{{suite.Assembly}}", "mode": "unattended" } """))}} },
              "profiles": { "rc": { "requiredSuites": [{{string.Join(",", _suites.Select(suite => $"\"{suite.Id}\""))}}], "exclusions": [{{string.Join(",", Exclusions)}}] } }
            }
            """);

        internal LinuxTestsSuite[] Suites() => _suites.Select(suite => new LinuxTestsSuite(suite.Id, suite.Assembly, Compiled[suite.Assembly].ToArray(), MarkersOf(suite.Assembly))).ToArray();
        internal LinuxTestsList List(string only = "") => LinuxTestsList.Build(Policy(), Suites(),
            Manual.Select(id => new LinuxTestsSuite(id, ManualTests, [], MarkersOf(ManualTests))).ToArray(), _roster.ToArray(), only);

        /// <summary>The markers of an assembly's tests, "Ns.Class.Method" by name.</summary>
        internal LinuxTestsMarkers MarkersOf(string assembly)
        {
            var markers = new LinuxTestsMarkers();
            markers.LinuxOnly.UnionWith(MarkedLinux.GetValueOrDefault(assembly, []));
            markers.WindowsOnly.UnionWith(MarkedWindows.GetValueOrDefault(assembly, []));
            return markers;
        }

        internal int Run(params string[] arguments) => RunOn(Machine, arguments);

        internal int RunOn(ILinuxTestsMachine machine, params string[] arguments)
        {
            _output = new StringWriter();
            _errors = new StringWriter();
            _clock.Advance(TimeSpan.FromMinutes(1));
            var inputs = new LinuxTestsInputs { Policy = Policy(), Costs = CostTable, SkipRoster = _roster.ToArray(), RunsFolder = Runs };
            var options = LinuxTestsOptions.Parse(arguments);
            var exit = LinuxTestsRun.Execute(options, inputs, machine, _output, _errors, _clock, Cancel.Token);
            if (options.Resume == null && exit != LinuxTestsSummary.RefusedExit) Folder = Newest();
            return exit;
        }

        private string Newest() => Directory.GetDirectories(Runs).Order(StringComparer.Ordinal).Last();

        internal void NewRun() => Machine.Outcomes.Clear();

        internal LinuxTestsSummary Summary() => LinuxTestsFolder.Read<LinuxTestsSummary>(Path.Combine(Current(), "summary.json"));
        internal string Markdown() => File.ReadAllText(Path.Combine(Current(), "summary.md"));
        private string Current() => Folder.Length > 0 && Newest() == Folder || Copied != null ? Folder : Newest();

        /// <summary>The run folder as it is on disk now: what a kill at this moment leaves.</summary>
        internal void CopyNow()
        {
            var source = Newest();
            Copied = Path.Combine(Root, "copy");
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file) == "run.lock") continue; // Held by the run.
                var target = Path.Combine(Copied, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        /// <summary>Goes on from the copy; answers the tests that had a result in it.</summary>
        internal string[] UseCopy()
        {
            Folder = Copied.ShouldNotBeNull("no group reached the state to copy");
            var kept = Machine.FinishedAtCopy;
            Machine.Forget();
            return kept;
        }

        public void Dispose()
        {
            Cancel.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class FakeMachine(World world) : ILinuxTestsMachine
    {
        private readonly object _gate = new();
        private readonly List<string> _ended = [];

        internal Dictionary<string, Outcome> Outcomes { get; } = [];

        /// <summary>What a test does when it runs alone after the lanes; without an entry, the same as before.</summary>
        internal Dictionary<string, Outcome> Alone { get; } = [];
        internal List<LinuxTestGroup> Launched { get; } = [];
        internal IEnumerable<string> LaunchedTests => Launched.SelectMany(group => group.Tests).Select(test => test.Class + "." + test.Method);
        internal string[] FinishedAtCopy { get; private set; } = [];
        internal string HeadSha { get; set; } = World.Sha;
        internal string[] Changed { get; set; } = [];
        internal string[] Lacks { get; set; } = [];
        internal int Builds { get; private set; }
        internal int BuildExit { get; set; }
        internal bool AskedForDocker { get; private set; }
        internal string? LastLine { get; set; }
        internal Action<LinuxTestGroup>? Launching { get; set; }
        internal bool HangsAtTheEnd { get; set; }

        /// <summary>The host's exit code; null for its own, 2 with a failed test and 0 without.</summary>
        internal Func<LinuxTestGroup, int?> Exit { get; set; } = _ => null;
        internal Func<LinuxTestGroup, double> Seconds { get; set; } = _ => 12;

        /// <summary>Asked before each method with the number finished: how the group is stopped there, or null.</summary>
        internal Func<LinuxTestGroup, int, string?>? Stop { get; set; }

        /// <summary>Asked likewise: copy the run folder at this moment.</summary>
        internal Func<LinuxTestGroup, int, bool>? Copy { get; set; }

        public string HostId { get; set; } = "fixture";

        private Outcome Of(LinuxTestGroup group, LinuxTest test)
        {
            var name = test.Class + "." + test.Method;
            return group.SecondTry && Alone.TryGetValue(name, out var alone) ? alone : Outcomes.GetValueOrDefault(name, Outcome.Passed);
        }

        internal void Forget()
        {
            Launched.Clear();
            Outcomes.Remove("Ns.Signals.Second");
            Builds = 0;
            Copy = null;
        }

        public IReadOnlyList<string> Missing(bool docker) { AskedForDocker = docker; return Lacks; }
        public string Head() => HeadSha;
        public IReadOnlyList<string> Changes() => Changed;
        internal Action? Building { get; set; }
        internal Action? Listing { get; set; }

        public int Build(string log, bool noSlot)
        {
            Building?.Invoke();
            Builds++;
            return BuildExit;
        }

        public object[] List(PolicySuite suite, string folder)
        {
            Listing?.Invoke();
            return world.Compiled.TryGetValue(suite.Assembly, out var tests) ? tests.ToArray()
                : throw new NightlyRefusal("the tests of " + suite.Assembly + " could not be listed");
        }

        public LinuxTestsMarkers Markers(PolicySuite suite) => world.MarkersOf(suite.Assembly);

        public LinuxGroupRun Run(LinuxTestGroup group, string folder, bool noSlot)
        {
            lock (_gate)
            {
                Launched.Add(group);
                Launching?.Invoke(group);
                if (LastLine != null) File.WriteAllText(Path.Combine(folder, LinuxTestsFolder.OutputName), LastLine);
                var log = Path.Combine(folder, LinuxTestsFolder.DiagnosticsName, "log_1.diag");
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.WriteAllText(log, "2026-12-28T06:00:00.0000000+00:00 Microsoft.Testing.Platform.Builder.TestApplication INFORMATION Version: 2.5.3\n");
                for (var done = 0; done < group.Tests.Length; done++)
                {
                    var test = group.Tests[done];
                    // The next method has begun and only some of its cases have ended.
                    var cut = LogRecord(test.Class, test.Method, 0, "InProgress", "") + (test.Cases > 1 ? LogRecord(test.Class, test.Method, 0, Of(group, test).Word, Of(group, test).Message) : "");
                    if (Copy?.Invoke(group, done) == true)
                    {
                        var text = File.ReadAllText(log);
                        File.AppendAllText(log, cut + cut[..120]);
                        world.CopyNow();
                        FinishedAtCopy = [.. _ended];
                        File.WriteAllText(log, text);
                    }
                    if (Stop?.Invoke(group, done) is { } end)
                    {
                        File.AppendAllText(log, cut);
                        return new LinuxGroupRun(end, null, 1800);
                    }
                    var outcome = Of(group, test);
                    for (var i = 0; i < test.Cases; i++)
                        File.AppendAllText(log, LogRecord(test.Class, test.Method, i, outcome.Word == "NotExecuted" ? "Skipped" : outcome.Word, outcome.Message));
                }
                _ended.AddRange(group.Tests.Select(test => test.Class + "." + test.Method));
                if (HangsAtTheEnd) return new LinuxGroupRun(LinuxGroupEnd.OutOfTime, null, 1800);
                File.WriteAllText(Path.Combine(folder, LinuxTestsFolder.TrxName),
                    Trx(group.Tests.Select(test => (test.Class, test.Method, test.Cases, Of(group, test)))));
                var failed = group.Tests.Any(test => Of(group, test).Word == "Failed");
                return new LinuxGroupRun(LinuxGroupEnd.Ended, Exit(group) ?? (failed ? 2 : 0), Seconds(group));
            }
        }
    }

    // Holder processes without processes: a number, and whether it still lives.
    private sealed class FakeHolders : Antiphon.SessionRunner.IProcessLivenessProbe
    {
        private static readonly DateTime Start = new(2026, 12, 28, 5, 0, 0, DateTimeKind.Utc);
        private readonly HashSet<int> _alive = [];

        internal static LinuxSlotHolder None() => throw new InvalidOperationException("no slot, no holder");

        internal int Started { get; private set; }
        internal int[] Alive { get { lock (_alive) return [.. _alive]; } }

        internal LinuxSlotHolder Open()
        {
            lock (_alive)
            {
                var pid = 9001 + Started++;
                _alive.Add(pid);
                return new LinuxSlotHolder(pid, () => { lock (_alive) _alive.Remove(pid); });
            }
        }

        public bool IsAlive(int pid, DateTime startedAt) { lock (_alive) return _alive.Contains(pid); }
        public string? TryGetProcessName(int pid) => null;
        public DateTime? TryGetStartTimeUtc(int pid) => Start;
    }

    // The runner's broker class behind the HTTP calls of the real build slot code; the hosts are fakes.
    private sealed class RealBroker : IBuildSlotChildren, INightlyProcessTable
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        private readonly Antiphon.SessionRunner.BuildSlotBroker _broker;
        private readonly object _gate = new();
        private int _hosts;

        internal RealBroker(int slots) => _broker = new(Microsoft.Extensions.Options.Options.Create(new Antiphon.SessionRunner.BuildSlotSettings
        {
            MaxConcurrent = slots, MinAvailableMemoryMb = 0, RetryAfterMs = 20,
        }), Holders, new Antiphon.SessionRunner.SystemHostMemoryProbe(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Antiphon.SessionRunner.BuildSlotBroker>.Instance);

        internal FakeHolders Holders { get; } = new();
        internal int MostHosts { get; private set; }
        internal bool EveryHostHadItsOwnLease { get; private set; } = true;
        internal int Leases => _broker.List().Leases.Count;
        internal Action<string> Host { get; set; } = _ => { };

        public int CurrentPid => 4242;
        public DateTime? StartTimeUtc(int processId) => Holders.TryGetStartTimeUtc(processId);
        public bool IsAlive(int processId) => Holders.IsAlive(processId, default);
        public NightlyParent Parent(int processId) => NightlyParent.None;
        public string BootId() => "";
        public string HostId() => "";

        internal BuildSlotRunner Runner(string path) => (options, capture) => BuildSlot.Run(options, new BuildSlotHost
        {
            Out = capture, Error = capture, Clock = TimeProvider.System, Sleep = _ => Thread.Sleep(5), Http = Http, Children = this, Processes = this,
            Variables = name => name switch
            {
                "ANTIPHON_BUILD_SLOTS_URL" => "http://slots.test/build-slots",
                "PATH" => path,
                _ => null,
            },
            Files = new System.IO.Abstractions.FileSystem(), Windows = false,
        });

        private NightlyReportHttpResponse Http(string method, string uri, IReadOnlyDictionary<string, string> headers, string body)
        {
            if (method == "DELETE") return new(_broker.Release(Guid.Parse(uri[(uri.LastIndexOf('/') + 1)..])) ? 204 : 404, "");
            _broker.TryAcquire(JsonSerializer.Deserialize<Antiphon.SessionRunner.Contracts.BuildSlotRequest>(body, Web)!, out var outcome);
            return outcome switch
            {
                Antiphon.SessionRunner.BuildSlotOutcome.Granted granted => new(200, JsonSerializer.Serialize(granted.Grant, Web)),
                Antiphon.SessionRunner.BuildSlotOutcome.Busy busy => new(409, JsonSerializer.Serialize(new { type = "build_slot_busy", queuePosition = busy.Refusal.QueuePosition }, Web)),
                _ => new(400, ""),
            };
        }

        public int Run(BuildSlotChild child)
        {
            Seen(+1);
            // Long enough that the lanes overlap.
            Thread.Sleep(60);
            Host(child.Arguments[child.Arguments.ToList().IndexOf("--results-directory") + 1]);
            Seen(-1);
            return 0;
        }

        private void Seen(int change)
        {
            lock (_gate)
            {
                if (change > 0) MostHosts = Math.Max(MostHosts, ++_hosts);
                if (Leases < _hosts) EveryHostHadItsOwnLease = false;
                if (change < 0) _hosts--;
            }
        }
    }

    // The real machine starts the groups; the rest is the fake one's.
    private sealed class SlottedMachine : ILinuxTestsMachine
    {
        private readonly FakeMachine _fake;
        private readonly LinuxTestsMachine _real;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LinuxTestGroup> _groups = new();

        internal SlottedMachine(World world, RealBroker broker)
        {
            _fake = world.Machine;
            // Resolve the Linux command using a fixture file. The fake child never executes it.
            File.WriteAllText(Path.Combine(world.Root, "dotnet"), "");
            _real = new LinuxTestsMachine(world.Root, world.Policy(), broker.Runner(world.Root), TextWriter.Synchronized(new StringWriter()), false, CancellationToken.None, broker.Holders.Open);
            broker.Host = folder => File.WriteAllText(Path.Combine(folder, LinuxTestsFolder.TrxName),
                Trx(_groups[folder].Tests.Select(test => (test.Class, test.Method, test.Cases, Outcome.Passed))));
        }

        public string HostId => "slotted";
        public IReadOnlyList<string> Missing(bool docker) => [];
        public string Head() => _fake.Head();
        public IReadOnlyList<string> Changes() => [];
        public int Build(string log, bool noSlot) => 0;
        public object[] List(PolicySuite suite, string folder) => _fake.List(suite, folder);
        public LinuxTestsMarkers Markers(PolicySuite suite) => _fake.Markers(suite);

        public LinuxGroupRun Run(LinuxTestGroup group, string folder, bool noSlot)
        {
            _groups[folder] = group;
            return _real.Run(group, folder, noSlot);
        }
    }
}
