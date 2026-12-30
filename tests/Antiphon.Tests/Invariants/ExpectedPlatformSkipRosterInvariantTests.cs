using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Scripts.ExpectedPlatformSkipRosterTests;

namespace Antiphon.Tests.Invariants;

[Category("Integration")]
[Category("RepositoryInvariant")]
public sealed class ExpectedPlatformSkipRosterInvariantTests
{
    [Test, ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void Committed_skip_roster_matches_its_methods_and_reasons()
    {
        var rows = new NightlyCaseRows();
        var skip = Row(Cleanup, "NotExecuted", Trace);
        var loaded = Verdict([skip]);
        var loadedReasons = Joined(loaded["reasons"]);
        rows.Check(Flag(loaded, "coverageComplete") && Flag(loaded, "testsPassed") && !loadedReasons.Contains("unexecuted-outcome"),
            "EPS autoload-roster-accepted", loadedReasons);

        var committed = NightlyChunkVerdict.SkipRoster(RosterPath);
        var c680Rows = committed.Where(e => PsValue.Str(PsValue.Prop(e, "test")).Contains("ClaudeDialogWatchdogCanaryTests", StringComparison.Ordinal)).ToArray();
        var liveRows = committed.Where(e => PsValue.Str(PsValue.Prop(e, "reasonClass")) == "live-context").ToArray();
        rows.Check(c680Rows.Length == 0 && liveRows.Length > 0, "EPS live-context-labeled", "c680=" + c680Rows.Length + " live-context=" + liveRows.Length);
        CheckReasonsAndDrift(rows, committed);
        rows.ShouldAllPass(6);
    }

    [Test, ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void Herdr_scheduling_skips_are_accepted_only_on_the_opposite_platform()
    {
        const string testNamespace = "Antiphon.SessionRunner.Tests";
        // Herdr slice 1 (b5f8717dfa) moved the class to tests/Antiphon.Herdr.Tests (namespace unchanged) and its rc exclusion
        // rows from suite session-runner to the manual herdr suite; the policy rows are the truth.
        const string suite = "herdr";
        const string shortName = "HerdrLabelFollowSchedulingTests";
        const string className = testNamespace + "." + shortName;
        var windowsSkips = new (string Method, string Reason)[]
        {
            ("Saved_snapshot_reads_while_writer_holds_mutex_on_unix", "Unix snapshot replacement permits a concurrent unlocked read."),
            ("Label_pump_readiness_waits_for_the_sweep_timer_on_unix", "The Unix fixture requires the label sweep timer before advancing fake time."),
        };
        var linuxSkips = new (string Method, string Reason)[]
        {
            ("Saved_snapshot_read_times_out_while_writer_holds_mutex", "Windows snapshot replacement sharing requires a bounded writer mutex wait in the reader."),
            ("Saved_snapshot_poll_expires_under_contention_and_rejects_late_success", "Only the Windows snapshot poll waits for the writer mutex within its deadline."),
            ("Saved_snapshot_mutex_name_matches_production_writer", "Only the Windows fixture opens the writer's named snapshot mutex."),
        };
        using var fixture = NightlyFixture.Create("eps-herdr");
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var roster = NightlyChunkVerdict.SkipRoster(RosterPath);
        var rcRoster = roster.Select(entry => new RcSkipEntry(PsValue.Str(PsValue.Prop(entry, "test")),
            PsValue.Str(PsValue.Prop(entry, "platform")), PsValue.Str(PsValue.Prop(entry, "reasonPrefix")),
            NightlyChunkVerdict.ReasonClass(entry))).ToArray();
        var policy = NightlyPolicy.Read(Repo, "").Object;
        var sourceIndex = new NightlyCsMethodIndex(Path.Combine(Repo, "tests"));
        foreach (var (platform, nativePlatform, skips) in new[] { ("windows", "linux", windowsSkips), ("linux", "windows", linuxSkips) })
        {
            var trx = fixture.PathOf(platform + ".trx");
            new XElement(ns + "TestRun",
                new XElement(ns + "TestDefinitions", skips.Select(skip =>
                    new XElement(ns + "UnitTest", new XAttribute("id", skip.Method),
                        new XElement(ns + "TestMethod", new XAttribute("className", className), new XAttribute("name", skip.Method))))),
                new XElement(ns + "Results", skips.Select(skip =>
                    new XElement(ns + "UnitTestResult", new XAttribute("testId", skip.Method),
                        new XAttribute("testName", skip.Method), new XAttribute("outcome", "NotExecuted"),
                        new XElement(ns + "Output", new XElement(ns + "DebugTrace", "Skipped: " + skip.Reason))))),
                new XElement(ns + "ResultSummary", new XAttribute("outcome", "Completed"),
                    new XElement(ns + "Counters", new XAttribute("total", skips.Length), new XAttribute("executed", 0),
                        new XAttribute("passed", 0), new XAttribute("failed", 0), new XAttribute("notExecuted", skips.Length))))
                .Save(trx);
            var parsed = NightlyTrx.ReadIdentities(trx);
            var expectedIds = skips.Select(skip => className + "." + skip.Method).ToArray();
            parsed.Select(row => row.Identity).ShouldBe(expectedIds);
            var accepted = Verdict(parsed, processExit: 8, roster: roster, platform: platform);
            Flag(accepted, "coverageComplete").ShouldBeTrue(platform + ": " + Joined(accepted["reasons"]));
            Flag(accepted, "testsPassed").ShouldBeTrue(Joined(accepted["reasons"]));
            PsValue.AsArray(accepted["toleratedSkips"]).Select(row => PsValue.Str(PsValue.Prop(row, "identity"))).ShouldBe(expectedIds);

            var refused = Verdict(parsed, processExit: 8, roster: roster, platform: nativePlatform);
            Flag(refused, "coverageComplete").ShouldBeFalse();
            PsValue.AsArray(refused["reasons"]).Select(PsValue.Str)
                .ShouldContain("unexecuted-outcome:" + string.Join(",", expectedIds));

            var rcAccepted = RcChunkOutcome.Read(0, false, trx, rcRoster, platform);
            rcAccepted.Outcome.ShouldBe("Passed", rcAccepted.Reason);
            var rcRefused = RcChunkOutcome.Read(0, false, trx, rcRoster, nativePlatform);
            rcRefused.Outcome.ShouldBe("Failed");
            rcRefused.Reason.ShouldBe("unexecuted-outcome:" + string.Join(",", expectedIds));

            // The same roster must still match a shared gate, and only its exact opposite-host suffix.
            var original = File.ReadAllText(trx);
            foreach (var required in new[] { nativePlatform, platform })
            {
                File.WriteAllText(trx, original.Replace("</DebugTrace>", $" [requires:{required}]</DebugTrace>", StringComparison.Ordinal));
                var marked = Verdict(NightlyTrx.ReadIdentities(trx), roster: roster, platform: platform);
                Flag(marked, "coverageComplete").ShouldBe(required == nativePlatform, Joined(marked["reasons"]));
                RcChunkOutcome.Read(0, false, trx, rcRoster, platform).Outcome.ShouldBe(required == nativePlatform ? "Passed" : "Failed");
            }

            var herdrEntries = roster.Where(entry => expectedIds.Contains(PsValue.Str(PsValue.Prop(entry, "test")))).ToArray();
            herdrEntries.Length.ShouldBe(expectedIds.Length);
            herdrEntries.ShouldAllBe(entry => PsValue.Str(PsValue.Prop(entry, "platform")) == platform);

            var classExclusions = NightlyPolicy.ProfileExclusions(policy, "rc", suite, platform)
                .Where(row => string.Equals(row.Class, shortName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(row.Class, className, StringComparison.OrdinalIgnoreCase)).ToArray();
            classExclusions.SelectMany(row => row.Methods).Order(StringComparer.Ordinal)
                .ShouldBe(skips.Select(skip => skip.Method).Order(StringComparer.Ordinal));
            classExclusions.ShouldAllBe(row => row.Methods.Length > 0);
            var nativeExclusions = NightlyPolicy.ProfileExclusions(policy, "rc", suite, nativePlatform);
            foreach (var (method, reason) in skips)
            {
                var node = new PlainObject(("ClassName", className), ("Method", method));
                NightlyPolicy.NodeExcluded(node, classExclusions).ShouldBeTrue(method);
                NightlyPolicy.NodeExcluded(node, nativeExclusions).ShouldBeFalse(method);
                sourceIndex.ReachableSkipTexts(shortName, method, testNamespace, fold: false).ShouldContain(reason, method);
            }
        }
    }

    /// <summary>
    /// rc run e4e44164 (rc/2026-12-07.3, Windows Full) reported these NotExecuted rows as unexecuted-outcome, which holds
    /// coverageComplete false with no failed test. Each platform or host skip is rostered with the exact text it throws, so
    /// the native verdict and the rc chunk outcome both accept it on Windows; each live-credential gate is excluded from the
    /// rc profile by method on both platforms, so it is never scheduled.
    /// </summary>
    [Test]
    public void Rc_e4e44164_windows_unexecuted_rows_are_accounted_for()
    {
        const string s7 = "S7 real phone-home recipient fixture requires Linux; Windows handle qualification is separate.";
        const string olderInbox = "older inbox conhost strips the markers; the test above pins that";
        const string paste = "Antiphon.Agents.Pty.Tests.PtyBracketedPasteContractTests.";
        var rostered = new (string Identity, string Reason)[]
        {
            ("Antiphon.Tests.Application.CardWorktreeMirrorCleanupTests.CardDoneTakesCardRowBeforeWorkspaceAdmission", s7),
            ("Antiphon.Tests.Infrastructure.WorktreeGuardedCleanupTests.C665_EmptyUnlistedJunctionTargetSurvivesRemoval",
                "This host's Git lists the empty directory link; the unlisted-junction boundary requires Windows review."),
            (paste + "Envelope_sized_pastes_arrive_whole_and_marked_on_current_windows", olderInbox),
            (paste + "Envelope_sized_pastes_arrive_whole_and_marked_on_current_windows", olderInbox),
            (paste + "The_inbox_conhost_on_current_windows_delivers_the_markers_to_a_vt_input_client", olderInbox),
        };
        using var fixture = NightlyFixture.Create("eps-e4e44164");
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var trx = fixture.PathOf("windows.trx");
        var ids = rostered.Select((row, i) => (Id: "t" + i, Class: row.Identity[..row.Identity.LastIndexOf('.')],
            Method: row.Identity[(row.Identity.LastIndexOf('.') + 1)..], row.Reason)).ToArray();
        new XElement(ns + "TestRun",
            new XElement(ns + "TestDefinitions", ids.Select(row =>
                new XElement(ns + "UnitTest", new XAttribute("id", row.Id),
                    new XElement(ns + "TestMethod", new XAttribute("className", row.Class), new XAttribute("name", row.Method))))),
            new XElement(ns + "Results", ids.Select(row =>
                new XElement(ns + "UnitTestResult", new XAttribute("testId", row.Id), new XAttribute("testName", row.Method),
                    new XAttribute("outcome", "NotExecuted"), new XElement(ns + "Output", new XElement(ns + "DebugTrace", "Skipped: " + row.Reason))))),
            new XElement(ns + "ResultSummary", new XAttribute("outcome", "Completed"),
                new XElement(ns + "Counters", new XAttribute("total", ids.Length), new XAttribute("executed", 0),
                    new XAttribute("passed", 0), new XAttribute("failed", 0), new XAttribute("notExecuted", ids.Length))))
            .Save(trx);
        var parsed = NightlyTrx.ReadIdentities(trx);
        parsed.Select(row => row.Identity).ShouldBe(rostered.Select(row => row.Identity));

        var roster = NightlyChunkVerdict.SkipRoster(RosterPath);
        var accepted = Verdict(parsed, processExit: 8, roster: roster);
        Flag(accepted, "coverageComplete").ShouldBeTrue(Joined(accepted["reasons"]));
        Flag(accepted, "testsPassed").ShouldBeTrue(Joined(accepted["reasons"]));
        var rcRoster = roster.Select(entry => new RcSkipEntry(PsValue.Str(PsValue.Prop(entry, "test")),
            PsValue.Str(PsValue.Prop(entry, "platform")), PsValue.Str(PsValue.Prop(entry, "reasonPrefix")),
            NightlyChunkVerdict.ReasonClass(entry))).ToArray();
        var rc = RcChunkOutcome.Read(0, false, trx, rcRoster, "windows");
        rc.Outcome.ShouldBe("Passed", rc.Reason);

        var policy = NightlyPolicy.Read(Repo, "").Object;
        var live = new (string Suite, string Class, string Method)[]
        {
            ("antiphon", "Antiphon.Tests.Review.ReviewLiveGitHubTests", "A_real_pr_is_reviewed_posted_answered_and_rechecked_through_the_app"),
            ("antiphon", "Antiphon.Tests.Review.ReviewLiveGitHubTests", "A_poll_pass_lists_the_pr_and_a_pr_comment_asks_for_another_round"),
            ("antiphon", "Antiphon.Tests.Review.ClaudeCliLiveTests", "Haiku_answers_a_noul_a_choice_and_a_score_question_through_the_real_cli"),
            ("agents-pty", "Antiphon.Agents.Pty.Tests.PtyPasteMarkerExperiments", "Real_claude_inbox_envelope_on_current_windows"),
        };
        var missing = new List<string>();
        foreach (var platform in new[] { "windows", "linux" })
            foreach (var (suite, className, method) in live)
            {
                var node = new PlainObject(("ClassName", className), ("Method", method));
                if (!NightlyPolicy.NodeExcluded(node, NightlyPolicy.ProfileExclusions(policy, "rc", suite, platform)))
                    missing.Add(platform + ":" + className + "." + method);
            }
        missing.ShouldBeEmpty(string.Join(", ", missing));
    }

    /// <summary>
    /// rc run a4f7e6f8 chunk antiphon/ordinary-all-profile-1876: its only test, RemoteScriptContractTests.
    /// C1105_Resume_extraction_is_closed, skips unconditionally on Windows (the CARD-1050 C1008 native-Linux gate). The
    /// roster explained the skip, but the Windows rc profile still scheduled it, so the chunk ran zero tests (TUnit exit 8,
    /// TRX ResultSummary Failed). Every roster test whose Windows skip is that unconditional gate is excluded from the
    /// Windows rc profile by method, as its CARD-1050 siblings already are; it stays required on Linux.
    /// </summary>
    [Test]
    public void Rc_a4f7e6f8_unconditional_native_linux_skips_are_not_scheduled_on_windows()
    {
        const string nativeLinux = "CARD-1050: C1008 host contracts require native Linux (bash, flock and POSIX filesystem semantics); Windows PowerShell wrapper contracts run separately.";
        var gated = NightlyChunkVerdict.SkipRoster(RosterPath)
            .Where(e => PsValue.Str(PsValue.Prop(e, "platform")) == "windows" && PsValue.Str(PsValue.Prop(e, "reasonPrefix")) == nativeLinux)
            .Select(e => PsValue.Str(PsValue.Prop(e, "test")))
            .ToArray();
        gated.ShouldContain("Antiphon.Tests.Scripts.RemoteScriptContractTests.C1105_Resume_extraction_is_closed");
        var policy = NightlyPolicy.Read(Repo, "").Object;
        var scheduled = new List<string>();
        foreach (var identity in gated)
        {
            var node = new PlainObject(("ClassName", identity[..identity.LastIndexOf('.')]), ("Method", identity[(identity.LastIndexOf('.') + 1)..]));
            // The gated classes run in two suites since the server2 stack split, and a class name is in one of them.
            string[] suites = ["antiphon", "server-stack"];
            if (!suites.Any(suite => NightlyPolicy.NodeExcluded(node, NightlyPolicy.ProfileExclusions(policy, "rc", suite, "windows"))))
                scheduled.Add(identity);
            if (suites.Any(suite => NightlyPolicy.NodeExcluded(node, NightlyPolicy.ProfileExclusions(policy, "rc", suite, "linux"))))
                scheduled.Add("linux-excluded:" + identity);
        }
        scheduled.ShouldBeEmpty(string.Join(", ", scheduled));
    }

    [Test]
    public void Windows_rc_keeps_the_native_writer_and_portable_checks_without_launching_Linux_walks()
    {
        // The class is in Antiphon.Server.Git.Tests, so its rc exclusions are rows of suite server-git.
        const string type = "WorktreeNoFollowDeleteTests";
        const string cls = "Antiphon.Tests.Infrastructure." + type;
        const string writer = "C1717_B3_WindowsOpenWriterRefusesTheDelete";
        const string portable = "C1717_B3_OpenWriterReadShareAdmitsTheWriter";
        const string postHash = "C1737_PostHashWriteSurvivesFinalStat";
        var linuxWalks = NightlyChunkVerdict.SkipRoster(RosterPath)
            .Where(entry => NightlyPlanCases.Str(entry, "platform") == "windows")
            .Select(entry => NightlyPlanCases.Str(entry, "test"))
            .Where(id => id.StartsWith(cls + ".C1717_", StringComparison.Ordinal))
            .Select(id => id[(cls.Length + 1)..]).ToArray();
        linuxWalks.Length.ShouldBe(8);

        var policy = NightlyPlanCases.Policy();
        var nodes = linuxWalks.Append(postHash).Append(writer).Append(portable)
            .Select(method => NightlyPlanCases.Node(cls, type, method, method, "Integration")).ToArray();
        var windows = NightlyPlanCases.Exclusions(policy, "rc", "server-git", "windows");
        var linux = NightlyPlanCases.Exclusions(policy, "rc", "server-git", "linux");
        nodes.Where(node => NightlyPlanCases.Str(node, "Method") != writer)
            .ShouldAllBe(node => !NightlyPolicy.NodeExcluded(node, linux));

        // A single excluded sibling (postHash) splits the class into exact method launches.
        var leaves = LaunchPlanner.ProfileExecutionChunks(nodes, NightlyPlanCases.AllChunk(), windows);
        var prefix = "/*/Antiphon.Tests.Infrastructure/" + type + "/";
        leaves.Select(leaf => NightlyPlanCases.Str(leaf, "exactFilter")).Order(StringComparer.Ordinal)
            .ShouldBe(new[] { prefix + portable, prefix + writer });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Exit_8_distinguishes_a_recorded_Windows_skip_from_empty_discovery(bool discovered)
    {
        using var fixture = NightlyFixture.Create("eps-exit8");
        const string method = "C1717_B2_ReusedInodeIsANewDirectoryIdentity";
        const string type = "WorktreeNoFollowDeleteTests";
        const string space = "Antiphon.Tests.Infrastructure";
        const string cls = space + "." + type;
        var node = new NightlyTestNode("one", type, method, space, ClassName: cls);
        var discovery = fixture.PathOf("discovery.json");
        var execution = fixture.PathOf("execution.json");
        var trx = fixture.PathOf("result.trx");
        NightlyFixture.WriteDiscovery(discovery, discovered ? [node] : []);
        NightlyFixture.WriteExecution(execution, discovered ? [node with { State = "Skipped" }] : []);
        var count = discovered ? 1 : 0;
        new XElement("TestRun",
            discovered ? new XElement("TestDefinitions", new XElement("UnitTest", new XAttribute("id", "one"),
                new XElement("TestMethod", new XAttribute("className", cls), new XAttribute("name", method)))) : null,
            new XElement("Results", discovered ? new XElement("UnitTestResult", new XAttribute("testId", "one"),
                new XAttribute("outcome", "NotExecuted"), new XElement("Output", new XElement("DebugTrace",
                    "Skipped: Inode reuse is the Linux identity; Windows file ids are a separate native witness."))) : null),
            new XElement("ResultSummary", new XAttribute("outcome", "Failed"),
                new XElement("Counters", new XAttribute("total", count), new XAttribute("executed", 0),
                    new XAttribute("failed", 0), new XAttribute("notExecuted", count)))).Save(trx);

        var verdict = (PlainObject)NightlyChunkVerdict.NativeSuiteVerdict(trx, discovery, execution, fixture.Root,
            DateTime.UtcNow.AddMinutes(-1), 8, "a", "a", "rc", "rc", "p", "p", [cls],
            Array.Empty<object>(), true, null, "windows", NightlyChunkVerdict.SkipRoster(RosterPath));
        var reasons = Joined(verdict["reasons"]);
        Flag(verdict, "processExitTolerated").ShouldBe(discovered, reasons);
        Flag(verdict, "testsPassed").ShouldBe(discovered, reasons);
        Flag(verdict, "coverageComplete").ShouldBe(discovered, reasons);
        if (!discovered)
        {
            reasons.ShouldContain("empty-discovery");
            reasons.ShouldContain("zero-terminal-rows");
        }
    }

    [Test]
    public void Land_graph_slow_evaluator_is_scheduled_only_on_linux()
    {
        // The class is in Antiphon.Tests.Release, so its rc exclusion is a row of suite antiphon-release.
        const string suite = "antiphon-release";
        const string className = "Antiphon.Tests.Application.LandGraphEvaluationTests";
        const string method = "EvaluationBudgetRefusesSlowDotnet";
        const string trace = "Skipped: The slow evaluator is a PATH shim named dotnet; Windows process start resolves dotnet.exe.";
        const string identity = className + "." + method;
        var skip = Verdict([Row(identity, "NotExecuted", trace)], processExit: 8);
        Flag(skip, "processExitTolerated").ShouldBeTrue(identity + " must retain its expected Windows skip.");

        var policy = NightlyPolicy.Read(Repo, "").Object;
        var node = new PlainObject(("ClassName", className), ("Method", method));
        NightlyPolicy.NodeExcluded(node, NightlyPolicy.ProfileExclusions(policy, "rc", suite, "windows"))
            .ShouldBeTrue(identity + " must be excluded before Windows rc chunking.");
        NightlyPolicy.NodeExcluded(node, NightlyPolicy.ProfileExclusions(policy, "rc", suite, "linux"))
            .ShouldBeFalse(identity + " must remain required on Linux.");
    }

    [Test]
    public void Non_utf8_filename_skip_is_tolerated_only_on_Windows()
    {
        const string identity = "Antiphon.Tests.Checkpoints.CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read";
        const string trace = "Skipped: non-UTF-8 file names need a byte-named filesystem";
        var skip = Row(identity, "NotExecuted", trace);
        var windows = Verdict([skip], platform: "windows");
        Flag(windows, "coverageComplete").ShouldBeTrue(Joined(windows["reasons"]));
        var tolerated = PsValue.AsArray(windows["toleratedSkips"]).Single();
        PsValue.Str(PsValue.Prop(tolerated, "identity")).ShouldBe(identity);
        PsValue.Str(PsValue.Prop(tolerated, "reasonClass")).ShouldBe("platform");

        Joined(Verdict([skip], platform: "linux")["reasons"]).ShouldBe("unexecuted-outcome:" + identity);
        Joined(Verdict([Row(identity, "NotExecuted", trace + " changed")])["reasons"]).ShouldBe("unexecuted-outcome:" + identity);
    }

    [Test]
    public void Windows_qualification_tolerates_the_three_linux_only_witnesses()
    {
        const string handleProbe = "Antiphon.Tests.Scripts.ScriptHarnessHandleProbeTests.Early_exit_reports_process_and_receipt_evidence";
        var verdict = Verdict([
            Row(handleProbe, "NotExecuted", "Skipped: This fake child uses a Linux shell."),
            Row(handleProbe, "NotExecuted", "Skipped: This fake child uses a Linux shell."),
            Row("Antiphon.Tests.Checkpoints.EvidenceFolderTests.generated_replay_preserves_native_property_arguments",
                "NotExecuted", "Skipped: Native Linux shell argument witness."),
        ]);

        Flag(verdict, "coverageComplete").ShouldBeTrue(Joined(verdict["reasons"]));
        PsValue.AsArray(verdict["toleratedSkips"]).Length.ShouldBe(3);
    }

    // Each source census uses its own git grep and syntax walk. Only the two reason checks
    // share the nightly reader's mutable method index, so keep those together and in order.
    [Test, ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void Committed_windows_skip_roster_names_unique_tests_in_source()
    {
        var rows = new NightlyCaseRows();
        var committed = NightlyChunkVerdict.SkipRoster(RosterPath);
        var windows = committed.Where(e => PsValue.Str(PsValue.Prop(e, "platform")) == "windows").ToArray();
        var unique = windows.Select(e => PsValue.Str(PsValue.Prop(e, "test"))).Distinct(StringComparer.Ordinal).Count();
        var gaps = NightlyExpectedSkips.SourceGaps(Repo, "windows", committed, null);
        rows.Check(windows.Length > 0 && unique == windows.Length && gaps.Length == 0, "EPS census-matches-source",
            "windows=" + windows.Length + " unique=" + unique + " gaps=" + string.Join(",", gaps));
        rows.ShouldAllPass(1);
    }

    [Test, ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void Source_census_reports_only_the_planted_missing_method()
    {
        var rows = new NightlyCaseRows();
        var committed = NightlyChunkVerdict.SkipRoster(RosterPath);
        var planted = committed.Append(Entry("windows", Missing, "gone")).ToArray();
        var plantedGaps = NightlyExpectedSkips.SourceGaps(Repo, "windows", planted, null);
        rows.Check(plantedGaps.Length == 1 && plantedGaps[0] == Missing, "EPS census-reports-missing", string.Join(",", plantedGaps));
        rows.ShouldAllPass(1);
    }

    private static void CheckReasonsAndDrift(NightlyCaseRows rows, object[] committed)
    {
        var reasonGaps = NightlyExpectedSkips.ReasonGaps(Repo, "windows", committed, null);
        rows.Check(reasonGaps.Length == 0, "EPS reason-text-matches-source", string.Join(",", reasonGaps));

        const string wrongId = "Antiphon.Tests.Scripts.RemoteScriptContractTests.C1105_Resume_extraction_is_closed";
        var wrongReason = committed.Select(e => PsValue.Str(PsValue.Prop(e, "test")) == wrongId
            ? Entry("windows", wrongId, "not-the-method-skip-text") : e).ToArray();
        var wrongGaps = NightlyExpectedSkips.ReasonGaps(Repo, "windows", wrongReason, null);
        rows.Check(wrongGaps.Contains(wrongId), "EPS reason-text-reports-mismatch", string.Join(",", wrongGaps));

        var drift = NightlyExpectedSkips.RosterDrift(Repo, committed, null);
        var overlap = PsValue.AsArray(PsValue.Prop(drift, "Overlap"));
        var mismatches = PsValue.AsArray(PsValue.Prop(drift, "Mismatches")).Select(PsValue.Str).ToArray();
        // The expected overlap comes from the compiled WindowsUnitSkipRoster entries, independent of the scanner's
        // source regex, so adding a roster method (CARD-2436) does not need a hand-edited count here.
        var compiledIdentities = typeof(Antiphon.Tests.Scripts.WindowsUnitSkipRoster)
            .GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Where(field => field.FieldType == typeof(Antiphon.Tests.Scripts.WindowsUnitSkipRoster.Entry[]))
            .SelectMany(field => (Antiphon.Tests.Scripts.WindowsUnitSkipRoster.Entry[])field.GetValue(null)!)
            .Select(entry => entry.Identity)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedOverlap = committed.Select(e => PsValue.Str(PsValue.Prop(e, "test")))
            .Where(compiledIdentities.Contains).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var actualOverlap = overlap.Select(PsValue.Str).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        rows.Check(expectedOverlap.Length > 0 && actualOverlap.SequenceEqual(expectedOverlap, StringComparer.OrdinalIgnoreCase)
                && mismatches.Length == 0, "EPS roster-drift-stable",
            "overlap=" + overlap.Length + " expected=" + expectedOverlap.Length + " mismatches=" + string.Join(",", mismatches)
            + " missing=" + string.Join(",", expectedOverlap.Except(actualOverlap, StringComparer.OrdinalIgnoreCase))
            + " extra=" + string.Join(",", actualOverlap.Except(expectedOverlap, StringComparer.OrdinalIgnoreCase)));

        var drifted = committed.Select(e => PsValue.Str(PsValue.Prop(e, "test")) == wrongId
            ? Entry(PsValue.Str(PsValue.Prop(e, "platform")), wrongId, "drifted-reason", "platform") : e).ToArray();
        var driftBad = PsValue.AsArray(PsValue.Prop(NightlyExpectedSkips.RosterDrift(Repo, drifted, null), "Mismatches")).Select(PsValue.Str).ToArray();
        rows.Check(driftBad.Contains(wrongId), "EPS roster-drift-reports-mismatch", string.Join(",", driftBad));
    }
}
