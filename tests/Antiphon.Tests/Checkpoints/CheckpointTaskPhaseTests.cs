using System.Text.Json;
using Antiphon.Checkpoints;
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
        var runtime = new CheckpointApp.Runtime
        {
            RepoRoot = repo, RowStamp = () => Stamp, SourceCapture = _ => source,
            TimeProvider = clock, Slots = slots, Driver = driver, Output = output, CancellationToken = cancellation,
            EnvironmentLookup = name => name switch
            {
                "ANTIPHON_TASK_ID" => TaskId,
                "ANTIPHON_SESSION_ID" => SessionId,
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
        var timing = Path.Combine(run, "timing", TaskId);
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
