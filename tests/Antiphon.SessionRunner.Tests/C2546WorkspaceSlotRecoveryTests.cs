using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor. CARD-2546 records the provisional samples.
public sealed class C2546WorkspaceSlotRecoveryTests
{
    private static PhoneHomeFrame Launch(string path, Guid session) =>
        Frame(PhoneHomeOperation.Launch, new RunnerLaunchRequest(session, "grok", [], new Dictionary<string, string>(),
            path, 80, 24, AcceptedStartedAt: T0.UtcDateTime));

    private static PhoneHomeFrame Spill(string path, Guid session) =>
        Frame(PhoneHomeOperation.Input, new
        {
            sessionId = session, input = "read the file", runnerCwd = path,
            spill = new { relativePath = ".antiphon/inbox/prompt.md", body = "task brief" }
        });

    [Test]
    public async Task C2843_A_waiting_release_does_not_overtake_a_slot_mirror(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/trace";
        await using var runner = new Runner(scratch);
        var order = new List<string>();
        Task<PhoneHomeFrame>? mirror = null, release = null;
        runner.Pool.PhaseCut = phase =>
        {
            if (phase != "leased") return;
            // A still owns the dispatcher gate. Queue B first and A's release second.
            var a = runner.OnlySlot;
            runner.Pool.PhaseCut = step =>
            {
                if (step is "enter" or "releasing") order.Add(step);
            };
            mirror = runner.Send(MirrorFrame(scratch.RequestB()), ct);
            release = runner.Send(Frame(PhoneHomeOperation.WorkspaceSlotRelease,
                new PhoneHomeWorkspaceSlotReleaseRequest(a.Id, a.LeaseGeneration, TaskA)), ct);
        };

        await runner.Mirror(scratch.RequestA(), ct);
        var replies = await Task.WhenAll(mirror!, release!);
        Receipt(replies[0]).SlotId.ShouldNotBeNull();
        Outcome(replies[1]).ShouldBe("released");
        order.ShouldBe(["enter", "releasing"]);
        Console.WriteLine("Git starts including helpers=" + File.ReadLines(scratch.GitTrace)
            .Count(line => line.Contains("\"event\":\"version\"")));
    }

