using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using CheckpointTooling = Antiphon.Checkpoints;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Scripts.ReleaseSelectionFixtures;

namespace Antiphon.Tests.Scripts;

public sealed class ImpactHistory : IDisposable
{
    internal readonly SelectionRepository Repo = new("impact-history");
    internal readonly string A, B, C, D;
    internal readonly AuthorityPolicy Policy;

    internal readonly Dictionary<string, string> Files;
    internal readonly PinnedBlob Blob;
    internal readonly string Direct, Whole, WindowsDirect, Elsewhere, Text;

    public ImpactHistory()
    {
        Repo.PutContractFiles();
        Repo.Put("version.json", ReleaseGateFixture.DefaultVersionFile);
        Repo.Put("tests/expected-platform-skips.json", """
            {"schema":1,"entries":[{"platform":"windows","test":"Cases.HTests.Linux","reasonPrefix":"Linux only."}]}
            """);
        Repo.Put("tests/impacted-classes.json", """
            {"schema":1,"kinds":[
              {"id":"hit","globs":["change.txt","windows-restart.txt"],"classes":["HTests","PhantomTests","TimingProbeTests"]},
              {"id":"elsewhere","globs":["elsewhere.txt"],"classes":["KTests","markdownpdfTests"]},
              {"id":"text","globs":["text.txt"],"classes":["KTests","PhantomTests"]},
              {"id":"first","globs":["direct.txt","windows-direct.txt"],"classes":["KTests"]},
              {"id":"excluded","globs":["windows-direct.txt","windows-restart.txt"],"classes":["C1981LeaseTempDriverTests","Card0168InteractiveProbeTests"]}]}
            """);
        Repo.Put("tests/derived-impact-index.json", """
            {"schema":1,"edges":[],"cappedPaths":[],"allowlist":["Directory.Build.props"]}
            """);
        Repo.Put("tests/Antiphon.Tests/Cases.cs", "public class HTests {}\npublic class KTests {}\npublic class Card0168InteractiveProbeTests {}\n");
        // The selector reads declarations by line: it takes a class out of fixture text, and books a class of a project
        // its catalog does not list under tests/Antiphon.Tests. Both are in every real selection.
        Repo.Put("tests/Antiphon.Tests/Fixtures.cs", "public static class Fixtures { public const string Source = \"\"\"\n    public class PhantomTests { }\n    \"\"\"; }\n");
        Repo.Put("tests/Antiphon.E2E/Fixtures.cs", "public static class Fixtures { public const string Source = \"\"\"\n    public class HTests { }\n    \"\"\"; }\n");
        foreach (var project in new[] { "Antiphon.Tests", "Antiphon.E2E", "Antiphon.MarkdownPdf.Tests", "Antiphon.TestTiming.Probe" })
            Repo.Put($"tests/{project}/{project}.csproj", "<Project />");
        Repo.Put("tests/Antiphon.MarkdownPdf.Tests/Pdf.cs", "public class markdownpdfTests { [Test] public void Runs() { } }\n");
        Repo.Put("tests/Antiphon.TestTiming.Probe/TimingProbeTests.cs", "public class TimingProbeTests { [Test] public void Runs() { } }\n");
        Repo.Put("tests/Antiphon.Tests.Checkpoints.Contracts/Driver.cs", "public class C1981LeaseTempDriverTests {}\n");
        foreach (var name in new[] { "Reset", "Rehome" })
        {
            var path = $"tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlot{name}Tests.cs";
            Repo.Put(path, File.ReadAllText(Path.Combine(NightlyPlanCases.Repo, path)));
        }
        Files = Directory.GetFiles(Path.Combine(Repo.Root, "tests"), "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(Repo.Root, p).Replace('\\', '/'), File.ReadAllText);
        Policy = ReleaseAuthority.PolicyFromBytes(File.ReadAllBytes(Path.Combine(Repo.Root, TestSelection.PolicyPath)));
        string Pin(string name)
        {
            Repo.Put("change.txt", name);
            Repo.Git("add", "--all");
            Repo.Git("commit", "-qm", name);
            return Repo.Git("rev-parse", "HEAD");
        }
        A = Pin("A");
        B = Pin("B");
        C = Pin("C");
        D = Pin("D");
        Blob = ReleaseAuthority.ReadPinnedBlob(Repo.Root, C);
        string Select(string path)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var options = ImpactedClassesOptions.Parse(["--path", path, "--repo", Repo.Root, "--release-uncapped", "--json"], Repo.Root, Repo.Root);
            ImpactedClasses.Run(options, NightlyHost.Production(output, error)).ShouldBe(0, error.ToString());
            return output.ToString();
        }
        Direct = Select("direct.txt");
        WindowsDirect = Select("windows-direct.txt");
        Elsewhere = Select("elsewhere.txt");
        Text = Select("text.txt");
        Whole = Select("Directory.Build.props");
    }

    public void Dispose() => Repo.Dispose();
}

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ImpactHistory>(Shared = SharedType.PerClass)]
public sealed class C2607ImpactReleaseTests(ImpactHistory history)
{
    private const string Line = "rc/2026-12-17.2", Run = "repair01-c", Source = "stopped1";
    private const string Tag = "v1.20261218.0-rc.1", Final = "v1.20261218.0";
    private const string Repository = ReleaseGateFixture.DefaultRepository;
    private const string Now = "2026-12-18T10:00:00Z";
    private static string Id(string sha) => "rc-2026-12-17.2-" + sha[..12];

    [Test]
    [Arguments((string?)null)]
    [Arguments("null")]
    [Arguments("A\u0007🤖")]
    [Arguments(@"A\u0007🤖")]
    public void C2901_Real_argument_slots_match_the_installed_writer(string? argument)
    {
        var uid = TestContext.Current!.Metadata.TestDetails.TestId;
        RcImpactCredit.TrxId(uid).ShouldBe(World.WriterId(uid));
        RcImpactCredit.TrxText($"Run({argument ?? "null"})").ShouldBe(
            argument is null or "null" ? "Run(null)" : @"Run(A\u0007🤖)");
    }

    [Test]
    public void C2901_A_literal_escape_cannot_supply_the_bell_cases_result()
    {
        using var crossed = new World(history, direct: true) { Crossed = true };
        crossed.Settle().CreditKind.ShouldBeEmpty();
        crossed.Reason.ShouldBe("impact-terminal-case");
    }

    [Test]
    public void C2901_Null_and_the_string_null_both_earn_credit()
    {
        using var genuine = new World(history, direct: true) { NullPair = true };
        genuine.StageGreen("two distinct UIDs displaying Run(null)");
    }

    [Test]
    [Arguments("crossed-id", true)]
    [Arguments("missing-diagnostic", true)]
    [Arguments("unlisted-skip", true)]
    [Arguments("crossed-id", false)]
    [Arguments("missing-diagnostic", false)]
    [Arguments("unlisted-skip", false)]
    public void C2901_First_restart_dispatches_the_unproved_group(string defect, bool stopped)
    {
        // Damage H before the journal and seed bind the TRX. Keep its class, method,
        // display and count intact. K is impacted and messaging is a valid cold pass.
        using var w = new World(history, live: true, stopped: stopped,
            skipOnlyOutcome: defect == "unlisted-skip" ? "Completed" : null, beforeStop: log =>
            {
                var stem = Path.Combine(log, "antiphon-H");
                if (defect == "missing-diagnostic")
                {
                    File.Delete(Path.Combine(stem + "-execution", "run.diag"));
                    return;
                }
                var path = stem + ".trx";
                var text = File.ReadAllText(path);
                var changed = defect == "crossed-id"
                    ? text.Replace(World.WriterId("H").ToString(), World.WriterId("other").ToString())
                    : text.Replace("Linux only.", "Unlisted.");
                changed.ShouldNotBe(text);
                File.WriteAllText(path, changed);
            });
        w.SkipOnlyOutcome = null;
        var result = w.Settle();
        var dispatched = Doc(w.Schedule)["entries"]!.AsArray().Select(e => e!["suite"] + "/" + e["chunk"]).ToArray();
        dispatched.ShouldContain("antiphon/H");
        dispatched.ShouldNotContain("messaging/messaging");
        Doc(w.Carry)["chunks"]!.AsArray().Select(e => e!["chunk"]!.ToString()).ShouldNotContain("H");
        result.CreditKind.ShouldBe("rc-release", w.Reason);
    }

    [Test]
    public void C2902_Three_runs_replay_and_credit_a_conservative_restart()
    {
        using var w = new World(history, live: true);
        w.StageGreen("first restart");
        // Corrupt just the supplied copy. The retained attempt still proves the other skips.
        Vary(w.Carry, doc =>
        {
            var rows = doc["chunks"]!.AsArray();
            rows.Add(rows.Single(r => r!["suite"]!.ToString() == "messaging")!.DeepClone());
        }, w.Next);
        var selection = Doc(w.Selection)["restart"]!;
        selection["run"]!.AsArray().Select(r => r!["suite"]!.ToString()).ShouldContain("messaging");
        selection["skip"]!.AsArray().Any(r => r!["passedSha"]!.ToString() == history.B).ShouldBeTrue();
        w.Replay().ShouldBe((0, "ACCEPTED"));
        w.StageGreen("second restart");
        Doc(w.Schedule)["entries"]!.AsArray().Select(e => e!["suite"]!.ToString()).ShouldContain("messaging");
    }

    [Test]
    [Arguments("missing-origin")]
    [Arguments("non-ancestor")]
    [Arguments("unbound-attempt")]
    public void C2902_Unproved_chain_reopens_the_inherited_group(string defect)
    {
        using var w = new World(history);
        w.StageGreen();
        if (defect == "missing-origin") File.Delete(Path.Combine(w.OldLog, "antiphon-K.trx"));
        if (defect == "non-ancestor") w.NonAncestor = true;
        if (defect == "unbound-attempt") File.Delete(Path.Combine(w.Attempt, "selection-attempt.json"));
        w.Next();
        Doc(w.Selection)["restart"]!["run"]!.AsArray().Select(r => r!["chunk"]!.ToString()).ShouldContain("K2");
        Doc(w.Carry)["chunks"]!.AsArray().Select(r => r!["chunk"]!.ToString()).ShouldNotContain("K2");
    }

    [Test]
    public void C2607_TrxPreservesSupplementaryCharactersInCaseNames()
    {
        // The eleven passed cases refused when replaying the 2026-12-30 Windows restart.
        const string candidate = "Candidate_pattern_lowers_ascii_and_wildcards_unfoldable_code_points";
        const string prefilter = "Prefilter_stays_bounded_to_spellings_of_equal_length_and_ascii_text";
        string[] names =
        [
            "GH289_an_alias_is_one_to_three_characters_without_spaces(🤖, True)",
            candidate + "(C:/𐐀x, c:/_x)",
            candidate + "(C:/𠀀x/é组, c:/𠀀x/_组)",
            prefilter + "(C:/𐐀, c:/é, True)",
            prefilter + "(C:/𐐀, c:/ab, False)",
            prefilter + @"(c:/𠀀x/, C:\𠀀x, True)",
            prefilter + "(C:/𠀀x, c:/𠀀X/, True)",
            prefilter + "(C:/𠀀x, c:/𠀁x, False)",
            prefilter + "(C:/𠀁x, c:/𠀀x, False)",
            prefilter + "(C:/𠀀𐐀, c:/𠀀𐐨, True)",
            prefilter + "(C:/𐐀𠀀, c:/𐐨𠀁, False)",
            "🤖start", "end🤖"
        ];
        names.Select(RcImpactCredit.TrxText).ToArray().ShouldBe(names);
        RcImpactCredit.TrxText("\ud83eA\udd16").ShouldBe(@"\ud83eA\udd16");
        RcImpactCredit.TrxText("\u0007🤖\ud83e").ShouldBe(@"\u0007🤖\ud83e");
    }

