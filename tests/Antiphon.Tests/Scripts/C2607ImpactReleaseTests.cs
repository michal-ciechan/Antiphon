using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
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

    public ImpactHistory()
    {
        Repo.PutContractFiles();
        Repo.Put("version.json", ReleaseGateFixture.DefaultVersionFile);
        Repo.Put("tests/expected-platform-skips.json", """
            {"schema":1,"entries":[{"platform":"windows","test":"Cases.HTests.Linux","reasonPrefix":"Linux only."}]}
            """);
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
    }

    public void Dispose() => Repo.Dispose();
}

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ImpactHistory>(Shared = SharedType.PerClass)]
public sealed class C2607ImpactReleaseTests(ImpactHistory history)
{
    private const string Line = "rc/2026-12-17.2", Run = "repair01-c", Source = "stopped1-b";
    private const string Tag = "v1.20261218.0-rc.1", Final = "v1.20261218.0";
    private const string Repository = ReleaseGateFixture.DefaultRepository;
    private const string Now = "2026-12-18T10:00:00Z";
    private static string Id(string sha) => "rc-2026-12-17.2-" + sha[..12];

    [Test]
    public void C2607_RestartAttemptMatchesExecutor()
    {
        using var w = new World(history);
        var bound = NightlyRun.SelectionAttempt(w.RequestMap());
        var selection = ReadJson(bound.SelectionPath);
        Field(selection, "effectiveMode").ShouldBe("Impact", "sealed-mode");
        Field(ReadJson(bound.SelectionAttemptPath), "coverageScope").ShouldBe("Impact", "sealed-scope");
    }

    [Test]
    public void C2607_RepairedRunEarnsCredit()
    {
        using var w = new World(history);
        var result = w.Settle();
        (result.ExitCode, result.TestsPassed, result.ReportDelivered).ShouldBe((0, true, true), result.Refusal);
        result.CreditKind.ShouldBe("rc-release", "repair-credit");
    }

    [Test]
    public void C2607_ImpactCanSupplyCarry()
    {
        using var w = new World(history, impactSource: true);
        var result = w.Settle();
        (result.ExitCode, result.TestsPassed, result.ReportDelivered).ShouldBe((0, true, true), result.Refusal);
        result.CreditKind.ShouldBe("rc-release", "impact-carry");
    }

    [Test]
    public void C2607_PublishRetainedImpact()
    {
        using var w = new World(history);
        w.StageGreen();
        var result = w.Publish();
        result.Published.ShouldBeTrue("impact-publish " + result.Refusal);
        result.Tag.ShouldBe(Tag);
    }

    [Test]
    public void C2607_PromoteImpactAtPin()
    {
        using var w = new World(history);
        w.StagePublished();
        var result = w.Promote();
        result.Promoted.ShouldBeTrue("impact-promote " + result.Refusal);
        w.Remote.Read("refs/tags/" + Final).ShouldBe(history.C);
        w.Promote().Resumed.ShouldBeTrue();
    }

    private sealed class World : IDisposable
    {
        private readonly ImpactHistory _history;
        internal readonly NightlyRunWorld Night = new("c2607-private");
        internal readonly FakeReleaseRemote Remote = new();
        internal readonly FakeReleaseGitHub Hub = new();
        internal string Root => Night.Releases;
        internal string Candidate => ReleaseGateCredit.CandidateRoot(Root, Id(_history.C));
        internal string Green => Path.Combine(Candidate, "complete-green.json");
        internal string Selection => Path.Combine(Night.Root, "plan", QualificationRestart.SelectionFile);
        internal string Seed => Path.Combine(Night.Root, "plan", QualificationRestart.SeedFile);
        internal string Timing => Path.Combine(Night.Logs, "timing-" + Run);
        internal string Log => Path.Combine(Night.Logs, NightlyRunParts.RunDirectoryName(Night.Clock.GetUtcNow().UtcDateTime, Run));

