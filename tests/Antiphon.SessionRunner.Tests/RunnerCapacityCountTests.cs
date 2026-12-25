using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0653: capacity counts live or occupied sessions. An exited record re-adopted from a
/// dead pty-host manifest must not fill the seat, and a later release must drop that record
/// so the next start does not adopt it again.
/// </summary>
[Category("Unit")]
public class RunnerCapacityCountTests
{
    [Test]
    public async Task C2584_Generation_kill_cannot_acknowledge_a_child_that_outlives_the_exit_wait()
    {
        var requests = 0;
        var child = new StubChild { Kill = _ => { requests++; return Task.FromResult(true); } };
        var (runtime, root, sessionId, manifest) = LiveSeat(child);
        try
        {
            var generation = SessionGeneration.Normalize(DateTime.UtcNow);
            runtime.SessionForTests(sessionId).BindDialogChildForTest(child, generation, "ready");
            var result = await runtime.KillGenerationAsync(sessionId, generation, TimeSpan.Zero, default);

            requests.ShouldBe(1);
            runtime.List().Single().Status.ShouldBe("Running");
            File.Exists(manifest).ShouldBeTrue();
            result.AcceptedStartedAt.ShouldBe(generation);
            result.Killed.ShouldBeFalse();
            result.Outcome.ShouldBe("exit-unconfirmed");
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Test]
    public async Task Dead_host_adoption_does_not_occupy_a_slot_and_release_forgets_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-c653-cap-" + Guid.NewGuid().ToString("N"));
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 0.02 };
        var sessionId = Guid.NewGuid();
        Directory.CreateDirectory(settings.PtyHostManifestDir);
        new PtyHostManifest
        {
            SessionId = sessionId,
            PipeName = "dead-host",
            HostPid = 1,
            HostStartTimeUtc = DateTime.UtcNow.AddHours(-1),
            ExitReason = "ProcessVanished",
            ExitedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            CreatedAtUtc = DateTime.UtcNow.AddHours(-2),
        }.SaveAtomic(PtyHostManifest.PathFor(settings.PtyHostManifestDir, sessionId));