    [Test]
    public void C2607_RestartAttemptMatchesExecutor()
    {
        using var w = new World(history);
        var bound = NightlyRun.SelectionAttempt(w.RequestMap());
        var selection = ReadJson(bound.SelectionPath);
        Field(selection, "effectiveMode").ShouldBe("Impact", "sealed-mode");
        foreach (var path in new[] { bound.SelectionPath, bound.SelectionAttemptPath })
        {
            var doc = Doc(path);
            foreach (var key in new[] { "coverageScope", "requestedMode", "effectiveMode" }) doc[key]!.ToString().ShouldBe("Impact");
            doc["fallbackReasons"]!.AsArray().Count.ShouldBe(0);
        }
        var plan = Doc(bound.SelectionPath);
        plan["executionEvidence"]!.GetValue<bool>().ShouldBeFalse();
        plan["sourceRunId"]!.ToString().ShouldBe(Source);
        plan["oldSha"]!.ToString().ShouldBe(history.B);
        var retained = Path.Combine(w.Attempt, QualificationRestart.SelectionFile);
        var seed = Path.Combine(w.Attempt, QualificationRestart.SeedFile);
        foreach (var (path, field) in new[] { (w.Selection, "impactDigest"), (w.Carry, "carryDigest"), (w.Seed, "seedDigest") })
        {
            File.ReadAllBytes(Path.Combine(w.Attempt, Path.GetFileName(path))).ShouldBe(File.ReadAllBytes(path));
            plan[field]!.ToString().ShouldBe(NightlyPaths.FileSha256(path));
        }
        Doc(bound.SelectionAttemptPath)["selectionDigest"]!.ToString().ShouldBe(NightlyPaths.FileSha256(bound.SelectionPath));
        NightlyRun.SelectionAttempt(w.RequestMap()).SelectionAttemptDigest.ShouldBe(NightlyPaths.FileSha256(bound.SelectionAttemptPath));
        var request = ReleaseSelectionRequest.From(w.RequestMap());
        Bind(request);
        request.ImpactSelectionPath = retained;
        request.PriorFailuresPath = seed;
        ReleaseSelectionAttempt.Read(request);
        Replace(retained, "{", " {", () => Should.Throw<NightlyRefusal>(() => ReleaseSelectionAttempt.Read(request), "swapped-bytes").Message.ShouldContain("selection-hop-impact-digest"));
        Replace(w.Selection, "{", " {", () =>
            Should.Throw<NightlyRefusal>(() => NightlyRun.SelectionAttempt(w.RequestMap()), "rebind-conflict").Message.ShouldContain("attempt-conflict"));
        foreach (var (key, value) in new (string, object)[] { ("PriorFailuresDigest", ""), ("AcceptCrossCandidateSeed", false), ("RunId", "../bad"), ("CandidateId", "a/b"), ("ReleaseRoot", Path.Combine(history.Repo.Root, "ignored")) })
        {
            var map = w.RequestMap();
            map[key] = value;
            Should.Throw<NightlyRefusal>(() => NightlyRun.SelectionAttempt(map), key);
        }
        var original = w.Attempt + ".original";
        Directory.Move(w.Attempt, original);
        ReleaseGateFixture.DirectoryLink(w.Attempt, original);
        try { Should.Throw<NightlyRefusal>(() => ReleaseSelectionAttempt.Read(request), "linked-input"); }
        finally { Directory.Delete(w.Attempt); Directory.Move(original, w.Attempt); }
        Should.Throw<NightlyRefusal>(() => ReleaseSelectionAttempt.Read(Copy(request, r => r.SelectionMode = "Full"))).Message.ShouldContain("scope");
        Should.Throw<NightlyRefusal>(() => ReleaseSelectionAttempt.Read(Copy(request, r => r.SelectionDigest = new string('0', 64)))).Message.ShouldContain("digest");

        NightlyTestsWorld.CopyPolicyProjects(w.Night.Clone);
        File.WriteAllText(Path.Combine(w.Night.Clone, "scripts", "nightly-run.ps1"), "# private hop");
        NightlyTestsOptions? received = null;
        w.OnHop = options => received = options;
        w.Settle(o =>
        {
            // The recording launcher has no Git stdout or build outputs for selected-mode preparation.
            o.RcBuildMode = RcPrerequisiteBuild.Clean;
            o.SelectionAttemptPath = bound.SelectionAttemptPath;
            o.SelectionAttemptDigest = bound.SelectionAttemptDigest;
            o.SelectionPath = bound.SelectionPath;
            o.SelectionDigest = bound.SelectionDigest;
            o.ImpactSelectionPath = retained;
        }).ExitCode.ShouldBe(0, w.Night.TraceText);
        received.ShouldNotBeNull();
        File.Exists(w.Selection).ShouldBeFalse();
        received.ImpactSelectionPath.ShouldBe(retained, "bound-hop");
        received.PriorFailuresPath.ShouldBe(seed);
        var preparedSuites = new List<string>();
        var starts = new List<string>();
        NightlyRunState? impactState = null;
        var bindings = NightlyTestsWorld.SeamedBindings();
        bindings.ImpactSteps = state => new NightlyDispatchSteps
        {
            Prepare = (id, _) =>
            {
                preparedSuites.Add(id);
                string[] names = id switch
                {
                    "antiphon" => ["F", "U", "H", "K", "N"],
                    "scripts" or "client" => ["all"],
                    _ => [id.Replace("-", "")]
                };
                // The stopped world planned K and its K-B case (CARD-2741 carries by case identity), so the seam plans both.
                var planned = names.Select(n => (n == "K" ? new[] { "K", "K-B" } : [n])
                    .Select(uid => new PlainObject(("Uid", uid), ("ClassName", "Cases." + n + "Tests"), ("Method", "Run"))).ToArray()).ToArray();
                var chunks = names.Select((n, i) => new PlainObject(("id", n is "F" or "K" ? n + "2" : n),
                    ("classes", new[] { "Cases." + n + "Tests" }), ("nodes", planned[i]))).ToArray();
                return new PlainObject(("id", id), ("nodes", planned.SelectMany(x => x).ToArray()), ("chunks", chunks));
            },
            RunChunk = (suite, chunk) =>
            {
                impactState = state;
                preparedSuites.ShouldBe(history.Policy.RequiredSuites);
                var id = Field(suite, "id");
                var name = Field(chunk, "id");
                starts.Add(id + "/" + name);
                state.SuiteResults.Add(Map(("id", id), ("chunk", name), ("result", "pass"), ("exitCode", 0), ("skipped", false), ("timedOut", false)));
            },
            Complete = _ => { }
        };
        received.LogRoot = Path.Combine(w.Night.Logs, "receiver");
        var prepared = NightlyTests.Run(received, w.Night.Host(), bindings);
        prepared.ExitCode.ShouldBe(0, prepared.Refusal + string.Join(",", prepared.Reasons));
        prepared.Selected.ShouldBe(history.Policy.RequiredSuites);
        starts.ShouldBe(["antiphon/F2", "antiphon/U", "antiphon/H", "antiphon/N", "client/all", "scripts/all"]);
        var receiver = Doc(prepared.SummaryPath);
        receiver["coverageScope"]!.ToString().ShouldBe("Impact");
        receiver["selectionAttemptDigest"]!.ToString().ShouldBe(bound.SelectionAttemptDigest);
        receiver["suites"]!.AsArray().Count.ShouldBe(6);
        receiver["seamed"]!.GetValue<bool>().ShouldBeTrue();
        Doc(Path.Combine(received.LogRoot, "dispatch-schedule.json"))["entries"]!.AsArray()[0]!["priorFailure"]!.GetValue<bool>().ShouldBeTrue();
        // Drive one native chunk with the receiver's actual Impact settings and a recording host.
        using (var native = new NightlyChunkWorld())
        {
            var state = impactState.ShouldNotBeNull();
            state.Host = native.Host;
            state.StartedAt = native.Context().StartedAt;
            state.PublishObservation = native.Published.Add;
            var chunk = NightlyChunkWorld.Chunk("producer");
            new NightlySuiteRunner(state).RunChunk(new NightlyPreparedSuite(native.Suite(), [chunk]), chunk);
            var produced = (IDictionary)state.SuiteResults.Last();
            var stem = Path.Combine(received.LogRoot, "antiphon-producer");
            var diagnostic = Path.Combine(stem + "-execution", "log.diag");
            produced["executionDiagnostic"].ShouldBe(diagnostic);
            produced["executionDiagnosticDigest"].ShouldBe(NightlyPaths.FileSha256(diagnostic));
            produced["trxDigest"].ShouldBe(NightlyPaths.FileSha256(stem + ".trx"));
        }
        received.SelectionDigest = new string('e', 64);
        var bad = NightlyTests.Run(received, w.Night.Host(), NightlyTestsWorld.SeamedBindings());
        bad.Refusal.ShouldContain("selection-hop-digest");
        bad.LaunchCount.ShouldBe(0);
    }

    [Test]
    public void C2607_RepairedRunEarnsCredit()
    {
        using var w = new World(history);
        var sentinels = ReleaseGatePublication.MasterStateFiles(Path.Combine(w.Night.Root, "master")).Append(w.Night.LastGreenPath).ToArray();
        foreach (var file in sentinels) Write(file, new { sentinel = file });
        var hashes = sentinels.Select(NightlyPaths.FileSha256).ToArray();
        File.WriteAllText(Path.Combine(w.Night.Clone, "scripts", "nightly-run.ps1"), "# self hop");
        var parent = w.Settle();
        parent.Phase.ShouldBe("hop");
        parent.ExitCode.ShouldBe(0, w.Night.TraceText);
        var result = w.Child.ShouldNotBeNull();
        (result.ExitCode, result.TestsPassed, result.ReportDelivered).ShouldBe((0, true, true), result.Refusal + w.Night.TraceText);
        result.CreditKind.ShouldBe("rc-release", "repair-credit " + w.Reason);
        var last = Doc(w.Night.LastRunPath);
        last["creditKind"]!.ToString().ShouldBe("rc-release", "hop-credit");
        var completion = NightlyRun.ResultRecord(parent);
        Field(completion, "nativeRunId").ShouldBe(Run);
        Field(completion, "sha").ShouldBe(history.C);
        Field(completion, "creditKind").ShouldBe("rc-release", "parent-credit");
        var green = Doc(w.Green);
        foreach (var doc in new[] { last, green, Doc(w.Facts) })
        {
            doc["runId"]!.ToString().ShouldBe(Run);
            doc["sha"]!.ToString().ShouldBe(history.C);
            doc["candidateId"]!.ToString().ShouldBe(Id(history.C));
            doc["coverageScope"]!.ToString().ShouldBe("Impact");
            doc["timingRoot"]!.ToString().ShouldBe(w.Timing);
            doc["logDir"]!.ToString().ShouldBe(w.Log);
        }
        green["gateCredit"]!.GetValue<bool>().ShouldBeTrue();
        green["impactDigest"]!.ToString().Length.ShouldBe(64);
        green["selectedOutsideRc"]!.AsArray().Select(v => v!.ToString()).ShouldHaveSingleItem()
            .ShouldStartWith("TimingProbeTests | tests/Antiphon.TestTiming.Probe | Existing CARD-1514 timing probe");
        sentinels.Select(NightlyPaths.FileSha256).ShouldBe(hashes);
        w.Validations.Count.ShouldBe(2);
        foreach (var args in w.Validations) args.ShouldBe(["validate", "--evidence", args[2], "--expected-source-sha", history.C, "--verify-pack"]);
        w.Validations.Select(a => a[2]).Distinct().Count().ShouldBe(2);

        foreach (var (field, value, reason) in new (string, JsonNode?, string)[] {
            ("phase", "running", "impact-scope"), ("seamed", true, "impact-seamed"), ("noReport", true, "impact-noReport"),
            ("partial", true, "impact-partial"), ("diagnostic", true, "impact-diagnostic"), ("requestedSelectionMode", "Incremental", "impact-scope"),
            ("runId", null, "impact-run-identity"), ("policyHash", "", "policy-hash-mismatch"), ("exitCode", "0", "impact-exit"),
            ("reportExit", 3, "impact-exit"), ("testExit", 1, "impact-exit"), ("testsPassed", "true", "impact-flag"),
            ("reportDelivered", false, "impact-flag"), ("coverageComplete", false, "impact-flag"), ("logDir", w.Root, "impact-log-root"),
            ("completedAt", "2026-12-18T10:02:01Z", "impact-time"), ("startedAt", "2026-12-18T10:00:01Z", "impact-time") })
            w.Reject(w.Facts, d => d[field] = value, reason, field switch { "seamed" => "seamed-run", "completedAt" => "future-end", "testsPassed" => "typed-result", _ => field });
        w.Reject(w.Summary, d => d["seamed"] = true, "impact-summary-seamed", "seamed-summary");
        w.Reject(w.Summary, d => d["testsPassed"] = "true", "impact-summary-flag", "typed-summary");
        Missing(w.Plan, () => w.Refuse("impact-plan-suite", "missing-suite"));
        w.Reject(w.Discovery, d => { var n = d["nodes"]!.AsArray(); var extra = n[0]!.DeepClone(); extra["uid"] = "extra"; extra["method"] = "Extra"; n.Add(extra); }, "impact-plan-roster", "missing-member");
        Missing(w.Schedule, () => w.Refuse("impact-schedule-missing", "missing-schedule"));
        w.Reject(w.Schedule, d => d["attempt"] = "2", "impact-schedule-identity", "attempt");
        w.Reject(w.Schedule, d => d["historyFallbackReason"] = "fallback", "impact-schedule-history", "fallback");
        w.Reject(w.Schedule, d => d["unresolved"]!.AsArray().Add("F"), "impact-schedule-history", "unresolved");
        w.Reject(w.Schedule, d => d["entries"]![0] = d["entries"]![1]!.DeepClone(), "impact-schedule-order", "priority");
        w.Reject(w.Summary, d => d["suites"]!.AsArray().Add(d["suites"]![2]!.DeepClone()), "impact-duplicate-result", "duplicate-result");
        w.Reject(w.Summary, d => d["suites"]!.AsArray().RemoveAt(0), "impact-result-missing", "missing-result");
        w.Reject(w.Summary, d => d["suites"]![0]!["timedOut"] = true, "impact-result-failed", "timeout");
        var trx = Path.Combine(w.Log, "antiphon-H.trx");
        Replace(trx, "Linux only.", "unknown", () => w.Refuse("impact-native-verdict", "unexpected-skip"));
        Replace(trx, "name=\"Run\"", "name=\"Different\"", () => w.Refuse("impact-native-identity", "wrong-identity"));
        Replace(trx, "total=\"2\"", "total=\"7\"", () => w.Refuse("impact-native-verdict", "wrong-counter"));
        var pack = Path.Combine(w.RunnerPack, "report.json");
        w.InvalidPack = true;
        w.Refuse("impact-linux-validation", "pack-failed");
        w.InvalidPack = false;
        Missing(pack, () => w.Refuse("impact-linux-report", "no-pack"));
        w.Reject(pack, d => d["source"]!["sourceMode"] = "head", "impact-linux-source", "strict-source");
        w.Reject(pack, d => d["source"]!.AsObject().Remove("sourceMode"), "impact-linux-source", "implicit-source");
        w.Reject(pack, d => d["builds"]![0]!["source"]!["buildSource"] = "unknown", "impact-linux-source", "build");
        w.Reject(pack, d => d["commit"] = history.B, "impact-linux-host", "wrong-pin");
        w.Reject(pack, d => d["host"]!["os"] = "Windows", "impact-linux-host", "linux-host");
        foreach (var scope in new[] { "", "Full", "PlatformDiagnostic" })
        {
            using var other = new World(history);
            other.SummaryChange = d =>
            {
                if (scope == "") d.Remove("coverageScope");
                else d["coverageScope"] = scope;
                if (scope == "PlatformDiagnostic") d["platform"] = "linux";
            };
            var refusal = other.Settle();
            refusal.CoverageScope.ShouldBe(scope, "linux-scope");
            refusal.CreditKind.ShouldBeEmpty();
            File.Exists(other.Green).ShouldBeFalse();
        }
        using var blocked = new World(history);
        Directory.CreateDirectory(blocked.Green);
        var denied = blocked.Settle();
        denied.GreenPath.ShouldBeNullOrEmpty("write-failed");
        denied.CreditKind.ShouldBeEmpty();
        blocked.Reason.ShouldBe("green-write-failed");
        using var failed = new World(history);
        failed.Night.ReportExit = 3;
        Write(failed.Green, new { runId = "earlier" });
        failed.Settle().ExitCode.ShouldBe(3, "report-exit");
        Doc(failed.Green)["runId"]!.ToString().ShouldBe("earlier");
        history.ShouldSatisfyAllConditions(
            h => StoppedCarry(h, false),
            h => StoppedCarry(h, true),
            h => WindowsSelection(h, direct: true),
            h => WindowsSelection(h, direct: false),
            h => DuplicateObservation(h, impact: false, failed: true),
            h => DuplicateObservation(h, impact: true, failed: true),
            h => DuplicateObservation(h, impact: true, failed: false),
            h => ProjectedDuplicate(h, impact: false),
            h => ProjectedDuplicate(h, impact: true),
            h =>
            {
                using var real = new World(h);
                var journal = Path.Combine(real.Candidate, "candidate.json");
                var original = File.ReadAllBytes(journal);
                Doc(journal)["pushed"]!.GetValue<bool>().ShouldBeFalse();
                real.StageGreen("long-lived-journal");
                real.Publish().Published.ShouldBeTrue("journal-publish");
                real.Promote().Promoted.ShouldBeTrue("journal-promote");
                File.ReadAllBytes(journal).ShouldBe(original);
            },
            h =>
            {
                using var fixture = new World(h) { Decorated = true };
                fixture.StageGreen("constructor-discovery");
            },
            h =>
            {
                using var missing = new World(h, direct: true) { OmitSelected = true };
                missing.Settle().CreditKind.ShouldBeEmpty("joint-omission");
                missing.Reason.ShouldBe("impact-selected-class: declared in the booked project, compiled into it or under no project");
            },
            h =>
            {
                // The selector books it under Antiphon.Tests, so a first cut never dispatches its real suite.
                using var elsewhere = new World(h, direct: true, elsewhere: true);
                elsewhere.Settle().CreditKind.ShouldBeEmpty("another project's class");
                elsewhere.Reason.ShouldBe("impact-selected-class: a group of a suite that discovered it was not dispatched", "its suite did not run");
            },
            _ => w.RejectProof(Path.Combine(w.Candidate, "candidate.json"), d => d["remoteUrl"] = "https://github.com/other/repo",
                "impact-journal-pin", "journal-origin"),
            _ => w.RejectProof(w.Plan, d => d["assemblyDigest"] = new string('a', 64), "impact-plan-assembly", "assembly-binding"),
            h =>
            {
                using var prefix = new World(h, direct: true) { Invariant = true };
                prefix.StageGreen("invariant-complete");
                prefix.RejectProof(prefix.Schedule, d => d["invariantPrefix"]!["complete"] = false, "impact-invariant-prefix", "prefix-incomplete");
                prefix.RejectProof(prefix.Summary, d => d["suites"]![0]!["observedInvariantUids"] = new JsonArray(), "impact-invariant-uids", "prefix-observed");
            },
            h =>
            {
                using var parameter = new World(h, direct: true);
                parameter.StageGreen("parameter-pass");
                var diag = Path.Combine(parameter.Log, "antiphon-K-execution", "run.diag");
                var results = Path.Combine(parameter.Log, "antiphon-K.trx");
                Replace(results, "Run(B)", "Run(A)", () =>
                    Replace(diag, "K-B", "K-other", () => parameter.DenyProof("impact-terminal-uid", "both-substituted")));
                Replace(diag, "K-B", "K-other", () => parameter.DenyProof("impact-terminal-uid", "parameter-substitution"));
                Replace(diag, "Passed", "Failed", () => parameter.DenyProof("impact-terminal-outcome", "terminal-failed"));
                Replace(results, "Run(B)", "Run(A)", () => parameter.DenyProof("impact-terminal-case", "trx-only-duplicate"));
                parameter.RejectProof(parameter.Summary, d =>
                {
                    var row = d["suites"]![0]!.AsObject();
                    row.Remove("executionDiagnostic");
                    row.Remove("executionDiagnosticDigest");
                    row.Remove("trxDigest");
                }, "impact-execution-digest", "missing-binding");
                Replace(results, "Run(B)", "Run(C)", () =>
                    Replace(diag, "Run(B)", "Run(C)", () => parameter.DenyProof("impact-execution-digest", "changed-pair")));
            },
            _ => Replace(Path.Combine(w.OldLog, "antiphon-K.trx"), "Run(B)", "Run(C)", () =>
                w.DenyProof("impact-terminal-case", "carried-trx-only-substitution")),
            _ => Replace(Path.Combine(w.OldLog, "antiphon-K-execution", "run.diag"), "K-B", "K-other", () =>
                w.DenyProof("impact-terminal-uid", "carried-parameter")),
            _ => Replace(Path.Combine(w.Log, "antiphon-H-execution", "run.diag"), "Passed", "Failed",
                () => w.DenyProof("impact-terminal-outcome", "terminal-disagreement")),
            _ => w.RejectProof(pack, d => d["builds"]!.AsArray().Clear(), "impact-linux-build", "missing-build"),
            _ => w.RejectProof(pack, d => d["rows"]!.AsArray().RemoveAt(1), "impact-linux-rows", "missing-filter"),
            _ => w.RejectProof(pack, d => d["rows"]![1]!["build"] = "other", "impact-linux-build", "row-build"),
            _ => w.RejectProof(pack, d => d["rows"]![1]!["filter"] = "/*/*/Unrelated/Run", "impact-linux-filter", "wrong-filter"),
            _ => w.RejectProof(pack, d => d["rows"]![1]!["trx"] = d["rows"]![2]!["trx"]!.DeepClone(), "impact-linux-binding", "report-trx"),
            _ => Replace(w.CensusTrx, World.WriterId("uid0").ToString(), World.WriterId("stale0").ToString(), () => w.DenyProof("impact-linux-binding", "stale-result")),
            _ => w.VaryCensus("2026-12-18", "2026-12-17", "impact-linux-binding", "old-execution"),
            _ => w.VaryCensus("notExecuted=\"0\"", "notExecuted=\"1\"", "impact-linux-trx", "linux-counters"));
        using var cold = new World(history, badCold: true);
        cold.Settle().CreditKind.ShouldBeEmpty("cold-verdict");
        cold.Reason.ShouldBe("impact-origin-verdict");
        foreach (var answer in new[] { "error", history.D + "\trefs/heads/" + Line })
        {
            using var moved = new World(history) { HeadAnswer = answer };
            moved.Settle().CreditKind.ShouldBeEmpty();
            moved.Reason.ShouldContain("remote-candidate");
        }
    }

