using System.Diagnostics;
using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Hosting;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
public class PhoneHomeCommandDispatcherTests
{
    [Test]
    public async Task SetCapacity_persists_and_bounds_the_next_launch()
    {
        var path = Path.Combine(Path.GetTempPath(), "c654-capacity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runtime = new RecordingRuntime { Owned = 2 };
            var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
            {
                Enabled = true, AllowedCwd = "/work", Capacity = 3, CapacityStatePath = path,
            });
            var changed = await dispatcher.DispatchAsync(SetCapacity(2), CancellationToken.None);
            changed.Kind.ShouldBe(PhoneHomeFrameKind.Result);
            changed.Payload!.Value.Deserialize<PhoneHomeSetCapacityResponse>(PhoneHomeFraming.Json)!.Persisted.ShouldBeTrue();
            File.ReadAllText(path).Trim().ShouldBe("2");
            var refused = await dispatcher.DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
            runtime.Owned.ShouldBe(2);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Test]
    public async Task SetCapacity_below_one_is_refused_and_keeps_the_old_value()
    {
        var path = Path.Combine(Path.GetTempPath(), "c654-capacity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dispatcher = new PhoneHomeCommandDispatcher(new RecordingRuntime(), new PhoneHomeSettings
            {
                Enabled = true, AllowedCwd = "/work", Capacity = 2, CapacityStatePath = path,
            });
            var refused = await dispatcher.DispatchAsync(SetCapacity(0), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
            File.Exists(path).ShouldBeFalse();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    private static PhoneHomeFrame SetCapacity(int capacity) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.SetCapacity,
            JsonSerializer.SerializeToElement(new PhoneHomeSetCapacityRequest(capacity, "operator test"), PhoneHomeFraming.Json));

    [Test]
    public async Task Retire_refuses_while_sessions_are_owned_unless_forced()
    {
        var runtime = new RecordingRuntime { Owned = 1 };
        var dispatcher = Dispatcher(runtime);
        var refused = await dispatcher.DispatchAsync(Retire(false), CancellationToken.None);
        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RunnerBusy);
        refused.ErrorDetail.ShouldContain("1");
        runtime.KillAllCalls.ShouldBe(0);

        var forced = await dispatcher.DispatchAsync(Retire(true), CancellationToken.None);
        forced.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        forced.Payload!.Value.Deserialize<RunnerRetireResult>(PhoneHomeFraming.Json)!.KilledSessions.ShouldBe(1);
        runtime.KillAllCalls.ShouldBe(1);
    }

