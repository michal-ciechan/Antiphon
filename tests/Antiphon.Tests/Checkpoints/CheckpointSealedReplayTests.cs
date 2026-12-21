using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointSealedReplayTests : CheckpointTestBase
{
    [Test]
    public async Task Same_sha_second_run_reuses_the_sealed_build_without_building()
    {
        var fixture = new Fixture(TempDir());
        var first = await fixture.Group();
        var second = await fixture.Group();

        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        fixture.Slots.Labels.Count(label => label.StartsWith("build:", StringComparison.Ordinal)).ShouldBe(1);
        fixture.Slots.Labels.Count.ShouldBe(3, "one producer lease and two independent test leases");
        second.Builds.Single().State.ShouldBe("reused");
        second.Builds.Single().Seconds.ShouldBe(0);
        AssertReplay(first, second);
    }

    [Test]
    public async Task A_standalone_row_and_a_manifest_share_only_the_build()
    {
        var fixture = new Fixture(TempDir());
        var producer = await fixture.Row();
        var consumer = await fixture.Group();
        var review = await fixture.Row();

        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(3);
        fixture.Slots.Labels.Count.ShouldBe(3);
        AssertReplay(producer, consumer);
        AssertReplay(producer, review);
    }

    [Test]
    public async Task A_second_consumer_refuses_output_replaced_by_an_intervening_project_build()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Other"));
        File.WriteAllText(Path.Combine(fixture.Root, "Other", "Other.csproj"),
            """<Project><ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup></Project>""");
        fixture.Driver.When(CheckpointFixtures.IsBuild, (request, _) =>
        {
            request.Arguments.ShouldContain("Other");
            fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(2, "producer and first consumer before the rebuild");
            File.AppendAllText(Path.Combine(fixture.Root, "App", "bin", "Debug", "net9.0", "App.dll"), "rebuilt dependency");
            return Task.FromResult(new DriverResult(0, "", ""));
        });

        var report = await fixture.Group(manifest =>
        {
            // Exclusive rows release the lane between hosts. SerialAll instead drains every ready consumer first.
            manifest.Checkpoints.Single().Serial = true;
            manifest.Builds.Add(new BuildSpec { Id = "bin-other", Project = "Other", OutputPath = "bin-other/" });
            foreach (var (id, build) in new[] { ("CP-11", "bin-other"), ("CP-12", "bin-plan") })
                manifest.Checkpoints.Add(new CheckpointSpec
                {
                    Id = id, Build = build, After = ["S1"], Filter = "/*/*/Sample/*", MinExecuted = 1, Serial = true,
                });
        }, ExitCodes.Invalid);
        report.Rows.Single(row => row.Id == "CP-10").Line.ShouldContain("build=reused ");
        report.Rows.Single(row => row.Id == "CP-11").State.ShouldBe("green");
        report.Rows.Single(row => row.Id == "CP-12").State.ShouldBe("build_source_mismatch");
        fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(3, "producer and two valid hosts");
    }

    [Test]
    [Arguments("repositoryRoot")]
    [Arguments("commit")]
    [Arguments("fingerprint")]
    [Arguments("sdkVersion")]
    [Arguments("runtimeIdentifier")]
    [Arguments("toolBinding")]
    [Arguments("assembly")]
    [Arguments("unsealed")]
    [Arguments("malformed")]
    public async Task Foreign_or_stale_binding_forces_a_build_and_keeps_the_directory(string changed)
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        var record = JsonNode.Parse(File.ReadAllText(fixture.Record))!;
        var kept = Path.Combine(fixture.Root, "App", "bin", "keep.txt");
        File.WriteAllText(kept, "warm");
        switch (changed)
        {
            case "assembly": File.AppendAllText(Path.Combine(fixture.Root, "App", "bin", "Debug", "net9.0", "App.dll"), "changed"); break;
            case "unsealed": record.AsObject().Remove("seal"); break;
            case "sdkVersion" or "runtimeIdentifier" or "toolBinding":
                record["seal"] ??= new JsonObject();
                record["seal"]![changed] = "foreign";
                break;
            default: record[changed] = "foreign"; break;
        }
        File.WriteAllText(fixture.Record, changed == "malformed" ? "{" : record.ToJsonString());

        var rebuilt = await fixture.Row();
        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(2, changed);
        rebuilt.Rows.Single().Line.ShouldContain("build=ok ");
        File.ReadAllText(kept).ShouldBe("warm");
        rebuilt.Rows.Single().ReuseRefused.ShouldNotBeNullOrEmpty();
        AssertReplay(rebuilt, await fixture.Row());
    }

    [Test]
    public async Task Default_strict_unpinned_and_other_properties_still_build()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        await fixture.Row(reuse: false);
        await fixture.Row();
        await fixture.Row(strict: true);
        await fixture.Row();
        await fixture.Row(pinned: false);
        await fixture.Row();
        var changed = await fixture.Row(analyzers: true);
        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(8);
        changed.Analyzers.ShouldBe("on");
        AssertReplay(changed, await fixture.Row(analyzers: true));
    }

    [Test]
    public async Task Refused_build_slot_preserves_the_seal_but_a_failed_build_invalidates_it()
    {
        var fixture = new Fixture(TempDir());
        var producer = await fixture.Row();
        fixture.Slots.Refuse = true;
        await fixture.Row(analyzers: true, expectedExit: ExitCodes.SlotTimeout);
        fixture.Slots.Refuse = false;
        AssertReplay(producer, await fixture.Row());
        fixture.Driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(1, "", "")));
        await fixture.Row(analyzers: true, expectedExit: ExitCodes.Invalid);
        File.Exists(fixture.Record).ShouldBeFalse();
        fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(2);
    }

    private static void AssertReplay(ReportModel producer, ReportModel consumer)
    {
        var row = consumer.Rows.Single();
        row.Line.ShouldContain("build=reused ");
        row.Source.BuildSource.ShouldBe("verified");
        row.Trx.ShouldNotBe(producer.Rows.Single().Trx);
        File.Exists(row.Trx).ShouldBeTrue();
        var seal = row.BuildReuse.ShouldNotBeNull();
        seal.ProducerRunId.ShouldBe(producer.RunId);
        seal.ProducerBuildLog.ShouldContain(producer.RunId);
        seal.SdkVersion.ShouldBe("10.0.404");
        seal.SealedAtUtc.ShouldNotBe(default(DateTimeOffset));
        row.ReuseRefused.ShouldBeNull();
    }

    private sealed class Fixture
    {
        public string Root { get; }
        public string Record => Path.Combine(Root, "App", "obj", CheckpointBuildBinding.FileName);
        public FakeDriver Driver { get; } = new();
        public RecordingSlots Slots { get; } = new();
        private readonly SourceObservation _source = CheckpointFixtures.CleanSource();
        private readonly CheckpointApp.Runtime _runtime;
        private readonly StringWriter _output = new();
        private int _row;

        public Fixture(string root)
        {
            Root = root;
            Directory.CreateDirectory(Path.Combine(root, "App"));
            File.WriteAllText(Path.Combine(root, "App", "App.csproj"), "<Project />");
            HostSnapshot.CachedDotnetVersion(HostSnapshot.DotnetVersionKey(root, Environment.GetEnvironmentVariables()), () => "10.0.404");
            Driver.When(CheckpointFixtures.IsRun, (request, _) =>
            {
                CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("App.Sample.test", "Passed"));
                return Task.FromResult(new DriverResult(0, "", ""));
            });
            _runtime = new CheckpointApp.Runtime
            {
                Driver = Driver, Slots = Slots, Output = _output, SourceCapture = _ => _source,
                EnvironmentLookup = _ => null, HostSnapshotText = "fixture", GitSnapshotText = "fixture",
                RowStamp = () => "fixture",
            };
        }

        public async Task<ReportModel> Row(bool reuse = true, bool strict = false, bool pinned = true,
            bool analyzers = false, int expectedExit = 0)
        {
            var name = "CP-" + ++_row;
            var args = new List<string> { "row", "--repo-root", Root, "--name", name, "--project", "App",
                "--output-path", "bin-" + name + "/", "--filter", "/*/*/Sample/*", "--results-root", "results" };
            if (reuse) args.Add("--reuse-sealed");
            if (strict) args.Add("--strict-source");
            if (pinned) args.AddRange(["--expected-source-sha", _source.Commit!]);
            if (analyzers) args.Add("--analyzers");
            var exit = await Antiphon.Checkpoints.Program.RunAsync(args.ToArray(), _runtime);
            exit.ShouldBe(expectedExit, _output.ToString());
            return Read(Path.Combine(Root, "results", name + "-fixture"), exit);
        }

        public async Task<ReportModel> Group(Action<CheckpointManifest>? configure = null, int expectedExit = 0)
        {
            var manifest = ManifestLoader.LoadYaml("""
                build:
                  reuse: sealed
                  properties: { RunAnalyzers: 'false' }
                builds:
                  - { id: bin-plan, project: App, outputPath: bin-plan/ }
                checkpoints:
                  - { id: CP-10, after: [S1], build: bin-plan, filter: '/*/*/Sample/*', minExecuted: 1 }
                """, Root);
            configure?.Invoke(manifest);
            var run = CheckpointApp.CreateRun(manifest, new RunRequest
            {
                Branch = "fixture", ExpectedSourceSha = _source.Commit, Source = new SourceEvidence { SourceMode = "head" },
            }, Root, _runtime);
            var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, _runtime);
            exit.ShouldBe(expectedExit, _output.ToString());
            return Read(run, exit);
        }

        private ReportModel Read(string run, int exit)
        {
            var report = ReceiptJson.Read<ReportModel>(Path.Combine(run, "report.json"), ReportWriter.Json);
            if (exit == 0) ReportValidator.Validate(report, _source.Commit!).ShouldBeNull(_output.ToString());
            return report;
        }
    }

    private sealed class RecordingSlots : IBuildSlotClient
    {
        public List<string> Labels { get; } = [];
        public bool Refuse { get; set; }
        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(new SlotSession("granted", 4));
        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            Labels.Add(label);
            return Task.FromResult(Refuse ? new SlotLease { State = "timeout", ExitCode = ExitCodes.SlotTimeout }
                : new SlotLease { State = "granted" });
        }
    }
}