    private static void WindowsSelection(ImpactHistory history, bool direct)
    {
        var label = direct ? "windows-direct" : "windows-restart";
        using var w = new World(history, direct: direct, windowsExclusions: true);
        w.StageGreen(label);
        var path = Path.Combine(w.Log, "checkpoint-contracts-profile.discovery.json");
        w.RejectProof(path, d =>
        {
            var nodes = d["nodes"]!.AsArray();
            var extra = nodes.Single(n => n!["uid"]!.ToString() == "driver-1")!.DeepClone();
            extra["uid"] = "required";
            extra["method"] = "StillEligible";
            nodes.Add(extra);
        }, "impact-plan-roster", label + "-partial");
        w.RejectProof(path, d =>
        {
            var nodes = d["nodes"]!.AsArray();
            foreach (var uid in new[] { "driver-1", "driver-2" })
                nodes.Remove(nodes.Single(n => n!["uid"]!.ToString() == uid));
        }, "impact-selected-class: declared in the booked project, compiled into it or under no project", label + "-missing");
    }

    private static void DuplicateObservation(ImpactHistory history, bool impact, bool failed)
    {
        var label = $"stopped-duplicate impact={impact} failed={failed}";
        using var w = new World(history, stopped: true, impactSource: impact, earlierFailure: failed);
        Doc(w.Carry)["chunks"]!.AsArray().Single(c => c!["chunk"]!.ToString() == "K")!["passedSha"]!.ToString().ShouldBe(history.B);
        var result = w.Settle();
        (result.TestsPassed, result.ReportDelivered).ShouldBe((true, true), label);
        result.CreditKind.ShouldBeEmpty(label);
        w.Reason.ShouldBe("impact-stopped-duplicate", label);
        File.Exists(w.Green).ShouldBeFalse(label);
    }

    private static void ProjectedDuplicate(ImpactHistory history, bool impact)
    {
        var label = impact ? "projected-impact" : "projected-full";
        using var w = new World(history, stopped: true, impactSource: impact, earlierFailure: true);
        var timing = Path.Combine(w.Night.Logs, "timing-" + Source);
        var journal = TestPhaseJournal.JournalRoot(timing);
        var projection = TestPhasePublication.CompleteProjection(w.OldLog, timing, "stopped",
            new TestPhasePublicationScope { QualificationTimingRoot = timing });
        projection.Refused.ShouldBeFalse(projection.Reason);
        var raw = projection.Records.Cast<TestPhaseJournalRecord>().Where(r => r.FreshChunk == "K").ToArray();
        raw.Select(r => JsonNode.Parse(r.FreshJson)!["exitCode"]!.GetValue<int>()).ShouldBe(new[] { 1, 0 }, label);
        var rows = Doc(Path.Combine(timing, "groups-executed.json"))["chunks"]!.AsArray();
        rows.Count.ShouldBe(projection.Records.Count - 1, label);
        rows.Single(c => c!["chunk"]!.ToString() == "K")!["exitCode"]!.GetValue<int>().ShouldBe(0, label);
        Doc(Path.Combine(timing, "groups-executed.state.json"))["publicationComplete"]!.GetValue<bool>().ShouldBeTrue(label);
        Doc(w.Carry)["chunks"]!.AsArray().Single(c => c!["chunk"]!.ToString() == "K")!["passedSha"]!.ToString().ShouldBe(history.B);

        var held = Path.Combine(w.Night.Root, "held-journal");
        Directory.Move(journal, held);
        Directory.Exists(journal).ShouldBeFalse();
        const string reason = "impact-stopped-execution";
        var result = w.Settle();
        (result.ExitCode, result.TestsPassed, result.ReportDelivered).ShouldBe((0, true, true), label);
        result.ShouldSatisfyAllConditions(
            r => r.CreditKind.ShouldBeEmpty(label),
            r => r.GreenPath.ShouldBeNullOrEmpty(label),
            _ => w.Reason.ShouldBe(reason, label),
            _ => Doc(w.Night.LastRunPath)["gateCredit"]!.GetValue<bool>().ShouldBeFalse(label),
            _ => File.Exists(w.Green).ShouldBeFalse(label),
            _ => w.Refuse(reason, label, Run, preview: true),
            _ =>
            {
                Directory.Move(held, journal);
                w.Refuse("impact-stopped-duplicate", label + "-restored", Run, preview: true);
                File.Move(Path.Combine(journal, projection.Generation, $"{raw[0].Sequence:D8}.json"), Path.Combine(w.Night.Root, "held-failure"));
                w.Refuse(reason, label + "-gap", Run, preview: true);
            });
    }

    private static void StoppedCarry(ImpactHistory history, bool impact)
    {
        using var stopped = new World(history, stopped: true, impactSource: impact);
        var timing = Path.Combine(stopped.Night.Logs, "timing-" + Source);
        File.Exists(Path.Combine(timing, "groups-executed.json")).ShouldBeFalse();
        var before = Tree(timing);
        stopped.StageGreen(impact ? "stopped-impact" : "stopped-full");
        stopped.Next();
        stopped.StageGreen("stopped-inherited");
        stopped.Publish(true).ExitCode.ShouldBe(0);
        Tree(timing).ShouldBe(before, "read-only-recovery");
        // LatestDiagnosticLog also considers non-.diag files in the execution directory.
        var folder = Path.Combine(stopped.OldLog, "antiphon-K-execution");
        var path = Path.Combine(folder, "run.diag");
        var held = Path.Combine(stopped.OldLog, "held.diag");
        File.Move(path, held);
        try
        {
            Directory.GetFiles(folder).ShouldBeEmpty();
            stopped.DenyProof("impact-execution-missing", "stopped-origin-proof");
            stopped.Refuse("impact-execution-missing", "stopped-origin");
        }
        finally { File.Move(held, path); }
    }

    [Test]
    public void C2760_Restart_reselects_a_failed_summary_even_for_listed_skips()
    {
        using var w = new World(history, elsewhere: true, skipOnlyOutcome: "Failed");
        File.ReadAllText(Path.Combine(w.OldLog, "antiphon-H.trx")).ShouldContain("outcome=\"Failed\"><Counters total=\"1\" executed=\"0\"");
        var run = Doc(w.Selection)["restart"]!["run"]!.AsArray().Single(c => c!["chunk"]!.ToString() == "H")!;
        run["why"]!.ToString().ShouldBe("failed");
        Doc(w.Carry)["chunks"]!.AsArray().Select(c => c!["chunk"]!.ToString()).ShouldNotContain("H");
    }