    [Test]
    public async Task Retire_reply_is_written_before_the_host_stops()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 27, 0, 0, 0, TimeSpan.Zero));
        var lifetime = new RecordingLifetime(clock);
        var dispatcher = new PhoneHomeCommandDispatcher(new RecordingRuntime(), new PhoneHomeSettings { CapacityStatePath = TestCapacityPath() },
            lifetime: lifetime, time: clock);
        var reply = await dispatcher.DispatchAsync(Retire(false), CancellationToken.None);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var writtenAt = clock.GetUtcNow();
        dispatcher.NotifyRetireReplyWritten();
        clock.Advance(TimeSpan.FromMilliseconds(249));
        lifetime.StopCount.ShouldBe(0);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.Yield();
        lifetime.StopCount.ShouldBe(1);
        lifetime.StoppedAt.ShouldBeGreaterThanOrEqualTo(writtenAt);
    }

    private static PhoneHomeFrame Retire(bool force) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.Retire,
            JsonSerializer.SerializeToElement(new RunnerRetireRequest(force, "upgrade"), PhoneHomeFraming.Json));

    private sealed class RecordingLifetime(TimeProvider clock) : IHostApplicationLifetime
    {
        public int StopCount { get; private set; }
        public DateTimeOffset StoppedAt { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { StopCount++; StoppedAt = clock.GetUtcNow(); }
    }
    [Test]
    public async Task Unsupported_operation_or_launch_never_enters_runtime()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        });

        var herdr = await dispatcher.DispatchAsync(Launch(new RunnerLaunchRequest(
            Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24, Backend: SessionBackends.Herdr)), CancellationToken.None);
        herdr.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        runtime.Mutations.ShouldBeEmpty();
        var runtimeMutations = runtime.Mutations;

        var unknown = await dispatcher.DispatchAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), (PhoneHomeOperation)999), CancellationToken.None);
        unknown.Kind.ShouldBe(PhoneHomeFrameKind.Error);

        var custody = await dispatcher.DispatchAsync(Launch(new RunnerLaunchRequest(
            Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24,
            VerificationBinding: new VerificationExecutionBinding(
                Guid.NewGuid(),
                new VerificationSourceIdentity(Guid.NewGuid(), Guid.NewGuid(), "deadbeef"),
                new VerificationSessionGeneration(Guid.NewGuid(), DateTime.UtcNow),
                new VerificationCreationCoordinates("r", "g", "w", "wg", "main", Guid.NewGuid()),
                VerificationCustodyBackends.WindowsJob, Guid.NewGuid()))), CancellationToken.None);
        custody.Kind.ShouldBe(PhoneHomeFrameKind.Error);

        var wrongCwd = await dispatcher.DispatchAsync(Launch(new RunnerLaunchRequest(
            Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "C:\\Windows", 80, 24)), CancellationToken.None);
        wrongCwd.Kind.ShouldBe(PhoneHomeFrameKind.Error);

        var emptyExe = await dispatcher.DispatchAsync(Launch(new RunnerLaunchRequest(
            Guid.NewGuid(), "", [], new Dictionary<string, string>(), "/work", 80, 24)), CancellationToken.None);
        emptyExe.Kind.ShouldBe(PhoneHomeFrameKind.Error);

        runtimeMutations.ShouldBeEmpty();
        runtime.Capabilities().VerificationCustodyBackend.ShouldBeNull();
    }

    [Test]
    public async Task C2924_An_independent_launch_finishes_while_a_start_owns_its_session_and_folder()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeStart = () =>
        {
            runtime.BeforeStart = null;
            entered.SetResult();
            return finish.Task;
        };
        var first = WithGeneration(Request("codex", "/work/worktrees/one")) with { RequiredPlatform = RunnerPlatformWire.Linux };
        var slow = dispatcher.DispatchAsync(Launch(first) with { Operation = PhoneHomeOperation.LaunchPlatformConstrained }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = dispatcher.DispatchAsync(Launch(first with { Cwd = "/work/worktrees/other" }), default);
        var sameFolder = dispatcher.DispatchAsync(Launch(Request("claude", first.Cwd)), default);
        var independent = dispatcher.DispatchAsync(Launch(Request("grok", "/work/worktrees/two")), default);
        try
        {
            await Task.WhenAny(independent, Task.Delay(TimeSpan.FromSeconds(5)));
            independent.IsCompletedSuccessfully.ShouldBeTrue("a different session and worktree must be able to start");
            (await independent).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            duplicate.IsCompleted.ShouldBeFalse("a resend must wait for the original session even at a different path");
            sameFolder.IsCompleted.ShouldBeFalse("the first launch still owns the folder");
            runtime.StartCalls.ShouldBe(2);
        }
        finally
        {
            finish.TrySetResult();
            await Task.WhenAll(slow, duplicate, sameFolder, independent).WaitAsync(TimeSpan.FromSeconds(5));
        }
        (await duplicate).Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)
            .ShouldBe((await slow).Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json));
        (await sameFolder).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.StartCalls.ShouldBe(3);
    }

    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    [Arguments("mirror")]
    [Arguments("slot-mirror")]
    [Arguments("workspace-release")]
    public async Task C2924_Only_a_conflicting_start_holds_up_the_command(string command)
    {
        var root = Directory.CreateTempSubdirectory("c2924-");
        try
        {
            var runtime = new RecordingRuntime();
            var slots = command is "slot-mirror" or "workspace-release";
            var owner = Guid.NewGuid();
            var other = Guid.NewGuid();
            var cwd = Path.Combine(root.FullName, "worktrees", slots ? "ws-01-d2" : "task-deadbeef");
            if (slots)
            {
                using var ledger = RunnerWorkspaceSlotLedger.ForWorkspace(root.FullName);
                ledger.Write(new() { Slots = [new()
                {
                    Id = "ws-01", Path = cwd, DirectoryGeneration = 2, LeaseGeneration = 1,
                    State = WorkspaceSlotStates.Leased, TaskId = owner,
                }] });
            }
            var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
            {
                Enabled = true, AllowedCwd = root.FullName, CapacityStatePath = Path.Combine(root.FullName, "capacity"),
                WorkspaceSlots = new() { Enabled = slots },
            });
            var start = WithGeneration(Request("grok", cwd));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.BeforeStart = () => { entered.SetResult(); return finish.Task; };
            var slow = dispatcher.DispatchAsync(Launch(start), default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var independent = dispatcher.DispatchAsync(Command(false), default);
            var same = dispatcher.DispatchAsync(Command(true), default);
            try
            {
                await Task.WhenAny(independent, Task.Delay(TimeSpan.FromSeconds(5)));
                independent.IsCompletedSuccessfully.ShouldBeTrue($"{command} waited for a different start");
                same.IsCompleted.ShouldBeFalse($"{command} overtook its own start");
            }
            finally
            {
                finish.SetResult();
                await Task.WhenAll(slow, independent, same).WaitAsync(TimeSpan.FromSeconds(5));
            }
            // Use admission refusals to observe workspace commands without running Git or resetting a directory.
            if (command == "workspace-release")
            {
                (await independent).ErrorDetail.ShouldBe(WorkspaceSlotCodes.UnknownSlot);
                (await same).ErrorDetail.ShouldBe(WorkspaceSlotCodes.GenerationMismatch);
            }
            else if (command is "mirror" or "slot-mirror")
            {
                (await independent).ErrorDetail.ShouldBe((await same).ErrorDetail);
                (await same).ErrorDetail.ShouldBe(slots ? "runner_store_mismatch" : "Mirror sha must be 40 lowercase hex characters.");
            }
            else
            {
                (await independent).Kind.ShouldBe(PhoneHomeFrameKind.Result);
                (await same).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            }

            PhoneHomeFrame Command(bool matches)
            {
                var task = matches ? owner : other;
                if (command == "workspace-release")
                    return new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceSlotRelease,
                        JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotReleaseRequest(
                            matches ? "ws-01" : "ws-02", 2, task), PhoneHomeFraming.Json));
                if (command is "mirror" or "slot-mirror")
                    return new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
                        JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorRequest("main", "bad-sha",
                            matches ? "task-deadbeef" : "task-12345678",
                            Binding: slots ? new(task, 1, Guid.NewGuid(), "other-runner") : null,
                            Slot: slots), PhoneHomeFraming.Json));
                return Stop(command, matches ? start : start with { SessionId = Guid.NewGuid() });
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task C2924_A_registered_start_counts_once_and_reports_slow_preparation_outside_the_lock()
    {
        var root = Directory.CreateTempSubdirectory("c2924-");
        var clock = new FakeTimeProvider();
        var logs = new List<string>();
        try
        {
            await using var runtime = new SessionRunnerRuntime(
                Microsoft.Extensions.Options.Options.Create(new SessionRunnerSettings { SessionLogPath = root.FullName, CpuWatchdogEnabled = false }),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionRunnerRuntime>.Instance);
            var dispatcher = new PhoneHomeCommandDispatcher(new PhoneHomeRuntimeAdapter(runtime, RunnerBuildIdentity.Resolve()),
                new PhoneHomeSettings { AllowedCwd = "/work", Capacity = 2, CapacityStatePath = TestCapacityPath() },
                logger: new ListLogger<PhoneHomeCommandDispatcher>(logs), time: clock);
            var first = WithGeneration(Request("/bin/sh", "/work/worktrees/one"));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The real runtime has inserted a Starting row. Stop before any process can be created.
            runtime.CreationEffectForTest = async (id, _) =>
            {
                if (id == first.SessionId)
                {
                    entered.TrySetResult();
                    await finish.Task;
                }
                throw new InvalidOperationException("before spawn");
            };
            var slow = dispatcher.DispatchAsync(Launch(first), default);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var other = dispatcher.DispatchAsync(Launch(Request("/bin/sh", "/work/worktrees/two")), default);
            try
            {
                await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5)));
                other.IsCompletedSuccessfully.ShouldBeTrue("one of the two seats is still free");
                (await other).ErrorDetail.ShouldBe("before spawn");
                clock.Advance(TimeSpan.FromSeconds(6));
            }
            finally
            {
                finish.TrySetResult();
                await Task.WhenAll(slow, other).WaitAsync(TimeSpan.FromSeconds(5));
            }
            (await slow).ErrorDetail.ShouldBe("before spawn");
            var timing = logs.Single(line => line.Contains("Runner launch timing"));
            timing.ShouldContain("holdMs=0");
            timing.ShouldContain("startMs=6000");
            timing.ShouldContain("prepareHostMs=6000");
            runtime.List().ShouldBeEmpty();
            (await dispatcher.DispatchAsync(Launch(first), default)).ErrorDetail.ShouldBe("before spawn",
                "a failed pre-process launch must withdraw its generation");
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task C2924_A_failed_start_returns_its_reserved_seat_to_a_waiting_launch()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeStart = async () =>
        {
            runtime.BeforeStart = null;
            entered.SetResult();
            await finish.Task;
            throw new InvalidOperationException("failed start");
        };
        var first = dispatcher.DispatchAsync(Launch(Request("codex", "/work/worktrees/one")), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waiting = dispatcher.DispatchAsync(Launch(Request("grok", "/work/worktrees/two")), default);
        try
        {
            await Task.WhenAny(waiting, Task.Delay(500));
            runtime.StartCalls.ShouldBe(1, "the starting launch holds the only seat");
        }
        finally
        {
            finish.SetResult();
            await Task.WhenAll(first, waiting).WaitAsync(TimeSpan.FromSeconds(5));
        }
        (await first).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        (await waiting).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.Owned.ShouldBe(1);
    }

    [Test]
    [Arguments(5000, false)]
    [Arguments(5001, true)]
    public async Task C2924_Only_a_slow_hold_logs_steps_even_on_refusal(int elapsed, bool slow)
    {
        var clock = new FakeTimeProvider();
        var logs = new List<string>();
        var runtime = new RecordingRuntime
        {
            BeforeAcceptance = () =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(elapsed));
                throw new InvalidOperationException("model refused");
            },
        };
        var dispatcher = new PhoneHomeCommandDispatcher(runtime,
            new PhoneHomeSettings { AllowedCwd = "/work", CapacityStatePath = TestCapacityPath() },
            logger: new ListLogger<PhoneHomeCommandDispatcher>(logs), time: clock);
        var request = Launch(Request("codex", "/work/worktrees/private-folder") with
        {
            RequiredPlatform = RunnerPlatformWire.Linux, Args = ["private-argument"],
        }) with { Operation = PhoneHomeOperation.LaunchPlatformConstrained };
        (await dispatcher.DispatchAsync(request, default)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        var lines = logs.Where(line => line.Contains("Runner launch timing")).ToArray();
        lines.Length.ShouldBe(slow ? 1 : 0);
        if (!slow) return;
        var line = lines.Single();
        line.ShouldContain(request.RequestId.ToString());
        line.ShouldContain("holdMs=5001");
        line.ShouldContain("modelMs=5001");
        line.ShouldContain("workspaceMs=0");
        line.ShouldNotContain("private-");
    }

    [Test]
    public async Task Capacity_counts_adopted_and_concurrent_launches()
    {
        var runtime = new RecordingRuntime { Owned = 1 };
        var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        });
        var result = await dispatcher.DispatchAsync(Launch(new RunnerLaunchRequest(
            Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24)), CancellationToken.None);
        result.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        result.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
        var maxOwnedSessions = runtime.OwnedSessionCount;
        maxOwnedSessions.ShouldBe(1);
    }

    [Test]
    public async Task Concurrent_launches_at_capacity_admit_exactly_capacity()
    {
        const int capacity = 2;
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity, new GateProbe(capacity + 1));
        var launches = Enumerable.Range(0, capacity + 1)
            .Select(_ => dispatcher.DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None))
            .ToArray();
        var results = await Task.WhenAll(launches);
        results.Count(frame => frame.Kind == PhoneHomeFrameKind.Result).ShouldBe(capacity);
        results.Count(frame => frame.Kind == PhoneHomeFrameKind.Error
            && frame.ErrorCode == PhoneHomeProblemTypes.Capacity).ShouldBe(1);
        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(capacity);
        runtime.Owned.ShouldBe(capacity);
    }

    // --- CARD-0604 D-2/D-15: the runner's own admission of the widened shapes. ---

    [Test]
    public async Task Raw_exe_outside_allow_list_is_refused()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var exe in new[] { "/bin/sh", "/bin/bash", "/usr/local/bin/pwsh", "grok" })
        {
            var admitted = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, exe + " is image-owned and must be admitted");
        }

        // A host path that merely ends in an allow-listed name is not the image's own executable,
        // and neither is anything else the server might name.
        foreach (var exe in new[] { "/usr/bin/sh", "/opt/evil/bash", "/bin/sh ", "sh", "/usr/local/bin/node" })
        {
            var refused = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, exe + " is not image-owned");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        }
    }

    [Test]
    public async Task Cwd_outside_workspace_is_refused()
    {
        var dispatcher = Dispatcher(new RecordingRuntime());

        // The workspace root itself, and a single-segment mirror directly under its worktrees/.
        foreach (var cwd in new[] { "/work", "/work/worktrees/task-deadbeef" })
        {
            var admitted = await dispatcher.DispatchAsync(Launch(Request("grok", cwd)), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, cwd + " is inside the runner workspace");
        }

        // Traversal, nesting, a sibling that merely shares the prefix, and the root of nothing.
        foreach (var cwd in new[]
                 {
                     "/work/worktrees", "/work/worktrees/", "/work/worktrees/..",
                     "/work/worktrees/task-deadbeef/src", "/work/worktrees/../../etc",
                     "/workspace", "/work-other", "/", "", "C:\\src\\Antiphon",
                 })
        {
            var refused = await dispatcher.DispatchAsync(Launch(Request("grok", cwd)), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, cwd + " is outside the runner workspace");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        }
    }

    [Test]
    public async Task Capacity_is_the_configured_value()
    {
        // CARD-0604 D-14: the seat count is configuration, not the constant 1 CARD-0490 pinned.
        var runtime = new RecordingRuntime { Owned = 1 };
        var dispatcher = Dispatcher(runtime, capacity: 2);
        var admitted = await dispatcher.DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
        admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result);

        var full = await dispatcher.DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
        full.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        full.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
    }

    [Test]
    public async Task Workspace_ops_are_admitted_only_under_allowed_cwd()
    {
        var dispatcher = Dispatcher(new RecordingRuntime());
        var removeOutside = await dispatcher.DispatchAsync(
            new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceRemove,
                System.Text.Json.JsonSerializer.SerializeToElement(
                    new PhoneHomeWorkspaceRemoveRequest("/etc"), PhoneHomeFraming.Json)),
            CancellationToken.None);
        removeOutside.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        removeOutside.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);

        // A mirror name outside task-<8 hex> never becomes a directory the runner creates.
        var badName = await dispatcher.DispatchAsync(
            new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
                System.Text.Json.JsonSerializer.SerializeToElement(
                    new PhoneHomeWorkspaceMirrorRequest("main", new string('a', 40), "../escape"), PhoneHomeFraming.Json)),
            CancellationToken.None);
        badName.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        badName.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
    }

    [Test]
    public async Task Workspace_mirror_naming_an_unadmitted_repository_is_refused_before_any_git_runs()
    {
        var dispatcher = Dispatcher(new RecordingRuntime());
        var reply = await dispatcher.DispatchAsync(
            new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
                JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorRequest(
                    "main", new string('a', 40), "task-deadbeef",
                    "https://github.com/outside/repo.git"), PhoneHomeFraming.Json)), CancellationToken.None);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        reply.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RepositoryNotAdmitted);
    }

    [Test]
    public async Task Workspace_publish_route_rejects_a_foreign_target_before_git()
    {
        var dispatcher = Dispatcher(new RecordingRuntime());
        var reply = await dispatcher.DispatchAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspacePublish,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspacePublishRequest(
                "/etc", "feat/card-task-deadbeef", new string('a', 40), null, true), PhoneHomeFraming.Json)),
            CancellationToken.None);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        reply.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
    }

    // CARD-0604 D-19 / G-37 (Cut B). Cut A refused EVERY verification binding here, because the
    // runner had no containment at all. Cut B refuses on capability instead: a binding is admitted
    // only when this runner advertises a backend AND the binding names that exact backend and this
    // runner's own store. The three refusals below are the whole of that gate.
    [Test]
    public async Task Binding_without_custody_backend_is_refused()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        var frame = await dispatcher.DispatchAsync(
            Launch(TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId)), CancellationToken.None);

        frame.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        frame.ErrorDetail.ShouldContain("advertises no verification custody backend");
        runtime.Mutations.ShouldBeEmpty();
    }

    [Test]
    public async Task Foreign_backend_binding_is_refused_by_the_dispatcher()
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var dispatcher = Dispatcher(runtime);

        var frame = await dispatcher.DispatchAsync(
            Launch(TrackedRequest(VerificationCustodyBackends.WindowsJob, runtime.RunnerStoreId)), CancellationToken.None);

        frame.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        frame.ErrorDetail.ShouldBe("verification_custody_invalid_binding");
        runtime.Mutations.ShouldBeEmpty();
    }

    [Test]
    public async Task Binding_with_foreign_store_is_refused()
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var dispatcher = Dispatcher(runtime);

        var frame = await dispatcher.DispatchAsync(
            Launch(TrackedRequest(VerificationCustodyBackends.LinuxCgroup, Guid.NewGuid())), CancellationToken.None);

        frame.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        frame.ErrorCode.ShouldBe(PhoneHomeProblemTypes.StoreMismatch);
        runtime.Mutations.ShouldBeEmpty();
    }

    // The positive half: with an advertised backend, a matching binding and this runner's own
    // store, the launch reaches the runtime. Without this the three refusals above would pass
    // just as well if the gate refused everything.
    [Test]
    public async Task Matching_backend_and_store_admits_the_tracked_launch()
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var dispatcher = Dispatcher(runtime);
        var request = TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId);

        var frame = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);

        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.Mutations.ShouldContain("start");
        var release = await dispatcher.DispatchAsync(ReleaseSlot(request.SessionId), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        release.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.List().ShouldBeEmpty();
    }

    [Test]
    public async Task Unrelated_slot_release_does_not_wait_for_stuck_linux_placement()
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var dispatcher = Dispatcher(runtime, capacity: 2);
        var other = Request("grok", "/work");
        (await dispatcher.DispatchAsync(Launch(other), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.MarkExited(other.SessionId, 0, "test done");

        var tracked = TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        runtime.BeforeStart = async () =>
        {
            // Model a silent stage from the runtime's placement wait, using the production cutoff.
            var stamp = LinuxPlacementLaunch.Stamp(0, 0);
            var budget = Stopwatch.GetElapsedTime(0, LinuxPlacementLaunch.ClampAtReceipt(stamp, 0));
            entered.SetResult();
            try { await Task.Delay(budget, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            expired.SetResult();
            throw new VerificationCustodyException("verification_custody_start_failed");
        };

        var launch = dispatcher.DispatchAsync(Launch(tracked), CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stopwatch = Stopwatch.StartNew();
            var release = dispatcher.DispatchAsync(ReleaseSlot(other.SessionId), CancellationToken.None);
            var sameSession = dispatcher.DispatchAsync(ReleaseSlot(tracked.SessionId), CancellationToken.None);
            try
            {
                var result = await release;
                Console.WriteLine($"Unrelated ReleaseSlot elapsedMs={stopwatch.ElapsedMilliseconds} placementEnded={expired.Task.IsCompleted}");
                result.Kind.ShouldBe(PhoneHomeFrameKind.Result);
                runtime.List().ShouldNotContain(session => session.SessionId == other.SessionId);
                expired.Task.IsCompleted.ShouldBeFalse("the unrelated seat must be released while placement is still pending");
                sameSession.IsCompleted.ShouldBeFalse("the release for the launching session must stay ordered after placement");
            }
            finally
            {
                await stop.CancelAsync();
                (await AwaitReplyAsync(launch, "The failed placement did not return."))
                    .ErrorDetail.ShouldBe("verification_custody_start_failed");
                (await AwaitReplyAsync(sameSession, "The pending placement reservation blocked ReleaseSlot after failure."))
                    .Kind.ShouldBe(PhoneHomeFrameKind.Result);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await AwaitReplyAsync(launch, "The placement did not return after cancellation.");
        }
    }

    [Test]
    public async Task Pending_linux_placement_orders_admission_of_the_last_seat()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;
        var contender = Request("grok", "/work");
        var next = placement.Dispatcher.DispatchAsync(Launch(contender), CancellationToken.None);

        next.IsCompleted.ShouldBeFalse("capacity admission overtook the pending placement");
        placement.Runtime.StartCalls.ShouldBe(1);
        await placement.CompleteAsync();

        var refusal = await AwaitReplyAsync(next, "Capacity admission stayed blocked after successful placement.");
        refusal.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refusal.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
        placement.Runtime.StartCalls.ShouldBe(1);
        placement.Runtime.Owned.ShouldBe(1);
        placement.Runtime.List().ShouldNotContain(session => session.SessionId == contender.SessionId);
    }

    [Test]
    public async Task Same_generation_resend_waits_for_placement_and_acks_the_first_start()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;
        var resend = Launch(placement.Request);
        var next = placement.Dispatcher.DispatchAsync(resend, CancellationToken.None);

        next.IsCompleted.ShouldBeFalse("the resend answered before the first launch published its session");
        placement.Runtime.StartCalls.ShouldBe(1);
        var first = await placement.CompleteAsync();

        var duplicate = await AwaitReplyAsync(next, "The same-generation resend stayed blocked after placement.");
        duplicate.Kind.ShouldBe(PhoneHomeFrameKind.Result, duplicate.ErrorDetail);
        duplicate.RequestId.ShouldBe(resend.RequestId);
        duplicate.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)
            .ShouldBe(first.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json));
        placement.Runtime.StartCalls.ShouldBe(1, "the duplicate ack must reuse the first start");
    }

    [Test]
    public async Task Newer_generation_waits_for_placement_and_cannot_replace_the_live_session()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;
        var newer = placement.Request with
        {
            AcceptedStartedAt = placement.Request.AcceptedStartedAt!.Value.AddSeconds(1),
            VerificationBinding = null,
        };
        var next = placement.Dispatcher.DispatchAsync(Launch(newer), CancellationToken.None);

        next.IsCompleted.ShouldBeFalse("the newer generation overtook the pending placement");
        placement.Runtime.StartCalls.ShouldBe(1);
        await placement.CompleteAsync();

        var refusal = await AwaitReplyAsync(next, "The newer-generation launch stayed blocked after placement.");
        refusal.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refusal.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionAlreadyRunning);
        placement.Runtime.StartCalls.ShouldBe(1);
        placement.Runtime.List().Single().AcceptedStartedAt.ShouldBe(placement.Request.AcceptedStartedAt);
    }

    [Test]
    public async Task Kill_generation_waits_for_the_launching_session_to_be_registered()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;
        var request = new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
            PhoneHomeOperation.KillGeneration, JsonSerializer.SerializeToElement(new
            {
                sessionId = placement.Request.SessionId,
                expectedAcceptedStartedAt = placement.Request.AcceptedStartedAt!.Value,
            }, PhoneHomeFraming.Json));
        var kill = placement.Dispatcher.DispatchAsync(request, CancellationToken.None);

        kill.IsCompleted.ShouldBeFalse("KillGeneration overtook registration of the launching session");
        await placement.CompleteAsync();

        var reply = await AwaitReplyAsync(kill, "KillGeneration stayed blocked after placement.");
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        var killed = reply.Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json).ShouldNotBeNull();
        killed.Killed.ShouldBeTrue();
        killed.Outcome.ShouldBe(KillGenerationOutcomes.Killed);
        placement.Runtime.List().Single().Status.ShouldBe("Exited");
    }

    [Test]
    public async Task Workspace_mirror_admission_waits_for_pending_linux_placement()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;
        // Repository admission runs inside the workspace mutation fence, before Git.
        var request = new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
            PhoneHomeOperation.WorkspaceMirror, JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorRequest(
                "main", new string('a', 40), "task-deadbeef", "https://github.com/outside/repo.git"), PhoneHomeFraming.Json));
        var mirror = placement.Dispatcher.DispatchAsync(request, CancellationToken.None);

        mirror.IsCompleted.ShouldBeFalse("WorkspaceMirror admission overtook the pending placement");
        await placement.CompleteAsync();

        var refusal = await AwaitReplyAsync(mirror, "WorkspaceMirror stayed blocked after placement.");
        refusal.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refusal.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RepositoryNotAdmitted);
    }

    /// <summary>
    /// CARD-0683. The end of a connection joins its requests, so a wait for the lock that ignores it
    /// would hold up the reconnect for as long as the launch in front takes. WorkspaceRetain and
    /// WorkspaceSlotReleaseTerminal are Linux only and are refused before the lock elsewhere.
    /// </summary>
    [Test]
    public async Task C0683_Every_request_queued_behind_a_launch_ends_with_its_connection()
    {
        PhoneHomeOperation[] mutations =
        [
            PhoneHomeOperation.CompletedCardWorkspaceInspect, PhoneHomeOperation.CompletedCardWorkspaceRemove,
            PhoneHomeOperation.WorkspaceMirror, PhoneHomeOperation.WorkspaceSlotRelease,
            PhoneHomeOperation.WorkspaceSlotColdReset, PhoneHomeOperation.WorkspaceSlotQuarantineRelease,
            PhoneHomeOperation.WorkspaceRemove, PhoneHomeOperation.WorkspaceBranchRefsDelete,
            PhoneHomeOperation.WorkspacePublish, PhoneHomeOperation.ReadCustody,
            PhoneHomeOperation.VerificationWorkspaceCreate, PhoneHomeOperation.VerificationWorkspaceValidate,
            PhoneHomeOperation.VerificationWorkspaceRemove,
            PhoneHomeOperation.WorkspacePark, PhoneHomeOperation.ReleaseTerminalSeat,
            PhoneHomeOperation.StopCompactionContinuation, PhoneHomeOperation.PrepareAbsenceEvidence,
            PhoneHomeOperation.CertifyAbsence, PhoneHomeOperation.SetCapacity,
            PhoneHomeOperation.KillGeneration, PhoneHomeOperation.ReleaseSlot,
        ];
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, grokAuthProbeEnabled: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeStart = () => { entered.SetResult(); return finish.Task; };
        var start = Request("grok", "/work");
        var launch = dispatcher.DispatchAsync(Launch(start), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // CARD-2780: these change one session only and may wait for its host, so they must not queue here.
        foreach (var operation in new[] { PhoneHomeOperation.ClearBuffer, PhoneHomeOperation.Resize })
            (await AwaitReplyAsync(dispatcher.DispatchAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation,
                JsonSerializer.SerializeToElement(new { sessionId = Guid.NewGuid(), cols = 80, rows = 24 }, PhoneHomeFraming.Json)),
                CancellationToken.None), $"{operation} waited for the launch.")).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        using var connection = new CancellationTokenSource();
        var queued = mutations.Select(operation => (operation, Reply: dispatcher.DispatchAsync(
            new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation,
                operation == PhoneHomeOperation.WorkspaceMirror
                    ? JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorRequest("main", new string('a', 40),
                        "task-deadbeef"), PhoneHomeFraming.Json)
                    : JsonSerializer.SerializeToElement(new
                    {
                        sessionId = start.SessionId, reason = "test", expectedAcceptedStartedAt = DateTime.UtcNow,
                    }, PhoneHomeFraming.Json)), connection.Token))).ToArray();
        queued.Where(q => q.Reply.IsCompleted).Select(q => q.operation).ShouldBeEmpty("each waits for the lock");

        await connection.CancelAsync();
        await Task.WhenAny(Task.WhenAll(queued.Select(q => q.Reply)), Task.Delay(TimeSpan.FromSeconds(5)));
        var held = queued.Where(q => !q.Reply.IsCanceled).Select(q => q.operation).ToArray();
        finish.SetResult();

        held.ShouldBeEmpty("these outlived their connection");
        (await AwaitReplyAsync(launch, "The launch did not finish.")).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.Mutations.ShouldBe(["start"]);
    }

    [Test]
    [Arguments("kill-generation", false)]
    [Arguments("release-slot", false)]
    [Arguments("kill-generation", true)]
    [Arguments("release-slot", true)]
    public async Task C0683_A_stop_during_the_sign_in_probe_ends_the_launch(string stop, bool tracked)
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var probe = new HeldProbe();
        var dispatcher = Dispatcher(runtime, probe: probe);
        var request = WithGeneration(tracked
            ? TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId) : Request("grok", "/work"));
        var launch = dispatcher.DispatchAsync(Launch(request), CancellationToken.None);
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopped = await AwaitReplyAsync(dispatcher.DispatchAsync(Stop(stop, request), CancellationToken.None),
            "The stop waited for the probe.");
        probe.Answer.SetResult();

        stopped.Kind.ShouldBe(PhoneHomeFrameKind.Result, stopped.ErrorDetail);
        var ended = await AwaitReplyAsync(launch, "The stopped launch did not answer.");
        ended.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        ended.ErrorDetail.ShouldNotBeNull().ShouldContain("was stopped before");
        (await AwaitReplyAsync(dispatcher.DispatchAsync(Launch(request), CancellationToken.None), "The re-send did not answer."))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "stopped, so not started again");
        runtime.StartCalls.ShouldBe(0);
    }

    /// <summary>The stop ends the launch at once and then waits for the lock, where its connection may leave it.</summary>
    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    public async Task C0683_A_stop_whose_connection_drops_behind_the_lock_still_fences_the_launch(string stop)
    {
        var runtime = new RecordingRuntime();
        var probe = new HeldProbe();
        var dispatcher = Dispatcher(runtime, probe: probe, claudeAuthProbeEnabled: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = WithGeneration(Request("grok", "/work"));
        // A start of this same session keeps the stop queued while the retry is in its sign-in probe.
        runtime.BeforeStart = async () =>
        {
            entered.SetResult();
            await finish.Task;
            throw new InvalidOperationException("failed start");
        };
        var other = dispatcher.DispatchAsync(Launch(Request("claude", "/work") with { SessionId = request.SessionId }), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var launch = dispatcher.DispatchAsync(Launch(request), CancellationToken.None);
        await probe.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var connection = new CancellationTokenSource();
        var stopping = dispatcher.DispatchAsync(Stop(stop, request), connection.Token);
        stopping.IsCompleted.ShouldBeFalse("the first launch holds the session");

        await connection.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => stopping.WaitAsync(TimeSpan.FromSeconds(5)));
        probe.Answer.SetResult();
        (await AwaitReplyAsync(launch, "The stopped launch did not answer."))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
        runtime.BeforeStart = null;
        finish.SetResult();
        await AwaitReplyAsync(other, "The other launch did not finish.");

        (await AwaitReplyAsync(dispatcher.DispatchAsync(Launch(request), CancellationToken.None), "The re-send did not answer."))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "stopped, so not started again");
        runtime.StartCalls.ShouldBe(1, "only the other launch ran");
    }

    /// <summary>The last moment at which a stop still ends a Linux custody launch: admitted, not yet placed.</summary>
    [Test]
    public async Task C0683_A_stop_just_before_a_linux_placement_ends_the_launch()
    {
        var runtime = new RecordingRuntime { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        var dispatcher = Dispatcher(runtime, grokAuthProbeEnabled: false);
        var request = WithGeneration(TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId));
        Task<PhoneHomeFrame>? stopping = null;
        runtime.BeforeAcceptance = () =>
        {
            runtime.BeforeAcceptance = null;
            stopping = dispatcher.DispatchAsync(Stop("kill-generation", request), CancellationToken.None);
        };

        var ended = await AwaitReplyAsync(dispatcher.DispatchAsync(Launch(request), CancellationToken.None), "The launch did not answer.");

        ended.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, ended.ErrorDetail);
        (await AwaitReplyAsync(stopping.ShouldNotBeNull(), "The stop did not answer.")).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.StartCalls.ShouldBe(0);
    }

    /// <summary>Its host may already hold the request, so a stop waits for the session and then ends it.</summary>
    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    public async Task C0683_A_stop_does_not_cancel_a_linux_placement_under_way(string stop)
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;

        var stopping = placement.Dispatcher.DispatchAsync(Stop(stop, placement.Request), CancellationToken.None);

        placement.Runtime.StartToken.IsCancellationRequested.ShouldBeFalse("the placement was cancelled");
        await placement.CompleteAsync();
        (await AwaitReplyAsync(stopping, "The stop stayed blocked after placement.")).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        placement.Runtime.List().ShouldNotContain(session => session.Status != "Exited");
    }

    [Test]
    public async Task C0683_The_runners_stop_does_cancel_a_linux_placement()
    {
        await using var placement = new PendingLinuxLaunch();
        await placement.Entered;

        var ending = placement.Dispatcher.EndLaunchesAsync();

        placement.Runtime.StartToken.IsCancellationRequested.ShouldBeTrue();
        ending.IsCompleted.ShouldBeFalse("the stop waits for the clean-up");
        await placement.CompleteAsync();
        await ending.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Custody writes its records before the process, so a refusal there may not free the generation.</summary>
    [Test]
    public async Task C0683_A_tracked_launch_reports_a_possible_process_before_custody()
    {
        var root = Path.Combine(Path.GetTempPath(), "c683-custody-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new SessionRunnerRuntime(
            Microsoft.Extensions.Options.Options.Create(new SessionRunnerSettings { SessionLogPath = root, CpuWatchdogEnabled = false }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionRunnerRuntime>.Instance);
        try
        {
            var reported = false;
            await Should.ThrowAsync<VerificationCustodyException>(() => runtime.StartAsync(
                TrackedRequest(VerificationCustodyBackends.LinuxCgroup, Guid.NewGuid()) with { Exe = "/bin/sh" },
                () => reported = true, CancellationToken.None));
            reported.ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The Herdr lane creates its pane out of the runner's sight, so everything in it may leave a process.</summary>
    [Test]
    public async Task C0683_A_herdr_launch_reports_a_possible_process_before_its_first_effect()
    {
        var root = Path.Combine(Path.GetTempPath(), "c683-herdr-" + Guid.NewGuid().ToString("N"));
        await using var herdr = new FakeHerdrServer { LaunchScriptAgentKind = HerdrAgentKinds.Grok };
        herdr.Start();
        await herdr.WaitUntilListeningAsync();
        await using var runtime = new SessionRunnerRuntime(
            Microsoft.Extensions.Options.Options.Create(new SessionRunnerSettings { SessionLogPath = root, CpuWatchdogEnabled = false }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionRunnerRuntime>.Instance,
            new HerdrClient(new HerdrSettings { Enabled = true, Session = herdr.Session, SocketPath = herdr.EndpointPath }),
            new PowershellProcessProbe());
        try
        {
            var reported = false;
            bool? reportedFirst = null;
            runtime.CreationEffectForTest = (_, _) =>
            {
                reportedFirst = reported;
                throw new IOException("no space left");
            };

            await Should.ThrowAsync<IOException>(() => runtime.StartAsync(
                new RunnerLaunchRequest(Guid.NewGuid(), "/bin/sh", [], new Dictionary<string, string>(), root, 80, 24,
                    TranscriptFormat: TranscriptFormats.Grok, Backend: SessionBackends.Herdr,
                    Herdr: new HerdrLaunchOptions("c683-" + Guid.NewGuid().ToString("N"), "lost", root, "lost", AgentKind: HerdrAgentKinds.Grok)),
                () => reported = true, CancellationToken.None));

            reportedFirst.ShouldBe(true);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task C0683_A_launch_that_was_only_queued_leaves_no_warning_when_its_connection_ends()
    {
        var logs = new List<string>();
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, grokAuthProbeEnabled: false, logs: logs);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeStart = () => { entered.SetResult(); return finish.Task; };
        var first = dispatcher.DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var connection = new CancellationTokenSource();
        var queued = Request("grok", "/work");
        var second = dispatcher.DispatchAsync(Launch(queued), connection.Token);

        await connection.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5)));

        string? line = null;
        for (var deadline = DateTime.UtcNow.AddSeconds(5); line is null && DateTime.UtcNow < deadline; await Task.Delay(10))
            lock (logs) line = logs.FirstOrDefault(entry => entry.Contains(queued.SessionId.ToString(), StringComparison.Ordinal));
        finish.SetResult();
        await AwaitReplyAsync(first, "The first launch did not finish.");
        line.ShouldNotBeNull().ShouldStartWith("[Information]");
    }

    private static RunnerLaunchRequest WithGeneration(RunnerLaunchRequest request)
    {
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        return request with
        {
            AcceptedStartedAt = generation,
            VerificationBinding = request.VerificationBinding is { } binding
                ? binding with { Generation = new(request.SessionId, generation) } : null,
        };
    }

    private static PhoneHomeFrame Stop(string stop, RunnerLaunchRequest request) => stop == "release-slot"
        ? ReleaseSlot(request.SessionId)
        : new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.KillGeneration,
            JsonSerializer.SerializeToElement(new
            {
                sessionId = request.SessionId, expectedAcceptedStartedAt = request.AcceptedStartedAt!.Value,
            }, PhoneHomeFraming.Json));

    /// <summary>A probe that answers late whether or not its caller still waits.</summary>
    private sealed class HeldProbe : IProviderAuthProbe
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Answer.Task;
            return new RunnerProviderAuthDto(provider, true, "test", null, DateTimeOffset.UtcNow, null);
        }
    }

    private static async Task<PhoneHomeFrame> AwaitReplyAsync(Task<PhoneHomeFrame> reply, string timeoutMessage)
    {
        try { return await reply.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex) { throw new TimeoutException(timeoutMessage, ex); }
    }

    // With the auth probe disabled by the fixture and a free mutation lock, a request
    // runs inline until it reaches the pending placement. No delay is needed to observe it.
    private sealed class PendingLinuxLaunch : IAsyncDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<PhoneHomeFrame> _launch;

        public RecordingRuntime Runtime { get; } = new() { CustodyBackend = VerificationCustodyBackends.LinuxCgroup };
        public RunnerLaunchRequest Request { get; }
        public PhoneHomeCommandDispatcher Dispatcher { get; }
        public Task Entered => _entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public PendingLinuxLaunch()
        {
            var generation = SessionGeneration.Normalize(DateTime.UtcNow);
            var tracked = TrackedRequest(VerificationCustodyBackends.LinuxCgroup, Runtime.RunnerStoreId);
            var binding = tracked.VerificationBinding!;
            Request = tracked with
            {
                AcceptedStartedAt = generation,
                VerificationBinding = binding with { Generation = new(tracked.SessionId, generation) },
            };
            Dispatcher = PhoneHomeCommandDispatcherTests.Dispatcher(Runtime, capacity: 1, grokAuthProbeEnabled: false);
            Runtime.BeforeStart = () =>
            {
                Runtime.BeforeStart = null;
                _entered.SetResult();
                return _finish.Task;
            };
            _launch = Dispatcher.DispatchAsync(Launch(Request), CancellationToken.None);
        }

        public async Task<PhoneHomeFrame> CompleteAsync()
        {
            _finish.TrySetResult();
            var reply = await AwaitReplyAsync(_launch, "The pending Linux launch did not finish after its gate opened.");
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            return reply;
        }

        public async ValueTask DisposeAsync()
        {
            _finish.TrySetResult();
            await AwaitReplyAsync(_launch, "The pending Linux launch did not finish during fixture cleanup.");
        }
    }

    private static RunnerLaunchRequest TrackedRequest(string backend, Guid storeId) =>
        new(Guid.NewGuid(), "grok", [], new Dictionary<string, string>(), "/work", 80, 24,
            VerificationBinding: new VerificationExecutionBinding(
                Guid.NewGuid(),
                new VerificationSourceIdentity(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)),
                new VerificationSessionGeneration(Guid.NewGuid(), DateTime.UtcNow),
                new VerificationCreationCoordinates("/work/repos/antiphon", "/work/repos/antiphon/.git",
                    "/work", "/work/repos/antiphon/.git/worktrees/w", "feat/card-task-12345678", Guid.NewGuid()),
                backend, storeId));

    // --- CARD-0628 D-5/D-7: Claude on the runner. ---

    [Test]
    public async Task Claude_exe_is_image_owned()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var exe in new[] { "claude", "/usr/local/bin/claude" })
        {
            var admitted = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, exe + " is the image's claude and must be admitted");
        }

        runtime.Mutations.Count.ShouldBe(2);

        // A trailing space, a Windows binary name, and a Windows path that merely ends in "claude".
        foreach (var exe in new[] { "/opt/evil/claude ", "claude.exe", "C:\\tools\\claude", "Claude", "claude-code" })
        {
            var refused = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, exe + " is not the image's claude");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        }

        runtime.Mutations.Count.ShouldBe(2);
    }

    [Test]
    public async Task Claude_exe_is_only_the_bare_name_or_the_image_install_path()
    {
        // Review be0f8640: a POSIX path merely ending in "/claude" is not the image's binary.
        // The Dockerfile installs exactly /usr/local/bin/claude; nothing else may launch as Claude.
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var exe in new[] { "/opt/evil/claude", "/usr/local/bin/claude/../../tmp/claude", "./claude", "/tmp/claude" })
        {
            PhoneHomeCommandDispatcher.IsClaudeExe(exe).ShouldBeFalse(exe);
            var refused = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, exe + " is not the image's claude");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        }

        runtime.Mutations.ShouldBeEmpty();

        foreach (var exe in new[] { "claude", "/usr/local/bin/claude" })
        {
            PhoneHomeCommandDispatcher.IsClaudeExe(exe).ShouldBeTrue(exe);
            var admitted = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, exe + " is the image's claude and must be admitted");
        }

        runtime.Mutations.Count.ShouldBe(2);
    }

    [Test]
    public async Task Grok_exe_is_only_the_bare_name_or_the_image_install_path()
    {
        // CARD-0640. Same contract as Claude: the Dockerfile installs exactly /usr/local/bin/grok.
        // A path that merely ends in "/grok" is not this image's binary.
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var exe in new[]
                 {
                     "/opt/evil/grok",
                     "/usr/local/bin/grok/../../tmp/grok",
                     "./grok",
                     "Grok",
                     "grok.exe",
                 })
        {
            PhoneHomeCommandDispatcher.IsGrokExe(exe).ShouldBeFalse(exe);
            var refused = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, exe + " is not the image's grok");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        }

        runtime.Mutations.ShouldBeEmpty();

        foreach (var exe in new[] { "grok", "/usr/local/bin/grok" })
        {
            PhoneHomeCommandDispatcher.IsGrokExe(exe).ShouldBeTrue(exe);
            var admitted = await dispatcher.DispatchAsync(Launch(Request(exe, "/work")), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, exe + " is the image's grok and must be admitted");
        }

        runtime.Mutations.Count.ShouldBe(2);
    }

    [Test]
    public async Task Transcript_format_null_grok_claude_and_codex_admitted_others_refused()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var format in new string?[] { null, TranscriptFormats.Grok, TranscriptFormats.Claude, TranscriptFormats.Codex })
        {
            var admitted = await dispatcher.DispatchAsync(
                Launch(Request("claude", "/work") with { TranscriptFormat = format }), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, (format ?? "null") + " must be admitted");
        }

        foreach (var format in new[] { "opencode", "Codex-rollout", "" })
        {
            var refused = await dispatcher.DispatchAsync(
                Launch(Request("claude", "/work") with { TranscriptFormat = format }), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, format + " has no tailer on this runner");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
            refused.ErrorDetail.ShouldBe("Only the Grok, Claude and Codex transcript formats are admitted.");
        }

        runtime.Mutations.Count.ShouldBe(4);
    }

    [Test]
    public async Task Claude_launch_is_refused_when_the_probe_says_logged_out()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(false);
        var dispatcher = Dispatcher(runtime, probe: probe);

        var refused = await dispatcher.DispatchAsync(Launch(Request("claude", "/work")), CancellationToken.None);

        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.ProviderSignInRequired);
        refused.ErrorCode.ShouldBe("provider_sign_in_required");
        refused.StatusCode.ShouldBe(409);
        refused.ErrorDetail.ShouldNotBeNull();
        refused.ErrorDetail.ShouldContain("CLAUDE_CODE_OAUTH_TOKEN");
        refused.ErrorDetail.ShouldContain("claude auth login");
        refused.ErrorDetail.ShouldContain("/state/claude");
        probe.Calls.ShouldBe(["claude"]);
        runtime.Mutations.ShouldBeEmpty();

        // The setting is the kill switch: off, the same signed-out answer is never asked for.
        var disabledProbe = new RecordingProbe(false);
        var disabled = Dispatcher(runtime, probe: disabledProbe, claudeAuthProbeEnabled: false);
        var admitted = await disabled.DispatchAsync(Launch(Request("claude", "/work")), CancellationToken.None);
        admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        disabledProbe.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task Claude_launch_is_admitted_when_the_probe_is_unknown_or_absent()
    {
        foreach (var loggedIn in new bool?[] { null, true })
        {
            var runtime = new RecordingRuntime();
            var probe = new RecordingProbe(loggedIn);
            var admitted = await Dispatcher(runtime, probe: probe)
                .DispatchAsync(Launch(Request("claude", "/work")), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"loggedIn={loggedIn?.ToString() ?? "null"} must admit");
            probe.Calls.ShouldBe(["claude"]);
            runtime.Mutations.ShouldBe(["start"]);
        }

        var noProbe = await Dispatcher(new RecordingRuntime())
            .DispatchAsync(Launch(Request("claude", "/work")), CancellationToken.None);
        noProbe.Kind.ShouldBe(PhoneHomeFrameKind.Result);

        // A grok launch asks the Grok probe, never Claude's. Unknown still admits.
        var grokProbe = new RecordingProbe(null);
        var grok = await Dispatcher(new RecordingRuntime(), probe: grokProbe)
            .DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
        grok.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        grokProbe.Calls.ShouldBe(["grok"]);
    }

    [Test]
    public async Task Grok_launch_is_refused_when_the_probe_says_logged_out()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(false);
        var refused = await Dispatcher(runtime, probe: probe)
            .DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);

        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.ProviderSignInRequired);
        refused.StatusCode.ShouldBe(409);
        refused.ErrorDetail.ShouldNotBeNull();
        refused.ErrorDetail.ShouldContain("grok login");
        refused.ErrorDetail.ShouldContain("/state/grok");
        refused.ErrorDetail.ShouldNotContain("claude");
        probe.Calls.ShouldBe(["grok"]);
        runtime.Mutations.ShouldBeEmpty();

        var disabledProbe = new RecordingProbe(false);
        var admitted = await Dispatcher(runtime, probe: disabledProbe, grokAuthProbeEnabled: false)
            .DispatchAsync(Launch(Request("grok", "/work")), CancellationToken.None);
        admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        disabledProbe.Calls.ShouldBeEmpty();
    }

    [Test]
    [Arguments("refresh")]
    [Arguments("expired")]
    [Arguments("denied")]
    public async Task C2643_Grok_launch_follows_the_store(string store)
    {
        var probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = "/fake/grok" },
            fileExists: _ => true,
            clock: new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z")),
            readAllText: _ => store switch
            {
                "refresh" => """{"expires_at":"2026-12-09T11:00:00Z","refresh_token":null}""",
                "expired" => """{"expires_at":"2026-12-09T11:00:00Z"}""",
                "denied" => throw new UnauthorizedAccessException(),
                _ => throw new ArgumentOutOfRangeException(nameof(store)),
            });
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, probe: probe);
        var request = Request("grok", "/work");
        var auth = await dispatcher.DispatchAsync(ProviderAuth("grok"), CancellationToken.None);
        var launch = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);

        if (store == "refresh")
        {
            launch.Kind.ShouldBe(PhoneHomeFrameKind.Result, launch.ErrorDetail);
            runtime.StartCalls.ShouldBe(1);
            var started = runtime.Started.ShouldHaveSingleItem();
            started.SessionId.ShouldBe(request.SessionId);
            started.Exe.ShouldBe(request.Exe);
        }
        else
        {
            launch.Kind.ShouldBe(PhoneHomeFrameKind.Error);
            launch.StatusCode.ShouldBe(409);
            launch.ErrorCode.ShouldBe(PhoneHomeProblemTypes.ProviderSignInRequired);
            runtime.StartCalls.ShouldBe(0);
        }

        auth.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var dto = auth.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json);
        dto.ShouldNotBeNull();
        dto.Provider.ShouldBe("grok");
        dto.LoggedIn.ShouldBe(store == "refresh");
        dto.AuthMethod.ShouldBe(store == "refresh" ? "auth_file" : null);
        dto.Error.ShouldBe(store == "denied" ? "unreadable" : store == "expired" ? "expired" : null);
    }

    [Test]
    public async Task Provider_auth_operation_answers_the_probe_and_refuses_unknown_providers()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(true, authMethod: "claude.ai", subscriptionType: "max");
        var dispatcher = Dispatcher(runtime, probe: probe);

        var answered = await dispatcher.DispatchAsync(ProviderAuth("claude"), CancellationToken.None);
        answered.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        answered.Operation.ShouldBe(PhoneHomeOperation.ProviderAuth);
        var dto = answered.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json);
        dto.ShouldNotBeNull();
        dto.Provider.ShouldBe("claude");
        dto.LoggedIn.ShouldBe(true);
        dto.AuthMethod.ShouldBe("claude.ai");
        dto.SubscriptionType.ShouldBe("max");
        probe.Calls.ShouldBe(["claude"]);

        var grokAnswered = await dispatcher.DispatchAsync(ProviderAuth("grok"), CancellationToken.None);
        grokAnswered.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var grokDto = grokAnswered.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json);
        grokDto.ShouldNotBeNull();
        grokDto.Provider.ShouldBe("grok");
        grokDto.LoggedIn.ShouldBe(true);
        probe.Calls.ShouldBe(["claude", "grok"]);

        var opencode = await dispatcher.DispatchAsync(ProviderAuth("opencode"), CancellationToken.None);
        opencode.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        opencode.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        opencode.StatusCode.ShouldBe(400);
        probe.Calls.Count.ShouldBe(2);
        runtime.Mutations.ShouldBeEmpty();

        // The wire number follows CARD-0604 Cut B's custody operations (16-21); the server sends it by name.
        ((int)PhoneHomeOperation.ProviderAuth).ShouldBe(22);

        // A runner without a probe cannot tell, and says so rather than guessing.
        var unknown = await Dispatcher(runtime).DispatchAsync(ProviderAuth("claude"), CancellationToken.None);
        var unknownDto = unknown.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json)!;
        unknownDto.LoggedIn.ShouldBeNull();
        unknownDto.Error.ShouldBe("probe_unavailable");
    }

    // --- CARD-0660 D-7/D-9: Codex on the runner (V-3). ---

    [Test]
    public async Task Windows_runner_launches_its_configured_executables_under_a_drive_rooted_workspace()
    {
        // A native Windows phone-home runner: the server still projects bare names, admission still
        // keys on them, and only the process that starts is this host's configured executable. An
        // unconfigured name keeps its bare form; codex is not pinned to the Linux image path.
        var runtime = new RecordingRuntime();
        var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "C:/Antiphon/runner/work",
            Capacity = 5,
            CapacityStatePath = TestCapacityPath(),
            Executables = new(StringComparer.Ordinal)
            {
                ["claude"] = @"C:\Users\me\.local\bin\claude.exe",
                ["codex"] = @"C:\Users\me\AppData\Roaming\npm\codex.cmd",
            },
        });

        var claude = await dispatcher.DispatchAsync(
            Launch(Request("claude", "C:/Antiphon/runner/work")), CancellationToken.None);
        claude.Kind.ShouldBe(PhoneHomeFrameKind.Result, claude.ErrorDetail);
        var codex = await dispatcher.DispatchAsync(
            Launch(Request("codex", "C:/Antiphon/runner/work/worktrees/task-1") with { TranscriptFormat = TranscriptFormats.Codex }),
            CancellationToken.None);
        codex.Kind.ShouldBe(PhoneHomeFrameKind.Result, codex.ErrorDetail);
        var grok = await dispatcher.DispatchAsync(
            Launch(Request("grok", "C:/Antiphon/runner/work")), CancellationToken.None);
        grok.Kind.ShouldBe(PhoneHomeFrameKind.Result, grok.ErrorDetail);

        runtime.Started.Select(started => started.Exe).ShouldBe(
        [
            @"C:\Users\me\.local\bin\claude.exe",
            @"C:\Users\me\AppData\Roaming\npm\codex.cmd",
            "grok",
        ]);

        // The server never names a host path: the configured path itself is not an admitted exe,
        // and a sibling of the workspace root is not under it.
        var hostPath = await dispatcher.DispatchAsync(
            Launch(Request(@"C:\Users\me\.local\bin\claude.exe", "C:/Antiphon/runner/work")), CancellationToken.None);
        hostPath.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        var sibling = await dispatcher.DispatchAsync(
            Launch(Request("claude", "C:/Antiphon/runner/workspace")), CancellationToken.None);
        sibling.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        runtime.Started.Count.ShouldBe(3);
    }

    [Test]
    public void Windows_runner_settings_validate_and_malformed_paths_are_refused()
    {
        static PhoneHomeSettings Windows(Action<PhoneHomeSettings>? mutate = null)
        {
            var settings = new PhoneHomeSettings
            {
                Enabled = true,
                RunnerId = "laptop",
                ServerOrigin = "https://antiphon.desktop.codeperf.net",
                SecretPath = @"C:\Antiphon\runner\secrets\phone-home",
                StoreIdPath = @"C:\Antiphon\runner\state\runner-store-id",
                AllowedCwd = "C:/Antiphon/runner/work",
                RunnerRepository = "C:/Antiphon/runner/work/repos/antiphon",
                ClaudeHome = @"C:\Users\me\.claude",
                CodexHome = @"C:\Users\me\.codex",
                GrokHome = @"C:\Users\me\.grok",
                RawExeAllowList = [@"C:\Program Files\PowerShell\7\pwsh.exe"],
                Executables = new(StringComparer.Ordinal) { ["claude"] = @"C:\Users\me\.local\bin\claude.exe" },
            };
            mutate?.Invoke(settings);
            return settings;
        }

        Should.NotThrow(() => Windows().Validate());
        // The Linux container shape is unchanged.
        Should.NotThrow(() => new PhoneHomeSettings { Enabled = true, ServerOrigin = "https://x.example" }.Validate());

        foreach (var (field, mutate) in new (string, Action<PhoneHomeSettings>)[]
                 {
                     ("AllowedCwd", s => s.AllowedCwd = "work"),
                     ("AllowedCwd", s => s.AllowedCwd = "C:work"),
                     ("AllowedCwd", s => s.AllowedCwd = @"\\server\share\work"),
                     ("RunnerRepository", s => s.RunnerRepository = @"repos\antiphon"),
                     ("ClaudeHome", s => s.ClaudeHome = "~/.claude"),
                     ("CodexHome", s => s.CodexHome = ""),
                     ("RawExeAllowList", s => s.RawExeAllowList = ["pwsh.exe"]),
                     ("Executables:claude", s => s.Executables["claude"] = "claude.exe"),
                     ("Executables:node", s => s.Executables["node"] = @"C:\node.exe"),
                 })
        {
            var ex = Should.Throw<InvalidOperationException>(() => Windows(mutate).Validate(), field);
            ex.Message.ShouldContain("PhoneHome:" + field, Case.Sensitive);
        }
    }

    [Test]
    public async Task Codex_exe_is_only_the_bare_name_or_the_image_install_path()
    {
        // The Dockerfile links exactly /usr/local/bin/codex. The desktop's codex.cmd, another
        // directory's codex, a relative or traversing path and a case variant are not the image's.
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime);

        foreach (var exe in new[]
                 {
                     "codex.cmd", "codex.exe", "./codex", "Codex", "codex ", "/usr/bin/codex", "/opt/evil/codex",
                     "/usr/local/bin/codex/../../tmp/codex", "/usr/local/bin/../bin/codex", "/usr/local/bin//codex",
                     "C:\\Users\\me\\AppData\\Roaming\\npm\\codex.cmd", "/opt/codex/0.156.1/package/bin/codex.js",
                 })
        {
            PhoneHomeCommandDispatcher.IsCodexExe(exe).ShouldBeFalse(exe);
            var refused = await dispatcher.DispatchAsync(
                Launch(Request(exe, "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, exe + " is not the image's codex");
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget, exe);
        }

        runtime.Mutations.ShouldBeEmpty();

        foreach (var exe in new[] { "codex", "/usr/local/bin/codex" })
        {
            PhoneHomeCommandDispatcher.IsCodexExe(exe).ShouldBeTrue(exe);
            var admitted = await dispatcher.DispatchAsync(
                Launch(Request(exe, "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, exe + " is the image's codex and must be admitted: " + admitted.ErrorDetail);
        }

        runtime.Started.Select(started => started.Exe).ShouldBe(
            ["/usr/local/bin/codex", "/usr/local/bin/codex"], "a bare codex is launched as the image's own path");
    }

    [Test]
    public async Task Bare_codex_launches_the_image_path_never_a_competing_codex_earlier_on_path()
    {
        // Review of ff170389: the bare name used to reach the runtime unchanged, so which codex
        // ran depended on PATH lookup in the child's environment. A real, executable codex placed
        // first on the launch's PATH must never be the one launched.
        var competing = Path.Combine(Path.GetTempPath(), "c660-competing-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(competing);
        try
        {
            var marker = Path.Combine(competing, "ran");
            foreach (var name in new[] { "codex", "codex.cmd", "codex.exe" })
            {
                var fake = Path.Combine(competing, name);
                File.WriteAllText(fake, $"#!/bin/sh\necho ran > '{marker}'\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var path = competing + Path.PathSeparator + "/usr/local/bin" + Path.PathSeparator + "/usr/bin";
            var runtime = new RecordingRuntime();
            var request = Request("codex", "/work") with
            {
                Env = new Dictionary<string, string> { ["PATH"] = path, ["CODEX_HOME"] = "/state/codex" },
                TranscriptFormat = TranscriptFormats.Codex,
            };

            var reply = await Dispatcher(runtime, probe: new RecordingProbe(true)).DispatchAsync(Launch(request), CancellationToken.None);

            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            var started = runtime.Started.ShouldHaveSingleItem();
            started.Exe.ShouldBe(PhoneHomeCommandDispatcher.ImageCodexPath, "the fixed image path, never a PATH lookup");
            started.Exe.ShouldNotStartWith(competing);
            started.Env.ShouldBe(request.Env, "the child's environment is not rewritten");
            started.Args.ShouldBe(request.Args);
            File.Exists(marker).ShouldBeFalse("the competing codex never ran");
        }
        finally
        {
            try { Directory.Delete(competing, recursive: true); } catch (IOException) { }
        }
    }

    [Test]
    public async Task Codex_launch_reaches_the_runtime_with_the_codex_transcript_and_unchanged_launch()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(true);
        var dispatcher = Dispatcher(runtime, probe: probe);
        string[] args =
        [
            "--no-alt-screen", "--dangerously-bypass-approvals-and-sandbox", "-m", "gpt-5.5",
            "-c", "model_reasoning_effort=\"high\"", "-c", "disable_paste_burst=true",
            "-c", "developer_instructions=\"line one\nline two \\\"quoted\\\" \u00e9\"",
        ];
        var request = Request("/usr/local/bin/codex", "/work/worktrees/task-c660") with
        {
            Args = args,
            Env = new Dictionary<string, string> { ["CODEX_HOME"] = "/state/codex" },
            TranscriptEnabled = true,
            TranscriptFormat = TranscriptFormats.Codex,
            Backend = SessionBackends.PtyHost,
        };

        var reply = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);

        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        probe.Calls.ShouldBe(["codex"], "a Codex launch asks the Codex probe only");
        var started = runtime.Started.ShouldHaveSingleItem();
        started.SessionId.ShouldBe(request.SessionId);
        started.Exe.ShouldBe("/usr/local/bin/codex");
        started.TranscriptFormat.ShouldBe(TranscriptFormats.Codex);
        started.TranscriptEnabled.ShouldBeTrue();
        started.Cwd.ShouldBe("/work/worktrees/task-c660");
        started.Args.ShouldBe(args, "argv reaches the runtime byte-for-byte");
        started.Env.ShouldBe(request.Env);
        started.MemoryLimitMb.ShouldBe(0);
    }

    [Test]
    public async Task Codex_launch_is_refused_before_the_runtime_when_the_probe_says_logged_out()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(false);
        var refused = await Dispatcher(runtime, probe: probe)
            .DispatchAsync(Launch(Request("codex", "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);

        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.ProviderSignInRequired);
        refused.StatusCode.ShouldBe(409);
        refused.ErrorDetail.ShouldNotBeNull();
        refused.ErrorDetail.ShouldContain("Codex");
        refused.ErrorDetail.ShouldContain("CODEX_HOME=/state/codex");
        refused.ErrorDetail.ShouldContain("codex login --device-auth");
        refused.ErrorDetail.ShouldContain("uid 1654");
        refused.ErrorDetail.ShouldNotContain("grok login");
        refused.ErrorDetail.ShouldNotContain("claude");
        probe.Calls.ShouldBe(["codex"]);
        runtime.Mutations.ShouldBeEmpty();
    }

    [Test]
    public async Task Codex_launch_is_admitted_when_the_probe_is_signed_in_unknown_absent_or_disabled()
    {
        foreach (var loggedIn in new bool?[] { true, null })
        {
            var runtime = new RecordingRuntime();
            var probe = new RecordingProbe(loggedIn);
            var admitted = await Dispatcher(runtime, probe: probe)
                .DispatchAsync(Launch(Request("codex", "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);
            admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"loggedIn={loggedIn?.ToString() ?? "null"} must admit: {admitted.ErrorDetail}");
            probe.Calls.ShouldBe(["codex"]);
            runtime.Mutations.ShouldBe(["start"]);
        }

        var noProbeRuntime = new RecordingRuntime();
        var noProbe = await Dispatcher(noProbeRuntime)
            .DispatchAsync(Launch(Request("codex", "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);
        noProbe.Kind.ShouldBe(PhoneHomeFrameKind.Result, noProbe.ErrorDetail);
        noProbeRuntime.Mutations.ShouldBe(["start"]);

        // The setting is the kill switch: off, the same signed-out answer is never asked for.
        var disabledRuntime = new RecordingRuntime();
        var disabledProbe = new RecordingProbe(false);
        var disabled = await Dispatcher(disabledRuntime, probe: disabledProbe, codexAuthProbeEnabled: false)
            .DispatchAsync(Launch(Request("codex", "/work") with { TranscriptFormat = TranscriptFormats.Codex }), CancellationToken.None);
        disabled.Kind.ShouldBe(PhoneHomeFrameKind.Result, disabled.ErrorDetail);
        disabledProbe.Calls.ShouldBeEmpty();
        disabledRuntime.Mutations.ShouldBe(["start"]);

        // Codex's switch is its own: turning Grok's and Claude's off does not skip Codex's probe.
        var otherSwitchesProbe = new RecordingProbe(false);
        var otherSwitches = await Dispatcher(new RecordingRuntime(), probe: otherSwitchesProbe,
                claudeAuthProbeEnabled: false, grokAuthProbeEnabled: false)
            .DispatchAsync(Launch(Request("codex", "/work")), CancellationToken.None);
        otherSwitches.ErrorCode.ShouldBe(PhoneHomeProblemTypes.ProviderSignInRequired);
        otherSwitchesProbe.Calls.ShouldBe(["codex"]);
    }

    [Test]
    public async Task Codex_admission_keeps_cwd_backend_memory_custody_and_capacity_checks()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1);
        RunnerLaunchRequest Codex(string cwd = "/work") => Request("codex", cwd) with { TranscriptFormat = TranscriptFormats.Codex };

        foreach (var (label, request) in new (string, RunnerLaunchRequest)[]
                 {
                     ("windows cwd", Codex("C:\\src\\Antiphon")),
                     ("traversing cwd", Codex("/work/worktrees/../../etc")),
                     ("herdr backend", Codex() with { Backend = SessionBackends.Herdr }),
                     ("memory limit", Codex() with { MemoryLimitMb = 512 }),
                     ("custody without backend", TrackedRequest(VerificationCustodyBackends.LinuxCgroup, runtime.RunnerStoreId)
                         with { Exe = "codex", TranscriptFormat = TranscriptFormats.Codex }),
                     ("unknown format", Codex() with { TranscriptFormat = "opencode" }),
                 })
        {
            var refused = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, label);
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget, label);
        }

        runtime.Mutations.ShouldBeEmpty();

        // The positive control: the same dispatcher admits a well-formed Codex launch...
        var admitted = await dispatcher.DispatchAsync(Launch(Codex("/work/worktrees/task-c660")), CancellationToken.None);
        admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, admitted.ErrorDetail);

        // ...and then holds it to the one seat it has.
        var full = await dispatcher.DispatchAsync(Launch(Codex()), CancellationToken.None);
        full.ErrorCode.ShouldBe(PhoneHomeProblemTypes.Capacity);
        runtime.Mutations.ShouldBe(["start"]);
    }

    [Test]
    public async Task Provider_auth_operation_canonicalizes_codex_and_refuses_other_unknown_providers()
    {
        var runtime = new RecordingRuntime();
        var probe = new RecordingProbe(false);
        var dispatcher = Dispatcher(runtime, probe: probe);

        foreach (var spelling in new[] { "codex", "Codex", "CODEX" })
        {
            var answered = await dispatcher.DispatchAsync(ProviderAuth(spelling), CancellationToken.None);
            answered.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{spelling}: {answered.ErrorDetail}");
            var dto = answered.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json)!;
            dto.Provider.ShouldBe("codex", spelling);
            dto.LoggedIn.ShouldBe(false, spelling);
        }

        probe.Calls.ShouldBe(["codex", "codex", "codex"], "the probe is always asked by the canonical name");

        foreach (var other in new[] { "opencode", "codex-cli", "openai" })
        {
            var refused = await dispatcher.DispatchAsync(ProviderAuth(other), CancellationToken.None);
            refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, other);
            refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget, other);
            refused.StatusCode.ShouldBe(400, other);
            refused.ErrorDetail.ShouldNotBeNull();
            refused.ErrorDetail.ShouldContain("'codex'", customMessage: other);
        }

        probe.Calls.Count.ShouldBe(3);

        // No probe on this runner: Codex, like the others, cannot tell rather than guessing.
        var unknown = await Dispatcher(runtime).DispatchAsync(ProviderAuth("codex"), CancellationToken.None);
        unknown.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var unknownDto = unknown.Payload!.Value.Deserialize<RunnerProviderAuthDto>(PhoneHomeFraming.Json)!;
        unknownDto.Provider.ShouldBe("codex");
        unknownDto.LoggedIn.ShouldBeNull();
        unknownDto.Error.ShouldBe("probe_unavailable");
        runtime.Mutations.ShouldBeEmpty();
    }

    // --- CARD-0631 D-2/D-5: every handler fault still answers the request. ---

    [Test]
    public async Task Dispatch_replies_with_error_frame_when_handler_throws_unexpected_exception()
    {
        var faults = new (PhoneHomeOperation Op, Exception Fault)[]
        {
            (PhoneHomeOperation.Get, new System.ComponentModel.Win32Exception(2, "No such file or directory")),
            (PhoneHomeOperation.Health, new IOException("disk went away")),
            (PhoneHomeOperation.Get, new UnauthorizedAccessException("access to /work/repos denied")),
            (PhoneHomeOperation.Health, new JsonException("bad json from a child")),
        };
        foreach (var (op, fault) in faults)
        {
            var runtime = new RecordingRuntime { Fault = () => fault };
            var request = SessionRequest(op, epoch: 7);
            var reply = await Dispatcher(runtime).DispatchAsync(request, CancellationToken.None);

            var what = fault.GetType().Name;
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Error, what + " must be answered, not escape");
            reply.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RunnerInternalError, what);
            reply.StatusCode.ShouldBe(500, what);
            reply.Epoch.ShouldBe(request.Epoch, what);
            reply.RequestId.ShouldBe(request.RequestId, what);
            reply.Operation.ShouldBe(request.Operation, what);
            reply.ErrorDetail.ShouldNotBeNull();
            reply.ErrorDetail.ShouldStartWith(what + ": ");
            reply.ErrorDetail.ShouldContain(fault.Message);
            reply.ErrorDetail.ShouldNotContain("   at ");
            runtime.Mutations.ShouldBeEmpty();
        }

        // An oversized diagnostic is bounded under the default budget...
        var huge = new string('x', 200_000);
        var bounded = await Dispatcher(new RecordingRuntime { Fault = () => new IOException(huge) })
            .DispatchAsync(SessionRequest(PhoneHomeOperation.Get, epoch: 7), CancellationToken.None);
        bounded.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RunnerInternalError);
        bounded.ErrorDetail!.Length.ShouldBeLessThan(2048);
        bounded.ErrorDetail.ShouldStartWith("IOException: ");

        // ...and a tight message budget still yields a frame that fits, rather than one the
        // writer must refuse and the server never sees.
        const int budget = 600;
        var tightRequest = SessionRequest(PhoneHomeOperation.Get, epoch: 7);
        var tight = await Dispatcher(new RecordingRuntime { Fault = () => new IOException(huge) }, maxMessageUtf8Bytes: budget)
            .DispatchAsync(tightRequest, CancellationToken.None);
        tight.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        tight.ErrorCode.ShouldBe(PhoneHomeProblemTypes.RunnerInternalError);
        tight.RequestId.ShouldBe(tightRequest.RequestId);
        tight.ErrorDetail!.ShouldStartWith("IOException");
        JsonSerializer.SerializeToUtf8Bytes(tight, PhoneHomeFraming.Json).Length.ShouldBeLessThanOrEqualTo(budget);
    }

    // --- CARD-0679 D-9: a retried Launch for a session the runner already holds. ---

    [Test]
    public async Task Duplicate_launch_with_the_same_generation_returns_the_existing_session()
    {
        var logs = new List<string>();
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1, logs: logs);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc));
        var request = Request("grok", "/work") with { AcceptedStartedAt = generation };

        var first = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);
        first.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        // Capacity 1 is full with the first launch: the retry must be recognised before capacity refuses it.
        var second = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);

        second.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{second.ErrorCode}: {second.ErrorDetail}");
        var firstDto = first.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)!;
        var secondDto = second.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)!;
        secondDto.SessionId.ShouldBe(firstDto.SessionId);
        secondDto.AcceptedStartedAt.ShouldBe(firstDto.AcceptedStartedAt);
        secondDto.AcceptedStartedAt.ShouldBe(generation);
        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(1);
        runtime.List().Count.ShouldBe(1);
        lock (logs)
            logs.Count(line => line.StartsWith("[Information]", StringComparison.Ordinal)
                && line.Contains("duplicate-ack", StringComparison.Ordinal)
                && line.Contains(request.SessionId.ToString(), StringComparison.Ordinal)).ShouldBe(1, string.Join(Environment.NewLine, logs));
    }

    [Test]
    public async Task Duplicate_launch_with_another_generation_is_a_typed_409()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 2);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc));
        var request = Request("grok", "/work") with { AcceptedStartedAt = generation };
        (await dispatcher.DispatchAsync(Launch(request), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);

        var later = request with { AcceptedStartedAt = SessionGeneration.Next(generation, generation) };
        var refused = await dispatcher.DispatchAsync(Launch(later), CancellationToken.None);

        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.StatusCode.ShouldBe(409);
        // The wire value, pinned: the desktop matches on the code, never on detail text.
        refused.ErrorCode.ShouldBe("phone_home_session_already_running");
        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(1);
        runtime.List().Single().AcceptedStartedAt.ShouldBe(generation);
    }

    // --- CARD-0679 R5 repair (review 137c1631): a re-sent Launch for a session that already exited. ---

    [Test]
    public async Task Duplicate_launch_of_an_exited_session_with_the_same_generation_starts_no_second_process()
    {
        var logs = new List<string>();
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1, logs: logs);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 25, 10, 0, 0, DateTimeKind.Utc));
        var request = Request("grok", "/work") with { AcceptedStartedAt = generation };
        (await dispatcher.DispatchAsync(Launch(request), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        // The first process ran and exited before the desktop's pre-ack re-send arrived.
        runtime.MarkExited(request.SessionId, exitCode: 3, exitReason: "ProcessExited");

        var resend = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);

        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(1, "the same generation never runs twice");
        resend.Kind.ShouldBe(PhoneHomeFrameKind.Error, "the re-send is answered, not started");
        resend.StatusCode.ShouldBe(409);
        // The wire value, pinned: the desktop matches on the code, never on detail text.
        resend.ErrorCode.ShouldBe("phone_home_session_already_exited");
        var exited = resend.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)!;
        exited.SessionId.ShouldBe(request.SessionId);
        exited.Status.ShouldBe("Exited");
        exited.ExitCode.ShouldBe(3);
        exited.ExitReason.ShouldBe("ProcessExited");
        exited.AcceptedStartedAt.ShouldBe(generation);
        runtime.List().Single().Status.ShouldBe("Exited");
        lock (logs)
            logs.Count(line => line.StartsWith("[Information]", StringComparison.Ordinal)
                && line.Contains("phone_home_session_already_exited", StringComparison.Ordinal)
                && line.Contains(request.SessionId.ToString(), StringComparison.Ordinal)).ShouldBe(1, string.Join(Environment.NewLine, logs));
    }

    [Test]
    public async Task Launch_of_an_exited_session_under_a_new_generation_still_relaunches()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 25, 10, 0, 0, DateTimeKind.Utc));
        var request = Request("grok", "/work") with { AcceptedStartedAt = generation };
        (await dispatcher.DispatchAsync(Launch(request), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.MarkExited(request.SessionId, exitCode: 0, exitReason: "ProcessExited");

        // claude --resume reuses the session id under a new generation: today's relaunch stands.
        var next = request with { AcceptedStartedAt = SessionGeneration.Next(generation, generation) };
        var relaunched = await dispatcher.DispatchAsync(Launch(next), CancellationToken.None);

        relaunched.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{relaunched.ErrorCode}: {relaunched.ErrorDetail}");
        var dto = relaunched.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)!;
        dto.Status.ShouldBe("Running");
        dto.AcceptedStartedAt.ShouldBe(next.AcceptedStartedAt);
        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(2);
    }

    // --- CARD-0679 R5 repair 2 (review 18f52a40): the fence outlives the runner's session record. ---

    [Test]
    public async Task Pre_ack_resend_after_the_slot_was_released_starts_no_second_process()
    {
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, capacity: 1);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 25, 12, 0, 0, DateTimeKind.Utc));
        var request = Request("grok", "/work") with { AcceptedStartedAt = generation };
        (await dispatcher.DispatchAsync(Launch(request), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.MarkExited(request.SessionId, exitCode: 0, exitReason: "ProcessExited");
        // The seat is released before the desktop's pre-ack re-send arrives: the runner no longer lists the session.
        var released = await dispatcher.DispatchAsync(ReleaseSlot(request.SessionId), CancellationToken.None);
        released.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{released.ErrorCode}: {released.ErrorDetail}");
        runtime.List().ShouldBeEmpty();

        var resend = await dispatcher.DispatchAsync(Launch(request), CancellationToken.None);
        var older = await dispatcher.DispatchAsync(
            Launch(request with { AcceptedStartedAt = generation.AddTicks(-SessionGeneration.MicrosecondTicks) }),
            CancellationToken.None);

        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(1, "an accepted generation never starts twice");
        resend.Kind.ShouldBe(PhoneHomeFrameKind.Error, "the re-send is refused, not started");
        resend.StatusCode.ShouldBe(409);
        // The wire value, pinned: the desktop matches on the code, never on detail text.
        resend.ErrorCode.ShouldBe("phone_home_session_generation_already_accepted");
        older.Kind.ShouldBe(PhoneHomeFrameKind.Error, "an older generation than the accepted one is refused too");
        older.ErrorCode.ShouldBe("phone_home_session_generation_already_accepted");

        // A resume under a newer generation is not blocked by the fence.
        var next = await dispatcher.DispatchAsync(
            Launch(request with { AcceptedStartedAt = SessionGeneration.Next(generation, generation) }), CancellationToken.None);
        next.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{next.ErrorCode}: {next.ErrorDetail}");
        runtime.Mutations.Count(mutation => mutation == "start").ShouldBe(2);
    }

    [Test]
    public async Task Pre_ack_resend_after_a_runner_restart_starts_no_second_process()
    {
        var state = Path.Combine(Path.GetTempPath(), $"antiphon-launch-generations-{Guid.NewGuid():N}");
        try
        {
            var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 25, 12, 30, 0, DateTimeKind.Utc));
            var request = Request("grok", "/work") with { AcceptedStartedAt = generation };
            var before = new RecordingRuntime();
            (await Dispatcher(before, capacity: 1, launchGenerationsPath: state)
                .DispatchAsync(Launch(request), CancellationToken.None)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            before.Mutations.Count(mutation => mutation == "start").ShouldBe(1);

            // The runner restarts: a new process with an empty session table over the same state directory.
            var after = new RecordingRuntime();
            var restarted = Dispatcher(after, capacity: 1, launchGenerationsPath: state);
            var resend = await restarted.DispatchAsync(Launch(request), CancellationToken.None);

            after.Mutations.Count(mutation => mutation == "start").ShouldBe(0, "the generation accepted before the restart never starts again");
            resend.Kind.ShouldBe(PhoneHomeFrameKind.Error, "the re-send is refused, not started");
            resend.StatusCode.ShouldBe(409);
            resend.ErrorCode.ShouldBe("phone_home_session_generation_already_accepted");

            var next = await restarted.DispatchAsync(
                Launch(request with { AcceptedStartedAt = SessionGeneration.Next(generation, generation) }), CancellationToken.None);
            next.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{next.ErrorCode}: {next.ErrorDetail}");
            after.Mutations.Count(mutation => mutation == "start").ShouldBe(1);
        }
        finally
        {
            if (Directory.Exists(state))
                Directory.Delete(state, recursive: true);
        }
    }

    // --- CARD-0679 D-4: the mutation log line carries ids, exe basename and generations only. ---

    [Test]
    public async Task Launch_and_kill_log_lines_carry_no_argv_env_cwd_or_error_detail()
    {
        const string argSentinel = "ARG-SENTINEL-7f3c-do-not-log";
        const string envKeySentinel = "ENV_KEY_SENTINEL_7f3c";
        const string envValueSentinel = "ENV-VALUE-SENTINEL-7f3c";
        const string cwdSentinel = "/work/worktrees/task-7f3c0bad";
        var logs = new List<string>();
        var runtime = new RecordingRuntime();
        var dispatcher = Dispatcher(runtime, logs: logs);
        var generation = SessionGeneration.Normalize(new DateTime(2026, 9, 24, 11, 0, 0, DateTimeKind.Utc));
        var env = new Dictionary<string, string> { [envKeySentinel] = envValueSentinel };
        var admittedRequest = new RunnerLaunchRequest(Guid.NewGuid(), "/usr/local/bin/grok",
            ["--prompt", argSentinel], env, cwdSentinel, 80, 24) with { AcceptedStartedAt = generation };

        var admitted = await dispatcher.DispatchAsync(Launch(admittedRequest), CancellationToken.None);
        admitted.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{admitted.ErrorCode}: {admitted.ErrorDetail}");

        // A refusal whose detail text is non-empty: the line names the code, never the detail.
        var refusedRequest = admittedRequest with { SessionId = Guid.NewGuid(), Cwd = "/outside-" + cwdSentinel.TrimStart('/') };
        var refused = await dispatcher.DispatchAsync(Launch(refusedRequest), CancellationToken.None);
        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        refused.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        refused.ErrorDetail.ShouldNotBeNullOrWhiteSpace();

        var killSession = Guid.NewGuid();
        var kill = await dispatcher.DispatchAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.KillGeneration,
            JsonSerializer.SerializeToElement(
                new { sessionId = killSession, expectedAcceptedStartedAt = generation }, PhoneHomeFraming.Json)),
            CancellationToken.None);
        kill.Kind.ShouldBe(PhoneHomeFrameKind.Result, $"{kill.ErrorCode}: {kill.ErrorDetail}");

        string[] lines;
        lock (logs)
            lines = [.. logs];
        var all = string.Join(Environment.NewLine, lines);

        var admittedLine = lines.Single(line => line.Contains("Phone-home Launch", StringComparison.Ordinal)
            && line.Contains(admittedRequest.SessionId.ToString(), StringComparison.Ordinal));
        admittedLine.ShouldStartWith("[Information]");
        admittedLine.ShouldContain(" exe=grok ");
        admittedLine.ShouldContain("outcome=started");
        admittedLine.ShouldNotContain("/usr/local/bin");

        var refusedLine = lines.Single(line => line.Contains("Phone-home Launch", StringComparison.Ordinal)
            && line.Contains(refusedRequest.SessionId.ToString(), StringComparison.Ordinal));
        refusedLine.ShouldStartWith("[Information]");
        refusedLine.ShouldContain(" exe=grok ");
        refusedLine.ShouldContain($"outcome=refused:{PhoneHomeProblemTypes.UnsupportedTarget}");
        refusedLine.ShouldNotContain(refused.ErrorDetail!);
        refusedLine.ShouldNotContain("cwd must be");

        foreach (var sentinel in new[] { argSentinel, envKeySentinel, envValueSentinel, cwdSentinel, "task-7f3c0bad", "--prompt" })
            all.ShouldNotContain(sentinel, customMessage: "log leaked " + sentinel + Environment.NewLine + all);

        var killLine = lines.Single(line => line.Contains("Phone-home KillGeneration", StringComparison.Ordinal));
        killLine.ShouldStartWith("[Information]");
        killLine.ShouldContain(kill.RequestId.ToString());
        killLine.ShouldContain($"session={killSession}");
        killLine.ShouldContain("expectedGeneration=2026-09-24T11:00:00");
        killLine.ShouldContain($"outcome={KillGenerationOutcomes.Missing}");
    }

    private static PhoneHomeFrame SessionRequest(PhoneHomeOperation operation, long epoch) =>
        new(PhoneHomeFrameKind.Request, epoch, Guid.NewGuid(), operation,
            JsonSerializer.SerializeToElement(new { sessionId = Guid.NewGuid() }, PhoneHomeFraming.Json));

    private static PhoneHomeFrame ProviderAuth(string provider) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.ProviderAuth,
            System.Text.Json.JsonSerializer.SerializeToElement(new PhoneHomeProviderAuthRequest(provider), PhoneHomeFraming.Json));

    [Test]
    public async Task Host_stats_operation_answers_the_store_snapshot()
    {
        var (dispatcher, store) = HostStatsDispatcher();
        var frame = await dispatcher.DispatchAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.HostStats), CancellationToken.None);
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var dto = frame.Payload!.Value.Deserialize<RunnerHostStatsDto>(PhoneHomeFraming.Json);
        var expected = store.Snapshot();
        dto.ShouldNotBeNull();
        dto.At.ShouldBe(expected.At);
        dto.Rollups["1m"].CpuPercent!.Avg.ShouldBe(expected.Rollups["1m"].CpuPercent!.Avg);
    }

    [Test]
    public async Task Host_stats_series_answers_points_and_rejects_a_bad_window()
    {
        var (dispatcher, _) = HostStatsDispatcher();
        var good = await dispatcher.DispatchAsync(HostStatsSeriesFrame("cpu", "1m"), CancellationToken.None);
        good.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var series = good.Payload!.Value.Deserialize<RunnerHostSeriesDto>(PhoneHomeFraming.Json);
        series.ShouldNotBeNull();
        series.Points.Count.ShouldBe(2);

        var bad = await dispatcher.DispatchAsync(HostStatsSeriesFrame("cpu", "2h"), CancellationToken.None);
        bad.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        bad.StatusCode.ShouldBe(400);
        bad.ErrorCode.ShouldBe(HostStatsRoutes.InvalidQueryCode);
    }

    [Test]
    public async Task Host_stats_without_the_seam_is_unsupported()
    {
        var dispatcher = new PhoneHomeCommandDispatcher(new RecordingRuntime(), new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "/work",
            Capacity = 1,
            CapacityStatePath = TestCapacityPath(),
        });
        foreach (var operation in new[] { PhoneHomeOperation.HostStats, PhoneHomeOperation.HostStatsSeries })
        {
            var frame = await dispatcher.DispatchAsync(new PhoneHomeFrame(
                PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation), CancellationToken.None);
            frame.Kind.ShouldBe(PhoneHomeFrameKind.Error);
            frame.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedOperation);
        }
    }

    private static (PhoneHomeCommandDispatcher Dispatcher, HostStatsStore Store) HostStatsDispatcher()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new HostStatsStore(new HostStatsSettings(), time);
        store.Add(HostStatsStoreTests.Sample(0, cpu: 10));
        time.Advance(TimeSpan.FromSeconds(5));
        store.Add(HostStatsStoreTests.Sample(1, cpu: 30) with { At = time.GetUtcNow() });
        var dispatcher = new PhoneHomeCommandDispatcher(
            new RecordingRuntime(),
            new PhoneHomeSettings { Enabled = true, AllowedCwd = "/work", Capacity = 1, CapacityStatePath = TestCapacityPath() },
            hostStats: store);
        return (dispatcher, store);
    }

    private static PhoneHomeFrame HostStatsSeriesFrame(string metric, string window) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.HostStatsSeries,
            JsonSerializer.SerializeToElement(new PhoneHomeHostSeriesRequest(metric, window), PhoneHomeFraming.Json));

    /// <summary>
    /// Holds every probe until <paramref name="expected"/> launches are inside it, so they all
    /// pass any capacity check that runs before the mutation lock.
    /// </summary>
    private sealed class GateProbe(int expected) : IProviderAuthProbe
    {
        private int _entered;
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _entered) >= expected)
                _gate.TrySetResult();
            await _gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new RunnerProviderAuthDto(provider, true, "test", null, DateTimeOffset.UtcNow, null);
        }
    }

    private sealed class RecordingProbe(bool? loggedIn, string? authMethod = null, string? subscriptionType = null)
        : IProviderAuthProbe
    {
        public List<string> Calls { get; } = [];

        public Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
        {
            Calls.Add(provider);
            return Task.FromResult(new RunnerProviderAuthDto(
                provider, loggedIn, authMethod, subscriptionType, DateTimeOffset.UtcNow, loggedIn is null ? "timeout" : null));
        }
    }

    private static PhoneHomeCommandDispatcher Dispatcher(
        IPhoneHomeRuntimeSurface runtime, int capacity = 8, IProviderAuthProbe? probe = null, bool claudeAuthProbeEnabled = true,
        bool grokAuthProbeEnabled = true, bool codexAuthProbeEnabled = true,
        int maxMessageUtf8Bytes = PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes, List<string>? logs = null,
        string? launchGenerationsPath = null)
    {
        var settings = new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = "/work",
            RunnerRepository = "/work/repos/antiphon",
            Capacity = capacity,
            CapacityStatePath = TestCapacityPath(),
            ClaudeAuthProbeEnabled = claudeAuthProbeEnabled,
            GrokAuthProbeEnabled = grokAuthProbeEnabled,
            CodexAuthProbeEnabled = codexAuthProbeEnabled,
            Limits = new PhoneHomeLimits(MaxMessageUtf8Bytes: maxMessageUtf8Bytes),
        };
        // Bound from configuration, the way the runner reads it (PhoneHome:LaunchGenerationsPath).
        if (launchGenerationsPath is not null)
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["LaunchGenerationsPath"] = launchGenerationsPath })
                .Build().Bind(settings);
        return new(runtime, settings, probe, logs is null ? null : new ListLogger<PhoneHomeCommandDispatcher>(logs));
    }

    private static string TestCapacityPath() =>
        Path.Combine(Path.GetTempPath(), "antiphon-runner-tests", Guid.NewGuid().ToString("N"), "capacity");

    private static PhoneHomeFrame ReleaseSlot(Guid sessionId) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.ReleaseSlot,
            JsonSerializer.SerializeToElement(new { sessionId, reason = "test-release" }, PhoneHomeFraming.Json));

    private static RunnerLaunchRequest Request(string exe, string cwd) =>
        new(Guid.NewGuid(), exe, [], new Dictionary<string, string>(), cwd, 80, 24);

    private static PhoneHomeFrame Launch(RunnerLaunchRequest request) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.Launch,
            System.Text.Json.JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json));

    internal sealed class RecordingRuntime : IPhoneHomeRuntimeSurface
    {
        public int Owned { get; set; }
        public int KillAllCalls { get; private set; }
        public Task<int> KillAllAsync(TimeSpan timeout, CancellationToken ct)
        {
            KillAllCalls++;
            var killed = Owned;
            Owned = 0;
            return Task.FromResult(killed);
        }
        public List<string> Mutations { get; } = [];
        public List<RunnerLaunchRequest> Started { get; } = [];
        private int _startCalls;
        public int StartCalls => Volatile.Read(ref _startCalls);
        public CancellationToken StartToken { get; private set; }

        /// <summary>CARD-0631: a runtime fault Health and Get throw, standing in for an escaping handler.</summary>
        public Func<Exception>? Fault { get; set; }
        public int OwnedSessionCount => Owned;

        /// <summary>Null (the default) is a runner that advertises no custody at all.</summary>
        public string? CustodyBackend { get; init; }
        public Func<Task>? BeforeStart { get; set; }

        /// <summary>Runs under the dispatcher's lock, after every admission check and before the generation is recorded.</summary>
        public Action? BeforeAcceptance { get; set; }
        public void RequireSupportedCodexModel(RunnerLaunchRequest request) => BeforeAcceptance?.Invoke();
        public string? VerificationCustodyBackend => CustodyBackend;
        public Guid RunnerStoreId { get; } = Guid.NewGuid();

        public RunnerCapabilitiesDto Capabilities() =>
            new("InboxConhost", "inbox", "test", false, Features: [], VerificationCustodyBackend: CustodyBackend);
        public string Health() => Fault is { } fault ? throw fault() : "Healthy";
        /// <summary>CARD-0679: started sessions, keyed like the real runtime: one live session per id.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, RunnerSessionDto> _sessions = new();
        public IReadOnlyList<RunnerSessionDto> List() => [.. _sessions.Values];
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw (Fault?.Invoke() ?? new KeyNotFoundException());
        public async Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _startCalls);
            StartToken = ct;
            if (BeforeStart is { } beforeStart)
                await beforeStart();
            // The real runtime refuses a second live session with the same id.
            if (_sessions.TryGetValue(request.SessionId, out var running) && running.Status != "Exited")
                throw new InvalidOperationException($"Session '{request.SessionId}' is already running.");
            Mutations.Add("start");
            Started.Add(request);
            Owned++;
            var session = new RunnerSessionDto(request.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
                AcceptedStartedAt: request.AcceptedStartedAt);
            _sessions[request.SessionId] = session;
            return session;
        }

        /// <summary>The session's process exited; like the real runtime, it stays listed as Exited.</summary>
        public void MarkExited(Guid sessionId, int? exitCode, string exitReason)
        {
            _sessions[sessionId] = _sessions[sessionId] with { Status = "Exited", ExitCode = exitCode, ExitReason = exitReason };
            Owned--;
        }

        /// <summary>Like the real runtime (CARD-0653): an exited record is evicted and forgotten.</summary>
        public Task<RunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
        {
            Mutations.Add("release");
            return Task.FromResult(_sessions.TryRemove(sessionId, out var released)
                ? released
                : new RunnerSessionDto(sessionId, null, DateTime.UtcNow, "Exited", null, "Released", 0));
        }
        public RunnerBufferDto GetBuffer(Guid sessionId) => new(sessionId, "", 0);
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(new RunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => new(sessionId, [], 0);
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
        {
            Mutations.Add("input");
            return Task.CompletedTask;
        }
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
            Task.FromResult(new RunnerConditionalInputResult(sessionId, ConditionalInputOutcomes.Unsupported, null, null));
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
            if (!SessionGeneration.Equal(session.AcceptedStartedAt, expectedAcceptedStartedAt))
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false,
                    KillGenerationOutcomes.Mismatch, session.AcceptedStartedAt));
            if (session.Status == "Exited")
                return Task.FromResult(new RunnerKillGenerationResult(sessionId, false,
                    KillGenerationOutcomes.AlreadyExited, session.AcceptedStartedAt, session.ExitReason));

            MarkExited(sessionId, null, "test kill");
            return Task.FromResult(new RunnerKillGenerationResult(sessionId, true,
                KillGenerationOutcomes.Killed, session.AcceptedStartedAt));
        }
    }
}