        internal World(ImpactHistory h, bool impactSource = false)
        {
            _history = h;
            Night.Clock = NightlyRunWorld.At(Now);
            Night.Git = new FakeGit(h.C);
            Remote.HeadSha = h.C;
            Remote.Set("refs/heads/" + Line, h.C);
            Write(Path.Combine(Candidate, "candidate.json"), new { schemaVersion = 1, candidateId = Id(h.C), @ref = Line, sha = h.C, cutUtc = Now, pushed = true });
            var old = Path.Combine(Night.Logs, "2026-12-18-0800-stopped1");
            var timing = Path.Combine(Night.Logs, "timing-" + Source);
            var request = Request(h.Repo.Root, Root, h.B, r =>
            {
                r.Repository = Repository;
                r.CandidateId = Id(h.B);
                r.CandidateRef = Line;
                r.RunId = Source;
                r.TimingRoot = timing;
                r.SelectionMode = impactSource ? "Impact" : "Full";
            });
            Bind(request);
            Write(Path.Combine(old, "owner.json"), new { runId = Source, candidateId = Id(h.B), sha = h.B, startedAt = Now });
            Write(Path.Combine(old, "summary.json"), new { runId = Source, candidateId = Id(h.B), sha = h.B, timingRoot = timing,
                coverageScope = request.SelectionMode, platform = "windows", policyHash = h.Policy.PolicyHash, testsPassed = false });
            Plans(old, timing, Source, h.B);
            var hits = Path.Combine(Night.Root, "hits.json");
            Write(hits, new { ok = true, mode = "release-uncapped", schema = 1, complete = true,
                classes = new[] { new { @class = "HTests", project = "tests/Antiphon.Tests" } }, filters = Array.Empty<string>(), owed = Array.Empty<string>() });
            var error = new StringWriter();
            var code = QualificationRestart.Run(["--stopped-run-directory", old, "--old-sha", h.B, "--new-sha", h.C,
                "--repo", h.Repo.Root, "--impacted", hits, "--output-directory", Path.GetDirectoryName(Selection)!],
                TextWriter.Null, error, (_, args) => new NightlyGitResult(0, args[0] == "rev-parse" ? args[^1][..40] : ""));
            code.ShouldBe(0, error.ToString());
            Plans(Log, Timing, Run, h.C);
        }

        private static void Write(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(value));
        }

        private void Plans(string log, string timing, string run, string sha)
        {
            Directory.CreateDirectory(log);
            foreach (var suite in _history.Policy.RequiredSuites.Where(s => s is not ("client" or "scripts")))
            {
                var groups = new List<object>();
                string[] names = suite == "antiphon" ? run == Source ? ["F", "U", "H", "K"] : ["F", "U", "H", "K", "N"] : [suite.Replace("-", "")];
                foreach (var name in names)
                {
                    var cls = "Cases." + name + "Tests";
                    var chunk = name + (run != Source && name is "F" or "K" ? "2" : "");
                    groups.Add(new { chunk, classes = new[] { cls }, plannedTestIds = new[] { name } });
                    if (run == Source ? name == "U" : name is not ("F" or "U" or "H" or "N")) continue;
                    var fail = run == Source && name == "F";
                    File.WriteAllText(Path.Combine(log, suite + "-" + chunk + ".trx"), $"""
                        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Times start="{Now}" finish="{Now}" />
                        <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="{(fail ? 0 : 1)}" failed="{(fail ? 1 : 0)}" /></ResultSummary>
                        <TestDefinitions><UnitTest id="{name}"><TestMethod className="{cls}" name="Run" /></UnitTest></TestDefinitions>
                        <Results><UnitTestResult testId="{name}" testName="Run" outcome="{(fail ? "Failed" : "Passed")}" /></Results></TestRun>
                        """);
                }
                Write(Path.Combine(timing, "groups-planned-" + suite + ".json"), new { version = 1, runId = run, attempt = "1", suite, sourceDigest = sha, groups, requiredPartitionExact = true });
            }
        }