    [Test]
    public void C2760_Restart_carries_the_original_skip_only_group()
    {
        using var w = new World(history, elsewhere: true, skipOnlyOutcome: "Completed");
        var origin = Path.Combine(w.OldLog, "antiphon-H.trx");
        File.ReadAllText(origin).ShouldContain("outcome=\"Completed\"><Counters total=\"1\" executed=\"0\"");
        Doc(Path.Combine(w.OldLog, "summary.json"))["suites"]!.AsArray().Single(s => s!["chunk"]!.ToString() == "H")!["exitCode"]!.GetValue<int>().ShouldBe(8);
        var carried = Doc(w.Carry)["chunks"]!.AsArray().Single(c => c!["chunk"]!.ToString() == "H")!;
        carried["passedSha"]!.ToString().ShouldBe(history.B);
        carried["cases"]!.ToString().ShouldBe(RcImpactSelection.CaseDigest(["H"]));
        w.StageGreen("carry exit-8");
        Doc(w.Schedule)["entries"]!.AsArray().Select(e => e!["chunk"]!.ToString()).ShouldNotContain("H");
        w.Publish(true).ExitCode.ShouldBe(0);
        Replace(origin, "Linux only.", "Linux only. extra", () => w.Refuse("impact-origin-verdict", "carried reason"));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void C1963_Impact_accepts_only_listed_skips_on_first_cut_and_restart(bool firstCut)
    {
        using var w = new World(history, direct: firstCut, whole: firstCut) { SkipOnlyOutcome = "Failed" };
        w.StageGreen("exit-8");
        var trx = Path.Combine(w.Log, "antiphon-H.trx");
        File.ReadAllText(trx).ShouldContain("outcome=\"Failed\"><Counters total=\"1\" executed=\"0\"");
        w.Publish(true).ExitCode.ShouldBe(0);
        Replace(trx, "Linux only.", "Linux only. extra", () => w.Refuse("impact-native-verdict:exit-8", "wrong reason"));
        Replace(trx, "name=\"Linux\"", "name=\"Unlisted\"", () => w.Refuse("impact-native-verdict:exit-8", "unlisted"));
        w.Reject(w.Summary, d => d["suites"]!.AsArray().Single(s => s!["chunk"]!.ToString() == "H")!["exitCode"] = 1,
            "impact-native-verdict:exit-1", "crash");
        w.Reject(w.Plan, d => d["groups"]!.AsArray().Single(g => g!["chunk"]!.ToString() == "H")!["plannedTestIds"] = new JsonArray(),
            "impact-plan-members", "empty group");
    }

    // de5b80e9ff731394c948eeeda396e0285486cf7e..ee1243de4de533f9b85e835eddd2cfd1ba561cd1
    // HostLoadModel's capped remainder selected LiveStartupIntegrationTests. The catalog omitted its project.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void C2753_Green_dispatch_earns_credit_for_observability(bool firstCut)
    {
        using var w = new World(history, direct: firstCut, live: true);
        w.Replay().ShouldBe((0, "ACCEPTED"));
        w.StageGreen("observability");
        Doc(w.Schedule)["entries"]!.AsArray().Select(e => e!["suite"] + "/" + e["chunk"]).ShouldContain("observability/all");
        var selected = JsonNode.Parse(w.LiveSelection!)!["classes"]!.AsArray();
        selected.Select(e => e!["class"] + "/" + e["project"]).ShouldBe(
            ["KTests/tests/Antiphon.Tests", "LiveStartupIntegrationTests/tests/Antiphon.Observability.Tests"]);
        var damaged = Doc(w.Selection);
        damaged["ownership"]!.ToString().ShouldBe("declarations-v1");
        foreach (var row in damaged["classes"]!.AsArray()) row!["project"] = "tests/Antiphon.E2E";
        Write(w.Selection, damaged);
        var rejected = w.Replay();
        rejected.Exit.ShouldBe(1);
        rejected.Output.ShouldStartWith("REFUSED");
        rejected.Output.ShouldContain(firstCut ? "impact-range-replay" : "impact-plan-replay");
        if (firstCut)
        {
            rejected.Output.ShouldContain("tests/Antiphon.Tests/KTests");
            rejected.Output.ShouldContain("tests/Antiphon.Observability.Tests/LiveStartupIntegrationTests");
        }
    }

    // Repair round 2 of the CARD-1781 fixture branch: Impact 9bdb52ca completed checkpoint-contracts-all-group-2 with a
    // Windows skip its roster did not hold. Without the roster in the range the restart carries that group, and credit,
    // validating the carried result against its own pin, rejects it (the cold world). A range that repairs the roster
    // selects the class, so the restart runs the group fresh instead of carrying it, and the original result stays as it was.
    [Test]
    public void C2607_ClassOwedElsewhereFollowsDiscovery()
    {
        // D-1: the sources hold PhantomTests only as text (a generator or an escaped name looks the same), but e2e discovers it.
        using (var text = new World(history, direct: true, text: true))
        {
            text.Settle().CreditKind.ShouldBeEmpty("discovered elsewhere");
            text.Reason.ShouldBe("impact-selected-class: a group of a suite that discovered it was not dispatched", "a first cut never dispatches e2e");
        }
        // The restart runs the markdown-pdf group the stopped run left unrun, so the class owed there is paid.
        using var restart = new World(history, elsewhere: true);
        restart.StageGreen("elsewhere-restart");
        Doc(restart.Schedule)["entries"]!.AsArray().Select(e => e!["suite"] + "/" + e["chunk"]).ShouldContain("markdown-pdf/markdownpdf");
    }

    [Test]
    public void C2607_RosterRepairRunsTheGroupWithAnUnmatchedSkip()
    {
        using var cold = new World(history, badCold: true);
        var original = Path.Combine(cold.OldLog, "antiphon-K.trx");
        var bytes = File.ReadAllBytes(original);
        var pinned = new[] { new RcSkipEntry("Cases.HTests.Linux", "windows", "Linux only.", "") };
        RcChunkOutcome.Read(0, false, original, pinned, "windows").Reason.ShouldStartWith("unexecuted-outcome:Cases.KTests.Linux");

        using var repair = new SelectionRepository("roster-repair");
        const string Roster = "tests/expected-platform-skips.json";
        string Entry(string cls) => $$"""{"platform":"windows","test":"Cases.{{cls}}.Linux","reasonPrefix":"Linux only."}""";
        var before = repair.Commit("", "before", () =>
        {
            repair.Put("tests/impacted-classes.json", """{"schema":1,"kinds":[]}""");
            repair.Put("tests/derived-impact-index.json", """{"schema":1,"edges":[],"cappedPaths":[],"allowlist":[]}""");
            repair.Put("tests/Antiphon.Tests/Cases.cs", "namespace Cases;\npublic class HTests {}\npublic class KTests {}\n");
            repair.Put(Roster, "{\"schema\":1,\"entries\":[" + Entry("HTests") + "]}");
        });
        var after = repair.Commit(before, "roster repair", () => repair.Put(Roster, "{\"schema\":1,\"entries\":[" + Entry("HTests") + "," + Entry("KTests") + "]}"));
        var selected = JsonNode.Parse(QualificationRestart.Impacted(repair.Root, before, after))!;
        selected["complete"]!.GetValue<bool>().ShouldBeTrue(selected.ToJsonString());
        var entry = selected["classes"]!.AsArray().Single(c => c!["class"]!.ToString() == "KTests")!;
        entry["reasons"]!.AsArray().Select(r => (r!["why"]!.ToString(), r["path"]!.ToString())).ShouldBe([("skip-roster", Roster)]);
        selected["classes"]!.AsArray().Select(c => c!["class"]!.ToString()).ShouldNotContain("HTests", "unchanged-entry");

        var impacted = Path.Combine(cold.Night.Root, "roster-repair.json");
        File.WriteAllText(impacted, selected.ToJsonString());
        var output = Path.Combine(cold.Night.Root, "roster-repair-restart");
        var error = new StringWriter();
        QualificationRestart.Run(["--stopped-run-directory", cold.OldLog, "--old-sha", history.B, "--new-sha", history.C, "--repo", history.Repo.Root,
            "--impacted", impacted, "--output-directory", output], TextWriter.Null, error, (_, argv) =>
            new NightlyGitResult(0, argv[0] == "rev-parse" ? argv[^1][..40] : "")).ShouldBe(0, error.ToString());
        var restart = Doc(Path.Combine(output, QualificationRestart.SelectionFile))["restart"]!;
        restart["run"]!.AsArray().Single(r => r!["chunk"]!.ToString() == "K")!["why"]!.ToString().ShouldBe("impacted");
        restart["skip"]!.AsArray().Select(r => r!["chunk"]!.ToString()).ShouldNotContain("K");
        Doc(Path.Combine(output, QualificationRestart.CarryFile))["chunks"]!.AsArray().Select(r => r!["chunk"]!.ToString()).ShouldNotContain("K");

        File.ReadAllBytes(original).ShouldBe(bytes, "original-result");
        cold.Settle().CreditKind.ShouldBeEmpty("unrepaired-carry");
        cold.Reason.ShouldBe("impact-origin-verdict");
    }

    [Test]
    public void C2607_ImpactCanSupplyCarry()
    {
        using var w = new World(history, impactSource: true);
        w.StageGreen("impact-carry");
        Replace(Path.Combine(w.OldLog, "antiphon-K.trx"), "Run(B)", "Run(A)", () =>
            w.DenyProof("impact-terminal-case", "impact-origin-trx-only"));
        foreach (var impact in new[] { false, true })
        {
            using var invalid = new World(history, impactSource: impact, substituteBeforeExport: true);
            invalid.Settle().CreditKind.ShouldBeEmpty("substituted-before-export");
            invalid.Reason.ShouldBe("impact-terminal-case", $"original evidence impact={impact}");
            File.Exists(invalid.Green).ShouldBeFalse();
        }
        var native = history.Policy.RequiredSuites.Where(s => s is not ("client" or "scripts")).ToArray();
        var skip = native.OrderBy(s => "groups-planned-" + s + ".json", StringComparer.OrdinalIgnoreCase).Select(s => (suite: s, chunk: s == "antiphon" ? "K" : s.Replace("-", "")))
            .Select(p => new { p.suite, p.chunk, classes = new[] { "Cases." + p.chunk + "Tests" }, passedSha = history.B,
                cases = RcImpactSelection.CaseDigest(p.chunk == "K" ? ["K", "K-B"] : [p.chunk]) }).ToArray();
        var run = new[] { ("F", "failed"), ("U", "unrun"), ("H", "impacted") }.Select(p =>
            new { suite = "antiphon", chunk = p.Item1, classes = new[] { "Cases." + p.Item1 + "Tests" }, why = p.Item2 }).ToArray();
        var empty = Array.Empty<string>();
        var json = new JsonSerializerOptions { WriteIndented = true };
        File.ReadAllBytes(w.Selection).ShouldBe(JsonSerializer.SerializeToUtf8Bytes(new { ok = true, mode = "restart", schema = 1, complete = true,
            oldSha = history.B, newSha = history.C, sourceRunId = Source, classes = empty, filters = empty, owed = empty, restart = new { run, skip } }, json));
        File.ReadAllBytes(w.Carry).ShouldBe(JsonSerializer.SerializeToUtf8Bytes(new { format = "antiphon-qualification-restart-carry-v1",
            sha = history.C, sourceRunId = Source, chunks = skip }, json));
        var twin = Path.Combine(w.Night.Logs, "2026-12-18-0801-" + Source);
        Write(Path.Combine(twin, "summary.json"), new { runId = Source });
        w.Refuse("impact-log-ambiguous", "two-run-directories");
        Directory.Delete(twin, true);
        w.Reject(Path.Combine(w.OldLog, "owner.json"), d => d["note"] = "altered", "impact-source-evidence", "changed-seed-evidence");
        Replace(Path.Combine(w.OldLog, "antiphon-K.trx"), "Passed", "Failed", () => w.Refuse("impact-origin-verdict", "origin-failed"));
        w.Reject(Path.Combine(w.OldLog, "summary.json"), d => d["suites"]!.AsArray().Single(r => r!["chunk"]!.ToString() == "K")!["result"] = "fail", "impact-result-failed", "fabricated-pass");
        var prior = Path.Combine(w.OldAttempt, "selection-attempt.json");
        w.Reject(prior, d => d["candidateRef"] = "rc/2026-12-17.3", "impact-source-line", "sibling-line");
        w.Reject(prior, d => d["repository"] = "other/repo", "impact-repository", "foreign-source");
        w.Reject(prior, d => d["runId"] = "stopped1-other", "impact-attempt-identity", "prefix");
        w.Reject(prior, d => d["requestedMode"] = "Unknown", "impact-attempt-scope", "unknown-source");
        Missing(prior, () => w.Refuse("impact-attempt-missing", "missing-source"));
        w.NonAncestor = true;
        w.Refuse("impact-ancestry", "non-ancestor");
        w.NonAncestor = false;
        // CARD-2741: these fixture UIDs omit the class, so the same planned cases skip K2 and the carry method check refuses the move.
        Replace(w.Discovery, "\"namespace\":\"Cases\",\"type\":\"KTests\"", "\"namespace\":\"Other\",\"type\":\"KTests\"", () =>
            Replace(w.Plan, "Cases.KTests", "Other.KTests", () => w.Refuse("impact-carry-membership", "changed-class")));
        foreach (var i in Enumerable.Range(0, 4))
            Vary(w.Schedule, d => d["entries"]!.AsArray().RemoveAt(i), () =>
                w.Reject(w.Summary, d => d["suites"]!.AsArray().RemoveAt(i), "impact-obligation", "new-obligation"));
        w.Reject(w.Summary, d => d["suites"]!.AsArray().Single(s => s!["id"]!.ToString() == "scripts")!["exitCode"] = 1, "impact-process-exit", "scripts");
        var client = Path.Combine(w.Log, "client-all.json");
        Missing(client, () => w.Refuse("impact-client-missing", "client-proof"));
        w.Reject(client, d => d["numFailedTests"] = 1, "impact-client-failed", "failed-client");
        Replace(Path.Combine(w.Log, "scripts-all-tests.log"), Run, "other", () => w.Refuse("impact-log-stale", "stale-log"));
        var earlier = w.Green;
        File.Delete(earlier);
        w.Next();
        w.StageGreen("inherited-impact");
        Doc(w.Carry)["chunks"]!.AsArray().Single(c => c!["chunk"]!.ToString() == "K2")!["passedSha"]!.ToString().ShouldBe(history.B);
        Missing(Path.Combine(w.OldLog, "antiphon-K.trx"), () => w.Refuse("impact-origin-trx", "missing-origin"));
        foreach (var key in new[] { "plan-byte", "carry-byte", "range-replay" })
        {
            using var altered = new World(history, wrongRange: key == "range-replay");
            if (key != "range-replay") File.AppendAllText(key == "plan-byte" ? altered.Selection : altered.Carry, " ");
            altered.Settle().CreditKind.ShouldBeEmpty(key);
            altered.Reason.ShouldBe(key == "carry-byte" ? "impact-carry-replay" : "impact-plan-replay", key);
        }
        using var direct = new World(history, direct: true);
        direct.StageGreen("first-impact");
        Doc(direct.Schedule)["entries"]!.AsArray().Select(e => e!["chunk"]!.ToString()).ShouldBe(["K", "all", "all"]);
        direct.NonAncestor = true;
        direct.Refuse("impact-ancestry", "base-ancestor");
        using var whole = new World(history, direct: true, whole: true);
        whole.StageGreen("whole-impact");
        Doc(whole.Schedule)["entries"]!.AsArray().Count.ShouldBe(native.Length + 5);
        using var cut = ReleaseCutWorld.Fake("impact-cut");
        cut.Remote.Refs[Line] = history.B;
        using var launched = new World(history, direct: true);
        var checkout = Path.Combine(launched.Root, "checkout");
        foreach (var file in Directory.EnumerateFiles(history.Repo.Root, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(checkout, Path.GetRelativePath(history.Repo.Root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
        File.AppendAllText(Path.Combine(checkout, ".git", "config"), "\n[remote \"origin\"]\n    url = " + NightlyRunOptions.DefaultRemoteUrl + "\n");
        Write(Path.Combine(checkout, ReleaseCandidate.OwnedMarker), new { kind = "release-clone" });
        Write(Path.Combine(checkout, ".antiphon-nightly-owned"), new { origin = NightlyRunOptions.DefaultRemoteUrl });
        cut.Answer = o => launched.Settle(launchOptions: o);
        var outcome = cut.Cut(o =>
        {
            o.ReleaseRoot = launched.Root;
            o.CoordinationRoot = launched.Night.Coordination;
            o.Ref = Line;
            o.SelectionMode = "Impact";
            o.BaselineSha = history.A;
            o.ImpactSelectionPath = launched.Selection;
            o.RemoteUrl = NightlyRunOptions.DefaultRemoteUrl;
            o.RunId = Run;
        });
        (outcome.ExitCode, outcome.Tested, outcome.Published, outcome.Sha).ShouldBe((0, true, false, history.B), outcome.Refusal);
        File.Exists(launched.Green).ShouldBeTrue("cut-credit " + string.Join(" ", cut.Lines));
        cut.Lines.ShouldContain(line => line.Contains("credit=rc-release") && line.Contains("--impact-run " + Run));
        cut.Lines.Count(l => l.StartsWith("[publish-release]")).ShouldBe(0, "human-only");
        cut.GitHub.Trace.Count.ShouldBe(0);
        cut.PublisherGit.Trace.ShouldBeEmpty("human-only");
    }

    [Test]
    public void C2607_PublishRetainedImpact()
    {
        using var w = new World(history);
        w.StageGreen();
        var result = w.Publish();
        result.Published.ShouldBeTrue("impact-publish " + result.Refusal);
        result.Tag.ShouldBe(Tag);
        var release = w.Hub.Releases.Single();
        release.IsDraft.ShouldBeFalse();
        (release.Id, release.Url).ShouldBe((result.ReleaseId, result.ReleaseUrl));
        var journal = Doc(w.PublishJournal);
        var row = Doc(w.Reservations)["reservations"]!.AsArray().Single()!;
        row["published"]!.GetValue<bool>().ShouldBeTrue();
        row["releaseId"]!.ToString().ShouldBe(release.Id);
        var carried = history.Policy.RequiredSuites.Length - 2;
        w.Assets.Count.ShouldBe(2);
        foreach (var (name, bytes) in w.Assets)
        {
            var asset = System.Text.Encoding.UTF8.GetString(bytes);
            var doc = JsonNode.Parse(asset)!;
            doc["coverageScope"]!.ToString().ShouldBe("Impact");
            doc["executedGroups"]!.GetValue<int>().ShouldBe(6, "public-counts");
            doc["carriedGroups"]!.GetValue<int>().ShouldBe(carried);
            doc["suites"]!.AsArray().Sum(s => s!["passed"]!.GetValue<int>()).ShouldBe(4);
            doc["suites"]!.AsArray().Sum(s => s!["toleratedSkips"]!.GetValue<int>()).ShouldBe(1);
            asset.ShouldNotContain("buildHash");
            asset.ShouldNotContain("c2607-private");
            journal["asset:" + name + ":digest"]!.ToString().ShouldBe(TestSelectionJson.Sha256Text(asset));
        }
        w.Notes.ShouldContain($"Impact executed groups 6, carried groups {carried}");
        w.Notes.Contains("c2607-private", StringComparison.Ordinal).ShouldBeFalse("public-notes");
        JsonSerializer.Serialize(ReleaseGatePublication.NewManifest(Map(("tag", "original")))).ShouldBe("""
            {"schemaVersion":1,"repository":null,"tag":"original","candidateRef":null,"candidateId":null,"sha":null,"nativeRunId":null,"windmillJobId":null,"scheduleSlot":null,"startedAt":null,"completedAt":null,"policyHash":null,"profile":null,"scriptHashes":null,"buildHash":null,"bundleHash":null,"suites":null,"exclusions":null,"summaryDigest":null,"capabilities":null,"publicationAuthorityDigest":null}
            """, "full-shape");

        using (var retained = new World(history, direct: true, packs: false))
        {
            retained.Settle().CreditKind.ShouldBeEmpty();
            retained.Reason.ShouldBe("impact-linux-probe");
            retained.StagePacks();
            Replace(Path.Combine(retained.Log, "antiphon-K.trx"), "Run(B)", "Run(A)", () =>
                retained.Refuse("impact-terminal-case", "retained-trx-only", Run, preview: true));
            File.Exists(retained.Green).ShouldBeFalse();
            retained.Publish(true, Run).ExitCode.ShouldBe(0, "restored-retained");
        }
        using var late = new World(history, packs: false);
        var saved = late.Settle();
        (saved.TestsPassed, saved.ReportDelivered, saved.CreditKind).ShouldBe((true, true, ""));
        File.Exists(late.Facts).ShouldBeTrue("retained-run");
        late.Reason.ShouldBe("impact-linux-probe");
        late.StagePacks();
        late.Refuse("missing-evidence", "no-implicit-run");
        var before = late.Snapshot();
        var preview = late.Publish(true, Run);
        preview.ExitCode.ShouldBe(0, preview.Refusal);
        late.Snapshot().ShouldBe(before, "preview-tree");
        const string upload = "release-upload:verification-summary.json";
        late.Hub.Fail(upload);
        var failed = late.Publish(run: Run);
        failed.ExitCode.ShouldBe(1, failed.Refusal);
        var draft = late.Hub.Releases.Single();
        draft.IsDraft.ShouldBeTrue("pending-draft");
        draft.Assets.ShouldBe(["release-manifest.json"]);
        Doc(late.Reservations)["reservations"]![0]!["published"]!.GetValue<bool>().ShouldBeFalse();
        late.Hub.Clear(upload);
        history.ShouldSatisfyAllConditions(
            h =>
            {
                using var missing = new World(h) { DropUpload = true };
                missing.StageGreen();
                var response = missing.Publish();
                response.Published.ShouldBeFalse("acknowledged-missing-upload");
                missing.Hub.Releases.Single().IsDraft.ShouldBeTrue("missing-upload-draft");
                missing.Hub.Trace.ShouldNotContain(line => line.StartsWith("GH release-publish"));
            },
            h =>
            {
                using var interrupted = new World(h) { RecordFailure = true };
                interrupted.StageGreen();
                Should.Throw<IOException>(() => interrupted.Publish()).Message.ShouldContain("journal fault");
                File.Exists(interrupted.Reservations).ShouldBeFalse();
                File.Exists(Path.Combine(ReleaseAuthority.Dir(interrupted.Candidate), "publication-authority.json"))
                    .ShouldBeFalse("no-authority-before-allocation");
                interrupted.RecordFailure = false;
                interrupted.Night.Clock = NightlyRunWorld.At("2026-12-19T00:01:00Z");
                var retry = interrupted.Publish();
                retry.Published.ShouldBeTrue("allocation-recovery " + retry.Refusal);
                retry.Tag.ShouldBe("v1.20261219.0-rc.1");
                interrupted.Hub.Releases.Single().TagName.ShouldBe(retry.Tag);
            },
            _ =>
            {
                const string asset = "release-manifest.json";
                var original = late.Assets[asset];
                late.Assets.Remove(asset);
                late.Refuse("impact-remote-asset", "draft-deleted");
                late.Assets[asset] = [.. original, 32];
                late.Refuse("impact-remote-asset", "draft-changed");
                late.Assets[asset] = original;
                late.ViewTag = Final;
                late.Refuse("impact-remote-release", "draft-tag");
                late.ViewTag = null;
                late.ViewId = "different";
                late.Refuse("impact-remote-release", "draft-replaced");
                late.ViewId = null;
            });
        late.HeadAnswer = history.D + "\trefs/heads/" + Line;
        late.Refuse("remote-candidate-moved", "retry-head");
        late.HeadAnswer = null;
        late.Refuse("impact-run-conflict", "other-run", "other");
        foreach (var key in new[] { "summaryDigest", "manifestDigest", "publicationAuthorityDigest", "runId" })
            late.Reject(late.PublishJournal, d => d[key] = "other", "journal-mismatch:" + key, "resume-digest");
        late.Reject(Path.Combine(late.Candidate, "verification-summary.json"), d => d["passed"] = -1, "impact-asset-changed", "summary");
        late.Reject(Path.Combine(ReleaseAuthority.Dir(late.Candidate), "publication-authority.json"), d => d["digest"] = "other", "publication-authority-changed", "publication-authority");
        late.Hub.Fail("release-publish", true);
        var recovered = late.Publish();
        recovered.Published.ShouldBeTrue(recovered.Refusal);
        recovered.Resumed.ShouldBeTrue();
        late.Hub.Releases.Single().Id.ShouldBe(draft.Id);
        late.Hub.Releases.Single().Assets.Count.ShouldBe(2);
        late.Assets.Count.ShouldBe(2, "recipient-recovered");
        late.Assets["verification-summary.json"].ShouldBe(File.ReadAllBytes(Path.Combine(late.Candidate, "verification-summary.json")));

        using var fresh = new World(history);
        fresh.StageGreen();
        fresh.Refuse("missing-evidence", "other-candidate", change: o => o.CandidateId = Id(history.D));
        fresh.Reject(Path.Combine(fresh.Candidate, "candidate.json"), d => d["sha"] = history.C[..12] + history.D[12..], "impact-journal-pin", "journal-pin");
        fresh.Reject(fresh.Green, d => d["impactDigest"] = "wrong", "impact-green-digest", "green-digest");
        fresh.Reject(fresh.Green, d => d["coverageScope"] = "Full", "impact-mixed-scope", "mixed");
        fresh.Reject(fresh.Facts, d => d["expectedSha"] = history.B, "impact-run-identity", "wrong-expectation");
        fresh.Reject(fresh.Facts, d => d["sourceDigest"] = "other", "impact-source", "sources");
        fresh.Origin = "https://github.com/other/repo";
        fresh.Refuse("impact-origin", "foreign-origin");
        fresh.Origin = NightlyRunOptions.DefaultRemoteUrl;
        fresh.Status = " M tracked";
        fresh.Refuse("impact-checkout", "dirty");
        fresh.Status = "";
        fresh.Remote.HeadSha = history.D;
        fresh.Refuse("impact-checkout", "wrong-head");
        fresh.Remote.HeadSha = history.C;
        fresh.Refuse("required-suites-mismatch", "suite-override", change: o => o.RequiredSuites = history.Policy.RequiredSuites.Where(s => s != "scripts").ToArray());
        fresh.Refuse("policy", "policy-override", change: o => o.ExpectedPolicyHash = "other");
        var head = history.C + "\trefs/heads/" + Line;
        foreach (var answer in new[] { "", head + "\n" + head, "error" })
        {
            fresh.HeadAnswer = answer;
            fresh.Refuse("remote-candidate-unresolved", "head", preview: true);
        }
        fresh.HeadAnswer = null;
        Missing(Path.Combine(fresh.Linux, "holder.json"), () => fresh.Refuse("impact-linux-probe", "probe"));
        fresh.VaryCensus("EBUSY", "EACCES", "impact-linux-census", "linux-cases");
        Missing(fresh.CensusTrx, () => fresh.Refuse("impact-linux-trx", "missing-cases"));
        foreach (var outcome in new[] { "Failed", "NotExecuted" })
            fresh.VaryCensus("Passed", outcome, "impact-linux-trx", outcome);
        fresh.StillDraft = true;
        fresh.Publish().Refusal.ShouldBe("still-draft", "draft-readback");

        using var legacy = new World(history, packs: false);
        legacy.Settle();
        legacy.StagePacks();
        var facts = Doc(legacy.Facts);
        facts.Remove("selectionAttemptDigest");
        facts["gateCredit"] = false;
        Write(legacy.Facts, facts);
        var selection = Path.Combine(legacy.Attempt, "selection.json");
        foreach (var path in new[] { selection, Path.Combine(legacy.Attempt, "selection-attempt.json") })
        {
            var doc = Doc(path);
            doc["effectiveMode"] = "Full";
            doc["coverageScope"] = "Full";
            if (path != selection) doc["selectionDigest"] = NightlyPaths.FileSha256(selection);
            Write(path, doc);
        }
        legacy.Refuse("impact-legacy-launch", "legacy-launch", Run);
        Write(Path.Combine(legacy.Attempt, "launch-record.json"), new { expectedSha = history.C, nightlyArguments = new[] {
            "-RunId", Run, "-ExpectedSha", history.C, "-Ref", Line, "-SelectionMode", "Impact", "-ImpactSelectionPath", legacy.Selection,
            "-PriorFailuresPath", legacy.Seed, "-PriorFailuresDigest", NightlyPaths.FileSha256(legacy.Seed), "-AcceptCrossCandidateSeed", "-SeedSourceCandidateId", Id(history.B) } });
        var admitted = legacy.Publish(true, Run);
        admitted.ExitCode.ShouldBe(0, admitted.Refusal);
        Doc(legacy.Facts)["gateCredit"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Test]
    public void C2607_PromoteImpactAtPin()
    {
        using var w = new World(history);
        w.StagePublished();
        var recipients = w.Hub.State();
        void CheckProof(bool preview)
        {
            w.HeadAnswer = "error";
            w.Deny("remote-candidate-unresolved", "unresolved", preview);
            w.HeadAnswer = history.D + "\trefs/heads/" + Line;
            w.Deny("remote-candidate-moved", "moved", preview);
            w.HeadAnswer = null;
            Vary(Path.Combine(w.Linux, "holder.json"), d => d["sha"] = history.B, () => w.Deny("impact-linux-probe", "resume-proof", preview));
        }
        CheckProof(true);
        CheckProof(false);
        var before = w.Snapshot();
        var preview = w.Promote(true);
        preview.ExitCode.ShouldBe(0, preview.Refusal);
        w.Snapshot().ShouldBe(before);
        w.Remote.Set("refs/tags/" + Tag, "");
        w.Deny("prerelease-missing", "missing");
        w.Remote.Set("refs/tags/" + Tag, "bad");
        w.Deny("tag-peel", "short");
        w.Remote.Set("refs/tags/" + Tag, history.C);
        w.Peel = "";
        w.Deny("tag-peel", "direct-without-peel");
        w.Peel = history.B;
        w.Deny("credited-sha-mismatch", "wrong-peel");
        w.Peel = null;
        w.ViewTag = Final;
        w.Deny("impact-remote-release", "wrong-release-tag", true);
        w.ViewTag = null;
        const string summary = "verification-summary.json";
        var stored = w.Assets[summary];
        w.Assets[summary] = [.. stored, 32];
        w.Deny("impact-remote-asset", "promotion-changed");
        w.Assets[summary] = stored;
        w.Remote.Set("refs/tags/" + Final, history.D);
        w.Deny("final-tag-conflict", "conflict");
        w.Remote.Set("refs/tags/" + Final, "");
        Missing(w.Reservations, () => w.Deny("promotion-reservation-missing", "missing-reservation"));
        Vary(w.Reservations, d => d["reservations"]!.AsArray().Add(d["reservations"]![0]!.DeepClone()), () => w.Deny("promotion-reservation-ambiguous", "ambiguous-reservation"));
        Vary(w.Reservations, d => d["reservations"]![0]!["published"] = false, () => w.Deny("promotion-reservation-unpublished", "unpublished"));
        Vary(w.Reservations, d => d["reservations"]![0]!["finalTag"] = "v1.20261218.9", () => w.Deny("promotion-reservation-final-conflict", "final-conflict"));
        var result = w.Promote();
        result.Promoted.ShouldBeTrue("impact-promote " + result.Refusal);
        result.ExitCode.ShouldBe(0);
        w.Remote.Read("refs/tags/" + Final).ShouldBe(history.C);
        Doc(w.Reservations)["reservations"]![0]!["finalTag"]!.ToString().ShouldBe(Final);
        CheckProof(false);
        w.Assets.Remove(summary);
        w.Deny("impact-remote-asset", "resume-asset");
        w.Assets[summary] = stored;
        var resumed = w.Promote();
        (resumed.Resumed, resumed.Promoted).ShouldBe((true, false));
        w.Remote.Read("refs/tags/" + Tag).ShouldBe(history.C);
        w.Hub.State().ShouldBe(recipients);

        using var fault = new World(history);
        fault.StagePublished();
        fault.RecordFailure = true;
        var interrupted = fault.Promote();
        interrupted.ExitCode.ShouldBe(1, "record-final");
        interrupted.Refusal.ShouldBe("promotion-journal-write-failed");
        fault.Remote.Read("refs/tags/" + Final).ShouldBe(history.C);
        Doc(fault.Reservations)["reservations"]![0]!["finalTag"].ShouldBeNull();
        fault.RecordFailure = false;
        var calls = fault.Remote.Trace.Count;
        Vary(fault.Green, d => d["impactDigest"] = "wrong", () => fault.Deny("impact-green-digest", "resume-digest"));
        fault.Promote().Resumed.ShouldBeTrue();
        fault.Remote.Trace.Skip(calls).ShouldNotContain(line => line.StartsWith("GIT push ") || line.StartsWith("GIT tag "));
        Doc(fault.Reservations)["reservations"]![0]!["finalTag"]!.ToString().ShouldBe(Final);
    }

    private static JsonObject Doc(string path) => ReleaseGateFixture.ReadObject(path);
    private static void Write(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value));
    }

    private static void Vary(string path, Action<JsonObject> change, Action verify)
    {
        var written = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        var doc = Doc(path);
        change(doc);
        Write(path, doc);
        File.SetLastWriteTimeUtc(path, written);
        try { verify(); }
        finally { File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, written); }
    }

    private static void Replace(string path, string from, string to, Action verify)
    {
        var text = File.ReadAllText(path);
        text.ShouldContain(from);
        var written = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, written);
        try { verify(); }
        finally { File.WriteAllText(path, text); File.SetLastWriteTimeUtc(path, written); }
    }

    private static void Missing(string path, Action verify)
    {
        File.Move(path, path + ".held");
        try { verify(); }
        finally { File.Move(path + ".held", path); }
    }

    internal sealed class World : IDisposable
    {
        private readonly ImpactHistory _history;
        internal readonly NightlyRunWorld Night = new("c2607-private");
        internal readonly FakeReleaseRemote Remote = new();
        internal readonly FakeReleaseGitHub Hub = new();
        internal readonly List<string[]> Validations = [];
        internal readonly Dictionary<string, byte[]> Assets = [];
        internal string Notes = "", Status = "", Origin = NightlyRunOptions.DefaultRemoteUrl;
        internal bool InvalidPack, NonAncestor, StillDraft, RecordFailure, DropUpload;
        internal bool Decorated, OmitSelected, Invariant;
        internal bool Crossed, NullPair;
        internal string? SkipOnlyOutcome;
        internal string? ViewTag, ViewId, Peel;
        internal string? HeadAnswer;
        internal string Root => Night.Releases;
        internal string Sha { get; private set; }
        internal string Current { get; private set; } = Run;
        private string Previous => Sha == _history.D ? _history.C : _history.B;
        internal string Candidate => ReleaseGateCredit.CandidateRoot(Root, Id(Sha));
        internal string Attempt => Path.Combine(Candidate, "attempts", Current);
        internal string OldAttempt => Path.Combine(ReleaseGateCredit.CandidateRoot(Root, Id(_history.B)), "attempts", Source);
        internal string Facts => Path.Combine(Attempt, "impact-run.json");
        internal string Green => Path.Combine(Candidate, "complete-green.json");
        internal string Linux => Path.Combine(Candidate, "linux");
        internal string RunnerPack => Path.Combine(Linux, "Antiphon.SessionRunner.Tests", "pack");
        internal string Selection => Path.Combine(Night.Root, Current, QualificationRestart.SelectionFile);
        internal string Seed => Path.Combine(Night.Root, Current, QualificationRestart.SeedFile);
        internal string Carry => Path.Combine(Night.Root, Current, QualificationRestart.CarryFile);
        internal string Timing => Path.Combine(Night.Logs, "timing-" + Current);
        internal string Log => Path.Combine(Night.Logs, NightlyRunParts.RunDirectoryName(Night.Clock.GetUtcNow().UtcDateTime, Current));
        internal string OldLog => Path.Combine(Night.Logs, "2026-12-18-0800-stopped1");
        internal string Summary => Path.Combine(Log, "summary.json");
        internal string Schedule => Path.Combine(Log, "dispatch-schedule.json");
        internal string Plan => Path.Combine(Timing, "groups-planned-antiphon.json");
        internal string Discovery => Path.Combine(Log, "antiphon-profile.discovery.json");
        internal string Reservations => Path.Combine(Root, "publications.json");
        internal string PublishJournal => Path.Combine(Candidate, "publish.json");
        internal string Reason => File.Exists(Night.LastRunPath) ? Doc(Night.LastRunPath)["creditRefusal"]?.ToString() ?? "" : Night.TraceText;
        internal Action<JsonObject>? SummaryChange;
        internal Action<NightlyTestsOptions>? OnHop;
        internal NightlyRunResult? Child;
        private readonly bool _badCold, _wrongRange;
        internal readonly string? LiveSelection;
        private readonly Dictionary<string, string> _inputs;
        private const string Model = "server/Infrastructure/Data/HostLoadModel.cs";
        private readonly bool _direct, _whole, _windowsExclusions, _elsewhere, _text;

        internal World(ImpactHistory h, bool impactSource = false, bool direct = false, bool whole = false,
            bool badCold = false, bool wrongRange = false, bool packs = true, bool stopped = false,
            bool windowsExclusions = false, bool? earlierFailure = null, bool substituteBeforeExport = false, bool elsewhere = false, bool text = false, bool live = false,
            string? skipOnlyOutcome = null, Action<string>? beforeStop = null)
        {
            _history = h;
            SkipOnlyOutcome = skipOnlyOutcome;
            _inputs = h.Files;
            if (live)
            {
                _inputs = new(h.Files)
                {
                    ["tests/test-selection-policy.json"] = """{"sets":[]}""",
                    ["tests/impacted-classes.json"] = """{"schema":1,"kinds":[{"id":"hit","globs":["server/**"],"classes":["KTests"]}]}""",
                    ["tests/Antiphon.Tests/Antiphon.Tests.csproj"] = MinimalTestProject(),
                    ["tests/Antiphon.Observability.Tests/Antiphon.Observability.Tests.csproj"] = MinimalTestProject(),
                    ["tests/Antiphon.Observability.Tests/LiveStartupIntegrationTests.cs"] = "public class LiveStartupIntegrationTests { [Test] public void Run() {} }",
                    ["tests/derived-impact-index.json"] = """
                        {"schema":1,"testProjects":["tests/Antiphon.Tests/Antiphon.Tests.csproj","tests/Antiphon.Observability.Tests/Antiphon.Observability.Tests.csproj"],
                         "edges":[],"cappedPaths":[{"path":"server/Infrastructure/Data/HostLoadModel.cs","reason":"cap","owed":2,
                         "owedClasses":["LiveStartupIntegrationTests","PhantomTests"]}]}
                        """
                };
                LiveSelection = QualificationRestart.Impacted(h.Repo.Root, direct ? h.A : h.B, direct ? h.B : h.C, _inputs,
                    (_, args) => new(0, args[1] == "--name-only" ? Model : ""));
            }
            _badCold = badCold;
            _wrongRange = wrongRange;
            _direct = direct;
            _whole = whole;
            _windowsExclusions = windowsExclusions;
            _elsewhere = elsewhere;
            _text = text;
            Night.Clock = NightlyRunWorld.At(Now);
            foreach (var file in TestSelection.ContractFiles)
            {
                var target = Path.Combine(Night.Clone, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(h.Repo.Root, file), target, true);
            }
            Sha = direct ? h.B : h.C;
            Journal();
            if (packs) StagePacks();
            if (direct)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Selection)!);
                File.WriteAllText(Selection, live ? LiveSelection : whole ? h.Whole : windowsExclusions ? h.WindowsDirect : elsewhere ? h.Elsewhere : text ? h.Text : h.Direct);
                return;
            }
            var timing = Path.Combine(Night.Logs, "timing-" + Source);
            var request = Request(h.Repo.Root, Root, h.B, r =>
            {
                r.Repository = Repository;
                r.CandidateId = Id(h.B);
                r.CandidateRef = Line;
                r.RunId = Source;
                r.TimingRoot = timing;
                if (impactSource)
                {
                    r.SelectionMode = "Impact";
                    r.ImpactSelectionPath = Path.Combine(Night.Root, "direct.json");
                    r.BaselineSha = h.A;
                    File.WriteAllText(r.ImpactSelectionPath, h.Whole);
                }
            });
            Bind(request);
            Write(Path.Combine(OldLog, "owner.json"), new { runId = Source, candidateId = Id(h.B), sha = h.B, startedAt = Now });
            Plans(OldLog, timing, Source, h.B, request.SelectionMode, substituteBeforeExport);
            beforeStop?.Invoke(OldLog);
            if (stopped)
            {
                var path = Path.Combine(OldLog, "summary.json");
                var owner = Doc(path);
                File.Delete(Path.Combine(timing, "summary.json")); // a stopped run never wrote it
                var scope = new TestPhasePublicationScope { QualificationTimingRoot = timing };
                var writer = TestPhasePublication.Open(OldLog, timing, Source, "1", "", h.B, "", false, false, scope);
                writer.Refused.ShouldBeFalse(writer.Reason);
                try
                {
                    var passed = true;
                    foreach (var row in owner["suites"]!.AsArray())
                    {
                        var suite = row!["id"]!.ToString();
                        if (suite is "client" or "scripts") continue;
                        var chunk = row["chunk"]!.ToString();
                        if (chunk == "K") passed.ShouldBeFalse("cumulative-after-F");
                        var trx = Path.Combine(OldLog, suite + "-" + chunk + ".trx");
                        if (chunk == "K" && earlierFailure is bool failed)
                        {
                            void Observe() => TestPhaseManifests.WriteExecuted(new PlainObject(("ExitCode", failed ? 1 : 0),
                                ("coverageComplete", true), ("testsPassed", passed)), OldLog, trx,
                                suite, chunk, Source, "1", 1, writer, scope).ShouldBeTrue("earlier-observation");
                            if (failed)
                                Replace(trx, "passed=\"2\" failed=\"0\"", "passed=\"0\" failed=\"2\"", () =>
                                    Replace(trx, "outcome=\"Passed\"", "outcome=\"Failed\"", Observe));
                            else Observe();
                        }
                        var verdict = new PlainObject(("ExitCode", row["exitCode"]!.GetValue<int>()),
                            ("coverageComplete", true), ("testsPassed", passed));
                        TestPhaseManifests.WriteExecuted(verdict, OldLog, trx,
                            suite, chunk, Source, "1", 1, writer, scope).ShouldBeTrue("persistent-observation");
                        passed &= chunk != "F";
                    }
                }
                finally { TestPhasePublication.Close(writer); } // hard stop before CompleteProjection
                owner.Remove("suites");
                Write(Path.Combine(OldLog, "owner.json"), owner);
                File.Delete(path);
            }
            // Preserve the admission attacks against a dishonest planner. The production
            // planner now reopens these groups before an invalid plan can reach admission.
            Restart(OldLog, h.B, forgePasses: badCold || substituteBeforeExport || earlierFailure.HasValue);
        }

