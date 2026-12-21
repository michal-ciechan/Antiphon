using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class GhostSeatRunnerTests
{
    [Test]
    public async Task Timed_out_release_queued_behind_mutation_cannot_kill_a_delivered_turn()
    {
        using var repo = new ScratchGitRepo("ghost-delay");
        await repo.CommitFileAsync("source", "baseline");
        var runner = GhostSeatReleaseTests.MirrorRunner.Create();
        runner.Tip = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        await using var world = await GhostSeatReleaseTests.World.StartAsync(runner: runner);
        var workspace = new RunnerWorkspaceService(repo.Path, repo.WorktreeRoot);
        var task = await world.SeedFailedAsync(30, null, null, root: workspace.WorktreeRoot);
        await repo.GitAsync("worktree", "add", "-b", task.WorktreeBranch!, task.RemoteWorktreePath!);
        await using var native = new GhostNativeSeat(repo.WorktreeRoot, world.SessionId, task.CreatedAt, AgentKind.ClaudeCode);
        await native.StartAsync();
        native.Session.RetainCheckout(task.RemoteWorktreePath!);
        await world.BindTranscriptAsync(native);
        var storeFile = Path.Combine(repo.WorktreeRoot, "registration-store");
        await File.WriteAllTextAsync(storeFile, runner.StoreId.ToString("D"));
        var dispatcher = new PhoneHomeCommandDispatcher(new PhoneHomeRuntimeAdapter(native.Runtime, RunnerBuildIdentity.Resolve()),
            new PhoneHomeSettings { AllowedCwd = repo.WorktreeRoot, StoreIdPath = storeFile });
        dispatcher.UseWorkspace(workspace);
        runner.Inspect = async read =>
        {
            var reply = await dispatcher.DispatchAsync(new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
                PhoneHomeOperation.WorkspacePublish, JsonSerializer.SerializeToElement(read, PhoneHomeFraming.Json)), default);
            return reply.Payload!.Value.Deserialize<PhoneHomeWorkspacePublishResponse>(PhoneHomeFraming.Json)!;
        };

        var clock = new FakeTimeProvider();
        using var socket = new PhoneHomeTestWebSocket();
        await using var connection = new PhoneHomeLiveConnection("server2", runner.StoreId, Guid.NewGuid(),
            1, socket, new(), clock, capabilities: dispatcher.Capabilities());
        var mutation = (SemaphoreSlim)typeof(PhoneHomeCommandDispatcher).GetProperty("MutationLock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(dispatcher)!;
        Task<PhoneHomeFrame>? delayed = null;
        string? timeout = null;
        world.Client.ReleaseSlotOverride = async () =>
        {
            await mutation.WaitAsync();
            var sent = new PhoneHomeRunnerClient(connection).ReleaseGhostSlotAsync(runner.Releases.Single(), default);
            delayed = dispatcher.DispatchAsync(socket.Sent.Single(), default);
            clock.Advance(PhoneHomeLiveConnection.RequestTimeoutFor(PhoneHomeOperation.ReleaseGhostSlot));
            try { await sent; }
            catch (PhoneHomeTransportException ex) { timeout = ex.Code; throw; }
            throw new InvalidOperationException("release unexpectedly replied");
        };
        try
        {
            await world.RetireAsync();
            timeout.ShouldBe(PhoneHomeProblemTypes.RequestTimeout);
            delayed.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            world.Queue.GetLock(world.SessionId).CurrentCount.ShouldBe(1);
            await world.DeliverAsync(native);
        }
        finally
        {
            if (mutation.CurrentCount == 0) mutation.Release();
            if (delayed is not null) await delayed;
        }
        native.Child.Kills.ShouldBe(0, "the command outlived the server waiter and a new prompt was delivered");
        (await delayed).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        native.Runtime.List().ShouldHaveSingleItem().AcceptedStartedAt.ShouldBe(task.CreatedAt);
    }

    [Test]
    public async Task Exact_advertisement_leaves_remote_only_commit_off_the_server()
    {
        using var server = await ScratchGitRepo.CreateSeededWithOriginAsync("ghost-server", "source", "baseline");
        using var runner = new ScratchGitRepo("ghost-writer");
        await runner.CommitFileAsync("source", "new work");
        var tip = (await runner.GitReadAsync("rev-parse", "HEAD")).Trim();
        var fullRef = "refs/heads/" + RemoteWorkspaceService.OwnedBranch(Guid.NewGuid());
        await runner.GitAsync("push", server.BareOrigin!, "HEAD:" + fullRef);

        var git = new TaskProgressGit(new RepositoryMutationLease(new LandingGit()));
        var fingerprint = (await git.EndpointFingerprintAsync(server.Path, default)).ShouldNotBeNull();
        var observed = await git.ReadAdvertisedRefAsync(server.Path, fullRef, fingerprint, default);
        observed.State.ShouldBe(ProgressRemoteState.Present);
        observed.Sha.ShouldBe(tip);
        observed.ObservationRef.ShouldBeNull();
        (await ScratchGitRepo.GitInAsync(server.Path, "cat-file", "-e", tip)).Ok.ShouldBeFalse();
        (await server.GitReadAsync("for-each-ref", TaskProgressGit.ProgressRefPrefix)).ShouldBeEmpty();
    }

    [Test]
    [Arguments("untracked")]
    [Arguments("assume-unchanged")]
    [Arguments("skip-worktree")]
    [Arguments("checkout")]
    [Arguments("generation")]
    [Arguments("store")]
    [Arguments("replacement")]
    [Arguments("release")]
    [Arguments("input")]
    [Arguments("turn")]
    [Arguments("ancestry")]
    [Arguments("unpushed")]
    public async Task Only_the_bound_clean_session_can_release(string change)
    {
        using var repo = new ScratchGitRepo("ghost-seat");
        await repo.CommitFileAsync("source", "baseline");
        var taskId = Guid.NewGuid();
        var branch = RemoteWorkspaceService.OwnedBranch(taskId);
        var workspace = new RunnerWorkspaceService(repo.Path, repo.WorktreeRoot);
        var path = Path.Combine(workspace.WorktreeRoot, RemoteWorkspaceService.MirrorName(taskId));
        await repo.GitAsync("worktree", "add", "-b", branch, path);
        var tip = (await repo.GitReadAsync("rev-parse", "HEAD")).Trim();
        var generation = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var sessionId = Guid.NewGuid();
        await using var native = new GhostNativeSeat(repo.WorktreeRoot, sessionId, generation, AgentKind.ClaudeCode);
        await native.StartAsync();
        var runtime = native.Runtime;
        var storeId = Guid.NewGuid();
        var storeFile = Path.Combine(repo.WorktreeRoot, "registration-store");
        await File.WriteAllTextAsync(storeFile, storeId.ToString("D"));
        var dispatcher = new PhoneHomeCommandDispatcher(new PhoneHomeRuntimeAdapter(runtime, RunnerBuildIdentity.Resolve()),
            new PhoneHomeSettings { AllowedCwd = repo.WorktreeRoot, StoreIdPath = storeFile });
        dispatcher.UseWorkspace(workspace);
        var child = native.Child;
        var session = native.Session;
        session.RetainCheckout(path);
        var seat = new GhostSeatBinding(sessionId, taskId, path, storeId, generation);
        var baseline = tip;
        var remote = tip;

        async Task<bool> CleanAsync()
        {
            var payload = JsonSerializer.SerializeToElement(new PhoneHomeWorkspacePublishRequest(
                path, branch, baseline, remote, false, seat), PhoneHomeFraming.Json);
            var reply = await dispatcher.DispatchAsync(new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
                PhoneHomeOperation.WorkspacePublish, payload), default);
            if (reply.Kind != PhoneHomeFrameKind.Result || reply.Payload?.Deserialize<PhoneHomeWorkspacePublishResponse>(
                PhoneHomeFraming.Json) is not { Dirty: false, Relation: "equal", DescendsFromBaseline: true, Refusal: null,
                    Pushed: false, Seat.Revision: { } revision } mirror || mirror.Tip != tip)
                return false;
            mirror.Seat.ShouldBe(seat with { Revision = revision });
            seat = mirror.Seat;
            return true;
        }

        (await CleanAsync()).ShouldBeTrue("valid owned mirror, live session and matching origin");
        switch (change)
        {
            case "untracked":
                await repo.GitAsync("config", "status.showUntrackedFiles", "no");
                await File.WriteAllTextAsync(Path.Combine(path, "draft"), "untracked");
                break;
            case "assume-unchanged":
            case "skip-worktree":
                (await ScratchGitRepo.GitInAsync(path, "update-index", "--" + change, "source")).Ok.ShouldBeTrue();
                await File.WriteAllTextAsync(Path.Combine(path, "source"), "edited");
                break;
            case "checkout": session.RetainCheckout(repo.Path); break;
            case "generation": session.BindAcceptedGeneration(generation.AddMinutes(1)); break;
            case "store": seat = seat with { RunnerStoreId = Guid.NewGuid() }; break;
            case "ancestry": baseline = new string('c', 40); break;
            case "unpushed": remote = new string('d', 40); break;
            case "release":
            case "input":
            case "turn":
            case "replacement":
                if (change == "replacement") session.BindAcceptedGeneration(generation.AddMinutes(1));
                if (change == "input")
                {
                    await runtime.SendInputAsync(sessionId, "unflushed", default);
                    await runtime.SendInputAsync(sessionId, "\r", default);
                    native.Snapshot().LastSequence.ShouldBe(2);
                }
                if (change == "turn")
                {
                    await native.AppendPromptAsync("new turn");
                    await File.AppendAllTextAsync(native.FilePath,
                        """{"type":"assistant","uuid":"end2","message":{"role":"assistant","content":[],"stop_reason":"end_turn"}}""" + "\n");
                    await native.PollAsync();
                    native.Snapshot().LastSequence.ShouldBe(4);
                    runtime.GetWorkingVerdict(sessionId).ShouldBe(TranscriptWorkingState.WorkingVerdict.Idle);
                }
                var payload = JsonSerializer.SerializeToElement(new GhostSlotReleaseRequest(seat, "ghost sweep"), PhoneHomeFraming.Json);
                var reply = await dispatcher.DispatchAsync(new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
                    PhoneHomeOperation.ReleaseGhostSlot, payload), default);
                if (change == "release")
                {
                    reply.Kind.ShouldBe(PhoneHomeFrameKind.Result);
                    reply.Payload?.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)?.AcceptedStartedAt.ShouldBe(generation);
                    child.Kills.ShouldBe(1);
                    runtime.List().ShouldBeEmpty();
                    return;
                }
                child.Kills.ShouldBe(0, "the command may only stop the inspected generation, input and turn");
                runtime.List().ShouldHaveSingleItem().AcceptedStartedAt.ShouldBe(change == "replacement" ? generation.AddMinutes(1) : generation);
                reply.Kind.ShouldBe(PhoneHomeFrameKind.Error);
                return;
        }

        (await CleanAsync()).ShouldBeFalse(change);
        child.Kills.ShouldBe(0);
    }
}