        internal IDictionary RequestMap() => Map(("RepositoryRoot", _history.Repo.Root), ("CandidateSha", _history.C), ("CandidateRef", Line),
            ("Repository", Repository), ("Profile", "rc"), ("ReleaseRoot", Root), ("CandidateId", Id(_history.C)), ("RunId", Run),
            ("SelectionMode", "Impact"), ("ImpactSelectionPath", Selection), ("TimingRoot", Timing), ("Attempt", 1),
            ("PriorFailuresPath", Seed), ("PriorFailuresDigest", NightlyPaths.FileSha256(Seed)), ("AcceptCrossCandidateSeed", true), ("SeedSourceCandidateId", Id(_history.B)));

        internal NightlyRunResult Settle()
        {
            Night.SelectionAttempts = request =>
            {
                request["RepositoryRoot"] = _history.Repo.Root;
                return NightlyRun.SelectionAttempt(request);
            };
            Night.Behaviour = NightlyRunWorld.TestsHop(JsonSerializer.Serialize(new
            {
                coverageComplete = true, testsPassed = true, reportDelivered = true, coverageScope = "Impact", platform = "windows",
                sha = _history.C, runId = Run, candidateId = Id(_history.C), policyHash = _history.Policy.PolicyHash,
                timingRoot = Timing, requiredSuites = _history.Policy.RequiredSuites,
                suites = new[] { "F2", "U", "H", "N", "client", "scripts" }.Select(x => new { id = x is "client" or "scripts" ? x : "antiphon",
                    chunk = x is "client" or "scripts" ? "all" : x, result = "pass", exitCode = 0 })
            }), 0);
            return Night.Run(o =>
            {
                o.Ref = Line;
                o.Profile = o.Trigger = "rc";
                o.ExpectedSha = _history.C;
                o.RunId = Run;
                o.ReleaseRoot = Root;
                o.TimingRoot = Timing;
                o.NoReport = false;
                o.SelectionMode = "Impact";
                o.ImpactSelectionPath = Selection;
                o.AcceptCrossCandidateSeed = true;
                o.SeedSourceCandidateId = Id(_history.B);
                o.PriorFailuresPath = Seed;
                o.PriorFailuresDigest = NightlyPaths.FileSha256(Seed);
            });
        }

        internal void StageGreen()
        {
            Settle().ReportDelivered.ShouldBeTrue("report-delivery");
            var state = ReleaseGateFixture.ReadObject(Night.LastRunPath);
            state["gateCredit"] = true;
            state["creditKind"] = "rc-release";
            ReleaseGateFixture.WriteNode(Green, state);
        }

        internal void StagePublished()
        {
            StageGreen();
            Remote.Set("refs/tags/" + Tag, _history.C);
            Hub.Seed(new FakeReleaseGitHub.StoredRelease { Id = "1", TagName = Tag, Url = "https://example.invalid/release" });
            Write(Path.Combine(Root, "publications.json"), new { schemaVersion = 1, reservations = new[] {
                new { candidateId = Id(_history.C), sha = _history.C, tag = Tag, published = true } } });
            Write(Path.Combine(Candidate, "publish.json"), new { candidateId = Id(_history.C), sha = _history.C, tag = Tag, steps = new[] { "published" } });
        }

        private ReleaseGateHost Host() => new()
        {
            Out = Night.Fixture.Out, Clock = Night.Clock, CardReader = (_, _) => throw new InvalidOperationException("unexpected card read"),
            Seams = new ReleaseGateSeams { Git = Remote.Run, GitHub = Hub.Run }
        };

        internal ReleasePublishResult Publish() => ReleasePublish.Run(new ReleasePublishOptions { ReleaseRoot = Root, CheckoutRoot = _history.Repo.Root,
            CandidateId = Id(_history.C), TestMode = true, Repository = Repository }, Host());

        internal ReleasePromoteResult Promote() => ReleasePromote.Run(new ReleasePromoteOptions { ReleaseRoot = Root, CheckoutRoot = _history.Repo.Root,
            CandidateId = Id(_history.C), TestMode = true, Repository = Repository, Tag = Tag }, Host());

        public void Dispose() => Night.Dispose();
    }
}
