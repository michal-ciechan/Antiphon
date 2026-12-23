using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointTaskPhaseTests : CheckpointTestBase
{
    private const string TaskId = "9750517d-c558-46fd-913f-d0a530661490";
    private const string SessionId = "be8e637d-973b-4345-a6e1-30499ea89e84";
    private const string LeaseId = "680dd065-b0f2-4c44-925f-6dda1e331d5e";
    private const string Stamp = "20261223-000000-abcd";

    [Test]
    public async Task RecordsByDefault()
    {
        var cancellation = TestContext.Current!.Execution.CancellationToken;
        var repo = TempDir();
        var project = Directory.CreateDirectory(Path.Combine(repo, "sample"));
        await File.WriteAllTextAsync(Path.Combine(project.FullName, "sample.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk" />""", cancellation);
        var clock = new ControlledTimeProvider(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero));
        var source = CheckpointFixtures.CleanSource() with { ObservedAtUtc = clock.GetUtcNow() };
        var slots = new SlotTrace();
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, async (request, token) =>
        {
            var start = clock.GetUtcNow();
            await File.WriteAllTextAsync(CheckpointFixtures.TrxFile(request), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results>
                    <UnitTestResult testId="1" testName="Pass" outcome="Passed" duration="00:00:05"
                                    startTime="{start.AddSeconds(1):O}" endTime="{start.AddSeconds(6):O}" />
                  </Results>
                  <TestDefinitions>
                    <UnitTest id="1"><TestMethod className="Sample.Tests" name="Pass" /></UnitTest>
                  </TestDefinitions>
                  <ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
                </TestRun>
                """, token);
            clock.Advance(TimeSpan.FromSeconds(8));
            return new DriverResult(0, "", "");
        });
        using var output = new StringWriter();
        using var owner = new ScriptedHttpHandler();
        owner.Enqueue(System.Net.HttpStatusCode.OK, JsonSerializer.Serialize(new { taskId = TaskId, state = "Working", attempt = 1 }));
        owner.Enqueue(System.Net.HttpStatusCode.ServiceUnavailable);
        var runtime = new CheckpointApp.Runtime
        {
            OwnerHandler = owner,
            RepoRoot = repo, RowStamp = () => Stamp, SourceCapture = _ => source,
            TimeProvider = clock, Slots = slots, Driver = driver, Output = output, CancellationToken = cancellation,
            EnvironmentLookup = name => name switch
            {
                "ANTIPHON_TASK_ID" => TaskId,
                "ANTIPHON_SESSION_ID" => SessionId,
                "ANTIPHON_API" => "http://owner.test",
                "ANTIPHON_TASK_TOKEN" => "fixture",
                _ => null,
            },
        };
        var exit = await Antiphon.Checkpoints.Program.MainAsync(
            ["row", "--name", "CP-1", "--project", "sample", "--output-path", "bin-c2103/",
             "--filter", "/*/*/Tests/Pass", "--min-executed", "1", "--expected-source-sha", source.Commit!],
            runtimeFactory: _ => runtime);

        exit.ShouldBe(0, output.ToString());
        var runId = "CP-1-" + Stamp;
        var run = Path.Combine(repo, ".antiphon", "checkpoints", runId);
        var trx = TrxReport.Parse(Path.Combine(run, "run.trx"));
        (trx.Executed, trx.Passed, trx.Failed, trx.Skipped).ShouldBe((1, 1, 0, 0));
        trx.ExecutedNames.Single().ShouldBe("Sample.Tests.Pass");
        slots.Events.ShouldBe(new[] { "grant " + LeaseId, "release " + LeaseId });

        // Read the durable contract independently of the producer. An absent shard contains no phases.
        var timing = Path.Combine(Path.GetDirectoryName(run)!, "timing", TaskId, runId);
        var hosts = new List<JsonElement>();
        if (Directory.Exists(timing))
        {
            foreach (var shard in Directory.EnumerateFiles(timing, "*.jsonl", SearchOption.AllDirectories))
            {
                await foreach (var line in File.ReadLinesAsync(shard, cancellation))
                {
                    var record = JsonSerializer.Deserialize<JsonElement>(line);
                    if (record.TryGetProperty("phase", out var phase) && phase.GetString() == "test-host")
                        hosts.Add(record);
                }
            }
        }
        hosts.Select(host => host.GetProperty("eventId").GetString()).Distinct().Count().ShouldBe(1, "distinct-host");
        var host = hosts.Single();
        host.GetProperty("eventId").GetString().ShouldNotBeNullOrWhiteSpace();
        host.GetProperty("taskId").GetString().ShouldBe(TaskId);
        host.GetProperty("attemptId").GetString().ShouldBe(SessionId);
        host.GetProperty("runId").GetString().ShouldBe(runId);
        host.GetProperty("rowId").GetString().ShouldBe("CP-1");
        host.GetProperty("leaseId").GetString().ShouldBe(LeaseId);
        host.GetProperty("sourceSha").GetString().ShouldBe(source.Commit);
        host.GetProperty("startedAt").GetDateTimeOffset().ShouldBe(source.ObservedAtUtc);
        host.GetProperty("endedAt").GetDateTimeOffset().ShouldBe(clock.GetUtcNow());
        host.GetProperty("durationSeconds").GetDouble().ShouldBe(8d);
    }

    private static Guid TaskKey => Guid.Parse(TaskId);
    private static Guid SessionKey => Guid.Parse(SessionId);

    [Test]
    public async Task MeasuresBoundaries(CancellationToken ct)
    {
        foreach (var refuse in new[] { false, true })
        {
            var root = TempDir();
            var run = Directory.CreateDirectory(Path.Combine(root, Stamp)).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "sample"));
            File.WriteAllText(Path.Combine(project.FullName, "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
            var arm = new TaskPhaseFixture(root, TaskKey, SessionKey);
            var time = arm.Clock;
            void Advance(int seconds) => time.Advance(TimeSpan.FromSeconds(seconds));
            var phases = TaskPhases.Start(time, TaskId, SessionId, 1, "grouped", Stamp)!;
            var source = CheckpointFixtures.CleanSource();
            var state = new RunState { RunId = Stamp, Source = new() { Start = source, SourceMode = "head" } };
            var scan = false;
            var launching = false;
            var verifying = false;
            var host = 0;
            var factory = new ScriptedBuildProcessFactory
            {
                Build = child =>
                {
                    Advance(5);
                    verifying = true;
                    return child.StandardBuild();
                },
                Run = child =>
                {
                    var now = time.GetUtcNow();
                    Advance(8);
                    var code = child.PassingRun("Sample.Tests.Pass");
                    if (++host == 1)
                    {
                        var path = CheckpointFixtures.TrxFile(child.Request);
                        var trx = System.Xml.Linq.XDocument.Load(path);
                        var test = trx.Descendants().Single(e => e.Name.LocalName == "UnitTestResult");
                        test.SetAttributeValue("startTime", now.AddSeconds(1).ToString("O"));
                        test.SetAttributeValue("endTime", now.AddSeconds(6).ToString("O"));
                        trx.Save(path);
                    }
                    return code;
                },
            };
            var manifest = new CheckpointManifest
            {
                Builds = [new BuildSpec { Id = "bin-a", Project = "sample/sample.csproj", OutputPath = "bin-a/" }],
                Checkpoints = [CheckpointFixtures.Row("CP-1", "bin-a"), CheckpointFixtures.Row("CP-2", "bin-a")],
            };
            foreach (var row in manifest.Checkpoints) { row.Expect = []; row.MinExecuted = 1; }
            var result = await new RunScheduler(factory.Driver(), new FakePlatform(), time).RunAsync(new SchedulerRequest
            {
                WorkingDirectory = root, RunDirectory = run, Manifest = manifest, Rows = manifest.Checkpoints,
                Slots = arm, Width = 1, State = state, Commit = source.Commit!, Phases = phases,
                Publish = () =>
                {
                    if (!scan && state.Builds.Any(b => b.State == "building")) { Advance(1); scan = true; }
                },
                BeforeLaunch = _ =>
                {
                    if (!launching) { Advance(3); launching = true; }
                    return Task.CompletedTask;
                },
                SourceGuard = new SourceRunGuard(root, state.Source, _ =>
                {
                    if (verifying) { Advance(2); verifying = false; }
                    return refuse && launching ? source with { DirtyFiles = 1 } : source;
                }),
            }, ct);
            await phases.PublishAsync(run, result.ExitCode, null, new() { EnvironmentLookup = _ => null });
            var events = new TaskPhaseJournal(run, TaskKey, time).Read(ct).Events;
            double? Cost(string phase) => events.SingleOrDefault(e => e.Phase == phase && e.RowId == null)?.DurationSeconds;
            Cost("preflight").ShouldBe(3);
            if (refuse)
            {
                factory.Builds.Count(c => c.Started).ShouldBe(0);
                Cost("build").ShouldBeNull("refused-invocation");
                events.Single(e => e.Phase == "producer").Outcome.ShouldBe("refused");
                Cost("slot-wait").ShouldBe(2);
                continue;
            }
            result.ExitCode.ShouldBe(0, string.Join(",", result.Rows.Select(r => r.Line)));
            Cost("producer").ShouldBe(13);
            Cost("hold").ShouldBe(10);
            Cost("build").ShouldBe(5);
            Cost("scan").ShouldBe(1);
            Cost("verification").ShouldBe(2);
            events.Count(e => e.Phase == "slot-wait" && e.DurationSeconds == 2).ShouldBe(3);
            events.Where(e => e.Phase == "test-host" && e.DurationSeconds == 8 && e.Cache == "row-reuse")
                .Select(e => e.RowId).ShouldBe(["CP-1", "CP-2"]);
            events.Where(e => e.Phase is "startup" or "cases" or "teardown").Select(e => e.DurationSeconds)
                .ShouldBe(new double?[] { 1, 5, 2 });
            events.ShouldNotContain(e => e.Phase == "restore");
            events.Single(e => e.Phase == "build").Cache.ShouldBe("unknown");
        }
        foreach (var (warm, clean, expected) in new (bool?, bool, string)[]
                 { (null, true, "cold"), (true, false, "verified-warm"), (false, true, "cold-fallback"), (null, false, "unknown") })
        {
            var producer = new TaskPhaseFixture(TempDir(), TaskKey, SessionKey)
                { BuildResult = new DriverResult(0, "", "") { VerifiedWarm = warm, CleanBuild = clean } };
            (await producer.ExecuteAsync(false, ct)).ShouldBe(0);
            producer.Journal.Read(ct).Events.Single(e => e.Phase == "build").Cache.ShouldBe(expected);
        }
        new[] { 130, 1, 5 }.Select(TaskPhases.Outcome).ShouldBe(["canceled", "failed", "timeout"]);
    }

    [Test]
    public async Task TerminalOrder(CancellationToken ct)
    {
        foreach (var grouped in new[] { true, false })
        foreach (var assigned in new[] { true, false })
        {
            TaskPhaseFixture? arm = null;
            bool premature = false;
            arm = new(TempDir(), TaskKey, SessionKey)
            {
                Assigned = assigned, Observe = assigned,
                BeforeRelease = () => premature |= arm!.Entered.Task.IsCompleted,
                Boundary = _ => premature |= arm!.Entered.Task.IsCompleted,
            };
            (await arm.ExecuteAsync(grouped, ct)).ShouldBe(0, arm.Console.ToString());
            arm.ReleasedAtSend.ShouldBeTrue("standalone-released");
            arm.ReadyAtSend.ShouldBeTrue("grouped-report-ready");
            arm.Posts.Count.ShouldBe(1, "grouped-posts");
            premature.ShouldBeFalse();
            var events = arm.Journal.Read(ct).Events;
            if (grouped)
            {
                var cleanup = events.Single(e => e.Phase == "cleanup");
                cleanup.DurationSeconds.ShouldBe(4);
                events.Single(e => e.Phase == "report").DurationSeconds.ShouldBe(1);
                events.Where(e => e.Phase == "hold").Max(e => e.EndedAt)!.Value.ShouldBeLessThanOrEqualTo(cleanup.StartedAt);
            }
            if (assigned) (await BuildObservationReplay.ReadAsync(arm.Run, ct)).Events.ShouldNotBeEmpty();
        }
    }

    [Test]
    public async Task PreservesVerdict(CancellationToken ct)
    {
        foreach (bool failed in new[] { true, false })
        {
            var repo = TempDir();
            byte[]? report = null, trx = null;
            foreach (var mode in new[] { "off", "append", "reject", "503", "token", "stall" })
            {
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var arm = new TaskPhaseFixture(repo, TaskKey, SessionKey)
                {
                    Fails = failed, Suppress = mode == "off", Token = mode == "token" ? null : "fixture",
                    Fault = mode == "append" ? TimingFault.BeforeSpool : TimingFault.None,
                    Send = async (_, _) =>
                    {
                        if (mode == "stall") await release.Task;
                        if (mode == "reject") throw new IOException("fixture");
                        return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
                    },
                };
                var running = arm.ExecuteAsync(false, ct);
                try
                {
                    if (mode == "stall")
                    {
                        (await Task.WhenAny(arm.Entered.Task, running).WaitAsync(ct)).ShouldBe(arm.Entered.Task);
                        var budget = arm.Clock.Events.Last(e => e.Action == "create").DueTime;
                        budget.TotalSeconds.ShouldBe(2, "wait-budget");
                        arm.Clock.Advance(budget);
                    }
                    (await running.WaitAsync(ct)).ShouldBe(failed ? 1 : 0, "failed-exit");
                    if (mode == "stall") arm.Publication.Completion.IsCompleted.ShouldBeFalse();
                }
                finally { release.TrySetResult(); await arm.Publication.Completion.WaitAsync(ct); }
                arm.Released.ShouldBe(1);
                arm.Driver.Calls.Count.ShouldBe(2);
                arm.Posts.Count.ShouldBe(mode is "off" or "append" or "token" ? 0 : 1);
                var bytes = File.ReadAllBytes(Path.Combine(arm.Run, "report.json"));
                bytes.ShouldBe(report ??= bytes);
                var current = File.ReadAllBytes(Path.Combine(arm.Run, "run.trx"));
                current.ShouldBe(trx ??= current);
                Directory.Move(Path.GetDirectoryName(arm.Run)!, Path.Combine(repo, mode));
            }
        }
    }

    [Test]
    public async Task PackSurvivesPublication(CancellationToken ct)
    {
        foreach (var grouped in new[] { true, false })
        foreach (var fault in new[] { TimingFault.BeforeSpool, TimingFault.AfterSpoolBeforeAppend,
                     TimingFault.AfterFlushBeforeAck, TimingFault.None })
        {
            var arm = new TaskPhaseFixture(TempDir(), TaskKey, SessionKey)
                { Observe = true, Fault = fault, BuildFault = fault };
            (await arm.ExecuteAsync(grouped, ct)).ShouldBe(0);
            var journal = CheckpointBuildObservation.JournalRoot(arm.Run);
            File.Exists(Path.Combine(journal, BuildObservationReplay.BatchFile)).ShouldBe(fault != TimingFault.None);
            if (fault == TimingFault.None)
                (await BuildObservationReplay.ReadAsync(arm.Run, ct)).Events.ShouldHaveSingleItem();
            var io = new CheckpointNativeIo();
            EvidenceContentPolicy.RequirePack(arm.Run, io, _ => null, ct);
            var authoritative = Directory.EnumerateFiles(arm.Run, "*", SearchOption.AllDirectories)
                .Sum(p => new FileInfo(p).Length);
            using (var pad = File.Create(Path.Combine(arm.Run, "padding.log")))
                pad.SetLength(1024 * 1024 - authoritative);
            EvidenceContentPolicy.RequirePack(arm.Run, io, key => key == EvidenceContentPolicy.PackLimitVariable ? "1" : null, ct);
            Directory.EnumerateFiles(arm.Run, "*", SearchOption.AllDirectories)
                .ShouldNotContain(p => p.StartsWith(journal));
            arm.Journal.Read(ct).Complete.ShouldBe(fault == TimingFault.None);
        }
    }

    [Test]
    public async Task FreeFormRow(CancellationToken ct)
    {
        var arm = new TaskPhaseFixture(TempDir(), TaskKey, SessionKey)
        {
            RowName = "private-canary",
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
        };
        (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
        var bytes = arm.Posts.Single();
        var run = TaskPhase.ReadJournal(bytes, false, ct).Single(e => e.Phase == "build").RunId;
        run.ShouldBe(TaskPhaseFixture.Stamp);
        var folder = Directory.GetDirectories(Path.Combine(Path.GetDirectoryName(arm.Run)!, "timing", TaskId)).Single();
        Path.GetFileName(folder).ShouldBe(run);
        File.ReadAllBytes(Path.Combine(folder, TaskPhaseJournal.Final)).ShouldBe(bytes);
        System.Text.Encoding.UTF8.GetString(bytes).ShouldNotContain("canary");
    }

    [Test]
    public async Task RecoversStaged(CancellationToken ct)
    {
        foreach (var fault in new[] { TimingFault.BeforeSpool, TimingFault.AfterSpoolBeforeAppend, TimingFault.AfterFlushBeforeAck })
        {
            var arm = new TaskPhaseFixture(TempDir(), TaskKey, SessionKey) { Fault = fault };
            (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
            var first = arm.Journal.Read(ct);
            first.Complete.ShouldBeFalse("terminal-complete");
            var second = arm.Journal.Read(ct);
            second.Events.ShouldBe(first.Events);
            var builds = second.Events.Where(p => p.Phase == "build").ToList();
            builds.Count.ShouldBe(fault == TimingFault.BeforeSpool ? 0 : 1);
            if (builds.Count > 0) builds.Sum(e => e.DurationSeconds).ShouldBe(5);
        }
    }

    [Test]
    public async Task BoundsJournal(CancellationToken ct)
    {
        TaskPhaseJournal.Fits(65536, 128).ShouldBeTrue();
        TaskPhaseJournal.Fits(65537, 1).ShouldBeFalse("byte-overflow");
        TaskPhaseJournal.Fits(100, 129).ShouldBeFalse("record-overflow");
        TaskPhaseJournal.RootBytes.ShouldBe(512 * 1024 * 1024);
        var arm = new TaskPhaseFixture(TempDir(), TaskKey, SessionKey);
        (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
        var sample = arm.Posts.Single();
        var split = Array.LastIndexOf(sample, (byte)10, sample.Length - 2) + 1;
        var terminal = sample[split..];
        byte[] Padded(int size) => [.. sample[..(split - 1)], .. Enumerable.Repeat((byte)32, size - sample.Length), 10];
        TaskPhaseJournal Empty() => new(Directory.CreateDirectory(Path.Combine(TempDir(), Stamp)).FullName, TaskKey, arm.Clock);
        var exact = Empty();
        await exact.WriteAsync(Padded(65536), terminal, ct);
        exact.Read(ct).Complete.ShouldBeTrue();
        await Should.ThrowAsync<TimingReadBoundException>(() => Empty().WriteAsync(Padded(65537), terminal, ct));
        var seed = arm.Journal.Read(ct).Events.Last();
        byte[] Lines(int count) => System.Text.Encoding.UTF8.GetBytes(string.Concat(
            Enumerable.Range(1, count).Select(n => JsonSerializer.Serialize(seed with
                { Phase = "scan", EventId = Guid.NewGuid(), Sequence = n }, TaskPhase.Json) + "\n")));
        var marker = JsonSerializer.SerializeToUtf8Bytes(seed with { Sequence = 128 }, TaskPhase.Json);
        var atCount = Empty();
        await atCount.WriteAsync(Lines(127), [.. marker, 10], ct);
        atCount.Read(ct).Events.Length.ShouldBe(128);
        var overCount = Lines(128);
        (overCount.Length + terminal.Length).ShouldBeLessThan(65536);
        await Should.ThrowAsync<TimingReadBoundException>(() => Empty().WriteAsync(overCount, terminal, ct));
        var run = Directory.CreateDirectory(Path.Combine(TempDir(), Stamp)).FullName;
        var many = TaskPhases.Start(arm.Clock, TaskId, SessionId, 1, "grouped", Stamp)!;
        for (var i = 0; i < 129; i++) many.Record("scan", many.Now());
        await many.PublishAsync(run, 0, null, new() { EnvironmentLookup = _ => null });
        var truncated = new TaskPhaseJournal(run, TaskKey, arm.Clock).Read(ct);
        truncated.Complete.ShouldBeTrue();
        truncated.Events.Length.ShouldBe(128);
        truncated.Events.Last().Outcome.ShouldBe("truncated");
        var clock = new ControlledTimeProvider();
        var root = TempDir();
        TaskPhaseJournal New(int n) => new(Directory.CreateDirectory(Path.Combine(root, n.ToString())).FullName, TaskKey, clock);
        for (var i = 1; i <= 16; i++) await New(i).WriteAsync([1], [2], ct);
        await Should.ThrowAsync<TimingReadBoundException>(() => New(17).WriteAsync([1], [2], ct));
        var managed = new TaskPhaseJournal(root, TaskKey, clock, rootBytes: 4);
        var active = new TaskPhaseJournal.Shard("active", TaskKey, 4, clock.GetUtcNow().UtcDateTime.AddDays(-20), false);
        managed.Victims([active], 1).Count.ShouldBe(0, "active-victims");
        var recent = active with { Size = 1, Finalized = true, LastWrite = clock.GetUtcNow().UtcDateTime.AddDays(-13.5) };
        managed.Victims([recent], 1).ShouldBeEmpty("kept-before-14d");
        var oldest = recent with { LastWrite = recent.LastWrite.AddDays(-1) };
        managed.Victims([recent, oldest], 3).ShouldBe([oldest]);
    }

    [Test]
    public async Task SharedJournalQuota(CancellationToken ct)
    {
        var repo = TempDir();
        var arm = new TaskPhaseFixture(repo, TaskKey, SessionKey) { Observe = true };
        (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
        (await BuildObservationReplay.ReadAsync(arm.Run, ct)).Events.ShouldNotBeEmpty();
        var root = Path.GetDirectoryName(arm.Run)!;
        TaskPhaseJournal New(int n) => new(Directory.CreateDirectory(Path.Combine(root, n.ToString())).FullName,
            TaskKey, arm.Clock);
        for (var n = 0; n < 14; n++) await New(n).WriteAsync([1], [2], ct);
        await Should.ThrowAsync<TimingReadBoundException>(() => New(14).WriteAsync([1], [2], ct));
        arm.Journal.Read(ct).Complete.ShouldBeTrue();
    }

    [Test]
    public async Task OwnsOnlyTiming(CancellationToken ct)
    {
        var root = TempDir();
        var run = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(TempDir(), "sibling")).FullName;
        var link = Path.Combine(root, "timing");
        var clock = new ControlledTimeProvider();
        var journal = new TaskPhaseJournal(run, TaskKey, clock);
        Directory.CreateSymbolicLink(link, sibling);
        try
        {
            TaskPhaseJournal.Admitted(link).ShouldBeFalse("link-admitted");
            await Should.ThrowAsync<TimingRootException>(() => journal.WriteAsync([1], [2], ct));
            Directory.GetFileSystemEntries(sibling).ShouldBeEmpty();
        }
        finally { Directory.Delete(link); }
        await journal.WriteAsync([1], [2], ct);
        var canaries = new[] { "report.json", "receipt.json", "source.cs" }.Select(n => Path.Combine(run, n)).ToArray();
        foreach (var file in canaries) File.WriteAllText(file, "canary");
        clock.AdvanceTo(DateTimeOffset.UtcNow.AddDays(15));
        var victims = journal.Victims(TaskPhaseJournal.Inventory(root, ct), 0);
        victims.Select(v => v.Path).Intersect(canaries).ShouldBeEmpty("receipt-candidate");
        victims.Count.ShouldBe(1);
        var next = Directory.CreateDirectory(Path.Combine(root, "next")).FullName;
        await new TaskPhaseJournal(next, TaskKey, clock).WriteAsync([3], [4], ct);
        File.Exists(victims.Single().Path).ShouldBeFalse();
        foreach (var file in canaries) File.ReadAllText(file).ShouldBe("canary");
    }

    [Test]
    public async Task TypedOnly(CancellationToken ct)
    {
        var repo = Directory.CreateDirectory(Path.Combine(TempDir(), "path-canary")).FullName;
        var arm = new TaskPhaseFixture(repo, TaskKey, SessionKey)
        {
            Token = "environment-canary", Send = (_, _) => throw new IOException("exception-canary"),
        };
        (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
        arm.Posts.Count.ShouldBe(1);
        var text = System.Text.Encoding.UTF8.GetString(arm.Posts[0]);
        text.ShouldNotContain("canary");
        text.ShouldBe(File.ReadAllText(Path.Combine(Path.GetDirectoryName(arm.Run)!, "timing", TaskId, Path.GetFileName(arm.Run), TaskPhaseJournal.Final)));
        var diagnostic = arm.Console.ToString().Split('\n').Single(l => l.StartsWith("TASK TIMING"));
        diagnostic.ShouldNotContain("canary");
        arm.Journal.Read(ct).Events.ShouldAllBe(p => p.ValidCheckpoint());
    }

    private sealed class SlotTrace : IBuildSlotClient
    {
        public List<string> Events { get; } = [];

        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SlotSession("enabled", 4));

        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            Events.Add("grant " + LeaseId);
            return Task.FromResult(new SlotLease
            {
                State = "granted", LeaseId = LeaseId, MaxCpuCount = session.MaxCpuCount,
                ReleaseAsync = _ =>
                {
                    Events.Add("release " + LeaseId);
                    return Task.CompletedTask;
                },
            });
        }
    }
}