        var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        try
        {
            await runtime.AdoptOrphanedHostsAsync(new DeadProbe(), CancellationToken.None);
            runtime.List().ShouldContain(s => s.SessionId == sessionId && s.Status == "Exited");
            var adapter = new PhoneHomeRuntimeAdapter(
                runtime, new RunnerBuildDto("test", null, DateTime.UtcNow, DateTime.UtcNow));
            adapter.OwnedSessionCount.ShouldBe(0, "an exited adoption must not count toward phone-home capacity");

            var probe = new AdmitProbe(adapter);
            var dispatcher = new PhoneHomeCommandDispatcher(
                probe,
                new PhoneHomeSettings
                {
                    Enabled = true,
                    AllowedCwd = "/work",
                    Capacity = 1,
                    CapacityStatePath = Path.Combine(root, "capacity"),
                    ClaudeAuthProbeEnabled = false,
                    GrokAuthProbeEnabled = false,
                });
            var admitted = await dispatcher.DispatchAsync(
                new PhoneHomeFrame(
                    PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.Launch,
                    System.Text.Json.JsonSerializer.SerializeToElement(
                        new RunnerLaunchRequest(Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24),
                        PhoneHomeFraming.Json)),
                CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result);
            admitted.ErrorCode.ShouldBeNull();
            probe.Started.ShouldBeTrue("the capacity gate runs before StartAsync and must admit");
            adapter.OwnedSessionCount.ShouldBe(0, "the exited record still must not reserve a seat");

            var manifest = PtyHostManifest.PathFor(settings.PtyHostManifestDir, sessionId);
            new PtyHostManifest
            {
                SessionId = sessionId,
                PipeName = "dead-host",
                HostPid = 1,
                HostStartTimeUtc = DateTime.UtcNow.AddHours(-1),
                ExitReason = "ProcessVanished",
                ExitedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow.AddHours(-2),
            }.SaveAtomic(manifest);
            var released = await runtime.ReleaseSlotAsync(sessionId, "operator evict", TimeSpan.FromSeconds(1), CancellationToken.None);
            released.SessionId.ShouldBe(sessionId);
            runtime.List().ShouldNotContain(s => s.SessionId == sessionId);
            File.Exists(manifest).ShouldBeFalse();
            File.ReadAllText(Path.Combine(root, "slot-releases.jsonl")).ShouldContain(sessionId.ToString("D"));

            var again = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
            try
            {
                await again.AdoptOrphanedHostsAsync(new DeadProbe(), CancellationToken.None);
                again.List().ShouldNotContain(s => s.SessionId == sessionId);
            }
            finally
            {
                await again.DisposeAsync();
            }
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Test]
    public async Task Release_keeps_custody_when_kill_throws()
    {
        var (runtime, root, sessionId, manifest) = LiveSeat(new StubChild
        {
            Kill = _ => throw new IOException("kill failed"),
        });
        try
        {
            var failed = await Should.ThrowAsync<InvalidOperationException>(() =>
                runtime.ReleaseSlotAsync(sessionId, "operator evict", TimeSpan.FromSeconds(1), CancellationToken.None));
            failed.Message.ShouldContain("custody was retained");
            runtime.List().ShouldContain(session => session.SessionId == sessionId && session.Status != "Exited");
            File.Exists(manifest).ShouldBeTrue();
            File.Exists(Path.Combine(root, "slot-releases.jsonl")).ShouldBeFalse();
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Test]
    public async Task Release_keeps_custody_when_kill_times_out()
    {
        var (runtime, root, sessionId, manifest) = LiveSeat(new StubChild
        {
            Kill = _ => Task.FromResult(false),
        });
        try
        {
            var failed = await Should.ThrowAsync<InvalidOperationException>(() =>
                runtime.ReleaseSlotAsync(sessionId, "operator evict", TimeSpan.Zero, CancellationToken.None));
            failed.Message.ShouldContain("custody was retained");
            runtime.List().ShouldContain(session => session.SessionId == sessionId && session.Status != "Exited");
            File.Exists(manifest).ShouldBeTrue();
        }
        finally
        {
            await runtime.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static (SessionRunnerRuntime Runtime, string Root, Guid SessionId, string Manifest) LiveSeat(StubChild child)
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-c653-rel-" + Guid.NewGuid().ToString("N"));
        var settings = new SessionRunnerSettings { SessionLogPath = root, PtyHostLingerHours = 0.02 };
        var sessionId = Guid.NewGuid();
        Directory.CreateDirectory(settings.PtyHostManifestDir);
        var manifest = PtyHostManifest.PathFor(settings.PtyHostManifestDir, sessionId);
        new PtyHostManifest
        {
            SessionId = sessionId,
            PipeName = "live-host",
            HostPid = 1,
            HostStartTimeUtc = DateTime.UtcNow,
            CreatedAtUtc = DateTime.UtcNow,
        }.SaveAtomic(manifest);
        var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var session = new SessionRunnerRuntime.RunnerSession(
            sessionId, settings, new SessionRunnerEventHub(), NullLogger<SessionRunnerRuntime>.Instance);
        session.BindChildForTest(child);
        runtime.Track(session);
        return (runtime, root, sessionId, manifest);
    }

    private sealed class StubChild : ISessionChild
    {
        public Func<CancellationToken, Task<bool>>? Kill { get; init; }
        public Task<ChildStarted> LaunchAsync(RunnerLaunchRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task WriteAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(CancellationToken ct) => Kill?.Invoke(ct) ?? Task.FromResult(false);
        public Task<ChildScreen?> ReadScreenAsync(CancellationToken ct) => Task.FromResult<ChildScreen?>(null);
        public event Action<ChildExit>? Exited { add { } remove { } }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AdmitProbe(PhoneHomeRuntimeAdapter adapter) : IPhoneHomeRuntimeSurface
    {
        public bool Started { get; private set; }
        public int OwnedSessionCount => adapter.OwnedSessionCount;
        public RunnerCapabilitiesDto Capabilities() => adapter.Capabilities();
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => adapter.List();
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => adapter.GetAsync(sessionId, ct);
        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct)
        {
            Started = true;
            return Task.FromResult(new RunnerSessionDto(request.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0));
        }
        public RunnerBufferDto GetBuffer(Guid sessionId) => new(sessionId, "", 0);
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(new RunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => new(sessionId, [], 0);
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
            Task.FromResult(new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Written, null, null));
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
    }

    private sealed class DeadProbe : IProcessLivenessProbe
    {
        public bool IsAlive(int pid, DateTime startedAt) => false;
        public string? TryGetProcessName(int pid) => "Antiphon.PtyHost";
        public DateTime? TryGetStartTimeUtc(int pid) => DateTime.UtcNow.AddHours(-1);
    }
}
