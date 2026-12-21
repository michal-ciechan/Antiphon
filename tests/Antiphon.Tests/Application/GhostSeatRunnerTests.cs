using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class GhostSeatRunnerTests
{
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
        var settings = new SessionRunnerSettings { SessionLogPath = Path.Combine(repo.WorktreeRoot, "logs") };
        await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var storeId = Guid.NewGuid();
        var storeFile = Path.Combine(repo.WorktreeRoot, "registration-store");
        await File.WriteAllTextAsync(storeFile, storeId.ToString("D"));
        var dispatcher = new PhoneHomeCommandDispatcher(new PhoneHomeRuntimeAdapter(runtime, RunnerBuildIdentity.Resolve()),
            new PhoneHomeSettings { AllowedCwd = repo.WorktreeRoot, StoreIdPath = storeFile });
        dispatcher.UseWorkspace(workspace);
        var generation = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var sessionId = Guid.NewGuid();
        var child = new RunnerSeatReleaseFixture.LiveSeat.NativeChild();
        var hub = new SessionRunnerEventHub();
        var session = new SessionRunnerRuntime.RunnerSession(sessionId, settings, hub, NullLogger.Instance);
        session.BindChildForTest(child, new TranscriptTailer(sessionId, path, hub, NullLogger.Instance), generation);
        session.RetainCheckout(path);
        runtime.Track(session);
        var seat = new GhostSeatBinding(sessionId, taskId, path, storeId, generation);
        var baseline = tip;
        var remote = tip;

        async Task<bool> CleanAsync()
        {
            var payload = JsonSerializer.SerializeToElement(new PhoneHomeWorkspacePublishRequest(
                path, branch, baseline, remote, false, seat), PhoneHomeFraming.Json);
            var reply = await dispatcher.DispatchAsync(new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(),
                PhoneHomeOperation.WorkspacePublish, payload), default);
            return reply.Kind == PhoneHomeFrameKind.Result && reply.Payload?.Deserialize<PhoneHomeWorkspacePublishResponse>(
                PhoneHomeFraming.Json) is { Dirty: false, Relation: "equal", DescendsFromBaseline: true, Refusal: null, Pushed: false }
                mirror && mirror.Tip == tip && mirror.Seat == seat;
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
            case "replacement":
                if (change == "replacement") session.BindAcceptedGeneration(generation.AddMinutes(1));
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
                child.Kills.ShouldBe(0, "the command may only stop the inspected generation");
                runtime.List().ShouldHaveSingleItem().AcceptedStartedAt.ShouldBe(generation.AddMinutes(1));
                reply.Kind.ShouldBe(PhoneHomeFrameKind.Error);
                return;
        }

        (await CleanAsync()).ShouldBeFalse(change);
        child.Kills.ShouldBe(0);
    }
}