    [Test]
    public async Task C2831_SpillFinishesDuringSiblingMirror(CancellationToken ct)
    {
        using var scratch = Create();
        var runtime = new PhoneHomeCommandDispatcherTests.RecordingRuntime();
        await using var runner = new Runner(scratch, runtime: runtime);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        var session = Guid.NewGuid();
        (await runner.Send(Launch(a.Path, session), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);

        await SendDuringMirrorAsync(runner, scratch.RequestB(), "leasing", Spill(a.Path, session), ct);
        File.ReadAllText(Path.Combine(a.Path, ".antiphon/inbox/prompt.md")).ShouldBe("task brief");
        runtime.Mutations.ShouldBe(["start", "input"]);
    }

    private static async Task<PhoneHomeWorkspaceMirrorResponse> SendDuringMirrorAsync(Runner runner,
        WorkspaceSlotLeaseRequest request, string pauseAt, PhoneHomeFrame command, CancellationToken ct)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        runner.Pool.PhaseCut = phase =>
        {
            if (phase == pauseAt && paused.TrySetResult()) resume.Wait(ct);
        };
        var mirror = Task.Run(() => runner.Mirror(request, ct), ct);
        Task<PhoneHomeFrame>? reply = null;
        try
        {
            (await Task.WhenAny(paused.Task, mirror).WaitAsync(ct)).ShouldBe(paused.Task);
            reply = runner.Send(command, ct);
            (await reply.WaitAsync(TimeSpan.FromSeconds(5), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            mirror.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            resume.Set();
            await mirror;
            if (reply is not null) await reply;
        }
        return await mirror;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2831_BackgroundSettlementAdmitsSiblingLaunch(bool restart, CancellationToken ct)
    {
        using var scratch = Create();
        var runtime = new PhoneHomeCommandDispatcherTests.RecordingRuntime();
        await using var first = new Runner(scratch, runtime: runtime);
        var a = await first.Mirror(scratch.RequestA(), ct);
        var b = await first.Mirror(scratch.RequestB(), ct);
        var release = ReleaseFrame(a, TaskA);
        if (restart)
            await first.Interrupt(release, "before-clean", ct);
        else
        {
            scratch.Processes.Holders = _ => [new(42, "busy", "cwd")];
            Outcome(await first.Send(release, ct)).ShouldBe("deferred");
            scratch.Processes.Holders = _ => [];
            scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        }

        await using var restarted = restart ? new Runner(scratch, runtime: runtime) : null;
        var runner = restarted ?? first;
        var c = await SendDuringMirrorAsync(runner, scratch.RequestC(), "before-clean", Launch(b.Path, Guid.NewGuid()), ct);
        runtime.Started.ShouldHaveSingleItem().Cwd.ShouldBe(b.Path);
        c.SlotId.ShouldBe(a.SlotId);
        c.Generation.ShouldBe(a.Generation + 1);
    }

    [Test]
    public async Task C2841_DeferredReleasePassSkipsReusedGeneration(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/trace";
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        var b = await runner.Mirror(scratch.RequestB(), ct);
        var releaseB = ReleaseFrame(b, TaskB);
        scratch.Processes.Holders = _ => [new(42, "busy", "cwd")];
        Outcome(await runner.Send(ReleaseFrame(a, TaskA), ct)).ShouldBe("deferred");
        Outcome(await runner.Send(releaseB, ct)).ShouldBe("deferred");
        scratch.Processes.Holders = _ => [];
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        var cutoff = scratch.Clock.GetUtcNow();

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        runner.Pool.PhaseCut = phase =>
        {
            if (phase == "before-clean" && paused.TrySetResult()) resume.Wait(ct);
        };
        var pass = Task.Run(() => runner.Mirror(scratch.RequestA(), ct), ct);
        const string file = ".playwright/new-owner.txt";
        const string content = "new owner's output";
        try
        {
            (await Task.WhenAny(paused.Task, pass).WaitAsync(ct)).ShouldBe(paused.Task);
            runner.Pool.Ledger().Slot(a.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Releasing);
            Outcome(await runner.Send(releaseB, ct)).ShouldBe("released");
            var c = await runner.Mirror(scratch.RequestC(), ct);
            c.SlotId.ShouldBe(b.SlotId);
            c.Generation.ShouldBe(b.Generation + 1);
            c.Path.ShouldBe(b.Path);
            Plant(c.Path, file, content);

            // A backward clock correction makes the new release due at the pass's original cutoff.
            scratch.Clock.AdjustTime(cutoff - TimeSpan.FromMinutes(1));
            scratch.Processes.Holders = _ => [new(42, "busy", "cwd")];
            Outcome(await runner.Send(ReleaseFrame(c, TaskC), ct)).ShouldBe("deferred");
            scratch.Clock.AdjustTime(cutoff);
            scratch.Processes.Holders = _ => [];
            runner.Pool.Ledger().Slot(c.SlotId!)!.NextLingerAt.ShouldBe(cutoff);
        }
        finally
        {
            resume.Set();
            await pass;
        }

        var preserved = runner.Pool.Ledger().Slot(b.SlotId!)!;
        preserved.State.ShouldBe(WorkspaceSlotStates.Leased, "the paused pass must skip a newer lease generation");
        preserved.TaskId.ShouldBe(TaskC);
        preserved.LeaseGeneration.ShouldBe(b.Generation!.Value + 1);
        File.ReadAllText(Path.Combine(b.Path, file)).ShouldBe(content);
        ReportGitStarts(scratch);
    }

    [Test]
    public async Task C2831_CleaningKeepsOnlyItsOwnSlotBusy(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/trace";
        var runtime = new PhoneHomeCommandDispatcherTests.RecordingRuntime();
        await using var runner = new Runner(scratch, runtime: runtime);
        var request = scratch.RequestA();
        var a = await runner.Mirror(request, ct);
        var old = Guid.NewGuid();
        (await runner.Send(Launch(a.Path, old), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        runtime.MarkExited(old, 0, "done");
        var output = OperatingSystem.IsLinux() ? "src/P/bin/a.dll" : ".playwright/a";
        Plant(a.Path, output);
        scratch.Disk.Physical = new PhysicalWorkspaceSlotDiskProbe();
        scratch.Disk.Bytes[a.Path] = 20 * FakeDisk.GiB;
        var release = Frame(PhoneHomeOperation.WorkspaceSlotRelease,
            new PhoneHomeWorkspaceSlotReleaseRequest(a.SlotId!, a.Generation!.Value, TaskA, true));
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        Task<PhoneHomeFrame>? beforeCount = null, late = null;
        var refusedAtRelease = false;
        runner.Pool.PhaseCut = phase =>
        {
            if (phase == "releasing")
            {
                late = runner.Send(Spill(a.Path, old), ct);
                refusedAtRelease = late.IsCompleted;
            }
            if (phase != "before-clean") return;
            beforeCount = runner.Send(Frame(PhoneHomeOperation.KillGeneration,
                new { sessionId = old, expectedAcceptedStartedAt = T0.UtcDateTime }), ct);
            beforeCount.IsCompletedSuccessfully.ShouldBeTrue("the gate must be free before counting output");
        };
        void Pause()
        {
            if (cleaning.TrySetResult()) resume.Wait(ct);
        }
        if (OperatingSystem.IsLinux())
            runner.Pool.BeforeTrimEntry = _ => Pause();
        else
            runner.Service.GitCallForTest = args => { if (args.Contains("clean")) Pause(); };
        var writer = Task.Run(() => runner.Send(release, ct), ct);
        Task<PhoneHomeFrame>? stop = null, duplicate = null;
        try
        {
            (await Task.WhenAny(cleaning.Task, writer).WaitAsync(ct)).ShouldBe(cleaning.Task);
            (await beforeCount!).Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!
                .Outcome.ShouldBe(KillGenerationOutcomes.AlreadyExited);
            runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Releasing);
            // This runtime completes the exited session's release synchronously unless the dispatcher queues it.
            stop = runner.Send(Frame(PhoneHomeOperation.ReleaseSlot, new { sessionId = old, reason = "done" }), ct);
            stop.IsCompleted.ShouldBeTrue("cleaning held the runner mutation lock across deletion");
            (await stop).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            runtime.List().ShouldBeEmpty();
            (await runner.Send(Launch(a.Path, Guid.NewGuid()), ct)).ErrorCode.ShouldBe("workspace_slot_not_leased");
            duplicate = runner.Send(release, ct);
            duplicate.IsCompleted.ShouldBeFalse("a duplicate waits for the original receipt without taking custody");
            (await runner.Send(MirrorFrame(request), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
            Refused(await runner.Send(Frame(PhoneHomeOperation.WorkspaceRemove,
                new PhoneHomeWorkspaceRemoveRequest(a.Path, true)), ct), WorkspaceSlotCodes.SlotManaged);
            var cold = await runner.Send(Frame(PhoneHomeOperation.WorkspaceSlotColdReset,
                new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [a.SlotId!], false, "test", "late")), ct);
            cold.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotColdResetResponse>(PhoneHomeFraming.Json)!
                .Slots.Single().Outcome.ShouldBe("pending");
            refusedAtRelease.ShouldBeTrue("a late spill must be refused at the start of settlement");
            (await late!).ErrorCode.ShouldBe(PhoneHomeProblemTypes.SpillWriteFailedBeforeInput);
            (await runner.Send(Spill(a.Path, old), ct)).ErrorCode.ShouldBe(PhoneHomeProblemTypes.SpillWriteFailedBeforeInput);
            runtime.Mutations.ShouldNotContain("input");
            File.Exists(Path.Combine(a.Path, ".antiphon/inbox/prompt.md")).ShouldBeFalse();

            // No Free slot yet. The mirror must not wait for this writer while holding the gate it needs to finish.
            runner.Pool.WaitingForRelease = () => throw new ShouldAssertException("mirror queued behind cleanup");
            var b = await runner.Mirror(scratch.RequestB(), ct);
            b.SlotId.ShouldNotBe(a.SlotId);
            var session = Guid.NewGuid();
            (await runner.Send(Launch(b.Path, session), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            var kill = await runner.Send(Frame(PhoneHomeOperation.KillGeneration,
                new { sessionId = session, expectedAcceptedStartedAt = T0.UtcDateTime }), ct);
            kill.Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!.Outcome
                .ShouldBe(KillGenerationOutcomes.Killed);
            Plant(b.Path, "b.txt", "publish this change");
            var tip = ScratchGit.CommitPath(b.Path, "b.txt", "published", "c2831");
            var publish = await runner.Send(Frame(PhoneHomeOperation.WorkspacePublish,
                new PhoneHomeWorkspacePublishRequest(b.Path, BranchB, scratch.ShaB, null, true)), ct);
            publish.Payload!.Value.Deserialize<PhoneHomeWorkspacePublishResponse>(PhoneHomeFraming.Json)!.Pushed.ShouldBeTrue();
            ScratchGit.RefSha(scratch.Origin, "refs/heads/" + BranchB).ShouldBe(tip);
            runner.Pool.Ledger().Slot(a.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Releasing);
            writer.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            resume.Set();
            await writer;
            if (late is not null) await late;
            if (stop is not null) await stop;
            if (duplicate is not null) await duplicate;
        }
        Outcome(await writer).ShouldBe("released");
        Outcome(await duplicate!).ShouldBe("already_free");
        var ledger = runner.Pool.Ledger();
        ledger.Slot(a.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Free);
        ledger.Slot(a.SlotId!)!.ColdResetPending.ShouldNotBeNull();
        ledger.Slots.Single(s => s.TaskId == TaskB).State.ShouldBe(WorkspaceSlotStates.Leased);
        File.Exists(Path.Combine(a.Path, output)).ShouldBeFalse();
        ReportGitStarts(scratch);
    }

    [Test]
    public async Task C2831_InterruptedCleanRefusesLaunchUntilRecovery(CancellationToken ct)
    {
        using var scratch = Create();
        scratch.GitTrace = scratch.Root + "/trace";
        PhoneHomeWorkspaceMirrorResponse a;
        const string residue = ".playwright/unfinished";
        await using (var runner = new Runner(scratch))
        {
            a = await runner.Mirror(scratch.RequestA(), ct);
            Plant(a.Path, residue);
            await runner.Interrupt(ReleaseFrame(a, TaskA), "before-clean", ct);
            runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Releasing);
        }

        await using var restarted = new Runner(scratch, runtime: new PhoneHomeCommandDispatcherTests.RecordingRuntime());
        var launch = Launch(a.Path, Guid.NewGuid());
        File.Exists(Path.Combine(a.Path, residue)).ShouldBeTrue();
        (await restarted.Send(launch, ct)).ErrorCode.ShouldBe("workspace_slot_not_leased");
        var b = await restarted.Mirror(scratch.RequestB(), ct);
        b.Path.ShouldBe(a.Path);
        b.Generation.ShouldBe(a.Generation + 1);
        File.Exists(Path.Combine(b.Path, residue)).ShouldBeFalse();
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        (await restarted.Send(launch, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        ReportGitStarts(scratch);
    }

    private static void ReportGitStarts(C0824SlotScratch scratch) =>
        Console.WriteLine("Git starts including helpers=" + File.ReadLines(scratch.GitTrace!)
            .Count(line => line.Contains("\"event\":\"version\"")));

    [Test]
    public async Task FailedFirstAddAtRestartDoesNotBlockSiblingSlots(CancellationToken ct)
    {
        using var scratch = Create();
        var mirror = MirrorFrame(scratch.RequestB());
        PhoneHomeWorkspaceMirrorResponse a;
        WorkspaceSlotRecord pending;
        await using (var runner = new Runner(scratch))
        {
            a = await runner.Mirror(scratch.RequestA(), ct);
            await runner.Interrupt(mirror, "leasing", ct);
            pending = runner.Pool.Ledger().Slots.Single(s => s.TaskId == TaskB);
            pending.State.ShouldBe(WorkspaceSlotStates.Leasing);
            pending.Creation.ShouldNotBeNull();
            Registrations(scratch).ShouldBe([a.Path]);
        }

        var fault = new GitFault((_, args) => args.Contains("add") && args.Contains(pending.Path),
            "cannot create reserved worktree", remaining: int.MaxValue);
        scratch.Faults.Add(fault);
        await using (var restarted = new Runner(scratch))
        {
            var release = await restarted.Send(ReleaseFrame(a, TaskA), ct);
            fault.Hits.ShouldBe(1);
            AssertSettled(release, a, "released");
            restarted.Log.Entries.ShouldContain(line => line.Contains(pending.Id) && line.Contains(fault.Stderr));
        }

        // A cold retry of B must not take A's now free tree. An independent mirror can.
        await using var next = new Runner(scratch);
        (await next.Send(mirror, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        fault.Hits.ShouldBe(2);
        var c = await next.Mirror(scratch.RequestC(), ct);
        c.Path.ShouldBe(a.Path);
        c.Generation.ShouldBe(a.Generation + 1);
        ScratchGit.Head(c.Path).ShouldBe(scratch.ShaC);
        fault.Hits.ShouldBe(3);
        var ledger = next.Pool.Ledger();
        var held = ledger.Slots.Single(s => s.TaskId == TaskB);
        held.Id.ShouldBe(pending.Id);
        held.State.ShouldBe(WorkspaceSlotStates.Leasing);
        held.Creation.ShouldBe(pending.Creation);
        held.PreparationId.ShouldBe(pending.PreparationId);
        Path.Exists(pending.Path).ShouldBeFalse();
        Registrations(scratch).ShouldBe([a.Path]);
        ledger.QuarantinedDirectories.ShouldBeEmpty();
        scratch.Clock.Advance(TimeSpan.FromMinutes(5));
        AssertTransition(await next.Heartbeat(ct), pending, T0, 300);
    }

    [Test]
    public async Task InterruptedFirstLeaseDoesNotConsumeQuarantine(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var request = scratch.RequestA();
        await runner.Interrupt(MirrorFrame(request), "leasing", ct);
        var pending = runner.OnlySlot;
        pending.State.ShouldBe(WorkspaceSlotStates.Leasing);
        Path.Exists(pending.Path).ShouldBeFalse();
        Registrations(scratch).ShouldBeEmpty();

        var lease = await runner.Mirror(request, ct);
        runner.Pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        lease.Path.ShouldBe(pending.Path);
        runner.OnlySlot.TaskId.ShouldBe(TaskA);
        runner.OnlySlot.Rehomes.ShouldBeEmpty();
        Registrations(scratch).ShouldBe([lease.Path]);
        ScratchGit.Head(lease.Path).ShouldBe(scratch.ShaA);

        // An intent alone is insufficient. Preserve an unexpected non-worktree at the reserved path.
        var b = scratch.RequestB();
        await runner.Interrupt(MirrorFrame(b), "leasing", ct);
        var second = runner.Pool.Ledger().Slots.Single(s => s.TaskId == TaskB);
        Plant(second.Path, "only.txt", "unknown owner");
        (await runner.Mirror(b, ct)).Path.ShouldNotBe(second.Path);
        var entry = runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(second.Path);
        entry.IsOpen.ShouldBeTrue();
        File.ReadAllText(Path.Combine(second.Path, "only.txt")).ShouldBe("unknown owner");
    }

    [Test]
    [Arguments("replacement-added")]
    [Arguments("replacement-stamped")]
    public async Task InterruptedReplacementResumesExactRegistration(string phase, CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        Plant(a.Path, "only.txt", "keep");
        var before = Tree(a.Path);
        var release = ReleaseFrame(a, TaskA);
        await runner.Interrupt(release, phase, ct);
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Rehoming);
        var replacement = scratch.Slot("ws-01-d2");
        var registration = GitDir(replacement);
        Registrations(scratch).ShouldBe([a.Path, replacement]);
        var quarantine = runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        AssertSettled(await runner.Send(release, ct), a, "quarantined");
        var free = runner.OnlySlot;
        free.Path.ShouldBe(replacement);
        free.DirectoryGeneration.ShouldBe(2);
        free.State.ShouldBe(WorkspaceSlotStates.Free);
        free.Rehomes.Count.ShouldBe(1);
        GitDir(free.Path).ShouldBe(registration);
        Registrations(scratch).ShouldBe([a.Path, replacement]);
        var kept = runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        kept.DirId.ShouldBe(quarantine.DirId);
        AssertKept(kept, a.Path, before);
        var b = await runner.Mirror(scratch.RequestB(), ct);
        b.Path.ShouldBe(replacement);
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        Registrations(scratch).ShouldBe([a.Path, replacement]);
    }

    private static string[] Registrations(C0824SlotScratch scratch)
    {
        var root = Path.Combine(scratch.Clone, ".git", "worktrees");
        return !Directory.Exists(root) ? [] : Directory.GetDirectories(root)
            .Select(dir => Path.GetDirectoryName(File.ReadAllText(Path.Combine(dir, "gitdir")).Trim())!.Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();
    }

    [Test]
    public async Task InterruptedReleaseWakesWaiter(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        const string evidence = ".antiphon/reports/task.md";
        const string native = "src/P/bin/a.dll";
        Plant(a.Path, evidence, "report");
        Plant(a.Path, native, "compiled");
        Plant(scratch.Root, "rc.lock");
        await runner.Pool.ColdResetAsync(new(Guid.NewGuid(), [a.SlotId!], false, "test", "pending"), ct);
        runner.OnlySlot.ColdResetPending.ShouldNotBeNull();
        var release = ReleaseFrame(a, TaskA);
        await runner.Interrupt(release, "releasing", ct);
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Releasing);

        // The pool waiter is independent of the dispatch gate. Only settlement can wake it at frozen time.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Pool.WaitingForRelease = () => waiting.TrySetResult();
        var waiter = runner.Pool.LeaseAsync(scratch.RequestB(), stop.Token);
        try
        {
            (await Task.WhenAny(waiting.Task, waiter).WaitAsync(ct)).ShouldBe(waiting.Task);
            var answer = await runner.Send(release, ct);
            AssertSettled(answer, a, "released");
            var b = await waiter.WaitAsync(ct);
            b.SlotId.ShouldBe(a.SlotId);
            b.Generation.ShouldBe(a.Generation!.Value + 1);
            b.Path.ShouldBe(a.Path);
            runner.OnlySlot.TaskId.ShouldBe(TaskB);
            ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
            File.ReadAllText(Path.Combine(runner.Pool.RetainedRoot, TaskA.ToString("N"), "1", evidence)).ShouldBe("report");
            File.Exists(Path.Combine(b.Path, evidence)).ShouldBeFalse();
            File.ReadAllText(Path.Combine(b.Path, native)).ShouldBe("compiled");
            Refused(await runner.Send(release, ct), WorkspaceSlotCodes.GenerationMismatch);
            runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Leased);
        }
        finally
        {
            stop.Cancel();
            try { await waiter; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task InterruptedLeaseReusesTreeAndReplays(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        var c = await runner.Mirror(scratch.RequestC(), ct);
        AssertSettled(await runner.Send(ReleaseFrame(a, TaskA), ct), a, "released");
        var request = scratch.RequestB();
        var mirror = MirrorFrame(request);
        await runner.Interrupt(mirror, "leasing", ct);
        var cut = runner.Pool.Ledger().Slot(a.SlotId!)!;
        cut.State.ShouldBe(WorkspaceSlotStates.Leasing);
        cut.Path.ShouldBe(a.Path);
        cut.PreparationId.ShouldBe(request.PreparationId);
        await runner.Interrupt(ReleaseFrame(c, TaskC), "releasing", ct);
        runner.Pool.Ledger().Slot(cut.Id)!.State.ShouldBe(WorkspaceSlotStates.Leasing, "a release can recover only its own row");

        // B's failed recovery must block its own mirror but allow recovery of C.
        // On the pre-fix pool the resend waits for C, then allocates a third tree.
        runner.Pool.WaitingForRelease = () => scratch.Clock.Advance(TimeSpan.FromSeconds(runner.Pool.Settings.OverflowWaitSeconds));
        var attempts = 0;
        scratch.Processes.Holders = path =>
        {
            if (path == a.Path)
            {
                attempts++;
                throw new IOException("recovery cut");
            }
            return path == c.Path ? [new(42, "busy", "cwd")] : [];
        };
        var failed = await runner.Send(mirror, ct);
        scratch.Processes.Holders = _ => [];
        failed.Kind.ShouldBe(PhoneHomeFrameKind.Error, "unresolved preparation must fail closed");
        attempts.ShouldBe(1);
        var ledger = runner.Pool.Ledger();
        ledger.Slots.Count.ShouldBe(2);
        ledger.Slot(cut.Id)!.State.ShouldBe(WorkspaceSlotStates.Releasing);
        ledger.Slot(c.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Free);
        var held = ledger.QuarantinedDirectories.ShouldHaveSingleItem();
        held.Path.ShouldBe(c.Path);
        held.Reason.ShouldBe("lingering");
        held.SettledLeaseGeneration.ShouldBeNull();
        held.IsOpen.ShouldBeTrue();
        Directory.Exists(c.Path).ShouldBeTrue();
        runner.Log.Entries.ShouldContain(line => line.Contains(cut.Id) && line.Contains("recovery cut"));

        await runner.DropReply(mirror, ct);
        var committed = runner.Pool.Ledger().Slot(cut.Id)!;
        committed.State.ShouldBe(WorkspaceSlotStates.Leased);
        committed.PreparationId.ShouldBe(request.PreparationId);
        committed.LeaseGeneration.ShouldBe(cut.LeaseGeneration + 1);
        var replay = await runner.Mirror(request, ct);
        replay.SlotId.ShouldBe(cut.Id);
        replay.Generation.ShouldBe(committed.LeaseGeneration);
        replay.Path.ShouldBe(a.Path);
        runner.Pool.Ledger().Slots.Single(s => s.State == WorkspaceSlotStates.Leased).TaskId.ShouldBe(TaskB);
        runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().DirId.ShouldBe(held.DirId);
        ScratchGit.Head(replay.Path).ShouldBe(scratch.ShaB);
        ScratchGit.HeadRef(replay.Path).ShouldBe("refs/heads/" + BranchB);
        using var repository = new LibGit2Sharp.Repository(replay.Path);
        repository.RetrieveStatus(new LibGit2Sharp.StatusOptions { IncludeUntracked = true }).IsDirty.ShouldBeFalse();
    }

    [Test]
    public async Task InterruptedQuarantinePreservesWork(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        Plant(a.Path, "local.txt", "only copy");
        var tip = ScratchGit.CommitPath(a.Path, "local.txt", "unpublished", "c2546");
        tip.ShouldNotBe(scratch.ShaA);
        var before = Tree(a.Path);
        var release = ReleaseFrame(a, TaskA);
        await runner.Interrupt(release, "releasing", ct);
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Releasing);
        await runner.Interrupt(release, "quarantine-recorded", ct);
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Rehoming);
        var original = runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        original.Reason.ShouldBe("unpushed");
        original.Head.ShouldBe(tip);
        scratch.Clock.Advance(TimeSpan.FromMinutes(5));
        AssertTransition(await runner.Heartbeat(ct), runner.OnlySlot, T0, 300);

        AssertSettled(await runner.Send(release, ct), a, "quarantined");
        Outcome(await runner.Send(release, ct)).ShouldBe("already_free");
        var free = runner.OnlySlot;
        free.State.ShouldBe(WorkspaceSlotStates.Free);
        free.Path.ShouldBe(scratch.Slot("ws-01-d2"));
        free.Rehomes.Count.ShouldBe(1);
        free.LeaseGeneration.ShouldBe(a.Generation!.Value);
        var kept = runner.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        kept.DirId.ShouldBe(original.DirId);
        AssertKept(kept, a.Path, before);
        ScratchGit.Head(a.Path).ShouldBe(tip);
        ScratchGit.RefSha(scratch.Origin, "refs/heads/" + BranchA).ShouldBe(scratch.ShaA);

        // Isolate dirt from the earlier unpublished-tip decision.
        var b = await runner.Mirror(scratch.RequestB(), ct);
        Plant(b.Path, "b.txt", "modified");
        Plant(b.Path, "scratch.txt", "untracked");
        var dirty = Tree(b.Path);
        var second = ReleaseFrame(b, TaskB);
        await runner.Interrupt(second, "releasing", ct);
        AssertSettled(await runner.Send(second, ct), b, "quarantined");
        var entries = runner.Pool.Ledger().QuarantinedDirectories;
        entries.Count.ShouldBe(2);
        AssertKept(entries.Single(q => q.Reason == "dirty"), b.Path, dirty);
        AssertKept(entries.Single(q => q.DirId == original.DirId), a.Path, before);
    }

    [Test]
    public async Task BusyWriterOwnsSlotPastWarning(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var request = scratch.RequestA();
        var mirror = MirrorFrame(request);
        var (first, replay) = await WhileBusy("leasing", mirror, async slot =>
        {
            var error = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
                runner.Pool.ReleaseAsync(new(slot.Id, slot.LeaseGeneration, TaskA), ct));
            error.Message.ShouldContain("Leasing");
        });
        var a = Receipt(first);
        Receipt(replay).ShouldBe(a);
        runner.OnlySlot.LeaseGeneration.ShouldBe(1);
        var release = ReleaseFrame(a, TaskA);
        var (released, duplicate) = await WhileBusy("releasing", release, async slot =>
        {
            var deferred = await runner.Pool.ReleaseAsync(new(slot.Id, slot.LeaseGeneration, TaskA), ct);
            deferred.Outcome.ShouldBe("deferred");
            runner.Log.AssertDeferred(0, TaskA, 300, "progress");
        });
        Outcome(released).ShouldBe("released");
        Outcome(duplicate).ShouldBe("already_free");
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Free);

        async Task<(PhoneHomeFrame, PhoneHomeFrame)> WhileBusy(
            string phase, PhoneHomeFrame frame, Func<WorkspaceSlotRecord, Task> probe)
        {
            var since = scratch.Clock.GetUtcNow();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume = new ManualResetEventSlim();
            var writers = 0;
            runner.Pool.PhaseCut = at =>
            {
                if (at != phase || Interlocked.Increment(ref writers) != 1) return;
                entered.TrySetResult();
                resume.Wait(ct);
            };
            var writer = Task.Run(() => runner.Send(frame, ct), ct);
            Task<PhoneHomeFrame>? follower = null;
            try
            {
                (await Task.WhenAny(entered.Task, writer).WaitAsync(ct)).ShouldBe(entered.Task);
                var held = runner.OnlySlot;
                held.State.ShouldBe(phase == "leasing" ? WorkspaceSlotStates.Leasing : WorkspaceSlotStates.Releasing);
                scratch.Clock.Advance(TimeSpan.FromSeconds(299));
                var early = await runner.Heartbeat(ct);
                scratch.Clock.Advance(TimeSpan.FromSeconds(1));
                var due = await runner.Heartbeat(ct);
                follower = runner.Send(frame, ct);
                follower.IsCompleted.ShouldBeFalse("the second command waits at the mutation gate");
                runner.OnlySlot.State.ShouldBe(held.State);
                await probe(held);
                resume.Set();
                var replies = await Task.WhenAll(writer, follower);
                writers.ShouldBe(1);
                early["workspaceSlotTransitions"].ShouldNotBeNull().AsArray().Count.ShouldBe(0);
                AssertTransition(due, held, since, 300);
                (await runner.Heartbeat(ct))["workspaceSlotTransitions"].ShouldNotBeNull().AsArray().Count.ShouldBe(0);
                return (replies[0], replies[1]);
            }
            finally
            {
                resume.Set();
                await Task.WhenAll(writer, follower ?? writer);
                runner.Pool.PhaseCut = null;
            }
        }
    }

    [Test]
    public async Task RepeatedCutKeepsAgeAndLeaseOwner(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        var b = scratch.RequestB();
        var live = await runner.Mirror(b, ct);
        var release = ReleaseFrame(a, TaskA);
        scratch.Clock.Advance(TimeSpan.FromSeconds(10));
        var start = scratch.Clock.GetUtcNow();
        await runner.Interrupt(release, "releasing", ct);
        scratch.Clock.Advance(TimeSpan.FromMinutes(2));
        Refused(await runner.Send(ReleaseFrame(a, TaskB), ct), WorkspaceSlotCodes.TaskMismatch);
        Refused(await runner.Send(ReleaseFrame(a with { Generation = 2 }, TaskA), ct), WorkspaceSlotCodes.GenerationMismatch);
        runner.Pool.Ledger().Slot(a.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Releasing);
        await runner.Interrupt(release, "releasing", ct);
        scratch.Clock.Advance(TimeSpan.FromMinutes(3));
        var pending = runner.Pool.Ledger().Slot(a.SlotId!)!;
        AssertTransition(await runner.Heartbeat(ct), pending, start, 300);
        pending.SettledRelease.ShouldBeFalse();
        await runner.DropReply(release, ct);
        Outcome(await runner.Send(release, ct)).ShouldBe("already_free");
        runner.Pool.Ledger().Slot(a.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Free);
        runner.Pool.Ledger().Slot(live.SlotId!)!.TaskId.ShouldBe(TaskB);

        // Only this comparison reopens the ledger. No startup call assisted the retry above.
        await using var restarted = new Runner(scratch);
        (await restarted.Mirror(b, ct)).ShouldBe(live);
        var c = await restarted.Mirror(scratch.RequestC(), ct);
        c.SlotId.ShouldBe(a.SlotId);
        c.Generation.ShouldBe(2);
        Refused(await restarted.Send(release, ct), WorkspaceSlotCodes.GenerationMismatch);
        restarted.Pool.Ledger().Slot(c.SlotId!)!.TaskId.ShouldBe(TaskC);
        ScratchGit.Head(c.Path).ShouldBe(scratch.ShaC);
    }

    [Test]
    public async Task DeferredReplyIsLoggedBeforeLossAndDuringBackoff(CancellationToken ct)
    {
        using var scratch = Create();
        await using var runner = new Runner(scratch);
        var a = await runner.Mirror(scratch.RequestA(), ct);
        var release = ReleaseFrame(a, TaskA);
        scratch.Processes.Holders = _ => [new(42, "busy", "cwd")];
        await runner.DropReply(release, ct);
        var deadline = T0.AddMinutes(1);
        runner.OnlySlot.NextLingerAt.ShouldBe(deadline);
        runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Leased);
        runner.Log.AssertDeferred(0, TaskA, 0, "1");
        var scans = scratch.Processes.Calls;
        scratch.Clock.Advance(TimeSpan.FromSeconds(59));
        var waiting = await runner.Send(release, ct);
        Outcome(waiting).ShouldBe("deferred");
        waiting.Payload!.Value.GetProperty("ageSeconds").GetInt64().ShouldBe(59);
        runner.Log.AssertDeferred(1, TaskA, 59, "1");
        scratch.Processes.Calls.ShouldBe(scans);
        runner.OnlySlot.NextLingerAt.ShouldBe(deadline);
        scratch.Clock.Advance(TimeSpan.FromSeconds(1));
        foreach (var (attempt, minutes, age) in new[] { (2, 2, 60), (3, 4, 180) })
        {
            var next = await runner.Send(release, ct);
            Outcome(next).ShouldBe("deferred");
            next.Payload!.Value.GetProperty("ageSeconds").GetInt64().ShouldBe(age);
            runner.Log.AssertDeferred(attempt, TaskA, age, attempt.ToString());
            runner.OnlySlot.NextLingerAt.ShouldBe(scratch.Clock.GetUtcNow().AddMinutes(minutes));
            scratch.Clock.Advance(TimeSpan.FromMinutes(minutes));
        }
        scratch.Processes.Holders = _ => [];
        Outcome(await runner.Send(release, ct)).ShouldBe("released");
        runner.OnlySlot.ReleaseRequested.ShouldBeFalse();
        var saved = JsonSerializer.SerializeToNode(runner.OnlySlot, PhoneHomeFraming.Json)!;
        saved["releaseRequestedAtUtc"].ShouldBeNull();
        saved["transitionStartedAtUtc"].ShouldBeNull();
        (await runner.Heartbeat(ct))["workspaceSlotTransitions"].ShouldNotBeNull().AsArray().Count.ShouldBe(0);
        await using var disabled = new Runner(scratch, enabled: false);
        (await disabled.Heartbeat(ct)).ContainsKey("workspaceSlotTransitions").ShouldBeFalse();
    }

    // CARD-2689 D-1 (review 394cfc2a). Producer to recipient through the phone-home dispatcher: a history
    // read fails and the settled release defers, its reply is lost, the runner restarts, and the reconciler's
    // retries end with the original task's settlement receipt and a clean slot the next task leases.
    [Test]
    public async Task ReleaseHistoryDeferralSurvivesLostReplyAndRestart(CancellationToken ct)
    {
        using var scratch = Create();
        PhoneHomeWorkspaceMirrorResponse a;
        PhoneHomeWorkspaceSlotReleaseRequest request;
        PhoneHomeFrame release;
        await using (var runner = new Runner(scratch))
        {
            a = await runner.Mirror(scratch.RequestA(), ct);
            request = new(a.SlotId!, a.Generation!.Value, TaskA, TaskSettled: true);
            release = Frame(PhoneHomeOperation.WorkspaceSlotRelease, request);
            var history = new GitFault((dir, args) => dir == a.Path && args.Contains("rev-list"),
                "fatal: injected read failure", exitCode: 128);
            scratch.Faults.Add(history);
            await runner.DropReply(release, ct);
            history.Hits.ShouldBe(1);
            runner.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Leased);
            runner.OnlySlot.HistoryAttempts.ShouldBe(1);
            runner.OnlySlot.NextLingerAt.ShouldBe(T0.AddMinutes(1));
        }

        await using var restarted = new Runner(scratch);
        Outcome(await restarted.Send(release, ct)).ShouldBe("deferred", "the backoff survives the restart");
        restarted.OnlySlot.State.ShouldBe(WorkspaceSlotStates.Leased);
        scratch.Clock.Advance(TimeSpan.FromMinutes(1));
        var answer = await restarted.Send(release, ct);
        AssertSettled(answer, a, "released");
        var receipt = restarted.Pool.Ledger().Settlement(request).ShouldNotBeNull();
        receipt.TaskId.ShouldBe(TaskA);
        receipt.Outcome.ShouldBe("released");
        restarted.Pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();

        var b = await restarted.Mirror(scratch.RequestB(), ct);
        b.SlotId.ShouldBe(a.SlotId);
        b.Generation.ShouldBe(a.Generation!.Value + 1);
        b.Path.ShouldBe(a.Path);
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        Git(b.Path, "status", "--porcelain=v1", "--untracked-files=all").ShouldBeEmpty();

        // That answer can be lost too. The reconciler's replay after reuse is refused but carries the receipt.
        var replay = await restarted.Send(release, ct);
        Refused(replay, WorkspaceSlotCodes.GenerationMismatch);
        replay.Payload!.Value.Deserialize<WorkspaceSlotSettlement>(PhoneHomeFraming.Json).ShouldBe(receipt);
        restarted.OnlySlot.TaskId.ShouldBe(TaskB);
    }

    private static void AssertKept(QuarantinedDirectoryRecord q, string path, SortedDictionary<string, string> before)
    {
        q.Path.ShouldBe(path);
        q.IsOpen.ShouldBeTrue();
        q.Locked.ShouldBeTrue();
        q.Disposition.ShouldBeNull();
        q.SettledLeaseGeneration.ShouldBeNull();
        q.AutoRemovalStarted.ShouldBeFalse();
        File.Exists(Path.Combine(GitDir(path), "locked")).ShouldBeTrue();
        Tree(path).ShouldBe(before);
    }

    private static void AssertTransition(JsonObject heartbeat, WorkspaceSlotRecord slot, DateTimeOffset since, long age)
    {
        var row = heartbeat["workspaceSlotTransitions"].ShouldNotBeNull().AsArray().ShouldHaveSingleItem()!.AsObject();
        row.Select(p => p.Key).Order().ToArray().ShouldBe(["ageSeconds", "generation", "sinceUtc", "slotId", "state"]);
        row["slotId"]!.GetValue<string>().ShouldBe(slot.Id);
        row["generation"]!.GetValue<int>().ShouldBe(slot.LeaseGeneration);
        row["state"]!.GetValue<string>().ShouldBe(slot.State);
        row["sinceUtc"]!.GetValue<DateTimeOffset>().ShouldBe(since);
        row["ageSeconds"]!.GetValue<long>().ShouldBe(age);
    }

    private static PhoneHomeFrame MirrorFrame(WorkspaceSlotLeaseRequest request) =>
        Frame(PhoneHomeOperation.WorkspaceMirror, new PhoneHomeWorkspaceMirrorRequest(
            request.Branch, request.Sha, "task-" + request.TaskId.ToString("N")[..8],
            Binding: new(request.TaskId, 1, request.PreparationId, "runner-a", Store.ToString("D")),
            Slot: true, Cold: request.Cold));

    private static PhoneHomeFrame ReleaseFrame(PhoneHomeWorkspaceMirrorResponse slot, Guid task) =>
        Frame(PhoneHomeOperation.WorkspaceSlotRelease, new PhoneHomeWorkspaceSlotReleaseRequest(slot.SlotId!, slot.Generation!.Value, task));

    private static PhoneHomeFrame Frame(PhoneHomeOperation operation, object body) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation, JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json));

    private static PhoneHomeWorkspaceMirrorResponse Receipt(PhoneHomeFrame frame)
    {
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result, frame.ErrorDetail);
        return frame.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!;
    }

    private static string Outcome(PhoneHomeFrame frame)
    {
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result, frame.ErrorDetail);
        return frame.Payload!.Value.GetProperty("outcome").GetString()!;
    }

    private static void AssertSettled(PhoneHomeFrame frame, PhoneHomeWorkspaceMirrorResponse lease, string actual)
    {
        Outcome(frame).ShouldBeOneOf(actual, "already_free");
        frame.Payload!.Value.GetProperty("slotId").GetString().ShouldBe(lease.SlotId);
        frame.Payload.Value.GetProperty("generation").GetInt32().ShouldBe(lease.Generation!.Value);
    }

    private static void Refused(PhoneHomeFrame frame, string reason)
    {
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Error);
        frame.ErrorDetail.ShouldBe(reason);
    }