        internal (int Exit, string Output) Replay()
        {
            var output = new StringWriter();
            var exit = QualificationReplay.Check(output, _history.Repo.Root, Sha, Selection, _history.A, Line, Root, seams: Host().Seams);
            return (exit, output.ToString().Trim());
        }

        private void Journal()
        {
            Night.Git = new FakeGit(Sha);
            Remote.HeadSha = Sha;
            Remote.Set("refs/heads/" + Line, Sha);
            var result = ReleaseCandidate.Run(new ReleaseCandidateOptions { Ref = Line, ReleaseRoot = Root },
                Night.Host(), new System.IO.Abstractions.FileSystem(), Host().Remote(true));
            result.ExitCode.ShouldBe(0, result.Refusal);
            result.CandidateId.ShouldBe(Id(Sha));
        }

        internal void Next()
        {
            var log = Log;
            var prior = Carry;
            var old = Sha;
            Sha = _history.D;
            Current = "repair02-d";
            Journal();
            StagePacks();
            Restart(log, old, prior);
        }

        private void Restart(string log, string old, string? incoming = null, bool forgePasses = false)
        {
            var hits = Path.Combine(Night.Root, "hits.json");
            if (LiveSelection != null) File.WriteAllText(hits, LiveSelection);
            else if (_elsewhere) File.WriteAllText(hits, _history.Elsewhere);
            else Write(hits, new { ok = true, mode = "release-uncapped", schema = 1, complete = true,
                classes = _wrongRange ? [] : new[] { new { @class = "HTests", project = "tests/Antiphon.Tests" } },
                filters = Array.Empty<string>(), owed = Array.Empty<string>() });
            var error = new StringWriter();
            string[] args = ["--stopped-run-directory", log, "--old-sha", old, "--new-sha", Sha, "--repo", _history.Repo.Root,
                "--impacted", hits, "--output-directory", Path.GetDirectoryName(Selection)!, "--release-root", Root];
            if (incoming != null) args = [.. args, "--carry", incoming];
            QualificationRestart.Run(args, TextWriter.Null, error, (_, argv) =>
                new NightlyGitResult(0, argv[0] == "rev-parse" ? argv[^1][..40] : ""),
                (repo, release, dir, seed) => forgePasses
                    ? new("", new Dictionary<(string, string), RcRestartChunk>(), (_, _, _) => { })
                    : RcImpactCredit.ProvenPasses(repo, release, dir, seed, Host().Seams)).ShouldBe(0, error.ToString());
            var seed = Doc(Seed);
            seed["createdAtUtc"] = Now;
            seed["contentHash"] = StoppedSeedFiles.ContentHash(ReadJsonObject(seed));
            Write(Seed, seed);
        }

