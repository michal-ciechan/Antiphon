using System.Net;
using System.Net.Http.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

// Both assemblies use the same task-bound invocation. No ambient API, Git repository or process.
internal sealed class TaskPhaseFixture(string repo, Guid task, Guid session) : IBuildSlotClient
{
    internal const string Stamp = "20261223-000000-efab";
    internal readonly ControlledTimeProvider Clock = new(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero));
    internal readonly FakeDriver Driver = new();
    internal readonly StringWriter Console = new();
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Assignment { get; init; }
    internal Guid? LaunchTask { get; init; }
    internal string? Token { get; init; } = "fixture";
    internal TimingFault Fault { get; init; }
    internal TimingFault BuildFault { get; init; }
    internal string RowName { get; init; } = "CP-1";
    internal DriverResult? BuildResult { get; init; }
    internal bool Observe { get; init; }
    internal bool Fails { get; init; }
    internal bool Suppress { get; init; }
    internal bool Assigned { get; init; }
    internal string Run { get; private set; } = "";
    internal int Released { get; private set; }
    internal int Grants { get; private set; }
    internal readonly BuildObservationPublication Publication = new();
    internal TaskPhaseJournal Journal => new(Run, task, Clock);
    internal Action? BeforeRelease { get; init; }
    internal Action<string>? Boundary { get; init; }
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool ReleasedAtSend { get; private set; }
    internal bool ReadyAtSend { get; private set; }
    internal List<byte[]> Posts { get; } = [];
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Send { get; init; } =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    public Task<SlotSession> ProbeAsync(CancellationToken ct) => Task.FromResult(new SlotSession("enabled", 4));
    public Task<SlotLease> AcquireAsync(SlotSession slot, string label, CancellationToken ct)
    {
        Grants++;
        Clock.Advance(TimeSpan.FromSeconds(2));
        return Task.FromResult(new SlotLease
        {
            LeaseId = Guid.NewGuid().ToString(), State = "granted", MaxCpuCount = 4, WaitedSeconds = 2,
            ReleaseAsync = _ => { BeforeRelease?.Invoke(); Released++; return Task.CompletedTask; },
        });
    }

    internal async Task<int> ExecuteAsync(bool grouped, CancellationToken ct, IDriver? driver = null)
    {
        var root = Path.Combine(repo, Assigned ? "assigned" : ".antiphon/checkpoints");
        Run = Path.Combine(root, grouped ? Stamp : RowName + "-" + Stamp);
        var project = Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(project.FullName, "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        var source = CheckpointFixtures.CleanSource() with { ObservedAtUtc = Clock.GetUtcNow() };
        Driver.When(CheckpointFixtures.IsBuild, (_, _) =>
        {
            Clock.Advance(TimeSpan.FromSeconds(5));
            return Task.FromResult(BuildResult ?? new DriverResult(0, "console-canary", ""));
        });
        Driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Sample.Tests.Pass(parameter-canary)", Fails ? "Failed" : "Passed"));
            Clock.Advance(TimeSpan.FromSeconds(8));
            return Task.FromResult(new DriverResult(Fails ? 1 : 0, "", ""));
        });
        using var handler = new Handler(async (message, token) =>
        {
            if (Assignment != null && message.Method == HttpMethod.Get) return await Assignment(message, token);
            if (message.RequestUri!.AbsolutePath.EndsWith("/current-assignment"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { taskId = task, attempt = 1, state = "Working" }),
                };
            if (message.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        summary = new { id = task, status = "Working", agentSessionId = session, attempt = 1 },
                        session = new { sessionId = session, status = "Running" },
                    }),
                };
            if (Posts.Count == 0)
            {
                ReleasedAtSend = Released == Grants && Grants > 0;
                ReadyAtSend = File.ReadAllText(Path.Combine(Run, "report.json")).Contains(grouped ? "CP-1" : RowName)
                    && File.Exists(Path.Combine(Run, "report.md")) && Journal.Read(token).Complete;
            }
            Posts.Add(await message.Content!.ReadAsByteArrayAsync(token));
            Entered.TrySetResult();
            return await Send(message, token);
        });
        var runtime = new CheckpointApp.Runtime
        {
            RepoRoot = repo, Driver = driver ?? Driver, Slots = this, SourceCapture = _ => source,
            EnvironmentLookup = key => key switch
            {
                "ANTIPHON_TASK_ID" when !Suppress => (LaunchTask ?? task).ToString(),
                "ANTIPHON_SESSION_ID" when !Suppress => session.ToString(),
                "ANTIPHON_API" => "http://url-canary.test",
                "ANTIPHON_TASK_TOKEN" => Token,
                _ => null,
            },
            OwnerHandler = handler, PhaseFault = Fault, PhasePublication = Publication,
            BuildObservationJournal = path =>
            {
                var journal = TimingJournal.Open(path, CheckpointBuildObservation.ByteLimit);
                journal.Fault = BuildFault;
                return journal;
            },
            TimeProvider = Clock, Output = Console, CancellationToken = ct,
            CleanupContext = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), Clock),
            RowStamp = () => Stamp, RunStamp = () => Stamp, HostSnapshotText = "fixture", GitSnapshotText = "fixture",
            ReportHost = new ReportHost { Os = "fixture", Cores = 4, MemAvailableMb = 65536, LoadAvg = "fixture" },
            PhaseBoundary = name =>
            {
                Boundary?.Invoke(name);
                if (name == "output-cleanup") Clock.Advance(TimeSpan.FromSeconds(4));
                if (name == "report-publication") Clock.Advance(TimeSpan.FromSeconds(1));
            },
        };
        if (!grouped)
        {
            string[] args = ["row", "--name", RowName, "--project", "sample", "--output-path", "bin-argument-canary/",
                "--filter", "/*/*/Tests/Pass", "--min-executed", "1"];
            if (Assigned) args = [..args, "--results-root", root];
            if (Observe) args = [..args, "--observe-builds"];
            return await Antiphon.Checkpoints.Program.MainAsync(args, runtimeFactory: _ => runtime);
        }

        const string build = "bin-argument-canary";
        var manifest = new CheckpointManifest
        {
            ResultsRoot = root, Builds = [new BuildSpec { Id = build, Project = "sample", OutputPath = build + "/" }],
            Checkpoints = [.. new[] { "CP-1", "CP-2" }.Select(id => new CheckpointSpec
                { Id = id, After = ["S1a"], Build = build, Filter = "/*/*/Tests/Pass", MinExecuted = 1 })],
        };
        Run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = source.Commit!, Branch = "fixture", ObserveBuilds = Observe, Serial = true,
            OwnerTaskId = task.ToString(), OwnerSessionId = session.ToString(), OwnerAttempt = 1,
        }, repo, runtime);
        var exit = await CheckpointApp.ExecuteAsync(Run, ct, runtime);
        await runtime.BuildObservationPublication.FlushOnExitAsync();
        return exit;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