    private static readonly Guid Store = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class Runner : IAsyncDisposable, IHttpClientFactory
    {
        private readonly SessionRunnerRuntime _runtime;
        private readonly PhoneHomeCommandDispatcher _dispatcher;
        private readonly PhoneHomeConnectionService _connection;
        public SlotLog Log { get; } = new();
        public RunnerWorkspaceSlotPool Pool { get; }
        public WorkspaceSlotRecord OnlySlot => Pool.Ledger().Slots.ShouldHaveSingleItem();

        public RunnerWorkspaceService Service { get; }

        public Runner(C0824SlotScratch scratch, bool enabled = true, IPhoneHomeRuntimeSurface? runtime = null)
        {
            var settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = "runner-a", AllowedCwd = scratch.Work, StoreIdPath = scratch.Root + "/store-id",
                RunnerRepository = scratch.Clone, Capacity = 2, CapacityStatePath = scratch.Root + "/capacity",
                LaunchGenerationsPath = scratch.Root + "/generations",
                WorkspaceSlots = Settings(s => { s.Enabled = enabled; s.RcFencePath = scratch.Root + "/rc.lock"; }),
            };
            File.WriteAllText(settings.StoreIdPath, Store.ToString("D"));
            var service = Service = scratch.Service();
            Pool = new(service, settings.WorkspaceSlots, settings.Capacity, scratch.Clock, scratch.FileSystem,
                scratch.Processes, scratch.Disk, logger: Log);
            if (enabled) service.SlotPool = Pool;
            _dispatcher = new(runtime ?? new C0824StoreRuntime(Store), settings, logger: Log, time: scratch.Clock);
            _dispatcher.UseWorkspace(service);
            _runtime = new(Options.Create(new SessionRunnerSettings { SessionLogPath = scratch.Root + "/sessions" }),
                NullLogger<SessionRunnerRuntime>.Instance);
            _connection = new(Options.Create(settings), new PhoneHomeAdoptionGate(), _dispatcher, _runtime,
                this, scratch.Clock, NullLogger<PhoneHomeConnectionService>.Instance);
        }

