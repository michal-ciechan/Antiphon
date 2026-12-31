using Antiphon.Server.Composition;
using System.Collections.Concurrent;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner;
using ScratchGit = Antiphon.SessionRunner.Tests.ScratchGit;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0727 V-2. Two runner ids on the real dispatcher graph. Default placement admits Claude
/// Code (and Grok and Codex workers); Raw is excluded as kind_not_supported, so the new task is
/// Claude Code. The phone-home host keeps a fake clock so its lease does not expire during the
/// queue's wall-clock confirm; the harness stays on the system clock so that confirm can finish.
/// </summary>
[Category("Integration")]
public sealed partial class PhoneHomeRollingRunnerTests
{
    // Operation 32 before the commit list was added. Detach and sequencer refusals
    // returned before reading HEAD. Exercise the actual missing JSON member.
    private sealed class ListlessPublisher(string? tip, string relation, string? refusal) : IRunnerMirrorPublisher
    {
        public Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
            AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                tip, relation, descendsFromBaseline = tip is null ? (bool?)null : true,
                dirty = false, pushed = false, refusal,
            }, PhoneHomeFraming.Json).Deserialize<PhoneHomeWorkspacePublishResponse>(PhoneHomeFraming.Json));
    }

    [Test]
    [Arguments("published", AgentTaskRole.Review)]
    [Arguments("master", AgentTaskRole.Review)]
    [Arguments("pin", AgentTaskRole.Custom)]
    [Arguments("landing", AgentTaskRole.Code)]
    [Arguments("behind", AgentTaskRole.Code)]
    [Arguments("rebase", AgentTaskRole.Custom)]
    [Arguments("master-only", AgentTaskRole.Code)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Final_listless_reply_warns_once(string ending, AgentTaskRole role)
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(role);
        var git = world.Git;
        var pushed = role == AgentTaskRole.Code ? await git.RunnerPushAsync("first.txt", "first") : git.Baseline;
        var tip = git.Baseline;
        if (ending is "master" or "landing" or "master-only")
        {
            await git.EnsureRunnerAsync();
            if (ending != "master-only") ScratchGit.Detach(git.Runner);
            File.WriteAllText(Path.Combine(git.Runner, "land.txt"), "land");
            tip = ScratchGit.CommitPath(git.Runner, "land.txt", "land", "c0837");
            ScratchGit.Push(git.Runner, "HEAD:refs/heads/master");
            ScratchGit.RefSha(git.Origin, "refs/heads/master").ShouldBe(tip);
        }
        var reply = ending switch
        {
            "behind" => new ListlessPublisher(tip, "behind", null),
            "master-only" => new ListlessPublisher(tip, "descends", null),
            "rebase" => new ListlessPublisher(null, "unknown", "sequencer_active"),
            _ => new ListlessPublisher(null, "unknown", "not_on_branch"),
        };
        world.ConfigureServices = services => services.AddScoped(_ => git.Service(publisher: reply));
        await world.RestartServicesAsync();

        await world.SettleAsync(RunnerSettlementWorld.Report("Work complete."));

        var note = (await world.NoteAsync())!.Body;
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, note);
        ScratchGit.Head(git.Worktree).ShouldBe(pushed);
        note.Split("commits could not be checked").Length.ShouldBe(2, note);
        note.ShouldNotContain("commits not pushed");
        note.ShouldNotContain("cherry-pick");
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("commits could not be checked")).ShouldBe(1);
    }

    [Test]
    [Arguments("diverged", RemoteSettlementSyncReasons.MirrorDiverged)]
    [Arguments("behind", RemoteSettlementSyncReasons.MirrorDiverged)]
    [Arguments("descends", RemoteSettlementSyncReasons.MirrorPublishFailed)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Final_listless_first_push_still_blocks(string relation, string reason)
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var reply = new ListlessPublisher(new string('a', 40), relation, null);
        world.ConfigureServices = services => services.AddScoped(_ => world.Git.Service(publisher: reply));
        await world.RestartServicesAsync();
        await world.SettleAsync(RunnerSettlementWorld.Report("Work complete."));
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(reason);
    }

    [Test]
    [Arguments("caller-gone", AgentTaskStatus.Canceled)]
    [Arguments("silent", AgentTaskStatus.Canceled)]
    [Arguments("failed", AgentTaskStatus.Failed)]
    [Arguments("blocked", AgentTaskStatus.Blocked)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Final_stop_is_committed_before_inspection(string ending, AgentTaskStatus expected)
    {
        await using var rolling = await RollingWorld.StartAsync();
        await using var world = await RunnerSettlementWorld.CreateAsync(profiled: ending == "failed");
        var clock = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        world.ConfigureServices = services =>
        {
            services.AddSingleton<ISessionRunnerDirectory>(rolling.RunnerDirectory);
            // Measure one real silent cancel. The report cases exercise the exact deadline in virtual time.
            if (ending != "silent") services.AddSingleton<TimeProvider>(clock);
        };
        await world.RestartServicesAsync();
        var inspecting = new TaskCompletionSource<PhoneHomeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        rolling.PeerA.SilentWhen(frame => frame.Operation == PhoneHomeOperation.WorkspacePublish
            && inspecting.TrySetResult(frame));
        using var caller = new CancellationTokenSource();
        await using var scope = world.Services.CreateAsyncScope();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Task stop = expected == AgentTaskStatus.Canceled
            ? scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(world.TaskId, caller.Token, "Stop here.")
            : world.SettleAsync("Stop here.\n" + DelegationReportFormatter.ReportToken(world.TaskId, ending));
        var frame = await inspecting.Task.WaitAsync(RunnerSyncKit.SliceReturnGuard);
        await world.ReloadAsync();
        var saved = world.Task.Status;
        var observedAt = timer.ElapsedMilliseconds;
        var pending = await world.NoteAsync();
        var obligation = (await world.ObligationsAsync()).SingleOrDefault();
        const string missing = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa unfinished work";
        if (ending == "caller-gone") caller.Cancel();
        // Release the old path too, so the red assertion never leaves an inspection running.
        if (ending == "caller-gone" || saved != expected)
            await rolling.PeerA.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch,
                frame.RequestId, frame.Operation, JsonSerializer.SerializeToElement(
                    new PhoneHomeWorkspacePublishResponse(missing[..40], "descends", true, false, false, null, [missing]),
                    PhoneHomeFraming.Json)));
        else if (ending != "silent")
            clock.Advance(TimeSpan.FromSeconds(15));
        try { await stop.WaitAsync(RunnerSyncKit.SliceReturnGuard); }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
        Console.WriteLine($"C0837 stop={ending} elapsedMs={timer.ElapsedMilliseconds} savedAtInspection={saved} observedMs={observedAt}");
        saved.ShouldBe(expected);
        stop.IsCompletedSuccessfully.ShouldBeTrue();
        if (expected == AgentTaskStatus.Canceled)
            world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldContain(world.SessionId);
        pending.ShouldBeNull();
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(expected);
        var warning = ending == "caller-gone" ? missing : "could not be inspected";
        var note = (await world.NoteAsync()).ShouldNotBeNull();
        note.Body.ShouldContain("Stop here.");
        note.Body.Split(warning).Length.ShouldBe(2, note.Body);
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Warning && e.Detail.Contains(warning)).ShouldBe(1);
        rolling.PeerA.RequestCount(PhoneHomeOperation.WorkspacePublish).ShouldBe(1);
        frame.Payload!.Value.Deserialize<PhoneHomeWorkspacePublishRequest>(PhoneHomeFraming.Json)!.Publish.ShouldBeFalse();
        obligation.ShouldNotBeNull();
        obligation.QueueMessageId.ShouldBeNull();
        note.SourceLandNotificationId.ShouldBe(obligation.Id);
        var savedNote = (await world.ObligationsAsync()).Single();
        savedNote.Body.ShouldBe(note.Body);
        savedNote.CompletionSnapshotJson.ShouldBe(obligation.CompletionSnapshotJson);
        TaskCompletionNotification.TryReadSnapshot(savedNote.CompletionSnapshotJson).ShouldNotBeNull().Status.ShouldBe(expected);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Final_cancel_with_runner_away()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        await using var scope = world.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        await service.CancelAsync(world.TaskId, default, "Stop here.");
        Console.WriteLine($"C0837 stop=away elapsedMs={timer.ElapsedMilliseconds}");
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(AgentTaskStatus.Canceled);
        (await world.NoteAsync())!.Body.ShouldContain("could not be inspected");
    }

    [Test]
    [Arguments("pin", AgentTaskRole.Custom, "detached")]
    [Arguments("master", AgentTaskRole.Review, "detached")]
    [Arguments("behind", AgentTaskRole.Code, "behind")]
    [Arguments("diverged", AgentTaskRole.Code, "diverged")]
    [Arguments("rebase", AgentTaskRole.Custom, "rebase")]
    [Arguments("dirty", AgentTaskRole.Investigate, "dirty")]
    [Arguments("dirty-pushed", AgentTaskRole.Code, "dirty")]
    [Arguments("unavailable", AgentTaskRole.Review, "could not be inspected")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Repair_warns_once_without_missing_commits(string scenario, AgentTaskRole role, string warning)
    {
        await using var rolling = await RollingWorld.StartAsync(new RollingOptions { PeerBWorkspacePublish = false });
        await using var world = await RunnerSettlementWorld.CreateAsync(role);
        var git = world.Git;
        var published = role == AgentTaskRole.Code ? await git.RunnerPushAsync("first.txt", "first") : git.Baseline;
        var mirror = await ConnectMirrorAsync(world, rolling, scenario == "unavailable");
        switch (scenario)
        {
            case "pin":
                ScratchGit.Detach(mirror);
                break;
            case "master":
                ScratchGit.Detach(mirror);
                File.WriteAllText(Path.Combine(mirror, "land.txt"), "land");
                var landed = ScratchGit.CommitPath(mirror, "land.txt", "land from mirror", "c0837");
                ScratchGit.Push(mirror, "HEAD:refs/heads/master");
                ScratchGit.RefSha(git.Origin, "refs/heads/master").ShouldBe(landed);
                break;
            case "behind":
                ScratchGit.ResetHard(mirror, git.Baseline);
                break;
            case "diverged":
                ScratchGit.ResetHard(mirror, git.Baseline);
                File.WriteAllText(Path.Combine(mirror, "other.txt"), "other");
                ScratchGit.CommitPath(mirror, "other.txt", "other branch", "c0837");
                ScratchGit.Push(mirror, git.FullRef + ":refs/heads/rescue");
                break;
            case "rebase":
                Directory.CreateDirectory(Path.Combine(ScratchGit.GitDir(mirror), "rebase-merge"));
                break;
            case "dirty":
            case "dirty-pushed":
                File.WriteAllText(Path.Combine(mirror, "unfinished.txt"), "unfinished");
                break;
        }

        await world.SettleAsync(RunnerSettlementWorld.Report("Work complete."));

        var note = (await world.NoteAsync())!.Body;
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, note);
        ScratchGit.Head(git.Worktree).ShouldBe(published);
        note.ShouldNotContain("commits not pushed");
        note.ShouldNotContain("cherry-pick");
        note.ShouldContain(warning);
        note.Split("Runner mirror ").Length.ShouldBe(2, note);
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("Runner mirror ") && e.Detail.Contains(warning)).ShouldBe(1);
    }

    [Test]
    [Arguments("failed", AgentTaskStatus.Failed)]
    [Arguments("blocked", AgentTaskStatus.Blocked)]
    [Arguments("canceled", AgentTaskStatus.Canceled)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Repair_names_unpushed_work_without_publishing_it(string verdict, AgentTaskStatus expected)
    {
        await using var rolling = await RollingWorld.StartAsync();
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var mirror = await ConnectMirrorAsync(world, rolling);
        File.WriteAllText(Path.Combine(mirror, "local.txt"), "local");
        var sha = ScratchGit.CommitPath(mirror, "local.txt", "unfinished work", "c0837");
        if (expected == AgentTaskStatus.Canceled)
        {
            await using var scope = world.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(world.TaskId, default, "Stop here.");
            await world.ReloadAsync();
        }
        else
            await world.SettleAsync("Stop here.\n" + DelegationReportFormatter.ReportToken(world.TaskId, verdict));

        world.Task.Status.ShouldBe(expected);
        ScratchGit.Head(mirror).ShouldBe(sha);
        ScratchGit.Head(world.Git.Worktree).ShouldBe(world.Git.Baseline);
        ScratchGit.RefSha(world.Git.Origin, world.Git.FullRef).ShouldBe(world.Git.Baseline);
        var line = $"1 commits not pushed: {sha} unfinished work";
        var note = await world.NoteAsync();
        note.ShouldNotBeNull();
        note.Body.ShouldContain("Stop here.");
        note.Body.Split(line).Length.ShouldBe(2, note.Body);
        (await world.EventsAsync()).Count(e => e.Type == AgentTaskEventType.Warning && e.Detail.Contains(line)).ShouldBe(1);
        var request = rolling.PeerA.Incoming.Single(f => f.Operation == PhoneHomeOperation.WorkspacePublish)
            .Payload!.Value.Deserialize<PhoneHomeWorkspacePublishRequest>(PhoneHomeFraming.Json)!;
        request.Publish.ShouldBeFalse();
    }

    private static async Task<string> ConnectMirrorAsync(RunnerSettlementWorld world, RollingWorld rolling,
        bool unavailable = false)
    {
        var mirror = await CreatePublishMirrorAsync(world.Git);
        var dispatcher = PublishDispatcher(world.Git);
        rolling.PeerA.Reply = frame => frame.Operation == PhoneHomeOperation.WorkspacePublish
            ? dispatcher.DispatchAsync(frame, CancellationToken.None).GetAwaiter().GetResult()
            : null;
        await using var db = world.CreateContext();
        var task = await db.AgentTasks.SingleAsync();
        task.RemoteWorktreePath = mirror;
        if (unavailable) task.RunnerId = RollingRunnerSettings.Server2Temp;
        await db.SaveChangesAsync();
        world.ConfigureServices = services =>
        {
            services.AddSingleton<ISessionRunnerDirectory>(rolling.RunnerDirectory);
            services.AddScoped(_ => PublishSync(world.Git, rolling.RunnerDirectory));
        };
        await world.RestartServicesAsync();
        return mirror;
    }

    [Test]
    [Arguments("partial")]
    [Arguments("detached")]
    [Arguments("rebase")]
    [Arguments("dirty")]
    [Arguments("pushed")]
    [Arguments("other-ref")]
    [Arguments("other-patch")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C0837_Settlement_accounts_for_mirror_commits_on_origin(string scenario)
    {
        await using var rolling = await RollingWorld.StartAsync();
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var git = world.Git;
        var published = scenario is "detached" or "rebase" or "dirty"
            ? git.Baseline : await git.RunnerPushAsync("first.txt", "first");
        var mirror = await ConnectMirrorAsync(world, rolling);

        static string Commit(string path, string subject)
        {
            File.WriteAllText(Path.Combine(path, "README.md"), subject + "\n");
            return ScratchGit.CommitPath(path, "README.md", subject, "c0837");
        }

        var missing = new List<string>();
        if (scenario != "pushed")
        {
            // The stopped commit must be recoverable from the rebase, even if no branch names it.
            if (scenario == "rebase") ScratchGit.Detach(mirror);
            var local = Commit(mirror, "second slice");
            if (scenario == "other-ref")
                ScratchGit.Push(git.Runner, git.FullRef + ":refs/heads/rescue");
            else if (scenario == "other-patch")
            {
                // Same diff, different parent. Only a different origin branch contains the patch.
                Commit(git.Runner, "second slice").ShouldNotBe(local);
                ScratchGit.Push(git.Runner, "refs/heads/runner-repository:refs/heads/rescue");
            }
            else
                missing.Add(local + " second slice");

            if (scenario == "detached")
            {
                ScratchGit.DetachAt(mirror, git.Baseline);
                missing.Add(Commit(mirror, "detached work") + " detached work");
            }
            if (scenario == "rebase")
            {
                var onto = Commit(git.Runner, "conflicting upstream");
                ScratchGit.Push(git.Runner, "refs/heads/runner-repository:refs/heads/master");
                (await git.TryRunAsync(mirror, "rebase", onto)).ShouldBe(1);
                ScratchGit.Head(mirror).ShouldBe(onto);
                Directory.Exists(Path.Combine(ScratchGit.GitDir(mirror), "rebase-merge")).ShouldBeTrue();
            }
            if (scenario == "dirty")
                File.WriteAllText(Path.Combine(mirror, "unfinished.txt"), "unfinished");
        }
        var head = ScratchGit.Head(mirror);

        await world.SettleAsync(RunnerSettlementWorld.Report("Work complete."));

        ScratchGit.RefSha(git.Origin, git.FullRef).ShouldBe(published, "settlement must not push unfinished work");
        ScratchGit.Head(mirror).ShouldBe(head);
        var sync = world.Evidence()!.RemoteSync!;
        (sync.UnpublishedCommits ?? []).Order().ShouldBe(missing.Order());
        var note = (await world.NoteAsync())!.Body;
        var events = await world.EventsAsync();
        if (missing.Count == 0)
        {
            world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, note);
            sync.ConfirmedSha.ShouldBe(published);
            note.ShouldNotContain("commits not pushed");
            events.ShouldNotContain(e => e.Detail.Contains("commits not pushed"));
        }
        else
        {
            world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, note);
            world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
            sync.State.ShouldBe(RemoteSettlementSyncState.Refused);
            sync.ConfirmedSha.ShouldBeNull();
            ScratchGit.Head(git.Worktree).ShouldBe(git.Baseline);
            note.ShouldContain(mirror);
            note.ShouldContain($"{missing.Count} commits not pushed:");
            foreach (var entry in missing)
            {
                note.ShouldContain(entry);
                events.ShouldContain(e => e.Type == AgentTaskEventType.Warning && e.Detail.Contains(entry));
            }
            if (scenario == "rebase") note.ShouldContain("sequencer_active");
            if (scenario == "detached") note.ShouldContain("not_on_branch");
        }
        sync.MirrorSha.ShouldBe(head);
        rolling.PeerA.RequestCount(PhoneHomeOperation.WorkspacePublish).ShouldBe(1);
    }

    [Test]
    [Timeout(120_000)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Settlement_publishes_unpushed_mirror_through_operation_32_and_runner_dispatcher()
    {
        await using var rolling = await RollingWorld.StartAsync();
        await using var git = await RunnerSyncKit.SyncWorld.CreateAsync();
        var mirror = await CreatePublishMirrorAsync(git);
        File.WriteAllText(Path.Combine(mirror, "publish.txt"), "runner work");
        await git.RunAsync(mirror, "add", "publish.txt");
        await git.RunAsync(mirror, "commit", "-m", "runner work");
        var tip = await git.RunAsync(mirror, "rev-parse", "HEAD");
        var dispatcher = PublishDispatcher(git);
        rolling.PeerB.Reply = frame => frame.Operation == PhoneHomeOperation.WorkspacePublish
            ? dispatcher.DispatchAsync(frame, CancellationToken.None).GetAwaiter().GetResult()
            : null;
        git.Task.RunnerId = RollingRunnerSettings.Server2Temp;
        git.Task.RemoteWorktreePath = mirror;

        var result = await PublishSync(git, rolling.RunnerDirectory).SyncAsync(git.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        result.MirrorPushed.ShouldBeTrue();
        result.DesktopAfterSha.ShouldBe(tip);
        (await git.HeadAsync()).ShouldBe(tip);
        (await git.RunAsync(git.Origin, "rev-parse", git.Branch)).ShouldBe(tip);
        var request = rolling.PeerB.Incoming.Single(f => f.Operation == PhoneHomeOperation.WorkspacePublish)
            .Payload!.Value.Deserialize<PhoneHomeWorkspacePublishRequest>(PhoneHomeFraming.Json)!;
        request.Path.ShouldBe(mirror);
        request.Branch.ShouldBe(git.Branch);
        request.BaselineSha.ShouldBe(git.Baseline);
        request.RemoteSha.ShouldBe(git.Baseline);
        request.Publish.ShouldBeTrue();
        rolling.PeerA.RequestCount(PhoneHomeOperation.WorkspacePublish).ShouldBe(0);
    }

    [Test]
    [Timeout(120_000)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Runner_without_publish_feature_never_receives_operation_32()
    {
        await using var rolling = await RollingWorld.StartAsync(new RollingOptions { PeerBWorkspacePublish = false });
        await using var git = await RunnerSyncKit.SyncWorld.CreateAsync();
        var mirror = await CreatePublishMirrorAsync(git);
        File.WriteAllText(Path.Combine(mirror, "unpublished.txt"), "runner work");
        await git.RunAsync(mirror, "add", "unpublished.txt");
        await git.RunAsync(mirror, "commit", "-m", "runner work");
        git.Task.RunnerId = RollingRunnerSettings.Server2Temp;
        git.Task.RemoteWorktreePath = mirror;

        var result = await PublishSync(git, rolling.RunnerDirectory).SyncAsync(git.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
        rolling.PeerB.RequestCount(PhoneHomeOperation.WorkspacePublish).ShouldBe(0);
        (await git.HeadAsync()).ShouldBe(git.Baseline);
    }

    private static async Task<string> CreatePublishMirrorAsync(RunnerSyncKit.SyncWorld git)
    {
        await git.EnsureRunnerAsync();
        await git.RunAsync(git.Runner, "checkout", "-b", "runner-repository", "origin/master");
        var mirror = Path.Combine(git.Root, "worktrees", RemoteWorkspaceService.MirrorName(git.TaskId));
        Directory.CreateDirectory(Path.GetDirectoryName(mirror)!);
        await git.RunAsync(git.Runner, "worktree", "add", mirror, git.Branch);
        return mirror;
    }

    private static PhoneHomeCommandDispatcher PublishDispatcher(RunnerSyncKit.SyncWorld git) =>
        new(new PublishRuntime(), new PhoneHomeSettings
        {
            AllowedCwd = git.Root,
            RunnerRepository = git.Runner,
            RunnerCloneSource = git.Origin,
            CapacityStatePath = Path.Combine(git.Root, "runner-capacity"),
        });

    private static RemoteWorkspaceService PublishSync(
        RunnerSyncKit.SyncWorld git, ISessionRunnerDirectory directory) =>
        new(directory, git.Git, NullLogger<RemoteWorkspaceService>.Instance, git.Git, git.Leases,
            mirrorPublisher: new PhoneHomeRunnerMirrorPublisher(directory));

    private sealed class PublishRuntime : IPhoneHomeRuntimeSurface
    {
        public RunnerCapabilitiesDto Capabilities() => new("modern", "test", "test", false);
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => [];
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) => throw new NotSupportedException();
        public RunnerBufferDto GetBuffer(Guid sessionId) => throw new NotSupportedException();
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) => throw new NotSupportedException();
        public int OwnedSessionCount => 0;
    }

    [Test]
    [Timeout(120_000)]
    public async Task Input_to_a_session_on_server2_reaches_server2_while_a_new_launch_goes_to_server2_temp()
    {
        await using var world = await RollingWorld.StartAsync();
        const string message = "stay-on-server2";

        var created = await world.CreateDefaultTaskAsync();
        var saved = await world.ReadTaskAsync(created.Id);
        saved.Task.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
        saved.Created.ShouldContain("selected=server2-temp");

        await world.StampDesktopWorktreeAsync(created.Id);
        for (var tick = 1; tick <= 5 && !world.PeerB.FirstLaunch.IsCompleted; tick++)
        {
            await world.TickAsync();
            await world.WaitForLaunchesAsync(TimeSpan.FromSeconds(3));
        }

        // CARD-2737: the dispatch tick only enqueues the launch; wait for the frame itself, not for a tick count.
        await world.PeerB.FirstLaunch.WaitAsync(TimeSpan.FromSeconds(60));
        world.PeerB.Launches.Count.ShouldBe(1, await world.DiagnoseAsync(created.Id));
        world.PeerA.Launches.Count.ShouldBe(0);
        var launched = await world.ReadTaskAsync(created.Id);
        var sessionId = launched.Task.AgentSessionId.ShouldNotBeNull();
        await using (var db = world.NewDb())
        {
            var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
            session.RunnerId.ShouldBe(RollingRunnerSettings.Server2Temp);
            session.RunnerStoreId.ShouldBe(world.StoreB);
        }

        await world.Queue.EnqueueAsync(world.SessionA, message, MessageSendMode.WhenIdle, CancellationToken.None);
        world.PeerA.Inputs.ShouldContain(frame => InputText(frame) == message);
        world.PeerB.Inputs.ShouldNotContain(frame => InputText(frame) == message);
        await using (var db = world.NewDb())
        {
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == world.SessionA);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        }

        var afterQueue = world.PeerA.Inputs.Count;
        var routing = new RoutingSessionRunnerClient(world.RunnerDirectory);
        await routing.SendInputAsync(world.SessionA, "x", CancellationToken.None);
        world.PeerA.Inputs.Count.ShouldBe(afterQueue + 1);
        InputText(world.PeerA.Inputs[^1]).ShouldBe("x");
        world.PeerB.Inputs.ShouldNotContain(frame => InputText(frame) == "x");
    }

    [Test]
    public async Task Retirement_mirror_remove_uses_confirmed_sha_and_keeps_unpublished_tip_as_residue()
    {
        await using var world = await RollingWorld.StartAsync();
        var baseline = new string('a', 40);
        var confirmed = new string('b', 40);
        var unpublished = new string('c', 40);
        world.PeerARemoveUnpublishedTip = unpublished;
        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            RunnerId = RollingRunnerSettings.Server2,
            RemoteWorktreePath = "/work/worktrees/task-07790000",
            WorktreeBaseSha = baseline,
            CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(new CompletionProgressEvidence(
                1, CompletionProgressAssessment.ProgressObserved,
                RemoteSync: new RemoteSyncEvidence(1, RemoteSettlementSyncState.Synchronized,
                    ConfirmedSha: confirmed))),
        };
        using var scope = world.Harness.Provider.CreateScope();

        var residue = await scope.ServiceProvider.GetRequiredService<RemoteWorkspaceService>()
            .RemoveMirrorAsync(task, CancellationToken.None);

        world.PeerA.Incoming.Single(frame => frame.Operation == PhoneHomeOperation.WorkspaceRemove)
            .Payload!.Value.Deserialize<PhoneHomeWorkspaceRemoveRequest>(PhoneHomeFraming.Json)!
            .PublishedSha.ShouldBe(confirmed);
        residue.ShouldNotBeNull();
        residue.ShouldContain(task.RemoteWorktreePath);
        residue.ShouldContain(unpublished);
    }

    [Test]
    public async Task C1125_PendingRemovalUsesObservedSha()
    {
        await using var world = await RollingWorld.StartAsync();
        var baseline = new string('a', 40);
        var observed = new string('b', 40);
        var task = RemovalTask(baseline, new RemoteSyncEvidence(
            1, RemoteSettlementSyncState.Pending, ObservedSha: observed, ConfirmedSha: null,
            Reason: RemoteSettlementSyncReasons.LeaseBusy));

        await AssertRemovalPublishesAsync(world, task, observed);
    }

    [Test]
    public async Task C1125_UnavailableRemovalUsesWorktreeBaseSha()
    {
        await using var world = await RollingWorld.StartAsync();
        var baseline = new string('a', 40);
        var observed = new string('b', 40);
        var task = RemovalTask(baseline, new RemoteSyncEvidence(
            1, RemoteSettlementSyncState.Unavailable, ObservedSha: observed, ConfirmedSha: null,
            Reason: RemoteSettlementSyncReasons.LeaseBusy));

        await AssertRemovalPublishesAsync(world, task, baseline);
    }

    [Test]
    public async Task C1125_PendingRemovalPrefersConfirmedSha()
    {
        await using var world = await RollingWorld.StartAsync();
        var baseline = new string('a', 40);
        var observed = new string('b', 40);
        var confirmed = new string('c', 40);
        var task = RemovalTask(baseline, new RemoteSyncEvidence(
            1, RemoteSettlementSyncState.Pending, ObservedSha: observed, ConfirmedSha: confirmed,
            Reason: RemoteSettlementSyncReasons.LeaseBusy));

        await AssertRemovalPublishesAsync(world, task, confirmed);
    }

    private static AgentTask RemovalTask(string baseline, RemoteSyncEvidence sync) => new()
    {
        Id = Guid.NewGuid(),
        RunnerId = RollingRunnerSettings.Server2,
        RemoteWorktreePath = "/work/worktrees/task-c1125",
        WorktreeBaseSha = baseline,
        CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(new CompletionProgressEvidence(
            1, CompletionProgressAssessment.ProgressObserved, RemoteSync: sync)),
    };

    /// <summary>CARD-1125: asserts the supplied SHA. It does not recompute the production fallback.</summary>
    private static async Task AssertRemovalPublishesAsync(RollingWorld world, AgentTask task, string expectedSha)
    {
        using var scope = world.Harness.Provider.CreateScope();
        var residue = await scope.ServiceProvider.GetRequiredService<RemoteWorkspaceService>()
            .RemoveMirrorAsync(task, CancellationToken.None);

        residue.ShouldBeNull();
        world.PeerA.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(1);
        world.PeerB.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0);
        var request = world.PeerA.Incoming
            .Single(frame => frame.Operation == PhoneHomeOperation.WorkspaceRemove)
            .Payload!.Value.Deserialize<PhoneHomeWorkspaceRemoveRequest>(PhoneHomeFraming.Json)!;
        request.Path.ShouldBe(task.RemoteWorktreePath);
        request.PublishedSha.ShouldBe(expectedSha);
    }

    private static string? InputText(PhoneHomeFrame frame)
    {
        if (frame.Payload is not { } payload || payload.ValueKind != JsonValueKind.Object)
            return null;
        return payload.TryGetProperty("input", out var input) ? input.GetString() : null;
    }

    private static Guid SessionIdOf(PhoneHomeFrame frame)
    {
        if (frame.Payload is not { } payload || payload.ValueKind != JsonValueKind.Object)
            return Guid.Empty;
        return payload.TryGetProperty("sessionId", out var id) && id.TryGetGuid(out var sessionId)
            ? sessionId
            : Guid.Empty;
    }

    /// <summary>CARD-0727 MS-2. Real queue, real dispatcher, real adapter factory, two scripted peers.</summary>
    private sealed partial class RollingWorld : IAsyncDisposable
    {
        private readonly List<IServiceScope> _scopes = [];
        private readonly string _root;
        private readonly ConcurrentDictionary<Guid, FakeAgentProtocolAdapter> _adapters = new();
        private string? _stampedWorktree;

        public PhoneHomeTestHost Host { get; }
        public PhoneHomeScriptedPeer PeerA { get; }
        public PhoneHomeScriptedPeer PeerB { get; }
        public BridgeQueueHarness Harness { get; }
        public IsolatedTestSchema Schema { get; }
        public Guid SessionA { get; }
        public Guid StoreA { get; }
        public Guid StoreB { get; }
        public TimeProvider HostClock { get; }
        public PhoneHomeRunnerDirectory RunnerDirectory => Host.Directory;
        public SessionMessageQueueService Queue => Harness.Queue;

        private RollingWorld(
            PhoneHomeTestHost host,
            PhoneHomeScriptedPeer peerA,
            PhoneHomeScriptedPeer peerB,
            BridgeQueueHarness harness,
            IsolatedTestSchema schema,
            Guid sessionA,
            Guid storeA,
            Guid storeB,
            TimeProvider hostClock,
            string root)
        {
            Host = host;
            PeerA = peerA;
            PeerB = peerB;
            Harness = harness;
            Schema = schema;
            SessionA = sessionA;
            StoreA = storeA;
            StoreB = storeB;
            HostClock = hostClock;
            _root = root;
        }

        public static Task<RollingWorld> StartAsync() => StartAsync(null);

        public static async Task<RollingWorld> StartAsync(RollingOptions? options)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var secretA = "rolling-a-" + Guid.NewGuid().ToString("N");
            var secretB = "rolling-b-" + Guid.NewGuid().ToString("N");
            var configured = options?.Settings ?? RollingRunnerSettings.Pair(secretA, secretB);
            options?.ConfigureSettings?.Invoke(configured);
            if (options?.Settings is not null || options?.ConfigureSettings is not null)
            {
                secretA = configured.Runners[RollingRunnerSettings.Server2].SharedSecret;
                secretB = configured.Runners[RollingRunnerSettings.Server2Temp].SharedSecret;
            }
            // Two map entries make the unscoped probe read the legacy singleton. Keep that false
            // so create and dispatch do not ask the peer for provider auth.
            configured.ClaudeAuthProbeEnabled = false;
            var clock = options?.Clock
                ?? new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
            var host = await PhoneHomeTestHost.StartAsync(clock, schema.ConnectionString, configured: configured);
            host.Capacity = options?.PeerACapacity ?? 4;
            var storeA = Guid.NewGuid();
            var storeB = Guid.NewGuid();
            var workspaceCapabilities = new RunnerCapabilitiesDto(
                "ModernConPty", "modern", "test", false,
                Features: [RunnerPlatformWire.Feature, RunnerCapabilityFeatures.WorkspaceRepositoryV1,
                    RunnerCapabilityFeatures.WorkspacePublishV1, ProviderDialogObservation.Capability], Platform: "linux");
            var peerA = await host.ConnectPeerAsync(
                runnerId: RollingRunnerSettings.Server2, storeId: storeA, secret: secretA,
                capabilities: workspaceCapabilities);
            if (options?.PeerBCapacity is int peerBCapacity)
                host.Capacity = peerBCapacity;
            var peerB = await host.ConnectPeerAsync(
                runnerId: RollingRunnerSettings.Server2Temp, storeId: storeB, secret: secretB,
                capabilities: options?.PeerBWorkspacePublish == false
                    ? workspaceCapabilities with { Features = [RunnerCapabilityFeatures.WorkspaceRepositoryV1] }
                    : workspaceCapabilities with { Platform = options?.PeerBPlatform ?? RunnerPlatformWire.Linux });
            host.Directory.MarkRecovered(await host.WaitLiveAsync(runnerId: RollingRunnerSettings.Server2));
            host.Directory.MarkRecovered(await host.WaitLiveAsync(runnerId: RollingRunnerSettings.Server2Temp));
            var directory = options?.Directory?.Invoke(host) ?? (ISessionRunnerDirectory)host.Directory;

            var root = RepoRoot();
            var harness = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
            {
                AlwaysOn = false,
                ConnectionString = schema.ConnectionString,
                TimeProvider = options?.Clock,
                Delegation = new DelegationSettings
                {
                    MaxConcurrentTasks = 32,
                    AllowedRoots = [root],
                },
                ConfigureServices = services => Configure(services, host, configured, root, directory),
            });

            var sessionA = Guid.NewGuid();
            var started = DateTime.UtcNow;
            await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionA,
                    DefinitionName = "claude",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running,
                    Cwd = root,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = started,
                    StartedAt = started,
                    LastSeenAt = started,
                    RunnerId = RollingRunnerSettings.Server2,
                    RunnerStoreId = storeA,
                    RunnerCwd = "/work",
                });
                await db.SaveChangesAsync();
            }

            var liveA = host.Directory.SnapshotLive(RollingRunnerSettings.Server2)!;
            liveA.NoteSessionLive(sessionA, started, liveA.BeginInventoryRead());

            var world = new RollingWorld(host, peerA, peerB, harness, schema, sessionA, storeA, storeB, clock, root);
            world.Configured = configured;
            world.Script(peerA);
            world.Script(peerB);
            return world;
        }

        public async Task<AgentTaskCreatedDto> CreateDefaultTaskAsync()
        {
            await using var db = NewDb();
            var defaults = new RunnerDefaultSettingsService(
                new RunnerDefaultSettingsStore(db), Options.Create(Harness.Delegation), TimeProvider.System, Harness.EventBus, RunnerDirectory);
            await defaults.EnsureInitializedAsync(CancellationToken.None);
            var current = await defaults.GetAsync(CancellationToken.None);
            await defaults.PutAsync(new PutRunnerDefaultsRequest(
                current.Revision,
                RollingRunnerSettings.Server2Temp,
                [],
                "Prove the new image on server2-temp.",
                "Human"), null, CancellationToken.None);

            using var scope = Harness.Provider.CreateScope();
            _scopes.Add(scope);
            return await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CreateAsync(
                new CreateAgentTaskRequest(
                    "rolling default lands on server2-temp",
                    Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode,
                    Workspace: WorkspaceMode.Worktree),
                new AgentTaskService.Caller(null, null, _root),
                CancellationToken.None);
        }

        public async Task StampDesktopWorktreeAsync(Guid taskId)
        {
            var path = Path.Combine(Path.GetTempPath(), "antiphon-c727-wt-" + taskId.ToString("N")[..8]);
            Directory.CreateDirectory(path);
            _stampedWorktree = path;
            await using var db = NewDb();
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.WorktreePath, path)
                .SetProperty(t => t.WorktreeBranch, DelegateBranchName.Legacy(taskId)));
        }

        public Task<AgentTaskDispatcher.TickResult> TickAsync(Action<AgentTaskDispatcher>? configure = null)
        {
            var scope = Harness.Provider.CreateScope();
            _scopes.Add(scope);
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            configure?.Invoke(dispatcher);
            return dispatcher.TickAsync(CancellationToken.None);
        }

        public async Task WaitForLaunchesAsync(TimeSpan budget)
        {
            var deadline = DateTime.UtcNow + budget;
            while (PeerB.Launches.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(20);
        }

        public async Task<DefaultRunnerKit.Saved> ReadTaskAsync(Guid taskId)
        {
            await using var db = NewDb();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            var events = await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId).ToListAsync();
            var created = events.Single(e => e.Type == AgentTaskEventType.Created).Detail ?? "";
            var warnings = events.Where(e => e.Type == AgentTaskEventType.Warning).Select(e => e.Detail ?? "").ToList();
            return new DefaultRunnerKit.Saved(task, created, warnings);
        }

        public async Task<string> DiagnoseAsync(Guid taskId)
        {
            await using var db = NewDb();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
            var events = await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == taskId)
                .OrderBy(e => e.At)
                .Select(e => e.Type + ": " + e.Detail)
                .ToListAsync();
            return $"status={task.Status} failure={task.FailureReason} remote={task.RemoteWorktreePath} events={string.Join(" | ", events)}";
        }

        public AppDbContext NewDb() => new(TestDbFixture.CreateDbContextOptions(Schema.ConnectionString));

        public async ValueTask DisposeAsync()
        {
            foreach (var scope in _scopes)
                scope.Dispose();
            await Harness.DisposeAsync();
            await PeerA.DisposeAsync();
            await PeerB.DisposeAsync();
            await Host.DisposeAsync();
            await Schema.DisposeAsync();
            if (_stampedWorktree is not null)
            {
                try { Directory.Delete(_stampedWorktree, recursive: true); } catch (IOException) { }
            }
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
        }

        private void Script(PhoneHomeScriptedPeer peer)
        {
            var connection = Schema.ConnectionString;
            FakeAgentProtocolAdapter Adapter(Guid sessionId) => _adapters.GetOrAdd(sessionId, id =>
            {
                var adapter = new FakeAgentProtocolAdapter();
                adapter.EnableClaudeDialogObservation(connection, id);
                // A newly launched Claude clears the readiness probe with Ctrl+U before the brief.
                adapter.ConditionalInputWritten = request =>
                {
                    if (request.Input == ComposerInputProbe.KillLine)
                        adapter.PrimeComposer("");
                };
                adapter.OnSubmitted = text => StoreAwareTranscript.WriteAsync(Harness.Provider, id, () =>
                    BridgeQueueHarness.InsertEntryAsync(id, TranscriptKinds.UserPrompt, text,
                        timestamp: DateTime.UtcNow, connectionString: connection));
                return adapter;
            });
            peer.Reply = frame =>
            {
                if (frame.Operation == PhoneHomeOperation.WorkspaceMirror)
                {
                    if (ReferenceEquals(peer, PeerB) && PeerBMirrorErrors > 0)
                    {
                        PeerBMirrorErrors--;
                        return new PhoneHomeFrame(
                            PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                            ErrorCode: PhoneHomeProblemTypes.Unavailable, ErrorDetail: "mirror failed");
                    }

                    var request = frame.Payload?.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json);
                    var name = string.IsNullOrWhiteSpace(request?.Name) ? "mirror" : request!.Name;
                    return Result(frame, new PhoneHomeWorkspaceMirrorResponse("/work/worktrees/" + name));
                }

                if (frame.Operation == PhoneHomeOperation.WorkspaceRemove)
                {
                    if (ReferenceEquals(peer, PeerA) && PeerARemoveUnpublishedTip is { } tip)
                        return new PhoneHomeFrame(
                            PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                            ErrorCode: PhoneHomeProblemTypes.UnpublishedWork,
                            ErrorDetail: "unpublished tip " + tip);
                    if (ReferenceEquals(peer, PeerA) && PeerARemoveErrors > 0)
                    {
                        PeerARemoveErrors--;
                        return new PhoneHomeFrame(
                            PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                            ErrorCode: PhoneHomeProblemTypes.Unavailable, ErrorDetail: "remove failed");
                    }

                    return Result(frame, new PhoneHomeWorkspaceRemoveResponse(true, null));
                }

                if (frame.Operation == PhoneHomeOperation.Capabilities && ReferenceEquals(peer, PeerA))
                {
                    return Result(frame, new RunnerCapabilitiesDto(
                        "ModernConPty", "modern", "test", false,
                        Features: [RunnerCapabilityFeatures.VerificationCustodyV1, ProviderDialogObservation.Capability],
                        VerificationCustodyBackend: VerificationCustodyBackends.LinuxCgroup,
                        RunnerStoreId: StoreA,
                        Platform: "linux"));
                }

                if (frame.Operation == PhoneHomeOperation.ReleaseSlot)
                {
                    var sessionId = SessionIdOf(frame);
                    return Result(frame, new RunnerSessionDto(
                        sessionId, 1, DateTime.UtcNow, "Exited", 0, "", 0, AcceptedStartedAt: DateTime.UtcNow));
                }

                if (frame.Operation == PhoneHomeOperation.Input)
                {
                    var sessionId = SessionIdOf(frame);
                    var text = InputText(frame);
                    if (sessionId != Guid.Empty && !string.IsNullOrEmpty(text))
                        Adapter(sessionId).SendInputAsync(text, CancellationToken.None).GetAwaiter().GetResult();

                    return null;
                }

                if (frame.Operation == PhoneHomeOperation.ConditionalInput)
                {
                    var sessionId = SessionIdOf(frame);
                    var request = frame.Payload!.Value.Deserialize<RunnerConditionalInputRequest>(PhoneHomeFraming.Json)!;
                    var result = Adapter(sessionId).SendConditionalInputAsync(request, CancellationToken.None)
                        .GetAwaiter().GetResult();
                    peer.Inputs.Add(frame);
                    return Result(frame, result with { SessionId = sessionId });
                }

                if (frame.Operation == PhoneHomeOperation.Snapshot)
                {
                    var sessionId = SessionIdOf(frame);
                    var adapter = Adapter(sessionId);
                    var screen = adapter.SnapshotRenderedScreen();
                    var dialog = adapter.ObserveDialogAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult();
                    return Result(frame, new RunnerSnapshotDto(sessionId, screen, screen, adapter.SnapshotSequence,
                        adapter.AcceptedStartedAt!.Value, adapter.AcceptedStartedAt, dialog));
                }

                return null;
            };
        }

        private static PhoneHomeFrame Result<T>(PhoneHomeFrame request, T payload) =>
            new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
                JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

        private static void Configure(
            IServiceCollection services, PhoneHomeTestHost host, PhoneHomeRunnerSettings configured, string root,
            ISessionRunnerDirectory directory)
        {
            var registry = new AgentRegistrySettings
            {
                DefaultDefinition = "claude",
                GrokCredentialProbeEnabled = false,
                Definitions =
                {
                    ["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" },
                },
            };
            services.RemoveAll<IOptionsMonitor<AgentRegistrySettings>>();
            services.RemoveAll<AgentRegistry>();
            services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(registry));
            services.AddSingleton<AgentRegistry>();
            services.RemoveAll<ISessionRunnerClient>();
            services.AddSingleton<ISessionRunnerClient>(new RoutingSessionRunnerClient(directory));
            services.RemoveAll<IAgentProtocolAdapterFactory>();
            services.AddSingleton<IAgentProtocolAdapterFactory>(sp => new AgentProtocolAdapterFactory(
                Options.Create(registry),
                sp.GetRequiredService<ISessionRunnerClient>(),
                directory: directory));
            services.AddSingleton(directory);
            services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<SourceLandingAdmission>();
            services.AddSingleton(Options.Create(configured));
            services.AddSingleton<PhoneHomeLaunchPolicy>();
            services.AddSingleton<ILandingGit>(new PushGit(root));
            services.AddSingleton<IRepositoryMutationLease>(new OpenLease());
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(root, "trees"),
            });
            services.RemoveAll<ITaskProgressGit>();
            // These directories model runner placement, not real repositories. Keep the
            // shared provisioner graph resolvable and answer baseline capture from PushGit's seed.
            var progress = new FakeTaskProgressGit { CommonDirectory = root };
            progress.LocalRefs["HEAD"] = new string('1', 40);
            services.AddSingleton<ITaskProgressGit>(progress);
            services.AddSingleton<RemoteWorkspaceService>();
            services.AddSingleton<RemoteWorkspacePreparer>();
            services.TryAddScoped<IRemoteWorkspaceReadinessStore, RemoteWorkspaceReadinessStore>();
            services.TryAddScoped<RemoteWorkspaceReadiness>();
            services.AddScoped<IRemoteWorkspacePreparationStore, RemoteWorkspacePreparationPersistence>();
            services.AddSingleton(new DelegationWorkspaceResolver(
                NullLogger<DelegationWorkspaceResolver>.Instance, (_, _) => Task.FromResult<string?>(root)));
            services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
            services.AddScoped<Antiphon.Server.Application.Interfaces.IRunnerDefaultSettingsStore, RunnerDefaultSettingsStore>();
            services.AddScoped<RunnerDefaultSettingsService>();
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
        }

        /// <summary>A lease that always grants, so the dispatch claim does not touch a real repository lock.</summary>
        private sealed class OpenLease : IRepositoryMutationLease
        {
            public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct) =>
                Task.FromResult<RepositoryLease?>(new TrivialLease(repository));

            public bool Owns(RepositoryLease lease, string commonDirectory) => lease is TrivialLease;

            private sealed class TrivialLease(string repository) : RepositoryLease
            {
                public override string CommonDirectory { get; } = Path.GetFullPath(repository);
                public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        private sealed class PushGit(string root) : ILandingGit
        {
            public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) =>
                Task.FromResult(Path.GetFullPath(path));

            public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) =>
                Task.FromResult(Path.GetFullPath(root));

            public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct) =>
                Task.FromResult(arguments[0] switch
                {
                    "rev-parse" => new LandingGitResult(0, new string('1', 40), ""),
                    "remote" => new LandingGitResult(0,
                        global::Antiphon.SessionRunner.RunnerWorkspaceService.DefaultCloneSource, ""),
                    "push" => new LandingGitResult(0, "", ""),
                    _ => throw new NotSupportedException(arguments[0]),
                });

            public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
            public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) => throw new NotSupportedException();
            public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
            public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
            public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) => throw new NotSupportedException();
        }
    }
}