        private static object ReadJsonObject(JsonObject value) => NightlyJson.ParseText(value.ToJsonString(), 1024, true)!;

        // XML cannot hold a control character or a lone surrogate: the platform's TRX writer spells each as \uXXXX.
        private const string RawA = "Run(A\u0007\ud83e\udd16)", TrxA = @"Run(A\u0007🤖)";

        // Use the installed reporter as the oracle, including for two cases with identical XML names.
        internal static readonly Func<string, Guid> WriterId = System.Reflection.Assembly.Load("Microsoft.Testing.Extensions.TrxReport")
            .GetType("Microsoft.Testing.Extensions.TrxReport.Abstractions.TrxReportEngine", throwOnError: true)!
            .GetMethod("GuidFromString", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!
            .CreateDelegate<Func<string, Guid>>();

        private static string TrxRow(string id, string display, string outcome) =>
            $"<UnitTestResult executionId=\"{Guid.NewGuid()}\" testId=\"{WriterId(id)}\" testName=\"{display}\" outcome=\"{outcome}\">" +
            (outcome == "NotExecuted" ? "<Output><DebugTrace>Skipped: Linux only.</DebugTrace></Output>" : "") + "</UnitTestResult>";

        private static string Definition(string id, string cls, string method) =>
            $"<UnitTest id=\"{WriterId(id)}\"><TestMethod className=\"{cls}\" name=\"{method}\" /></UnitTest>";

        private static void Trx(string path, string definitions, string results, int passed, int failed = 0, int skipped = 0, string outcome = "Completed")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Times start="{Now}" finish="{Now}" />
                <ResultSummary outcome="{outcome}"><Counters total="{passed+failed+skipped}" executed="{passed+failed}" passed="{passed}" failed="{failed}" notExecuted="{skipped}" /></ResultSummary>
                <TestDefinitions>{definitions}</TestDefinitions><Results>{results}</Results></TestRun>
                """);
            File.SetLastWriteTimeUtc(path, NightTime);
        }

        private static readonly DateTime NightTime = DateTime.Parse(Now, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        private void Plans(string log, string timing, string run, string sha, string scope, bool substituteBeforeExport = false)
        {
            var policy = _history.Policy;
            var old = run == Source;
            var first = old || _direct;
            var rows = new List<object>();
            var entries = new List<object>();
            Directory.CreateDirectory(log);
            var attempt = Path.Combine(ReleaseGateCredit.CandidateRoot(Root, Id(sha)), "attempts", run);
            var selector = Doc(Path.Combine(attempt, "selection.json"));
            string[] Names(string suite) => suite is "client" or "scripts" ? ["all"] : suite == "antiphon"
                ? first ? ["F", "U", "H", "K"] : ["F", "U", "H", "K", "N"]
                : LiveSelection != null && suite == "observability" ? ["LiveStartupIntegration"] : [suite.Replace("-", "")];
            string Chunk(string name) => name == "LiveStartupIntegration" ? "all" : name + (!first && name is "F" or "K" ? "2" : "");
            HashSet<string>? dispatched = null;
            if (LiveSelection != null && !old)
            {
                object Prepare(string suite)
                {
                    object[] Nodes(string name) => (name == "K" ? new[] { name, "K-B" } : new[] { name })
                        .Select(uid => (object)new PlainObject(("Uid", uid), ("ClassName", "Cases." + name + "Tests"), ("Method", "Run"))).ToArray();
                    var chunks = Names(suite).Select(n => (object)new PlainObject(("id", Chunk(n)),
                        ("classes", new[] { "Cases." + n + "Tests" }), ("nodes", Nodes(n)))).ToArray();
                    return new PlainObject(("id", suite), ("project", policy.Object.Suites[suite].Project),
                        ("nodes", Names(suite).SelectMany(Nodes).ToArray()), ("chunks", chunks));
                }
                var prepared = policy.RequiredSuites.Select(Prepare).ToArray();
                var schedule = NightlyDispatch.ImpactSchedule(prepared, RcImpactSelection.Plan(new RcImpactSelectionFile(Selection)), [], [],
                    first ? "" : NightlyPaths.FileSha256(Seed), first ? null : StoppedSeedFiles.Read(Seed, ""), "", run, "1", sha, NightTime, _ => { }, out _);
                NightlyDispatch.WriteSchedule(schedule, log);
                dispatched = Doc(Path.Combine(log, "dispatch-schedule.json"))["entries"]!.AsArray().Select(e => e!["suite"] + "/" + e["chunk"]).ToHashSet();
            }
            foreach (var suite in policy.RequiredSuites)
            {
                var process = suite is "client" or "scripts";
                var groups = new List<object>();
                var nodes = new List<object>();
                foreach (var name in Names(suite))
                {
                    if (OmitSelected && name == "K") continue;
                    var invariant = Invariant && name == "K";
                    var ns = invariant ? "Cases.Invariants" : "Cases";
                    var cls = ns + "." + name + "Tests";
                    var type = name + "Tests" + (Decorated && name == "H" ? "(WebAppFactory)" : "");
                    var parameter = name == "K";
                    var chunk = Chunk(name);
                    if (invariant) chunk = "invariant-K";
                    var only = name == "H" && SkipOnlyOutcome != null;
                    var skip = name == "H" && !only && !first && !_elsewhere && LiveSelection == null || name == "K" && _badCold;
                    if (!process)
                    {
                        void Node(string uid, string method) => nodes.Add(new { uid, @namespace = ns, type, method, assembly = suite,
                            categories = invariant ? new[] { "RepositoryInvariant" } : Array.Empty<string>() });
                        Node(name, only ? "Linux" : "Run");
                        var ids = new List<string> { name };
                        if (parameter) { Node("K-B", "Run"); ids.Add("K-B"); }
                        if (skip) { Node(name + "L", "Linux"); ids.Add(name + "L"); }
                        groups.Add(new { chunk, classes = new[] { cls }, plannedTestIds = ids });
                        if (dispatched != null ? !dispatched.Contains(suite + "/" + chunk) : !old && !(_direct ? _whole || name == "K" : _elsewhere ? name is "F" or "U" or "N" or "K" or "markdownpdf"
                            : name == "H" && !_wrongRange || sha != _history.D && name is "F" or "U" or "N")) continue;
                    }
                    var i = entries.Count;
                    entries.Add(new { suite, chunk, phase = invariant ? "repository-invariant" : null, canonicalOrdinal = i, dispatchOrdinal = i, priorFailure = !first && sha == _history.C && name == "F" });
                    if (old && (name == "U" || _elsewhere && name == "markdownpdf")) continue;
                    var fail = old && name == "F";
                    var stem = Path.Combine(log, suite + "-" + chunk);
                    var text = stem + "-tests.log";
                    File.WriteAllText(text, run + "\n");
                    File.SetLastWriteTimeUtc(text, NightTime);
                    rows.Add(new { id = suite, chunk, log = text, coverageComplete = true, observedInvariantUids = invariant ? new[] { "K", "K-B" } : null, timedOut = false, skipped = false, result = fail ? "fail" : "pass", exitCode = fail ? 1 : only ? 8 : 0, processExitTolerated = only });
                    if (suite == "client")
                    {
                        Write(stem + ".json", new { success = true, numFailedTests = 0, numPassedTests = 1 });
                        File.SetLastWriteTimeUtc(stem + ".json", NightTime);
                    }
                    if (process) continue;
                    var terminal = new List<object>();
                    static string Display(string? value) => $"Run({value ?? "null"})";
                    var firstDisplay = NullPair ? Display(null) : RawA;
                    var secondDisplay = NullPair ? Display("null") : "Run(B)";
                    void Terminal(string uid, string method, string state) => terminal.Add(new { uid, method, state, @namespace = ns, type,
                        displayName = parameter && method == "Run" ? uid == "K" ? firstDisplay : secondDisplay : method });
                    if (only) Terminal(name, "Linux", "Skipped");
                    else Terminal(name, "Run", fail ? "Failed" : "Passed");
                    if (parameter) Terminal("K-B", "Run", "Passed");
                    if (skip) Terminal(name + "L", "Linux", "Skipped");
                    var diag = Path.Combine(stem + "-execution", "run.diag");
                    Write(diag, new { format = "antiphon-tunit-execution-v1", tunitVersion = "1.95.10", mtpVersion = "2.5.3", nodes = terminal });
                    if (parameter && !old && !invariant)
                    {
                        string Record(string uid, string argument) => NightlyDiagnosticCases.D13StateRecord(uid, type, "Run", "Passed", "")
                            .Replace("Namespace = Probe", "Namespace = Cases").Replace("DisplayName = Run,", $"DisplayName = {argument},");
                        File.WriteAllText(diag, NightlyDiagnosticCases.StateText(Record("K-B", secondDisplay), Record("K", firstDisplay)));
                    }
                    File.SetLastWriteTimeUtc(diag, NightTime);
                    if (only)
                    {
                        Trx(stem + ".trx", Definition(name, cls, "Linux"), TrxRow(name, "Linux", "NotExecuted"), 0, skipped: 1, outcome: SkipOnlyOutcome!);
                        continue;
                    }
                    // A literal \u0007 and the real bell have the same TRX display, but occupy different UID slots.
                    var firstUid = parameter && Crossed ? "K-literal" : name;
                    Trx(stem + ".trx", Definition(firstUid, cls, "Run") + (parameter ? Definition("K-B", cls, "Run") : "") + (skip ? Definition(name + "L", cls, "Linux") : ""),
                        TrxRow(firstUid, parameter ? NullPair ? "Run(null)" : TrxA : "Run", fail ? "Failed" : "Passed") +
                        (parameter ? TrxRow("K-B", substituteBeforeExport ? "Run(A)" : secondDisplay, "Passed") : "") +
                        (skip ? TrxRow(name + "L", "Linux", "NotExecuted") : ""), fail ? 0 : parameter ? 2 : 1, fail ? 1 : 0, skip ? 1 : 0);
                }
                if (process) continue;
                if (_windowsExclusions && suite == "checkpoint-contracts")
                {
                    void Driver(string uid, string method) => nodes.Add(new { uid, method, @namespace = "Cases",
                        type = "C1981LeaseTempDriverTests", assembly = suite, categories = Array.Empty<string>() });
                    Driver("driver-1", "C1981_dotnet_child_tmpdir_is_removed_with_the_lease");
                    Driver("driver-2", "C1981_lease_dispose_does_not_follow_a_replaced_symlink");
                }
                if (_text && suite == "e2e")
                {
                    nodes.Add(new { uid = "phantom", @namespace = "Cases", type = "PhantomTests", method = "Run", assembly = suite, categories = Array.Empty<string>() });
                    groups.Add(new { chunk = "Phantom", classes = new[] { "Cases.PhantomTests" }, plannedTestIds = new[] { "phantom" } });
                }
                if (_windowsExclusions && suite == "antiphon")
                    nodes.Add(new { uid = "interactive", @namespace = "Cases", type = "Card0168InteractiveProbeTests",
                        method = "Probe", assembly = suite, categories = Array.Empty<string>() });
                var exclusion = policy.Exclusions.FirstOrDefault(e => e.Suite == suite);
                if (exclusion != null)
                {
                    var cls = exclusion.Class;
                    nodes.Add(new { uid = "excluded", @namespace = cls.Contains('.') ? cls[..cls.LastIndexOf('.')] : "Cases",
                        type = cls.Split('.').Last(), method = exclusion.Methods.FirstOrDefault() ?? "Excluded", assembly = suite, categories = Array.Empty<string>() });
                }
                Write(Path.Combine(log, suite + "-profile.discovery.json"), new { format = "antiphon-tunit-discovery-v1", tunitVersion = "1.95.10", mtpVersion = "2.5.3", assemblyHash = TestSelectionJson.Sha256Text(sha + suite), nodes });
                Write(Path.Combine(timing, "groups-planned-" + suite + ".json"), new { version = 1, runId = run, attempt = "1", suite,
                    sourceDigest = sha, assemblyDigest = TestSelectionJson.Sha256Text(sha + suite), policyDigest = policy.PolicyHash, groups, requiredPartitionExact = true });
            }
            if (dispatched == null) Write(Path.Combine(log, "dispatch-schedule.json"), new { format = "antiphon-nightly-dispatch-v1", runId = run, attempt = "1",
                invariantPrefix = Invariant ? new { complete = true, executedGroups = 1 } : null, preparationComplete = true, unresolved = Array.Empty<string>(), historyFallbackReason = first ? "history-not-requested" : "", historyDigest = first ? "" : NightlyPaths.FileSha256(Seed), entries });
            var summary = JsonSerializer.SerializeToNode(new { runId = run, attempt = "1", candidateId = Id(sha), sha, expectedSha = sha,
                gitRef = "origin/" + Line, logDir = log, timingRoot = timing, profile = "rc", trigger = "rc", startedAt = Now,
                completedAt = Now, outcome = old ? "TESTS" : "green",
                coverageScope = scope, platform = "windows", policyHash = policy.PolicyHash, selectedSuites = policy.RequiredSuites,
                requiredSuites = policy.RequiredSuites, selectionAttemptDigest = NightlyPaths.FileSha256(Path.Combine(attempt, "selection-attempt.json")),
                impactDigest = selector["impactDigest"]?.ToString(), reasons = Array.Empty<string>(), coverageComplete = !old, testsPassed = !old,
                succeeded = !old, reportDelivered = !old, suites = rows })!.AsObject();
            if (scope == "Impact")
                foreach (var row in summary["suites"]!.AsArray())
                {
                    var id = row!["id"]!.ToString();
                    if (id is "client" or "scripts") continue;
                    var stem = Path.Combine(log, id + "-" + row["chunk"]);
                    var diagnostic = Path.Combine(stem + "-execution", "run.diag");
                    row["executionDiagnostic"] = diagnostic;
                    row["executionDiagnosticDigest"] = NightlyPaths.FileSha256(diagnostic);
                    row["trxDigest"] = NightlyPaths.FileSha256(stem + ".trx");
                }
            if (!old) SummaryChange?.Invoke(summary);
            Write(Path.Combine(log, "summary.json"), summary);
            Write(Path.Combine(timing, "summary.json"), new { runId = run }); // the phase summary of every completed run
        }

        internal void StagePacks()
        {
            Write(Path.Combine(Linux, "holder.json"), new { sha = Sha, path = "/usr/local/lib/antiphon-workspace-holder-probe", sha256 = new string('f', 64) });
            Pack("Antiphon.Tests", [
                "C2368CheckpointSlotLayoutTests.C2368_CheckpointOutputReleasesAndReusesSlot",
                "C2368CheckpointSlotLayoutTests.C2368_ReferenceFolderIsATrackedLinuxDefault",
                "C2368CheckpointSlotLayoutTests.C2368_TrackedReferenceFolderReachesSdk",
                "HealthEndpointTests.C495_VersionAdvertisesLandV2"]);
            List<string> cases = ["C0824WorkspaceSlotCustodyTests.C0824_UnpushedTipQuarantines",
                "C0824WorkspaceSlotCustodyTests.C0824_UnpushedReflogOnlyCommitQuarantines",
                "C0824WorkspaceSlotProcessScanTests.C0824_CwdHolderDefersThenQuarantines"];
            foreach (var name in new[] { "Reset", "Rehome" })
            {
                var cls = "C0824WorkspaceSlot" + name + "Tests";
                var source = _history.Files["tests/Antiphon.SessionRunner.Tests/" + cls + ".cs"];
                var args = new List<string>();
                var active = false;
                foreach (var line in source.Split('\n'))
                {
                    if (line.Contains("[Test]")) active = true;
                    if (!active) continue;
                    if (line.Contains("[Arguments(")) args.Add(line[line.IndexOf('(')..(line.LastIndexOf(')') + 1)].Replace(" ", "").Replace("\"", ""));
                    var method = Regex.Match(line, @"public .* (C\d+_\w+)\(");
                    if (!method.Success) continue;
                    foreach (var arg in args.DefaultIfEmpty("")) cases.Add(cls + "." + method.Groups[1].Value + arg);
                    args.Clear();
                    active = false;
                }
            }
            Pack("Antiphon.SessionRunner.Tests", cases);
        }

        private void Pack(string project, List<string> cases)
        {
            var folder = Path.Combine(Linux, project);
            Write(Path.Combine(folder, "discovery.json"), new { sha = Sha, cases });
            var pin = new CheckpointTooling.SourceObservation(Sha, 0, new string('d', 64), NightTime, "known");
            var source = new CheckpointTooling.SourceEvidence { SourceMode = "strict", State = "clean", BuildSource = "verified", Start = pin, End = pin };
            var pack = Path.Combine(folder, "pack");
            var report = new CheckpointTooling.ReportModel
            {
                Commit = Sha, Source = source, RunId = "pack", StartedAt = NightTime, EndedAt = NightTime,
                Evidence = "/host/pack/report.md", Host = new() { Os = "Debian GNU/Linux" },
                Builds = [new() { Id = "shared", State = "ok", Project = "tests/" + project, Source = source }]
            };
            void Row(string filter, IEnumerable<string> names)
            {
                var id = "CP-" + (report.Rows.Count + 1);
                var results = Path.Combine(pack, "rows", id, "run.trx");
                string defs = "", rows = "";
                var count = 0;
                foreach (var name in names)
                {
                    var pair = name.Split('.', 2);
                    var ns = project == "Antiphon.Tests" ? pair[0] == "HealthEndpointTests" ? ".Application" : ".Infrastructure" : "";
                    defs += Definition("uid" + count, project + ns + "." + pair[0], pair[1].Split('(')[0]);
                    rows += TrxRow("uid" + count++, pair[1], "Passed");
                }
                Trx(results, defs, rows, count);
                var trx = $"/host/pack/rows/{id}/run.trx";
                var observed = CheckpointTooling.TrxReport.Parse(results, bindDigest: true);
                observed.Executed.ShouldBe(count);
                observed.Sha256.ShouldBe(NightlyPaths.FileSha256(results), "strict-trx-bytes");
                var line = CheckpointTooling.CheckpointLine.Format(new CheckpointTooling.CheckpointLineModel
                {
                    Name = id, Commit = Sha, Filter = filter, Source = source, Slot = "granted", Trx = trx,
                    Executed = count.ToString(), Passed = count.ToString(), TrxSha256 = observed.Sha256
                });
                report.Rows.Add(new() { Source = source, Id = id, Filter = filter, Build = "shared", Trx = trx, Line = line,
                    State = "green", Passed = count, Executed = count, Failed = 0, Skipped = 0 });
            }
            if (project != "Antiphon.Tests")
                Row("/*/*/(C0824WorkspaceSlotResetTests*)|(C0824WorkspaceSlotRehomeTests*)/*", cases.Skip(3));
            foreach (var test in cases.Take(project == "Antiphon.Tests" ? 6 : 3))
                Row("/*/*/" + test.Replace('.', '/'), [test]);
            CheckpointTooling.ReportValidator.Validate(report, Sha).ShouldBeNull("companion-receipt");
            File.WriteAllText(Path.Combine(pack, "report.json"), CheckpointTooling.ReportWriter.JsonText(report));
        }

        internal string CensusTrx => Path.Combine(RunnerPack, "rows", "CP-1", "run.trx");

        internal void VaryCensus(string from, string to, string reason, string label)
        {
            var digest = NightlyPaths.FileSha256(CensusTrx);
            Replace(CensusTrx, from, to, () =>
                Replace(Path.Combine(RunnerPack, "report.json"), digest, NightlyPaths.FileSha256(CensusTrx), () => { DenyProof(reason, label); Refuse(reason, label); }));
        }

        internal IDictionary RequestMap() => Map(("RepositoryRoot", _history.Repo.Root), ("CandidateSha", Sha), ("CandidateRef", Line),
            ("Repository", Repository), ("Profile", "rc"), ("ReleaseRoot", Root), ("CandidateId", Id(Sha)), ("RunId", Current),
            ("SelectionMode", "Impact"), ("ImpactSelectionPath", Selection), ("TimingRoot", Timing), ("Attempt", 1),
            ("PriorFailuresPath", Seed), ("PriorFailuresDigest", NightlyPaths.FileSha256(Seed)), ("AcceptCrossCandidateSeed", true), ("SeedSourceCandidateId", Id(Previous)));

        internal NightlyRunResult Settle(Action<NightlyRunOptions>? changes = null, NightlyRunOptions? launchOptions = null)
        {
            Night.SelectionAttempts = request =>
            {
                request["RepositoryRoot"] = _history.Repo.Root;
                return NightlyRun.SelectionAttempt(request);
            };
            var bindings = Night.Bindings();
            bindings.AdmitImages = (_, _, pin, _) => pin.ShouldBe(Sha);
            bindings.ImpactInputs = Host().Seams;
            Night.Behaviour = launch =>
            {
                if (NightlyRunHops.IsSelfHop(launch))
                {
                    var hop = NightlyRunHops.SelfHopOptions(launch);
                    File.Delete(Selection);
                    Child = NightlyRun.Run(hop, Night.Host(), bindings);
                    return NightlyTestsWorld.Result(Child.ExitCode);
                }
                if (NightlyRunHops.IsTestsHop(launch))
                {
                    var options = NightlyRunHops.TestsOptions(launch);
                    OnHop?.Invoke(options);
                    Plans(options.LogRoot, options.TimingRoot, Current, Sha, "Impact");
                }
                return NightlyTestsWorld.Result(0);
            };
            var options = Night.Options(o =>
            {
                o.Ref = Line;
                o.Profile = o.Trigger = "rc";
                o.ExpectedSha = Sha;
                o.RunId = Current;
                o.ReleaseRoot = Root;
                o.TimingRoot = Timing;
                o.NoReport = false;
                o.SelectionMode = "Impact";
                o.ImpactSelectionPath = Selection;
                if (_direct) o.BaselineSha = _history.A;
                else
                {
                    o.AcceptCrossCandidateSeed = true;
                    o.SeedSourceCandidateId = Id(Previous);
                    o.PriorFailuresPath = Seed;
                    o.PriorFailuresDigest = NightlyPaths.FileSha256(Seed);
                }
                changes?.Invoke(o);
            });
            return NightlyRun.Run(launchOptions ?? options, Night.Host(), bindings);
        }

        internal void StageGreen(string label = "repair-credit")
        {
            var result = Settle();
            (result.ExitCode, result.TestsPassed, result.ReportDelivered).ShouldBe((0, true, true), result.Refusal + Night.TraceText);
            result.CreditKind.ShouldBe("rc-release", label + " " + Reason);
            result.GreenPath.ShouldBe(Green);
        }

        internal void StagePublished()
        {
            StageGreen();
            // Supply the publisher's wire contract independently so promotion cannot
            // pass simply because both commands omitted the same input.
            const string releaseId = "fixture-pre", releaseUrl = "https://example.invalid/fixture";
            var green = ReleaseGateHost.ReadDocument(Green);
            var suites = _history.Policy.RequiredSuites.Select(id => Map(("id", id),
                ("executedGroups", id == "antiphon" ? 4 : id is "client" or "scripts" ? 1 : 0),
                ("carriedGroups", id is "client" or "scripts" ? 0 : 1), ("passed", id == "antiphon" ? 4 : 0),
                ("toleratedSkips", id == "antiphon" ? 1 : 0), ("processPassed", id is "client" or "scripts"))).ToArray();
            var summary = Map(("schemaVersion", 1), ("tag", Tag), ("sha", Sha), ("profile", "rc"), ("policyHash", _history.Policy.PolicyHash),
                ("coverageScope", "Impact"), ("executedGroups", 6), ("carriedGroups", suites.Length - 2), ("suites", suites));
            var summaryDigest = TestSelectionJson.Sha256Text(NightlyDocuments.CanonicalJson(summary));
            var inputs = Map(("schemaVersion", 1), ("candidateId", Id(Sha)), ("sha", Sha), ("runId", Run), ("repository", Repository),
                ("policyBlobId", _history.Blob.BlobId), ("policyHash", _history.Policy.PolicyHash), ("coverageScope", "Impact"),
                ("impactDigest", green["impactDigest"]), ("summaryDigest", summaryDigest));
            var digest = TestSelectionJson.Sha256Text(PlainJson.Canonical(inputs));
            var folder = ReleaseAuthority.Dir(Candidate);
            Directory.CreateDirectory(folder);
            PlainJson.WriteAtomic(Path.Combine(folder, "publication-authority.json"), Map(("digest", digest), ("inputs", inputs)));
            var summaryPath = Path.Combine(Candidate, "verification-summary.json");
            PlainJson.WriteAtomic(summaryPath, summary);
            var manifest = Map(("repository", Repository), ("candidateId", Id(Sha)), ("candidateRef", Line), ("nativeRunId", Run),
                ("startedAt", green["startedAt"]), ("completedAt", green["completedAt"]), ("summaryDigest", summaryDigest), ("publicationAuthorityDigest", digest));
            foreach (DictionaryEntry field in summary) manifest.Add(field.Key, field.Value);
            var manifestPath = Path.Combine(Candidate, "release-manifest.json");
            PlainJson.WriteAtomic(manifestPath, manifest);
            var manifestDigest = TestSelectionJson.Sha256Text(NightlyDocuments.CanonicalJson(manifest));
            Write(Reservations, new { schemaVersion = 1, reservations = new[] { new { candidateId = Id(Sha), sha = Sha, tag = Tag, published = true,
                releaseId, releaseUrl, publishedAt = Now, reservedAt = Now, rc = 1, sequence = 0 } } });
            var published = JsonSerializer.SerializeToNode(new { candidateId = Id(Sha), sha = Sha, repository = Repository, runId = Run,
                tag = Tag, publicationAuthorityDigest = digest, summaryDigest, manifestDigest, releaseId, releaseUrl,
                steps = new[] { "intent", "tag-local", "tag-pushed", "draft-created", "asset:release-manifest.json", "asset:verification-summary.json", "published" } })!.AsObject();
            published["asset:release-manifest.json:digest"] = NightlyPaths.FileSha256(manifestPath);
            published["asset:verification-summary.json:digest"] = NightlyPaths.FileSha256(summaryPath);
            Write(PublishJournal, published);
            Assets.Add("release-manifest.json", File.ReadAllBytes(manifestPath));
            Assets.Add("verification-summary.json", File.ReadAllBytes(summaryPath));
            Hub.Seed(new FakeReleaseGitHub.StoredRelease { Id = releaseId, TagName = Tag, Url = releaseUrl, Assets = ["release-manifest.json", "verification-summary.json"] });
            Remote.Replace(("refs/heads/" + Line, Sha), ("refs/tags/" + Tag, Sha));
        }

        private NightlyGitResult Git(string directory, IReadOnlyList<string> args)
        {
            if (args[0] == "remote") return new(0, Origin);
            if (args[0] == "status") return new(0, Status);
            if (args[0] == "merge-base") return new(NonAncestor ? 1 : 0, "");
            if (args[0] == "diff" && LiveSelection != null) return new(0, args[1] == "--name-only" ? Model : "");
            if (args[0] == "diff") return new(0, args[1] != "--name-only" ? "" : args[2].StartsWith(_history.A)
                ? !_direct || _whole ? "Directory.Build.props" : _windowsExclusions ? "windows-direct.txt" : _elsewhere ? "elsewhere.txt" : _text ? "text.txt" : "direct.txt"
                : _windowsExclusions ? "windows-restart.txt" : _elsewhere ? "elsewhere.txt" : "change.txt");
            if (args[0] == "ls-remote" && args[^1] == "refs/heads/" + Line && HeadAnswer != null) return new(HeadAnswer == "error" ? 1 : 0, HeadAnswer);
            var answer = Remote.Run(directory, args);
            if (args[0] == "ls-remote" && args[^1].StartsWith("refs/tags/") && answer.Output.Length > 0)
            {
                var reference = args[^1];
                if (!reference.EndsWith("^{}")) return new(0, new string('e', 40) + "\t" + reference);
                if (Peel != null && reference == "refs/tags/" + Tag + "^{}")
                    return new(0, Peel.Length == 0 ? "" : Peel + "\t" + reference);
            }
            return answer;
        }

        private ReleaseGateHost Host() => new()
        {
            Out = Night.Fixture.Out, Clock = Night.Clock, CardReader = (_, _) => throw new InvalidOperationException("unexpected card read"),
            Seams = new ReleaseGateSeams
            {
                Git = Git, PolicyBlob = _ => _history.Blob, SelectorInputs = _ => _inputs,
                ValidatePack = args =>
                {
                    Validations.Add(args.ToArray());
                    return !InvalidPack || !args[2].Contains("SessionRunner");
                },
                JournalWrite = (path, text) =>
                {
                    if (RecordFailure && path == Reservations) throw new IOException("injected journal fault");
                    ReleaseGateJournal.WriteAtomic(path, text);
                },
                GitHub = (verb, args, directory) =>
                {
                    if (verb == "release-create") Notes = File.ReadAllText((string)args["notesFile"]!);
                    if (verb == "release-publish" && StillDraft) return new ReleaseGateGitHubResult(0, "", verb, null);
                    if (verb == "release-upload" && DropUpload) return new ReleaseGateGitHubResult(0, "", verb, null);
                    var file = verb == "release-upload" ? (string)args["asset"]! : "";
                    var received = file.Length == 0 ? Array.Empty<byte>() : File.ReadAllBytes(file);
                    var answer = Hub.Run(verb, args, directory);
                    if (file.Length > 0 && answer.ExitCode == 0) Assets.Add(Path.GetFileName(file), received);
                    if (verb == "release-view" && answer.Body is IDictionary body)
                    {
                        args.Contains("assets").ShouldBeTrue("remote-asset-request");
                        if (ViewTag != null) body["tagName"] = ViewTag;
                        if (ViewId != null) body["id"] = ViewId;
                        body["assets"] = Assets.Select(pair => Map(("name", pair.Key),
                            ("digest", "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pair.Value))))).ToArray();
                    }
                    return answer;
                }
            }
        };

        internal ReleasePublishResult Publish(bool preview = false, string run = "", Action<ReleasePublishOptions>? change = null)
        {
            string[] args = ["--candidate-id", Id(Sha), "--release-root", Root, "--checkout-root", _history.Repo.Root, "--repository", Repository];
            if (run.Length > 0) args = [.. args, "--impact-run", run];
            var options = ReleasePublishOptions.Parse(args, "", _ => null);
            options.WhatIf = preview;
            options.TestMode = true;
            change?.Invoke(options);
            return ReleasePublish.Run(options, Host());
        }

        internal ReleasePromoteResult Promote(bool preview = false) => ReleasePromote.Run(new ReleasePromoteOptions { ReleaseRoot = Root, CheckoutRoot = _history.Repo.Root,
            CandidateId = Id(Sha), TestMode = true, Repository = Repository, Tag = Tag, WhatIf = preview }, Host());

        internal string Snapshot() => Tree(Root) + Hub.State() + JsonSerializer.Serialize(Assets) + Remote.Read("refs/tags/" + Tag) + Remote.Read("refs/tags/" + Final)
            + Remote.Trace.Count(line => line.StartsWith("GIT tag ") || line.StartsWith("GIT push "));

        internal void DenyProof(string reason, string label)
        {
            var host = Host();
            var refusal = Should.Throw<NightlyRefusal>(() => RcImpactCredit.Admit(Root, Id(Sha), Current, _history.Repo.Root,
                Repository, host.Remote(true), host.Seams, "", Night.Clock.GetUtcNow().UtcDateTime), label);
            refusal.Message.Contains(reason, StringComparison.Ordinal).ShouldBeTrue(label + " " + refusal.Message);
        }

        internal void Refuse(string reason, string label, string run = "", Action<ReleasePublishOptions>? change = null, bool preview = false)
        {
            var before = Snapshot();
            var result = Publish(preview, run, change);
            result.Refusal.Contains(reason, StringComparison.Ordinal).ShouldBeTrue(label + " expected " + reason + ", got " + result.Refusal);
            (result.ExitCode, result.Published).ShouldBe((3, false), label);
            Snapshot().ShouldBe(before, label);
        }

        internal void RejectProof(string file, Action<JsonObject> action, string reason, string label) =>
            Vary(file, action, () =>
            {
                if (file == Schedule || file == Summary)
                    Vary(Facts, facts => facts[file == Schedule ? "scheduleDigest" : "summaryDigest"] = NightlyPaths.FileSha256(file),
                        () => DenyProof(reason, label));
                else DenyProof(reason, label);
            });

        internal void Reject(string file, Action<JsonObject> action, string reason, string label) =>
            Vary(file, action, () => Refuse(reason, label));

        internal void Deny(string reason, string label, bool preview = false)
        {
            var before = Snapshot();
            var result = Promote(preview);
            result.Refusal.Contains(reason, StringComparison.Ordinal).ShouldBeTrue(label + " expected " + reason + ", got " + result.Refusal);
            (result.ExitCode, result.Promoted, result.Resumed).ShouldBe((3, false, false), label);
            Snapshot().ShouldBe(before, label);
        }

        public void Dispose() => Night.Dispose();
    }
}