        public HttpClient CreateClient(string name) => throw new NotSupportedException();

        public Task<PhoneHomeFrame> Send(PhoneHomeFrame frame, CancellationToken ct) =>
            _dispatcher.DispatchAsync(frame with { RequestId = Guid.NewGuid() }, ct);

        public async Task<PhoneHomeWorkspaceMirrorResponse> Mirror(WorkspaceSlotLeaseRequest request, CancellationToken ct) =>
            Receipt(await Send(MirrorFrame(request), ct));

        public async Task Interrupt(PhoneHomeFrame frame, string phase, CancellationToken ct)
        {
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Pool.PhaseCut = at =>
            {
                if (at != phase) return;
                cut.Cancel();
                cut.Token.ThrowIfCancellationRequested();
            };
            try
            {
                var reply = await Send(frame, cut.Token);
                throw new ShouldAssertException($"Expected cancellation at {phase}, got {reply.Kind} {reply.Payload} {reply.ErrorDetail}");
            }
            catch (OperationCanceledException) when (cut.IsCancellationRequested && !ct.IsCancellationRequested) { }
            finally { Pool.PhaseCut = null; }
        }

        public async Task DropReply(PhoneHomeFrame frame, CancellationToken ct)
        {
            using var socket = new PhoneHomeTestWebSocket();
            socket.FailNextSend(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
            await _connection.DispatchAndReplyAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes),
                frame with { RequestId = Guid.NewGuid() }, 1, ct);
            socket.State.ShouldBe(WebSocketState.Aborted);
            socket.Sent.ShouldBeEmpty();
        }

        public async Task<JsonObject> Heartbeat(CancellationToken ct)
        {
            using var socket = new PhoneHomeTestWebSocket();
            await _connection.SendHeartbeatAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), 1, ct);
            var frame = socket.Sent.ShouldHaveSingleItem();
            frame.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
            return JsonNode.Parse(frame.Payload!.Value.GetRawText())!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            _connection.Dispose();
            await _runtime.DisposeAsync();
            Pool.Dispose();
        }
    }

    private sealed class SlotLog : ILogger<PhoneHomeCommandDispatcher>
    {
        public List<string> Entries { get; } = [];
        private readonly List<Dictionary<string, object?>> _deferred = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            var message = format(state, error);
            Entries.Add(message + " " + error?.Message);
            if (message.Contains("deferred", StringComparison.OrdinalIgnoreCase)
                && state is IEnumerable<KeyValuePair<string, object?>> fields)
                _deferred.Add(fields.ToDictionary(StringComparer.OrdinalIgnoreCase));
        }

        public void AssertDeferred(int prior, Guid task, int age, string reason)
        {
            _deferred.Count.ShouldBe(prior + 1, "one runner log per deferred reply");
            var row = _deferred[prior];
            row["Runner"].ShouldBe("runner-a");
            row["Slot"].ShouldBe("ws-01");
            Convert.ToInt32(row["Generation"]).ShouldBe(1);
            row["Task"]!.ToString().ShouldBe(task.ToString());
            row["AgeSeconds"]!.ToString().ShouldBe(age.ToString());
            row["Reason"]!.ToString()!.ShouldContain(reason);
        }
    }
}
