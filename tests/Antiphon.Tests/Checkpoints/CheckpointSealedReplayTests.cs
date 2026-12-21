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
    [Arguments("AntiphonNativePlatforms", "all", "linux")]
    [Arguments("Configuration", "Debug", "Release")]
    [Arguments("UsePublishedPackages", "false", "true")]
    [Arguments("DefineConstants", "ONE", "TWO")]
    public async Task Environment_only_build_changes_miss_in_both_directions(string name, string first, string second)
    {
        var fixture = new Fixture(TempDir());
        fixture.Variables[name] = first;
        var producer = await fixture.Row();
        AssertReplay(producer, await fixture.Group());
        fixture.Variables[name] = second;
        var changed = await fixture.Group();
        changed.Builds.Single().State.ShouldBe("ok", name);
        AssertReplay(changed, await fixture.Row());
        fixture.Variables.Remove(name);
        (await fixture.Row()).Rows.Single().Line.ShouldContain("build=ok ");
        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(3);
    }

    [Test]
    public async Task A_new_process_private_powershell_cache_preserves_reuse_under_the_same_root()
    {
        var fixture = new Fixture(TempDir());
        const string cache = "XDG_CACHE_HOME";
        var first = "antiphon-pwsh-cache-1-" + Guid.NewGuid().ToString("N");
        var next = "antiphon-pwsh-cache-2-" + Guid.NewGuid().ToString("N");
        fixture.Variables[cache] = Path.Combine(fixture.Root, first);
        var producer = await fixture.Row();
        fixture.Variables[cache] = Path.Combine(fixture.Root, next);
        AssertReplay(producer, await fixture.Group());
        fixture.Variables[cache] = Path.Combine(fixture.Root, "elsewhere", next);
        (await fixture.Row()).Rows.Single().Line.ShouldContain("build=ok ");
    }

    [Test]
    public async Task Case_conflicting_msbuild_environment_names_do_not_produce_a_seal()
    {
        var fixture = new Fixture(TempDir());
        fixture.Variables["Configuration"] = "Debug";
        fixture.Variables["configuration"] = "Release";
        await fixture.Row();
        (await fixture.Group()).Builds.Single().State.ShouldBe("ok");
        JsonNode.Parse(File.ReadAllText(fixture.Record))!["seal"].ShouldBeNull();
    }

    [Test]
    public async Task A_per_host_environment_override_cannot_select_another_configuration_for_a_seal()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        var report = await fixture.Group(manifest => manifest.Checkpoints.Single().Environment["Configuration"] = "Release");
        report.Builds.Single().State.ShouldBe("ok");
        report.Rows.Single().BuildReuse.ShouldBeNull();
    }

    [Test]
    [Arguments("CP-merge-subset-portable")]
    [Arguments("CP-merge-windows-native")]
    [Arguments("CP-invariants-portable")]
    [Arguments("CP-invariants-windows-native")]
    [Arguments("strict")]
    [Arguments("qualification")]
    public async Task Final_verification_neither_consumes_nor_publishes_seals(string context)
    {
        var fixture = new Fixture(TempDir());
        var strict = context == "strict";
        var name = context.StartsWith("CP-", StringComparison.Ordinal) ? context : "CP-ordinary";
        await fixture.Row();
        if (context == "qualification") fixture.Variables["ANTIPHON_QUALIFICATION_RUN_ID"] = "qualifier";
        var standalone = await fixture.Row(strict: strict, rowId: name);
        var standaloneSealed = JsonNode.Parse(File.ReadAllText(fixture.Record))!["seal"] is not null;
        fixture.Variables.Clear();
        await fixture.Row();
        if (context == "qualification") fixture.Variables["ANTIPHON_QUALIFICATION_RUN_ID"] = "qualifier";
        var scheduled = await fixture.Group(manifest => manifest.Checkpoints.Single().Id = name, strict: strict);

        standalone.Rows.Single().Line.ShouldContain("build=ok ");
        standaloneSealed.ShouldBeFalse();
        scheduled.Builds.Single().State.ShouldBe("ok");
        JsonNode.Parse(File.ReadAllText(fixture.Record))!["seal"].ShouldBeNull();
    }

    [Test]
    public async Task A_nonserial_replay_holds_the_output_until_its_host_returns()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Other"));
        File.WriteAllText(Path.Combine(fixture.Root, "Other", "Other.csproj"),
            """<Project><ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup></Project>""");
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeResults = async (_, token) =>
        {
            consuming.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        fixture.Driver.When(CheckpointFixtures.IsBuild, async (request, token) =>
        {
            request.Arguments.ShouldContain("Other");
            await release.Task.WaitAsync(token);
            File.AppendAllText(Path.Combine(fixture.Root, "App", "bin", "Debug", "net9.0", "App.dll"), "replaced");
            return new DriverResult(0, "", "");
        });
        var run = fixture.Group(manifest =>
        {
            manifest.Parallel.MaxRows = 2;
            manifest.Builds.Add(new BuildSpec { Id = "bin-other", Project = "Other", OutputPath = "bin-other/" });
            manifest.Checkpoints.Add(new CheckpointSpec
            {
                Id = "CP-11", Build = "bin-other", After = ["S1"], Filter = "/*/*/Sample/*", MinExecuted = 1,
            });
        });
        try
        {
            await Task.WhenAny(consuming.Task, run).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
            await run;
        }
        var report = await run;
        report.Rows.Single(row => row.Id == "CP-10").BuildReuse.ShouldNotBeNull();
        report.Rows.Single(row => row.Id == "CP-11").State.ShouldBe("green");
        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(2);
        fixture.Driver.Starts.Where(start => CheckpointFixtures.IsBuild(start.Request))
            .SelectMany(start => start.InFlight).Any(CheckpointFixtures.IsRun).ShouldBeFalse();
        fixture.Driver.Starts.Where(start => CheckpointFixtures.IsRun(start.Request))
            .SelectMany(start => start.InFlight).Any(CheckpointFixtures.IsBuild).ShouldBeFalse();
    }

    [Test]
    public async Task A_fresh_seal_keeps_referencing_builds_out_while_sibling_hosts_run()
    {
        var fixture = new Fixture(TempDir());
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Other"));
        File.WriteAllText(Path.Combine(fixture.Root, "Other", "Other.csproj"),
            """<Project><ItemGroup><ProjectReference Include="../App/App.csproj" /></ItemGroup></Project>""");

        // With two lanes CP-10 must finish and the scheduler must reconsider Other while CP-11
        // is inside its host. CP-12's admission releases CP-11 without a timing race.
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeResults = async (request, token) =>
        {
            switch (Path.GetFileName(CheckpointFixtures.ResultsDirectory(request)))
            {
                case "CP-11": await admitted.Task.WaitAsync(TimeSpan.FromSeconds(10), token); break;
                case "CP-12": admitted.TrySetResult(); break;
            }
        };
        fixture.Driver.When(request => CheckpointFixtures.IsBuild(request) && request.Arguments.Contains("Other"), async (_, token) =>
        {
            // Even if launched early, defer replacement until every reader has passed its binding check.
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            File.AppendAllText(Path.Combine(fixture.Root, "App", "bin", "Debug", "net9.0", "App.dll"), "rebuilt");
            return new DriverResult(0, "", "");
        });
        var report = await fixture.Group(manifest =>
        {
            manifest.Parallel.MaxRows = 2;
            manifest.Builds.Add(new BuildSpec { Id = "bin-other", Project = "Other", OutputPath = "bin-other/" });
            foreach (var id in new[] { "CP-11", "CP-12", "CP-13" })
                manifest.Checkpoints.Add(new CheckpointSpec
                {
                    Id = id, Build = id == "CP-13" ? "bin-other" : "bin-plan",
                    After = ["S1"], Filter = "/*/*/Sample/*", MinExecuted = 1,
                });
        });

        report.Builds.Single(build => build.Id == "bin-plan").State.ShouldBe("ok");
        JsonNode.Parse(File.ReadAllText(fixture.Record))!["seal"]!["producerRunId"]!.GetValue<string>().ShouldBe(report.RunId);
        report.Rows.Single(row => row.Id == "CP-11").Line.ShouldContain("build=reused ");
        fixture.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(2);
        fixture.Driver.MaxInFlightFor(CheckpointFixtures.IsRun).ShouldBe(2);
        fixture.Driver.MaxInFlightFor(request => CheckpointFixtures.IsBuild(request)
            || Path.GetFileName(CheckpointFixtures.ResultsDirectory(request)) == "CP-11").ShouldBe(1);
    }

    [Test]
    public async Task A_seal_from_a_different_build_record_is_not_interchangeable()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row(analyzers: true);
        var first = JsonNode.Parse(File.ReadAllText(fixture.Record))!;
        await fixture.Row();
        var second = JsonNode.Parse(File.ReadAllText(fixture.Record))!;
        second["seal"] = first["seal"]!.DeepClone();
        File.WriteAllText(fixture.Record, second.ToJsonString());
        (await fixture.Group()).Builds.Single().State.ShouldBe("ok");
    }

    [Test]
    public async Task Receipt_validation_checks_the_producer_even_when_the_log_has_expired()
    {
        var fixture = new Fixture(TempDir());
        var producer = await fixture.Group();
        var consumer = await fixture.Row();
        AssertReplay(producer, consumer);
        var row = consumer.Rows.Single();
        var seal = row.BuildReuse.ShouldNotBeNull();
        File.Exists(seal.ProducerBuildLog).ShouldBeFalse("the fake driver writes no log");
        ReportValidator.Validate(consumer, consumer.Commit).ShouldBeNull();
        row.BuildReuse = seal with { ProducerRunId = "unrelated" };
        ReportValidator.Validate(consumer, consumer.Commit).ShouldBe("receipt_reuse_disagreement");
    }

    [Test]
    public async Task Consumers_of_one_scheduled_build_must_agree_on_the_producer_seal()
    {
        var fixture = new Fixture(TempDir());
        await fixture.Row();
        var report = await fixture.Group(manifest => manifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-11", Build = "bin-plan", After = ["S1"], Filter = "/*/*/Sample/*", MinExecuted = 1,
        }));
        var seal = report.Rows[0].BuildReuse.ShouldNotBeNull();
        report.Rows[1].BuildReuse.ShouldBe(seal);
        File.Exists(seal.ProducerBuildLog).ShouldBeFalse();
        ReportValidator.Validate(report, report.Commit).ShouldBeNull();

        // Replace only the second consumer's seal with a genuine one from another build of the same inputs.
        await fixture.Row(reuse: false);
        await fixture.Row();
        var other = (await fixture.Row()).Rows.Single().BuildReuse.ShouldNotBeNull();
        other.ProducerRunId.ShouldNotBe(seal.ProducerRunId);
        report.Rows[1].BuildReuse = other;
        ReportValidator.Validate(report, report.Commit).ShouldBe("receipt_reuse_disagreement");
        ReportValidator.Validate(report, report.Commit, [report.Rows[0].Id]).ShouldBe("receipt_reuse_disagreement");
    }

    [Test]
    [Arguments("CP-10/.")]
    [Arguments("cp-10")]
    [Arguments("CP-10.")]
    [Arguments("CP-10 ")]
    [Arguments(@"CP-10\.")]
    [Arguments("../CP-10")]
    [Arguments("NUL")]
    public async Task Aliased_results_cannot_lend_a_passing_trx_to_a_silent_second_host(string alias)
    {
        var fixture = new Fixture(TempDir()) { WriteTrx = invocation => invocation == 1 };
        var error = await Should.ThrowAsync<ManifestValidationException>(() => fixture.Group(manifest =>
        {
            manifest.Checkpoints.Single().Serial = true;
            manifest.Checkpoints.Add(new CheckpointSpec
            {
                Id = alias, Build = "bin-plan", After = ["S1"], Filter = "/*/*/Sample/*", MinExecuted = 1, Serial = true,
            });
        }));
        error.Field.ShouldBe("id");
        fixture.Driver.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task A_silent_host_in_a_distinct_row_has_no_results()
    {
        var fixture = new Fixture(TempDir()) { WriteTrx = invocation => invocation == 1 };
        await fixture.Row();
        var report = await fixture.Group(expectedExit: ExitCodes.Invalid);
        report.Rows.Single().State.ShouldBe("no-trx");
        fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(2);
    }

    [Test]
    public async Task A_preexisting_scheduled_results_directory_is_refused_before_host_launch()
    {
        var fixture = new Fixture(TempDir()) { WriteTrx = _ => false };
        var report = await fixture.Group(expectedExit: ExitCodes.Invalid, beforeExecute: run =>
        {
            var results = Directory.CreateDirectory(Path.Combine(run, "rows", "CP-10"));
            CheckpointFixtures.WriteResults(Path.Combine(results.FullName, "run.trx"), ("App.Sample.stale", "Passed"));
        });
        fixture.Driver.Count(CheckpointFixtures.IsRun).ShouldBe(0);
        report.Rows.Single().Passed.ShouldNotBe(1);
    }

    [Test]
    [Arguments("missing-version")]
    [Arguments("producer-id")]
    [Arguments("producer-log")]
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
            case "missing-version": record.AsObject().Remove("version"); break;
            case "producer-id": record["seal"]!["producerRunId"] = "unrelated"; break;
            case "producer-log": record["seal"]!["producerBuildLog"] = Path.Combine(fixture.Root, "foreign", "build.log"); break;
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
        public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal);
        public Func<DriverRequest, CancellationToken, Task>? BeforeResults { get; set; }
        public Func<int, bool> WriteTrx { get; init; } = _ => true;

        public Fixture(string root)
        {
            Root = root;
            Directory.CreateDirectory(Path.Combine(root, "App"));
            File.WriteAllText(Path.Combine(root, "App", "App.csproj"), "<Project />");
            HostSnapshot.CachedDotnetVersion(HostSnapshot.DotnetVersionKey(root, Environment.GetEnvironmentVariables()), () => "10.0.404");
            Driver.When(CheckpointFixtures.IsRun, async (request, token) =>
            {
                if (BeforeResults is not null) await BeforeResults(request, token);
                if (WriteTrx(Driver.Count(CheckpointFixtures.IsRun)))
                    CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("App.Sample.test", "Passed"));
                return new DriverResult(0, "", "");
            });
            _runtime = new CheckpointApp.Runtime
            {
                Driver = Driver, Slots = Slots, Output = _output, SourceCapture = _ => _source,
                EnvironmentLookup = name => Variables.GetValueOrDefault(name), BuildEnvironment = () => Variables,
                HostSnapshotText = "fixture", GitSnapshotText = "fixture",
                RowStamp = () => "fixture",
            };
        }

        public async Task<ReportModel> Row(bool reuse = true, bool strict = false, bool pinned = true,
            bool analyzers = false, int expectedExit = 0, string? rowId = null)
        {
            var name = rowId ?? "CP-" + ++_row;
            var args = new List<string> { "row", "--repo-root", Root, "--name", name, "--project", "App",
                "--output-path", "bin-" + name + "/", "--filter", "/*/*/Sample/*", "--results-root", "results" };
            if (reuse) args.Add("--reuse-sealed");
            if (strict) args.Add("--strict-source");
            if (pinned) args.AddRange(["--expected-source-sha", _source.Commit!]);
            if (analyzers) args.Add("--analyzers");
            if (rowId is not null) args.AddRange(["--msbuild-property", "RunAnalyzers=false"]);
            var exit = await Antiphon.Checkpoints.Program.RunAsync(args.ToArray(), _runtime);
            exit.ShouldBe(expectedExit, _output.ToString());
            return Read(Path.Combine(Root, "results", name + "-fixture"), exit);
        }

        public async Task<ReportModel> Group(Action<CheckpointManifest>? configure = null, int expectedExit = 0,
            bool strict = false, Action<string>? beforeExecute = null)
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
                Branch = "fixture", ExpectedSourceSha = _source.Commit, Source = new SourceEvidence { SourceMode = strict ? "strict" : "head" },
            }, Root, _runtime);
            beforeExecute?.Invoke(run);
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
