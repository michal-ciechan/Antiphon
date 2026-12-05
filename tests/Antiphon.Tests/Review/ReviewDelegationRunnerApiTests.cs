using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// The real <see cref="DelegationReviewAgentRunner"/> under the real executor and Postgres, with the
/// delegation seam (<see cref="IReviewTaskGateway"/>) scripted so no agent launches: the reviewer node
/// dispatches one read-only Review task in a worktree at the PR head, parks Waiting with the task id,
/// and completes from the task's report on a later pass (or fails with the task's reason).
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewDelegationRunner")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<ReviewDelegationRunnerApiTests.Factory>(Shared = SharedType.PerClass)]
public class ReviewDelegationRunnerApiTests(ReviewDelegationRunnerApiTests.Factory factory)
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);
    private static readonly string BaseSha = new('a', 40);
    private const string Repo = "acme/delegated";
    private const string RepoPath = @"C:\repos\acme-delegated";
    private const string Anchor = "finally { _lock.Release(); }";

    private const string Diff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,4 +10,6 @@ public sealed class Lease
             public async Task SaveAsync(CancellationToken ct)
             {
        -        await _db.SaveChangesAsync(ct);
        +        try { await _db.SaveChangesAsync(ct); }
        +        finally { _lock.Release(); }
        +        _released = true;
             }
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files = [new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1)];

    [Before(Test)]
    public async Task ResetAsync()
    {
        await factory.ResetAsync();
        factory.Decisions.Reset();
        factory.Tasks.Reset();
        await factory.EnsureProjectAsync();
    }

    [Test]
    public async Task The_reviewer_is_a_read_only_review_task_at_the_head_and_its_report_completes_the_node()
    {
        const int number = 301;
        var head = new string('b', 40);
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, head, Files, Diff);
        Script();
        using var client = factory.CreateClient();
        var id = await CreateRunAsync(client, number);

        // 1. One task is dispatched and the reviewer node parks with its id; the executor waits on nothing.
        var parked = await RunPassAsync(client, id);
        var (request, projectId, callerDirectory, taskId) = factory.Tasks.Created.ShouldHaveSingleItem(parked.GetRawText());
        AssertParkedReviewer(parked, "Waiting", taskId.ToString("D"));
        request.Kind.ShouldBe(AgentTaskKind.Worker);
        request.Role.ShouldBe(AgentTaskRole.Review);
        request.Workspace.ShouldBe(WorkspaceMode.Worktree);
        request.WorktreeBaseRequestedRef.ShouldBe(head);
        request.CommitOnSettle.ShouldBe("Never");
        request.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        request.ModelLevel.ShouldBe(AgentModelLevel.High, "SEED-0001 is major, so its group is the deep tier");
        request.RunnerId.ShouldBeNull();
        request.Goal.ShouldContain("read-only code review");
        request.Goal.ShouldContain("@abf 1 review-findings/1.0");
        request.Goal.ShouldContain("Assigned checks (each gets one row in the checks record): SEED-0001");
        request.Goal.ShouldContain("--- context pack", Case.Sensitive, "a small pack is inlined");
        request.Goal.ShouldContain(Anchor);
        request.Goal.Length.ShouldBeLessThanOrEqualTo(DelegationReviewAgentRunner.MaxGoalChars);
        projectId.ShouldBe(factory.ProjectId);
        callerDirectory.ShouldBe(RepoPath);
        factory.Tasks.Heads.ShouldHaveSingleItem().ShouldBe((RepoPath, ReviewHost.GitHub, (int?)number, head));

        var stillParked = await RunPassAsync(client, id);
        AssertParkedReviewer(stillParked, "Waiting", taskId.ToString("D"));
        factory.Tasks.Created.Count.ShouldBe(1, "a pass that finds the task still running dispatches nothing");

        // 2. The task settles with a review-findings document; a later pass completes the node and the walk goes on.
        factory.Tasks.Finish(taskId, AgentTaskStatus.Succeeded,
            "Reviewed the lease change.\n\n" + ScriptedReviewer.Document(["SEED-0001"],
            [
                new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", Anchor, "The release runs before the save is flushed",
                    "The lock is released while the flush is pending."),
            ]) + "\n--- next stage ---\nnext: done\n");
        var run = await RunPassAsync(client, id);
        run.GetProperty("status").GetString().ShouldBe("AwaitingFixes", run.GetRawText());
        var reviewer = Node(run, "reviewer");
        reviewer.GetProperty("status").GetString().ShouldBe("Succeeded");
        reviewer.GetProperty("summary").GetString()!.ShouldStartWith("1 findings");
        reviewer.GetProperty("provider").GetString().ShouldBe("delegate-claudecode");
        reviewer.GetProperty("transport").GetString().ShouldBe("Seat");
        reviewer.GetProperty("inputTokens").GetInt64().ShouldBe(4000);
        reviewer.GetProperty("costUsd").GetDecimal().ShouldBe(0.37m);
        Node(run, "review").GetProperty("status").GetString().ShouldBe("Succeeded");
        factory.Tasks.Created.Count.ShouldBe(1, "polling never dispatches a second task");

        var findings = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings")).GetProperty("items").EnumerateArray().ToList();
        var finding = findings.ShouldHaveSingleItem();
        finding.GetProperty("checkId").GetString().ShouldBe("SEED-0001");
        finding.GetProperty("severity").GetString().ShouldBe("Major");

        // 3. The pack a too-large brief points at is served as text.
        using var pack = await client.GetAsync($"/api/review-runs/{id}/packs/1/{Uri.EscapeDataString(reviewer.GetProperty("itemKey").GetString()!)}");
        pack.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await pack.Content.ReadAsStringAsync()).ShouldContain("# Output contract");
    }

    [Test]
    public async Task An_executor_restart_before_handle_save_recovers_the_existing_reviewer_task()
    {
        var request = new ReviewAgentRequest(Guid.NewGuid(), 2, 1, "restart",
            "fixture pack", new string('a', 64), ["SEED-0001"], Repo, 301, new string('b', 40), 1,
            NodeExecutionId: Guid.NewGuid());
        string? createdHandle;
        await using (var first = factory.Services.CreateAsyncScope())
        {
            var runner = first.ServiceProvider.GetRequiredService<DelegationReviewAgentRunner>();
            createdHandle = (await runner.RunAsync(request, default)).Handle;
        }

        await using var restarted = factory.Services.CreateAsyncScope();
        var recovered = await restarted.ServiceProvider.GetRequiredService<DelegationReviewAgentRunner>().RunAsync(request, default);
        recovered.Status.ShouldBe(ReviewAgentStatus.Pending);
        recovered.Handle.ShouldBe(createdHandle);
        var persisted = factory.Tasks.Created.ShouldHaveSingleItem();
        recovered.Handle.ShouldBe(persisted.Id.ToString("D"));
        factory.Tasks.Heads.ShouldHaveSingleItem();
    }

    [Test]
    public async Task A_failed_reviewer_task_fails_the_node_with_its_reason()
    {
        const int number = 302;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, new string('c', 40), Files, Diff);
        Script();
        using var client = factory.CreateClient();
        var id = await CreateRunAsync(client, number);
        var parked = await RunPassAsync(client, id);
        var (_, _, _, taskId) = factory.Tasks.Created.ShouldHaveSingleItem(parked.GetRawText());

        factory.Tasks.Finish(taskId, AgentTaskStatus.Failed, null, "the worktree could not be provisioned");
        var run = await RunPassAsync(client, id);
        run.GetProperty("status").GetString().ShouldBe("Failed", run.GetRawText());
        var reviewer = Node(run, "reviewer");
        reviewer.GetProperty("status").GetString().ShouldBe("Failed");
        reviewer.GetProperty("summary").GetString()!.ShouldContain("failed: the worktree could not be provisioned");
        Node(run, "review").GetProperty("summary").GetString()!.ShouldContain("the worktree could not be provisioned");
    }

    [Test]
    public async Task BusyAdmissionRetriesReviewerCreate()
    {
        const int number = 303;
        factory.Host.Open(number, "Retry a contended reviewer", "dana", BaseSha, new string('d', 40), Files, Diff);
        Script();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var journal = scope.ServiceProvider.GetRequiredService<IWorkspaceReservationJournal>();
        factory.Tasks.BeforeCreate = async ct =>
        {
            var admitted = await journal.TryAdmitConsumerAsync(new WorkspaceReservationCommand(
                WorkspaceReservationKey.For(Path.GetTempPath(), "", null), WorkspaceReservationKind.Launch), ct,
                WorkspaceAdmissionWaitPolicy.Interactive);
            await journal.ReleaseConsumerAsync(admitted.Snapshot!.Id, admitted.Snapshot.Generation, ct);
        };

        await using var holder = new NpgsqlConnection(db.Database.GetConnectionString());
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(1017, 459)", holder, transaction);
        await command.ExecuteNonQueryAsync();
        using var client = factory.CreateClient();
        var id = await CreateRunAsync(client, number);
        var deferred = await RunPassAsync(client, id);
        // The API projects a waiting reviewer with no task handle as Pending.
        AssertParkedReviewer(deferred, "Pending", "reviewer creation waiting for workspace admission");
        factory.Tasks.Created.ShouldBeEmpty();
        await transaction.RollbackAsync();

        var parked = await RunPassAsync(client, id);
        var (_, _, _, taskId) = factory.Tasks.Created.ShouldHaveSingleItem(parked.GetRawText());
        AssertParkedReviewer(parked, "Waiting", taskId.ToString("D"));

        // The class shares a store. Retire this queued run before the next test resets the task gateway.
        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    [Test]
    public async Task Real_gateway_parks_when_workspace_admission_is_busy()
    {
        const int number = 304;
        using var repo = await ScratchGitRepo.CreateSeededWithOriginAsync("review-admission", "fixture.txt", "Reviewer fixture");
        string head;
        using (var checkout = new LibGit2Sharp.Repository(repo.Path))
            head = checkout.Head.Tip.Sha;

        var cut = new AdmissionParkCut();
        await using var host = new RealGatewayFactory(repo.Path, cut);
        host.Host.Open(number, "Park a contended reviewer", "dana", BaseSha, head, Files, Diff);
        Script(host);
        await host.EnsureProjectAsync();
        using var client = host.CreateClient();
        var id = await CreateRunAsync(client, number);
        cut.RunId = Guid.Parse(id);
        await using var read = host.Services.CreateAsyncScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = db.Database.GetConnectionString();
        await using var holder = new NpgsqlConnection(connection);
        await using var probe = new NpgsqlConnection(connection);
        using var budget = new CancellationTokenSource(StepTimeout);
        var ct = budget.Token;
        await holder.OpenAsync(ct);
        await probe.OpenAsync(ct);
        await using var held = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);

        var executor = host.Services.GetServices<IHostedService>().OfType<ReviewWorkflowExecutor>().Single();
        var pass = executor.RunPendingAsync(ct);
        try
        {
            await ReachCutAsync(cut.AdmissionEntered.Task, pass, "workspace admission", ct);
            (await TryCreateGateAsync(probe, ct)).ShouldBeFalse("the real creator must hold the shared gate at journal entry");
            var running = await db.ReviewRuns.AsNoTracking().SingleAsync(run => run.Id == cut.RunId, ct);
            var started = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(node =>
                node.RunId == cut.RunId && node.NodeId == "reviewer", ct);
            running.Status.ShouldBe(ReviewRunStatus.Running);
            started.Status.ShouldBe(ReviewNodeStatus.Running);
            var attempt = ReviewWalk.Output<ReviewerOutput>(started)?.Attempts ?? 1;
            var taskId = ReviewPackTaskIdentity.ForAttempt(cut.RunId, started.Iteration, started.ItemKey!, started.Id, attempt);
            cut.ContinueAdmission.TrySetResult();

            await using var blockedByHolder = new NpgsqlCommand(
                "SELECT @holder = ANY(pg_blocking_pids(@journal))", probe);
            blockedByHolder.Parameters.AddWithValue("holder", holder.ProcessID);
            blockedByHolder.Parameters.AddWithValue("journal", await cut.AdmissionEntered.Task);
            while (!cut.ParkCommitting.Task.IsCompleted && !pass.IsCompleted)
            {
                if (Equals(await blockedByHolder.ExecuteScalarAsync(ct), true))
                {
                    var canCreate = await TryCreateGateAsync(probe, ct);
                    var state = await db.ReviewRuns.AsNoTracking().SingleAsync(run => run.Id == cut.RunId, ct);
                    state.Status.ShouldBe(ReviewRunStatus.Queued,
                        $"Reviewer journal is blocked by the live workspace holder; second create transaction acquired the shared gate: {canCreate}.");
                    break;
                }
            }

            await ReachCutAsync(cut.ParkCommitting.Task, pass, "park commit", ct);
            (await TryCreateGateAsync(probe, ct)).ShouldBeTrue("create rollback must release the shared gate before park commits");
            await using var tryWorkspace = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(1017, 459)", probe);
            Equals(await tryWorkspace.ExecuteScalarAsync(ct), false).ShouldBeTrue("workspace admission must still be held");
            cut.ContinuePark.TrySetResult();
            (await pass.WaitAsync(ct)).ShouldBe(1);

            var api = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);
            AssertParkedReviewer(api, "Pending", "reviewer creation waiting for workspace admission");
            var parked = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(node => node.Id == started.Id, ct);
            parked.Status.ShouldBe(ReviewNodeStatus.Waiting);
            var output = ReviewWalk.Output<ReviewerOutput>(parked).ShouldNotBeNull();
            output.Handle.ShouldBeNull();
            output.Attempts.ShouldBe(attempt);
            (await db.AgentTasks.AnyAsync(task => task.Id == taskId || task.ReviewerNodeId == started.Id, ct)).ShouldBeFalse();
            (await db.WorkspaceUseReservations.AnyAsync(row => row.TaskId == taskId, ct)).ShouldBeFalse();
            host.SessionRunner.LaunchAttempts.ShouldBeEmpty();
        }
        finally
        {
            await budget.CancelAsync();
            cut.ContinueAdmission.TrySetResult();
            cut.ContinuePark.TrySetResult();
            await held.RollbackAsync();
            try { await pass; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task Admission_release_preserves_the_park_then_resumes_the_same_attempt()
    {
        await using var world = await factory.RaceAsync("A-2");
        await using var held = await world.HoldWorkspaceAsync();
        var rollback = world.Cuts.Arm("old", "create-rollback");
        var park = world.Cuts.Arm("old", "park-commit");
        var pass = world.Pass("old");
        await world.ReachAsync(rollback, pass);
        var before = await world.ReadAsync();
        before.AssertRunning("A-2");
        (await world.CanTakeCreateGateAsync()).ShouldBeTrue("A-2 create rollback releases the gate");
        await held.RollbackAsync(world.Token);
        rollback.Release();

        await world.ReachAsync(park, pass);
        (await world.ReadAsync()).AssertSame(before, "A-2 admission release must not admit inline");
        (await world.CanTakeCreateGateAsync()).ShouldBeTrue("A-2 park must not hold the create gate");
        world.Cuts.JournalCalls("old").ShouldBe(1, "A-2 one immediate admission attempt");
        park.Release();
        (await pass).ShouldBe(1);
        var parked = await world.ReadAsync();
        parked.Owner.ShouldBe(before.Owner, "A-2 park still belongs to the original claim");
        parked.AssertParked(before, null, "A-2");
        await world.ResumeAsync(parked);
    }

    [Test]
    [Arguments("A-3a", false)]
    [Arguments("A-3b", true)]
    public async Task Close_serializes_with_the_admission_park(string id, bool parkFirst)
    {
        await using var world = await factory.RaceAsync(id, kafka: true);
        await using var held = await world.HoldWorkspaceAsync();
        var park = world.Cuts.Arm("old", parkFirst ? "park-commit" : "park-lock");
        var pass = world.Pass("old");
        var parkPid = await world.ReachAsync(park, pass);
        var before = await world.ReadAsync();
        before.AssertRunning(id);
        await using var hub = await world.ConnectHubAsync();
        if (parkFirst)
        {
            var closeCut = world.Cuts.Arm("close", "run-lock");
            var close = world.CloseAsync();
            var closePid = await world.ReachAsync(closeCut, close);
            closeCut.Release();
            await world.ConfirmBlockedAsync(closePid, parkPid, close);
            await world.NoInvalidationAsync(hub);
            park.Release();
            await pass;
            await close;
            (await world.ClosePreviousStatusAsync()).ShouldBe("Queued", id);
        }
        else
        {
            await world.CloseAsync();
            await world.DrainAsync(hub);
            var closed = await world.ReadAsync();
            park.Release();
            await pass;
            (await world.ReadAsync()).AssertSame(closed, id);
            await world.NoInvalidationAsync(hub);
        }
        var terminal = await world.ReadAsync();
        terminal.Status.ShouldBe(ReviewRunStatus.Closed, id);
        terminal.Parent!.Id.ShouldBe(before.Parent!.Id, id);
        terminal.Child!.Id.ShouldBe(before.Child!.Id, id);
        terminal.Parent.Status.ShouldBe(ReviewNodeStatus.Skipped, id);
        terminal.Child.Outcome.ShouldBe(ReviewNodeExecution.SupersededOutcome, id);
        terminal.TaskCount.ShouldBe(0, id);
    }

    [Test]
    [Arguments("A-4a", "graceful")]
    [Arguments("A-4b", "expired-lease")]
    [Arguments("A-4c", "lost-park-ack")]
    public async Task Restart_recovers_the_same_reviewer_attempt(string id, string mode)
    {
        await using var world = await factory.RaceAsync(id, kafka: true);
        await using var held = await world.HoldWorkspaceAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(world.Token);
        var park = world.Cuts.Arm("old", "park-commit");
        var lostAck = mode == "lost-park-ack" ? world.Cuts.Arm("old", "park-committed") : null;
        var recovery = mode != "lost-park-ack" ? world.Cuts.Arm("old", "recovery-lock") : null;
        var pass = world.Pass("old", stop.Token);
        await world.ReachAsync(park, pass);
        var before = await world.ReadAsync();
        before.AssertRunning(id);
        if (mode == "graceful")
            await stop.CancelAsync();
        park.Release(mode == "expired-lease" ? new InvalidOperationException("simulated precommit death") : null);
        if (lostAck is not null)
        {
            await world.ReachAsync(lostAck, pass);
            (await world.ReadAsync()).AssertParked(before, null, id);
            lostAck.Release(new InvalidOperationException("simulated loss of committed park acknowledgment"));
            await pass;
            (await world.ReadAsync()).AssertParked(before, null, id);
        }
        else
        {
            await world.ReachAsync(recovery!, pass);
            (await world.ReadAsync()).AssertSame(before, id + " rolled back before recovery");
            recovery!.Release(mode == "expired-lease" ? new InvalidOperationException("dying owner cannot write") : null);
            if (mode == "graceful")
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => { await pass; });
                var released = await world.ReadAsync();
                released.Status.ShouldBe(ReviewRunStatus.Queued, id);
                released.Parent!.Status.ShouldBe(ReviewNodeStatus.Pending, id);
                released.Child.ShouldBe(before.Child, id + " rollback discarded staged output before release");
            }
            else
            {
                await pass;
                (await world.ReadAsync()).AssertSame(before, id);
                (await world.Pass("early", fresh: true)).ShouldBe(0, id + " lease is still live");
                world.ExpireLease();
            }
        }
        await held.RollbackAsync(world.Token);
        await world.ResumeAsync(before, fresh: true);
    }

    [Test]
    public async Task Only_one_poll_claims_a_queued_run_with_a_fixed_clock()
    {
        await using var world = await factory.RaceAsync("A-5a");
        await world.CheckOneWalkingClaimAsync();
    }

    [Test]
    [Arguments("A-5b", "reclaim-park")]
    [Arguments("A-5c", "refresh-park")]
    [Arguments("A-5d", "reclaim-start")]
    [Arguments("A-5e", "reclaim-save")]
    [Arguments("A-5f", "reclaim-release")]
    [Arguments("A-5g", "reclaim-fail")]
    public async Task Stale_executor_cannot_write_after_ownership_changes(string id, string mode)
    {
        await using var world = await factory.RaceAsync(id, kafka: true);
        if (mode == "reclaim-save")
            (await world.Pass("seed")).ShouldBe(1, id);
        await using var held = await world.HoldWorkspaceAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(world.Token);
        var stage = mode switch
        {
            "reclaim-start" => "child-start-lock",
            "reclaim-save" => "child-save-lock",
            "reclaim-release" => "runner",
            "reclaim-fail" => "parent-start-lock",
            _ => "park-lock",
        };
        var oldCut = world.Cuts.Arm("old", stage);
        var old = world.Pass("old", stop.Token);
        await world.ReachAsync(oldCut, old);
        var previous = await world.ReadAsync();
        if (mode == "refresh-park")
            await world.RefreshAsync();
        else
            world.ExpireLease();
        var winner = world.Cuts.Arm("winner", "runner");
        var replace = world.Pass("winner");
        await world.ReachAsync(winner, replace);
        var state = await world.ReadAsync();
        state.AssertRunning(id);
        state.Owner.Version.ShouldNotBe(previous.Owner.Version, id);
        if (mode == "refresh-park")
        {
            state.Owner.IterationId.ShouldNotBe(previous.Owner.IterationId, id);
            (await world.VersionAsync(previous.Owner.IterationId)).ShouldBe(previous.Owner.Version, id);
        }
        else
        {
            state.Owner.IterationId.ShouldBe(previous.Owner.IterationId, id);
            if (previous.Child is not null)
                state.Child!.Id.ShouldBe(previous.Child.Id, id + " replacement reused the persisted reviewer");
        }

        if (mode is "reclaim-release" or "reclaim-fail")
        {
            var recovery = world.Cuts.Arm("old", "recovery-lock");
            if (mode == "reclaim-release")
                await stop.CancelAsync();
            oldCut.Release(mode == "reclaim-fail" ? new InvalidOperationException("force outer failure after rollback") : null);
            await world.ReachAsync(recovery, old);
            recovery.Release();
        }
        else
            oldCut.Release();

        if (mode == "reclaim-release")
            await Should.ThrowAsync<OperationCanceledException>(async () => { await old; });
        else
            await old;
        (await world.ReadAsync()).AssertSame(state, id);
        if (mode == "reclaim-start")
            world.Cuts.RunnerCalls("old").ShouldBe(0, id + " stale start must not enter the runner");
        winner.Release();
        await replace;
    }

    [Test]
    public async Task Owned_save_keeps_the_token_from_its_own_iteration_write()
    {
        const string id = "A-5h";
        await using var world = await factory.RaceAsync(id);
        await world.PrepareAuthorWaitAsync();
        await world.RequestRoundAsync("round", "version continuation");
        var before = await world.ReadAsync();
        var successor = world.Cuts.Arm("winner", "iteration-created");
        var intake = world.Cuts.Arm("winner", "iteration-updated");
        var runner = world.Cuts.Arm("winner", "runner");
        var pass = world.Pass("winner");
        await world.ReachAsync(successor, pass);
        (await world.ReadAsync()).Owner.IterationId.ShouldBe(before.Owner.IterationId, id);
        successor.Release();
        await world.ReachAsync(intake, pass);
        var inserted = await world.ReadAsync();
        inserted.Owner.IterationId.ShouldNotBe(before.Owner.IterationId, id);
        intake.Release();
        await world.ReachAsync(runner, pass);
        var updated = await world.ReadAsync();
        updated.Owner.IterationId.ShouldBe(inserted.Owner.IterationId, id);
        updated.Owner.Version.ShouldNotBe(inserted.Owner.Version, id);
        world.Cuts.Request("winner").Claim.ShouldBe(updated.Owner, id + " runner receives the version of the owned intake write");
        runner.Release();
        await pass;
        (await world.ReadAsync()).TaskCount.ShouldBe(1, id);
    }

    [Test]
    [Arguments("A-6a", "duplicate")]
    [Arguments("A-6b", "unrelated-run-update")]
    [Arguments("A-6c", "stale-manual-requeue")]
    public async Task Duplicate_park_and_requeue_preserve_the_winning_walk(string id, string mode)
    {
        await using var world = await factory.RaceAsync(id, kafka: true);
        if (mode == "stale-manual-requeue")
        {
            await world.PrepareAuthorWaitAsync();
            var stale = world.Cuts.Arm("old", "run-lock");
            var request = world.RequestRoundAsync("old", "stale steer");
            await world.ReachAsync(stale, request);
            await world.RequestRoundAsync("round", "winning steer");
            var winner = world.Cuts.Arm("winner", "runner");
            var pass = world.Pass("winner");
            await world.ReachAsync(winner, pass);
            var state = await world.ReadAsync();
            state.Steer.ShouldBe("winning steer", id);
            state.AssertRunning(id);
            stale.Release();
            await request;
            (await world.ReadAsync()).AssertSame(state, id);
            winner.Release();
            await pass;
            return;
        }

        await using var held = await world.HoldWorkspaceAsync();
        var park = world.Cuts.Arm("old", "park-lock");
        var old = world.Pass("old");
        await world.ReachAsync(park, old);
        var before = await world.ReadAsync();
        if (mode == "unrelated-run-update")
            await world.ChangeRunMetadataAsync();
        park.Release();
        await old;
        var parked = await world.ReadAsync();
        parked.AssertParked(before, null, id);
        parked.Owner.ShouldBe(before.Owner, id);
        if (mode == "unrelated-run-update")
        {
            parked.Steer.ShouldBe("unrelated metadata", id);
            return;
        }

        await using var hub = await world.ConnectHubAsync();
        await world.ReplayParkAsync(before.Owner);
        (await world.ReadAsync()).AssertSame(parked, id + " replay while queued");
        await world.NoInvalidationAsync(hub);
        await world.CheckOneClaimAsync(id);
        var claimed = await world.ReadAsync();
        await world.ReplayParkAsync(before.Owner);
        (await world.ReadAsync()).AssertSame(claimed, id + " replay after replacement claim");
        await world.NoInvalidationAsync(hub);
        await held.RollbackAsync(world.Token);
        world.ExpireLease();
        await world.ResumeAsync(parked);
    }

    [Test]
    [Arguments("A-7a", "create-first")]
    [Arguments("A-7b", "lost-create-ack")]
    [Arguments("A-7c", "park-first")]
    [Arguments("A-7d", "close-first")]
    [Arguments("A-7e", "refresh-first")]
    [Arguments("A-7f", "reclaim-first")]
    [Arguments("A-7g", "close-after-create")]
    [Arguments("A-7h", "refresh-after-create")]
    [Arguments("A-7m", "lock-order")]
    public async Task Late_create_is_serialized_with_the_park(string id, string mode)
    {
        await using var world = await factory.RaceAsync(id);
        if (mode is "close-after-create" or "refresh-after-create" or "lock-order")
        {
            await world.CheckCreateLockOrderAsync(mode);
            return;
        }

        await using var held = await world.HoldWorkspaceAsync();
        var park = world.Cuts.Arm("old", "park-lock");
        var pass = world.Pass("old");
        await world.ReachAsync(park, pass);
        var before = await world.ReadAsync();
        var request = world.Cuts.Request("old");
        await held.RollbackAsync(world.Token);
        if (mode is "create-first" or "lost-create-ack")
        {
            var ack = mode == "lost-create-ack" ? world.Cuts.Arm("late", "create-committed") : null;
            var late = world.CreateAsync("late", request);
            if (ack is not null)
            {
                await world.ReachAsync(ack, late);
                (await world.ReadAsync()).TaskCount.ShouldBe(1, id);
                ack.Release(new InvalidOperationException("simulated loss of committed task acknowledgment"));
            }
            (await late).ShouldBe(before.TaskId!.Value, id);
            park.Release();
            await pass;
            (await world.ReadAsync()).AssertParked(before, before.TaskId!.Value.ToString("D"), id);
            await world.ResumeAsync(before, alreadyCreated: true);
            return;
        }

        var create = world.Cuts.Arm("late", "run-lock");
        var losing = world.CreateAsync("late", request);
        await world.ReachAsync(create, losing);
        Task<int>? replacement = null;
        RaceCut? run = null;
        if (mode == "park-first")
        {
            park.Release();
            await pass;
            (await world.ReadAsync()).AssertParked(before, null, id);
        }
        else if (mode == "close-first")
            await world.CloseAsync();
        else
        {
            if (mode == "refresh-first")
                await world.RefreshAsync();
            else
                world.ExpireLease();
            run = world.Cuts.Arm("winner", "runner");
            replacement = world.Pass("winner");
            await world.ReachAsync(run, replacement);
        }

        var state = await world.ReadAsync();
        if (mode == "reclaim-first")
        {
            state.AssertRunning(id);
            state.Owner.IterationId.ShouldBe(before.Owner.IterationId, id);
            state.Owner.Version.ShouldNotBe(before.Owner.Version, id);
            state.Child!.Id.ShouldBe(before.Child!.Id, id);
        }
        create.Release();
        await Should.ThrowAsync<ReviewClaimLostException>(async () => { await losing; });
        world.Cuts.JournalCalls("late").ShouldBe(0, id);
        var after = await world.ReadAsync();
        after.AssertSame(state, id);
        after.TaskCount.ShouldBe(0, id);
        after.Reservations.ShouldBe(0, id);
        park.Release();
        await pass;
        (await world.ReadAsync()).AssertSame(state, id);
        if (run is not null)
        {
            run.Release();
            await replacement!;
        }
    }

    [Test]
    [Arguments("A-7i", "node")]
    [Arguments("A-7j", "group")]
    [Arguments("A-7k", "attempt")]
    [Arguments("A-7l", "task-id")]
    public async Task Invalid_pack_binding_has_no_create_effects(string id, string coordinate)
    {
        await using var world = await factory.RaceAsync(id);
        var runner = world.Cuts.Arm("winner", "runner");
        var pass = world.Pass("winner");
        await world.ReachAsync(runner, pass);
        var request = world.Cuts.Request("winner");
        var corrupted = coordinate switch
        {
            "node" => request with { NodeExecutionId = await world.AddNonReviewerAsync(request) },
            "group" => request with { GroupKey = request.GroupKey + "-other" },
            "attempt" => request with { Attempt = request.Attempt + 1 },
            _ => request,
        };
        var before = await world.ReadAsync();
        var wrongId = coordinate == "task-id" ? Guid.NewGuid() : RaceWorld.StableId(corrupted);
        var lockedDecision = world.Cuts.Arm("invalid", "claim-read");
        var create = world.CreateAsync("invalid", corrupted, wrongId);
        await world.ReachAsync(lockedDecision, create);
        lockedDecision.Release();
        await Should.ThrowAsync<ReviewClaimLostException>(async () => { await create; });
        world.Cuts.JournalCalls("invalid").ShouldBe(0, id + " reject before admission");
        await world.AssertNoTaskAsync(wrongId);
        (await world.ReadAsync()).AssertSame(before, id);
        runner.Release();
        await pass;
    }

    [Test]
    public async Task A_push_after_claim_cannot_post_an_old_gate_approval_on_the_new_head()
    {
        const string id = "A-9";
        await using var world = await factory.RaceAsync(id);
        await using (var held = await world.HoldWorkspaceAsync())
            (await world.Pass("prepare")).ShouldBe(1, id);
        var approval = await world.PrepareDecidedGateAsync();
        var read = world.Cuts.Arm("old", "walk-read");
        var pass = world.Pass("old");
        await world.ReachAsync(read, pass);
        var claimed = await world.ReadAsync();
        claimed.Status.ShouldBe(ReviewRunStatus.Running, id);
        await world.RefreshAsync();
        var winner = await world.ReadAsync();
        winner.Owner.IterationId.ShouldNotBe(claimed.Owner.IterationId, id);
        var pushedHead = world.HeadSha;
        pushedHead.ShouldNotBe(approval, id);
        read.Release();
        await pass;
        world.ApprovalSuccesses.ShouldBeEmpty(id + " the abandoned gate cannot approve " + pushedHead);
        (await world.ReadAsync()).AssertSame(winner, id);
    }

    [Test]
    public async Task A_delayed_gate_approval_cannot_reverse_a_same_head_withdrawal()
    {
        const string id = "A-9b";
        await using var world = await factory.RaceAsync(id);
        await using (var held = await world.HoldWorkspaceAsync())
            (await world.Pass("prepare")).ShouldBe(1, id);
        var head = await world.PrepareDecidedGateAsync();
        var fenced = world.Cuts.Arm("old", "approval-committed");
        var old = world.Pass("old");
        await world.ReachAsync(fenced, old);
        world.ApprovalStatuses(head).ShouldNotContain(CodeHostStatusState.Success, id);

        world.ExpireLease();
        (await world.PassWithoutMergeAsync()).ShouldBe(1, id);
        world.ApprovalStatuses(head).Last().ShouldBe(CodeHostStatusState.Success, id);
        (await world.ReadAsync()).Status.ShouldBe(ReviewRunStatus.AwaitingMerge, id);

        await world.RequestRoundAsync("withdraw", "Review the same head again");
        world.HeadSha.ShouldBe(head, id);
        world.ApprovalStatuses(head).Last().ShouldBe(CodeHostStatusState.Pending, id);
        var withdrawn = await world.ReadAsync();
        fenced.Release();
        await old;
        world.ApprovalStatuses(head).Last().ShouldBe(CodeHostStatusState.Pending, id + " delayed approval must leave the same SHA pending");
        (await world.ReadAsync()).AssertSame(withdrawn, id);
    }

    [Test]
    public async Task Reclaimed_template_render_survives_the_losing_executor()
    {
        const string id = "A-10";
        const string winningSteer = "Steer seen by the winning execution";
        await using var world = await factory.RaceAsync(id);
        var model = world.Cuts.Arm("old", "categorise");
        var old = world.Pass("old");
        await world.ReachAsync(model, old);
        var prior = await world.ReadAsync();
        await world.SeedLegacyCategoriseArtifactAsync("render left by an interrupted older server");
        await world.SetSteerAsync(winningSteer);
        world.ExpireLease();
        var committed = world.Cuts.Arm("winner", "categorise-committed");
        var replacement = world.Pass("winner");
        await world.ReachAsync(committed, replacement);
        (await world.CategoriseArtifactAsync()).ShouldBeNull(id + " the committed execution cannot serve the legacy render while replacement bytes are unavailable");
        committed.Release();
        (await replacement).ShouldBe(1, id);
        var winner = await world.ReadAsync();
        winner.Status.ShouldBe(ReviewRunStatus.Queued, id);
        winner.Owner.IterationId.ShouldBe(prior.Owner.IterationId, id);
        winner.Owner.Version.ShouldNotBe(prior.Owner.Version, id);
        var artifact = await world.CategoriseArtifactAsync();
        artifact.ShouldNotBeNull(id).ShouldContain(winningSteer, customMessage: id);
        model.Release();
        await old;
        (await world.CategoriseArtifactAsync()).ShouldBe(artifact, id + " retain the winning execution's render");
        (await world.ReadAsync()).AssertSame(winner, id);
        await world.ReplaceCommittedCategoriseArtifactAsync("different bytes at the winning artifact name");
        (await world.CategoriseArtifactAsync()).ShouldBeNull(id + " a digest mismatch must withhold the render");
    }

    [Test]
    public async Task Failed_park_recovers_the_committed_reviewer()
    {
        const string id = "A-8f";
        await using var world = await factory.RaceAsync(id, kafka: true);
        await using var held = await world.HoldWorkspaceAsync();
        var parkLock = world.Cuts.Arm("old", "park-lock");
        var parkCommit = world.Cuts.Arm("old", "park-commit");
        var fallback = world.Cuts.Arm("old", "recovery-lock");
        var pass = world.Pass("old");
        await world.ReachAsync(parkLock, pass);
        var before = await world.ReadAsync();
        before.AssertRunning(id);

        await held.RollbackAsync(world.Token);
        var taskId = await world.CreateAsync("late", world.Cuts.Request("old"));
        taskId.ShouldBe(before.TaskId!.Value, id);
        var admitted = await world.ReadAsync();
        admitted.TaskStatus.ShouldBe(AgentTaskStatus.Queued, id);
        (await world.LaunchReservationsAsync(taskId)).ShouldBe(1, id);
        parkLock.Release();
        await world.ReachAsync(parkCommit, pass);
        parkCommit.Release(new InvalidOperationException("abort the park after the late task commits"));
        await world.ReachAsync(fallback, pass);
        (await world.ReadAsync()).AssertSame(admitted, id + " rollback precedes the real failure fallback");
        fallback.Release();
        await pass;

        var recovered = await world.ReadAsync();
        recovered.AssertParked(before, taskId.ToString("D"), id + " the owned fallback preserves the committed task");
        recovered.TaskStatus.ShouldBe(AgentTaskStatus.Queued, id);
        recovered.Reservations.ShouldBe(admitted.Reservations, id);
        (await world.LaunchReservationsAsync(taskId)).ShouldBe(1, id);
        recovered.Events.ShouldBe(before.Events, id);
        await world.ResumeAsync(recovered, alreadyCreated: true);
    }

    [Test]
    public async Task Failed_resume_requeue_preserves_the_admitted_reviewer()
    {
        const string id = "A-8g";
        await using var world = await factory.RaceAsync(id, kafka: true);
        await using (var held = await world.HoldWorkspaceAsync())
            (await world.Pass("prepare")).ShouldBe(1, id);
        var parked = await world.ReadAsync();
        parked.Status.ShouldBe(ReviewRunStatus.Queued, id);
        parked.Parent!.Status.ShouldBe(ReviewNodeStatus.Waiting, id);
        parked.Child!.Status.ShouldBe(ReviewNodeStatus.Waiting, id);
        parked.Handle.ShouldBeNull(id);
        parked.TaskCount.ShouldBe(0, id);
        var requeue = world.Cuts.Arm("resume-fault", "park-commit");
        var fallback = world.Cuts.Arm("resume-fault", "recovery-lock");
        var pass = world.Pass("resume-fault");
        await world.ReachAsync(requeue, pass);

        var admitted = await world.ReadAsync();
        admitted.Status.ShouldBe(ReviewRunStatus.Running, id);
        admitted.Parent!.Status.ShouldBe(ReviewNodeStatus.Running, id);
        admitted.TaskId.ShouldBe(parked.TaskId, id);
        admitted.TaskCount.ShouldBe(1, id);
        admitted.TaskStatus.ShouldBe(AgentTaskStatus.Queued, id);
        (await world.LaunchReservationsAsync(admitted.TaskId!.Value)).ShouldBe(1, id);

        requeue.Release(new InvalidOperationException("abort the handle-bearing requeue commit"));
        await world.ReachAsync(fallback, pass);
        (await world.ReadAsync()).AssertSame(admitted, id + " requeue rollback precedes the real fallback");
        fallback.Release();
        await pass;

        var recovered = await world.ReadAsync();
        recovered.AssertParked(parked, admitted.TaskId.Value.ToString("D"), id);
        recovered.TaskStatus.ShouldBe(AgentTaskStatus.Queued, id);
        recovered.Reservations.ShouldBe(admitted.Reservations, id);
        (await world.LaunchReservationsAsync(admitted.TaskId.Value)).ShouldBe(1, id);
        recovered.Events.ShouldBe(parked.Events, id);
        await world.ResumeAsync(recovered, alreadyCreated: true);
    }

    [Test]
    public async Task Late_create_releases_the_shared_gate_when_the_review_row_is_held()
    {
        const string id = "A-7n";
        await using var world = await factory.RaceAsync(id);
        var runner = world.Cuts.Arm("old", "runner");
        var pass = world.Pass("old");
        await world.ReachAsync(runner, pass);
        var before = await world.ReadAsync();
        before.AssertRunning(id);

        await using var holder = await world.HoldRunLockAsync();
        var rowLock = world.Cuts.Arm("late", "run-lock");
        var create = world.CreateAsync("late", world.Cuts.Request("old"));
        var creatorPid = await world.ReachAsync(rowLock, create);
        creatorPid.ShouldNotBe(holder.Connection!.ProcessID, id);
        (await world.CanTakeCreateGateAsync()).ShouldBeFalse(id + " the creator already holds the shared gate");
        rowLock.Release();
        await world.ObserveWaitOrCompletionAsync(creatorPid, holder.Connection.ProcessID, create);
        (await world.CanTakeCreateGateAsync()).ShouldBeTrue(id + " an independent creator can take the gate while the review row stays locked");
        await Should.ThrowAsync<WorkspaceAdmissionBusyException>(async () => { await create; });
        world.Cuts.JournalCalls("late").ShouldBe(0, id);
        (await world.ReadAsync()).AssertSame(before, id);

        await holder.RollbackAsync(world.Token);
        runner.Release();
        await pass;
        (await world.ReadAsync()).AssertParked(before, before.TaskId!.Value.ToString("D"), id + " the same attempt can create after release");
    }

    [Test]
    [Arguments("A-8a", "off")]
    [Arguments("A-8b", "kafka-on")]
    [Arguments("A-8c", "kafka-abort")]
    [Arguments("A-8d", "kafka-stale")]
    [Arguments("A-8e", "kafka-interrupted-resume")]
    [Arguments("A-8h", "kafka-graceful-resume")]
    public async Task Park_visibility_and_notification_follow_commit(string id, string mode)
    {
        await using var world = await factory.RaceAsync(id, kafka: mode != "off");
        await using var held = await world.HoldWorkspaceAsync();
        var park = world.Cuts.Arm("old", mode == "kafka-stale" ? "park-lock" : "park-commit");
        var old = world.Pass("old");
        await world.ReachAsync(park, old);
        var before = await world.ReadAsync();
        before.AssertRunning(id);
        if (mode != "off")
            before.Events.ShouldNotBeEmpty(id + " Kafka capture must be active");
        await using var hub = await world.ConnectHubAsync();
        await world.NoInvalidationAsync(hub);
        if (mode == "kafka-stale")
        {
            world.ExpireLease();
            var winner = world.Cuts.Arm("winner", "runner");
            var pass = world.Pass("winner");
            await world.ReachAsync(winner, pass);
            await world.DrainAsync(hub);
            var state = await world.ReadAsync();
            state.AssertRunning(id);
            park.Release();
            await old;
            (await world.ReadAsync()).AssertSame(state, id);
            await world.NoInvalidationAsync(hub);
            winner.Release();
            await pass;
        }
        else if (mode == "kafka-abort")
        {
            var fallback = world.Cuts.Arm("old", "recovery-lock");
            park.Release(new InvalidOperationException("abort before SQL commit"));
            await world.ReachAsync(fallback, old);
            (await world.ReadAsync()).AssertSame(before, id);
            await world.NoInvalidationAsync(hub);
            fallback.Release(new InvalidOperationException("model executor death"));
            await old;
            world.ExpireLease();
            await held.RollbackAsync(world.Token);
            await world.ResumeAsync(before, fresh: true);
        }
        else
        {
            park.Release();
            await old;
            await world.WaitForInvalidationAsync(hub);
            var parked = await world.ReadAsync();
            parked.AssertParked(before, null, id);
            parked.Events.ShouldBe(before.Events, id);
            var detail = await world.DetailAsync();
            AssertParkedReviewer(detail, "Pending", "reviewer creation waiting for workspace admission");
            Node(detail, "reviewer").GetProperty("id").GetGuid().ShouldBe(parked.Child!.Id, id);
            if (mode is "kafka-on" or "kafka-interrupted-resume" or "kafka-graceful-resume")
            {
                await held.RollbackAsync(world.Token);
                if (mode is "kafka-interrupted-resume" or "kafka-graceful-resume")
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(world.Token);
                    var runner = world.Cuts.Arm("interrupted", "runner");
                    var fallback = world.Cuts.Arm("interrupted", "recovery-lock");
                    var interrupted = world.Pass("interrupted", stop.Token);
                    await world.ReachAsync(runner, interrupted);
                    var starting = await world.ReadAsync();
                    starting.AssertRunning(id);
                    starting.Child!.Id.ShouldBe(parked.Child.Id, id);
                    starting.Child.Json.ShouldBe(parked.Child.Json, id);
                    starting.Events.ShouldBe(before.Events, id);
                    await stop.CancelAsync();
                    await world.ReachAsync(fallback, interrupted);
                    fallback.Release(mode == "kafka-interrupted-resume"
                        ? new InvalidOperationException("model an abruptly stopped executor") : null);
                    await Should.ThrowAsync<OperationCanceledException>(async () => { await interrupted; });
                    var released = await world.ReadAsync();
                    if (mode == "kafka-interrupted-resume")
                    {
                        released.AssertSame(starting, id);
                        world.ExpireLease();
                    }
                    else
                    {
                        released.Status.ShouldBe(ReviewRunStatus.Queued, id);
                        released.Parent!.Status.ShouldBe(ReviewNodeStatus.Pending, id);
                    }
                }
                await world.ResumeAsync(parked, fresh: mode != "kafka-on");
                var resumed = await world.ReadAsync();
                resumed.Events.Except(before.Events).ShouldBeEmpty(id + " poll resume must not enqueue");
                resumed.Events.ShouldBe(before.Events, id);
                await world.CloseAsync();
                var terminal = await world.ReadAsync();
                terminal.Events.Where(e => before.Events.Contains(e)).ShouldBe(before.Events, id);
                terminal.Events.Except(before.Events).Count(e => e.Type == "review.run.finished").ShouldBe(1, id);
            }
        }
    }

    internal sealed class RaceCut(string label)
    {
        public string Label { get; } = label;
        public TaskCompletionSource<int> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception?> _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(Exception? fault = null) => _continue.TrySetResult(fault);

        public async Task PauseAsync(int pid, CancellationToken ct)
        {
            if (Entered.TrySetResult(pid) && await _continue.Task.WaitAsync(ct) is { } error)
                throw error;
        }
    }

    internal sealed class RaceCuts : SaveChangesInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
    {
        private readonly AsyncLocal<string?> _actor = new();
        private readonly ConcurrentDictionary<(string Actor, string Stage), RaceCut> _cuts = new();
        private readonly ConcurrentDictionary<string, int> _journals = new();
        private readonly ConcurrentDictionary<string, int> _runnerCalls = new();
        private readonly ConcurrentDictionary<string, ReviewAgentRequest> _requests = new();
        private readonly ConcurrentDictionary<Guid, string> _commits = new();
        public Guid RunId { get; set; }

        public RaceCut Arm(string actor, string stage)
        {
            var cut = new RaceCut($"{actor}/{stage}");
            _cuts.TryAdd((actor, stage), cut).ShouldBeTrue($"one cut for {actor}/{stage}");
            return cut;
        }

        public async Task<T> ActAsync<T>(string actor, Func<Task<T>> act)
        {
            var previous = _actor.Value;
            _actor.Value = actor;
            try { return await act(); }
            finally { _actor.Value = previous; }
        }

        public void Reset()
        {
            ReleaseAll();
            _cuts.Clear();
            _commits.Clear();
            _journals.Clear();
            _requests.Clear();
            _runnerCalls.Clear();
        }

        public void ReleaseAll()
        {
            foreach (var cut in _cuts.Values)
                cut.Release();
        }

        public ReviewAgentRequest Request(string actor) => _requests[actor];
        public int JournalCalls(string actor) => _journals.GetValueOrDefault(actor);
        public int RunnerCalls(string actor) => _runnerCalls.GetValueOrDefault(actor);

        public async Task BeforeRunnerAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            if (_actor.Value is not { } actor || request.RunId != RunId)
                return;
            _requests[actor] = request;
            _runnerCalls.AddOrUpdate(actor, 1, (_, count) => count + 1);
            await PauseAsync("runner", 0, ct);
        }

        public Task BeforeCategoriseAsync(DecisionRequest request, CancellationToken ct) =>
            request.Questions.Any(question => question.Name == "change_kind")
                ? PauseAsync("categorise", 0, ct) : Task.CompletedTask;

        private Task PauseAsync(string stage, int pid, CancellationToken ct) =>
            _actor.Value is { } actor && _cuts.TryGetValue((actor, stage), out var cut)
                ? cut.PauseAsync(pid, ct) : Task.CompletedTask;

        private async Task CommandAsync(DbCommand command, CommandEventData data, CancellationToken ct)
        {
            if (_actor.Value is not { } actor)
                return;
            var pid = ((NpgsqlConnection)command.Connection!).ProcessID;
            var sql = command.CommandText;
            var parameters = command.Parameters.Cast<DbParameter>();
            var writesThisRun = parameters.Any(parameter => Equals(parameter.Value, RunId));
            if (sql.Contains("pg_advisory_xact_lock(hashtext(", StringComparison.Ordinal)
                && parameters.Any(p => Equals(p.Value, "antiphon.delegation.max-open-tasks")))
            {
                _commits.TryAdd(data.Context!.Database.CurrentTransaction!.TransactionId, "create");
                await PauseAsync("create-gate", pid, ct);
            }
            if (sql.Contains("pg_try_advisory_xact_lock(1017, 459)", StringComparison.Ordinal)
                || sql.Contains("pg_advisory_xact_lock(1017, 459)", StringComparison.Ordinal))
                _journals.AddOrUpdate(actor, 1, (_, count) => count + 1);
            if (writesThisRun && sql.StartsWith("UPDATE \"ReviewRuns\" AS ", StringComparison.Ordinal)
                && sql.Contains("'Queued'", StringComparison.Ordinal))
                await PauseAsync("claim-update", pid, ct);
            if (writesThisRun && sql.Contains("i.xmin::text", StringComparison.Ordinal))
                await PauseAsync("claim-read", pid, ct);
            if (writesThisRun && sql.Contains("JOIN \"ReviewSubjects\"", StringComparison.Ordinal)
                && sql.Contains("\"TemplateSnapshotJson\"", StringComparison.Ordinal))
                await PauseAsync("walk-read", pid, ct);
            if (!writesThisRun || !sql.StartsWith("SELECT 1 FROM \"ReviewRuns\"", StringComparison.Ordinal)
                || !sql.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal))
                return;

            await PauseAsync("run-lock", pid, ct);
            var db = (AppDbContext)data.Context!;
            var trackedRun = db.ChangeTracker.Entries<ReviewRun>().SingleOrDefault(entry => entry.Entity.Id == RunId);
            if (trackedRun is null)
            {
                var transaction = db.Database.CurrentTransaction!.TransactionId;
                // The real gateway has no tracked review graph either. Its gate transaction
                // has its own cut and must complete before rollback recovery can be observed.
                if (_commits.GetValueOrDefault(transaction) != "create"
                    && (_runnerCalls.ContainsKey(actor) || _cuts.ContainsKey((actor, "parent-start-lock"))))
                    await PauseAsync("recovery-lock", pid, ct);
                return;
            }
            var child = db.ChangeTracker.Entries<ReviewNodeExecution>()
                .FirstOrDefault(entry => entry.Entity.RunId == RunId && entry.Entity.ItemKey != null
                    && entry.State is EntityState.Added or EntityState.Modified);
            if (child?.Entity.Status == ReviewNodeStatus.Waiting)
                await PauseAsync(trackedRun.Entity.Status == ReviewRunStatus.Queued ? "park-lock" : "child-save-lock", pid, ct);
            if (child?.Entity.Status == ReviewNodeStatus.Running)
                await PauseAsync("child-start-lock", pid, ct);
            if (db.ChangeTracker.Entries<ReviewNodeExecution>().Any(entry => entry.Entity.RunId == RunId
                && entry.Entity.Kind == ReviewNodeKind.FanOut && entry.Entity.Status == ReviewNodeStatus.Running
                && entry.State == EntityState.Modified))
                await PauseAsync("parent-start-lock", pid, ct);
        }

        async ValueTask<InterceptionResult<int>> IDbCommandInterceptor.NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            await CommandAsync(command, eventData, cancellationToken);
            return result;
        }

        async ValueTask<InterceptionResult<DbDataReader>> IDbCommandInterceptor.ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            await CommandAsync(command, eventData, cancellationToken);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (_actor.Value is null || eventData.Context is not AppDbContext db || db.Database.CurrentTransaction is not { } tx)
                return ValueTask.FromResult(result);
            if (db.ChangeTracker.Entries<AgentTask>().Any(e => e.State == EntityState.Added && e.Entity.ReviewerRunId == RunId))
                _commits[tx.TransactionId] = "create";
            else if (db.ChangeTracker.Entries<ReviewRun>().Any(e => e.Entity.Id == RunId && e.Entity.Status == ReviewRunStatus.Queued)
                && db.ChangeTracker.Entries<ReviewNodeExecution>().Any(e => e.Entity.RunId == RunId && e.Entity.Kind == ReviewNodeKind.FanOut
                    && e.State == EntityState.Modified && e.Entity.Status == ReviewNodeStatus.Waiting))
                _commits[tx.TransactionId] = "park";
            else if (db.ChangeTracker.Entries<ReviewNodeExecution>().Any(e => e.Entity.RunId == RunId && e.Entity.NodeId == "categorise"
                && e.State == EntityState.Modified && e.Entity.Status == ReviewNodeStatus.Succeeded))
                _commits[tx.TransactionId] = "categorise";
            else if (_cuts.ContainsKey((_actor.Value, "approval-committed"))
                && db.ChangeTracker.Entries<ReviewRun>().Any(e => e.Entity.Id == RunId)
                && db.ChangeTracker.Entries<ReviewNodeExecution>().Any(e => e.Entity.RunId == RunId
                    && e.Entity.NodeId == "human-approve" && e.Entity.Outcome == "approve"))
                _commits[tx.TransactionId] = "approval";
            else if (db.ChangeTracker.Entries<ReviewIteration>().Any(e => e.Entity.RunId == RunId && e.State == EntityState.Added))
                _commits[tx.TransactionId] = "iteration-created";
            else if (db.ChangeTracker.Entries<ReviewIteration>().Any(e => e.Entity.RunId == RunId && e.State == EntityState.Modified))
                _commits[tx.TransactionId] = "iteration-updated";
            return ValueTask.FromResult(result);
        }

        async ValueTask<InterceptionResult> IDbTransactionInterceptor.TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
        {
            if (_commits.TryGetValue(eventData.TransactionId, out var stage))
            {
                var cut = stage is "create" or "park" ? stage + "-commit" : stage;
                await PauseAsync(cut, ((NpgsqlConnection)transaction.Connection!).ProcessID, cancellationToken);
            }
            return result;
        }

        Task IDbTransactionInterceptor.TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken) =>
            _commits.TryRemove(eventData.TransactionId, out var stage) ? PauseAsync(stage + "-committed", 0, cancellationToken) : Task.CompletedTask;

        Task IDbTransactionInterceptor.TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken) =>
            _commits.TryRemove(eventData.TransactionId, out var stage) ? PauseAsync(stage + "-rollback", 0, cancellationToken) : Task.CompletedTask;
    }

    private sealed class ObservedRunner(DelegationReviewAgentRunner runner, RaceCuts cuts) : IReviewAgentRunner
    {
        public async Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct)
        {
            await cuts.BeforeRunnerAsync(request, ct);
            return await runner.RunAsync(request, ct);
        }
    }

    private sealed class ObservedDecisions(ScriptedDecisions model, RaceCuts cuts) : IDecisionModel
    {
        public bool Serves(string dialect) => model.Serves(dialect);

        public async Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            await cuts.BeforeCategoriseAsync(request, ct);
            return await model.DecideAsync(request, options, ct);
        }
    }

    internal sealed class RaceFactory(string checkout, string artifacts, bool kafka, RaceFactory? prior = null) : Factory
    {
        public RaceCuts Cuts { get; } = prior?.Cuts ?? new();
        public ControlledTimeProvider Clock { get; } =
            prior?.Clock ?? new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        internal string Database => ConnectionString;
        internal string RepoCheckout => checkout;
        public override ScriptedCodeHost Host => prior?.Host ?? base.Host;
        public override ScriptedDecisions Decisions => prior?.Decisions ?? base.Decisions;
        public override ScriptedCompletions Completions => prior?.Completions ?? base.Completions;
        protected override string ConnectionString => prior?.Database ?? base.ConnectionString;
        protected override string Checkout => checkout;
        protected override bool UseScriptedGateway => false;

        internal RaceFactory Restart() => new(checkout, artifacts, kafka, this);

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            base.ApplyTestOverrides(services);
            DisableBackgroundDispatch(services);
            foreach (var service in services.Where(service => service.ServiceType == typeof(IHostedService)
                && service.ImplementationType?.Name == "ReviewKafkaEventPublisher").ToArray())
                services.Remove(service);
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Cuts));
            services.RemoveAll<IReviewAgentRunner>();
            services.AddScoped<IReviewAgentRunner>(provider =>
                new ObservedRunner(provider.GetRequiredService<DelegationReviewAgentRunner>(), Cuts));
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(new ObservedDecisions(Decisions, Cuts));
            services.PostConfigure<ReviewDecisionSettings>(options => options.StateTemplates["categorise"] = "{{run.steer}}");
            services.PostConfigure<ReviewArtifactSettings>(options =>
            {
                options.Path = artifacts;
                options.Prune.Enabled = false;
            });
            services.PostConfigure<ReviewSettings>(options => options.Auth.Mode = ReviewAuthModes.None);
            services.PostConfigure<ReviewExecutorSettings>(options => options.LeaseSeconds = 30);
            services.PostConfigure<ReviewKafkaEventSettings>(options =>
            {
                options.Enabled = kafka;
                options.BootstrapServers = "127.0.0.1:1";
                options.Topic = "review-parking-fixture";
            });
            ConfigureLocalDelegation(services, checkout, SessionRunner);
        }
    }

    internal sealed record NodeState(Guid Id, ReviewNodeStatus Status, string? Outcome, string? Summary, string? Json,
        DateTime? StartedAt, DateTime? CompletedAt);
    internal sealed record EventState(Guid Id, string Type);
    internal sealed record RaceState(ReviewRunStatus Status, ReviewWaitingOn? WaitingOn, DateTime UpdatedAt, string? Steer,
        ReviewIterationClaim Owner, NodeState? Parent, NodeState? Child, int Attempt, string? Handle, Guid? TaskId,
        int TaskCount, AgentTaskStatus? TaskStatus, int Reservations, EventState[] Events, NodeState[] History)
    {
        public void AssertSame(RaceState prior, string id) =>
            JsonSerializer.Serialize(this).ShouldBe(JsonSerializer.Serialize(prior), id + " exact persisted run, node and outbox snapshot");

        public void AssertRunning(string id)
        {
            Status.ShouldBe(ReviewRunStatus.Running, id);
            Parent!.Status.ShouldBe(ReviewNodeStatus.Running, id);
            Child!.Status.ShouldBe(ReviewNodeStatus.Running, id);
        }

        public void AssertParked(RaceState prior, string? handle, string id)
        {
            Status.ShouldBe(ReviewRunStatus.Queued, id);
            WaitingOn.ShouldBe(ReviewWaitingOn.Bot, id);
            Parent!.Id.ShouldBe(prior.Parent!.Id, id);
            Parent.Status.ShouldBe(ReviewNodeStatus.Waiting, id);
            Child!.Id.ShouldBe(prior.Child!.Id, id);
            Child.Status.ShouldBe(ReviewNodeStatus.Waiting, id);
            Attempt.ShouldBe(prior.Attempt, id);
            Handle.ShouldBe(handle, id);
            TaskCount.ShouldBe(handle is null ? 0 : 1, id);
            if (handle is null)
                Reservations.ShouldBe(0, id);
            else
                Child.Summary.ShouldBe($"reviewer running ({handle})", id);
        }
    }

    internal sealed class RaceWorld : IAsyncDisposable
    {
        private readonly RaceFactory _host;
        private readonly HttpClient _client;
        private readonly ScriptedPr _pr;
        private readonly string _pushedHead;
        private readonly string _case;
        private readonly CancellationTokenSource _deadline = new(StepTimeout);
        private readonly List<Task> _actors = [];
        private readonly List<NpgsqlConnection> _connections = [];
        private readonly string _path;
        public Guid Id { get; }
        public CancellationToken Token => _deadline.Token;
        public RaceCuts Cuts => _host.Cuts;
        public string HeadSha => _pr.HeadSha;
        public string[] ApprovalSuccesses => _pr.Statuses.Where(status => status.Status.Context == ReviewWalk.ApprovalStatusContext
            && status.Status.State == CodeHostStatusState.Success).Select(status => status.Sha).ToArray();

        public CodeHostStatusState[] ApprovalStatuses(string sha) => _pr.Statuses
            .Where(status => status.Status.Context == ReviewWalk.ApprovalStatusContext && status.Sha == sha)
            .Select(status => status.Status.State).ToArray();

        public async Task<int> PassWithoutMergeAsync()
        {
            var capabilities = _host.Host.Capabilities;
            _host.Host.Capabilities = capabilities with { CanMerge = false };
            try { return await Pass("replacement"); }
            finally { _host.Host.Capabilities = capabilities; }
        }

        public RaceWorld(RaceFactory host, HttpClient client, ScriptedPr pr, string pushedHead, string @case, Guid runId)
        {
            _host = host;
            _client = client;
            _pr = pr;
            _pushedHead = pushedHead;
            _case = @case;
            Id = runId;
            _path = $"/api/review-runs/{Id:D}";
            Cuts.RunId = Id;
        }

        public void ExpireLease() => _host.Clock.Advance(TimeSpan.FromSeconds(31));

        private Task<T> Act<T>(string actor, Func<Task<T>> action)
        {
            var task = Cuts.ActAsync(actor, action);
            _actors.Add(task);
            return task;
        }

        public Task<int> Pass(string actor, CancellationToken? ct = null, bool fresh = false) => Act(actor, async () =>
        {
            if (!fresh)
            {
                using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(_host.Services, _host.Clock);
                return await executor.RunPendingAsync(ct ?? Token);
            }
            await using var restarted = _host.Restart();
            using var freshExecutor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(restarted.Services, restarted.Clock);
            return await freshExecutor.RunPendingAsync(ct ?? Token);
        });

        private async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> read)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        private async Task<T> ReviewAsync<T>(Func<ReviewService, Task<T>> action)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("fixture", null, []));
            return await action(service);
        }

        public Task CloseAsync() => Act("close", () => ReviewAsync(service => service.CloseAsync(Id, _case, Token)));

        public Task RefreshAsync()
        {
            _pr.Push(_pushedHead, Files, Diff);
            return Act("refresh", () => ReviewAsync(async service =>
            {
                await service.RefreshAsync(Id, Token);
                return await service.GetRunAsync(Id, Token);
            }));
        }

        public Task RequestRoundAsync(string actor, string steer) =>
            Act(actor, () => ReviewAsync(service => service.RequestRoundAsync(Id, steer, "fixture", Token)));

        public Task SetSteerAsync(string steer) => InDbAsync(db => db.ReviewRuns.Where(run => run.Id == Id)
            .ExecuteUpdateAsync(update => update.SetProperty(run => run.SteerPrompt, steer), Token));

        public Task<string> PrepareDecidedGateAsync() => InDbAsync(async db =>
        {
            var run = await db.ReviewRuns.Include(row => row.Subject).SingleAsync(row => row.Id == Id, Token);
            var iteration = (await ReviewIterationClaimQuery.Current(db, Id).SingleAsync(Token)).Iteration;
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = Id, Iteration = iteration, Sequence = 100, NodeId = "human-approve",
                Kind = ReviewNodeKind.Gate, Status = ReviewNodeStatus.Succeeded, Outcome = "approve",
            });
            db.ReviewGates.Add(new ReviewGate
            {
                Id = Guid.NewGuid(), RunId = Id, Iteration = iteration, NodeId = "human-approve", Kind = ReviewGateKind.ApprovalGate,
                Status = ReviewQueueItemStatus.Done, Decision = ReviewGateDecision.Approve, DecidedBy = "fixture",
                OpenedAt = run.UpdatedAt, DecidedAt = run.UpdatedAt,
            });
            await db.SaveChangesAsync(Token);
            return run.Subject.HeadSha;
        });

        public Task<string?> CategoriseArtifactAsync() => InDbAsync(async db =>
        {
            var execution = await CategoriseExecutionAsync(db);
            await using var scope = _host.Services.CreateAsyncScope();
            var reader = ActivatorUtilities.CreateInstance<ReviewExecutionArtifactReadService>(scope.ServiceProvider,
                new ReviewViewer("fixture", null, []));
            return await reader.ReadTemplateRenderAsync(Id, execution.Id, Token);
        });

        public Task SeedLegacyCategoriseArtifactAsync(string text) => InDbAsync(async db =>
        {
            var run = await db.ReviewRuns.AsNoTracking().Include(row => row.Subject).SingleAsync(row => row.Id == Id, Token);
            var execution = await CategoriseExecutionAsync(db);
            var store = _host.Services.GetRequiredService<IReviewArtifactStore>();
            var legacy = ReviewArtifactLocation.For(run, execution);
            await store.WriteAsync(legacy, 1, ReviewArtifactParts.TemplateRender, text, Token);
            (await store.ReadAsync(legacy, 1, ReviewArtifactParts.TemplateRender, Token)).ShouldBe(text, _case);
            return execution.Id;
        });

        public Task ReplaceCommittedCategoriseArtifactAsync(string text) => InDbAsync(async db =>
        {
            var run = await db.ReviewRuns.AsNoTracking().Include(row => row.Subject).SingleAsync(row => row.Id == Id, Token);
            var execution = await CategoriseExecutionAsync(db);
            var artifact = ReviewTemplateRenderArtifact.Read(execution.OutputJson).ShouldNotBeNull(_case);
            artifact.Name.ShouldNotBe(execution.Id, _case);
            var location = artifact.Locate(ReviewArtifactLocation.For(run, execution));
            var store = _host.Services.GetRequiredService<IReviewArtifactStore>();
            await store.WriteAsync(location, artifact.Attempt, ReviewArtifactParts.TemplateRender, text, Token);
            (await store.ReadAsync(location, artifact.Attempt, ReviewArtifactParts.TemplateRender, Token)).ShouldBe(text, _case);
            return execution.Id;
        });

        private Task<ReviewNodeExecution> CategoriseExecutionAsync(AppDbContext db) =>
            db.ReviewNodeExecutions.AsNoTracking().SingleAsync(row => row.RunId == Id && row.NodeId == "categorise", Token);

        public async Task<string?> ClosePreviousStatusAsync()
        {
            var json = await InDbAsync(db => db.ReviewNodeExecutions.Where(n => n.RunId == Id && n.NodeId == ReviewService.CloseAuditNode)
                .Select(n => n.OutputJson).SingleAsync(Token));
            using var parsed = JsonDocument.Parse(json!);
            return parsed.RootElement.GetProperty("previousStatus").GetString();
        }

        public async Task PrepareAuthorWaitAsync()
        {
            await InDbAsync(async db =>
            {
                var run = await db.ReviewRuns.SingleAsync(row => row.Id == Id, Token);
                run.Status = ReviewRunStatus.AwaitingFixes;
                run.Stage = ReviewStage.AwaitingFixes;
                run.WaitingOn = ReviewWaitingOn.Author;
                db.ReviewNodeExecutions.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = Id, Iteration = 1, Sequence = 100, NodeId = "await-fixes",
                    Kind = ReviewNodeKind.Wait, Status = ReviewNodeStatus.Waiting,
                    StartedAt = _host.Clock.GetUtcNow().UtcDateTime,
                });
                return await db.SaveChangesAsync(Token);
            });
        }

        public async Task<int> ReachAsync(RaceCut cut, Task actor)
        {
            await ReachCutAsync(cut.Entered.Task, actor, $"{_case} {cut.Label}", Token);
            return await cut.Entered.Task;
        }

        private async Task<NpgsqlConnection> OpenAsync()
        {
            var connection = new NpgsqlConnection(_host.Database);
            _connections.Add(connection);
            await connection.OpenAsync(Token);
            return connection;
        }

        public async Task<NpgsqlTransaction> HoldWorkspaceAsync() =>
            await WorkspaceAdmissionWaitProbe.HoldAsync(await OpenAsync());

        public async Task<NpgsqlTransaction> HoldRunLockAsync()
        {
            var connection = await OpenAsync();
            var transaction = await connection.BeginTransactionAsync(Token);
            await using var command = new NpgsqlCommand(
                "SELECT 1 FROM \"ReviewRuns\" WHERE \"Id\" = @id FOR NO KEY UPDATE", connection, transaction);
            command.Parameters.AddWithValue("id", Id);
            (await command.ExecuteScalarAsync(Token)).ShouldBe(1, _case);
            return transaction;
        }

        public async Task<bool> CanTakeCreateGateAsync()
        {
            await using var connection = await OpenAsync();
            return await TryCreateGateAsync(connection, Token);
        }

        public async Task ConfirmBlockedAsync(int waiter, int holder, Task actor)
        {
            await ObserveWaitOrCompletionAsync(waiter, holder, actor);
            actor.IsCompleted.ShouldBeFalse(_case + " actor must wait on the real PostgreSQL lock");
        }

        public async Task ObserveWaitOrCompletionAsync(int waiter, int holder, Task actor)
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand("SELECT @holder = ANY(pg_blocking_pids(@waiter))", connection);
            command.Parameters.AddWithValue("holder", holder);
            command.Parameters.AddWithValue("waiter", waiter);
            while (!actor.IsCompleted && !Equals(await command.ExecuteScalarAsync(Token), true))
                Token.ThrowIfCancellationRequested();
        }

        public Task<string> VersionAsync(Guid iterationId) => InDbAsync(db => db.Database.SqlQuery<string>(
            $"""SELECT xmin::text AS "Value" FROM "ReviewIterations" WHERE "Id" = {iterationId}""").SingleAsync(Token));

        public Task<RaceState> ReadAsync() => InDbAsync(async db =>
        {
            await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, Token);
            var run = await db.ReviewRuns.AsNoTracking().SingleAsync(row => row.Id == Id, Token);
            var current = (await ReviewIterationClaimQuery.Current(db, Id).SingleAsync(Token)).Claim(Id);
            var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(row => row.RunId == Id)
                .OrderBy(row => row.Sequence).ThenBy(row => row.Id).ToListAsync(Token);
            var parent = nodes.LastOrDefault(n => n.Iteration == current.Iteration && n.Kind == ReviewNodeKind.FanOut);
            var child = nodes.LastOrDefault(n => n.Iteration == current.Iteration && n.NodeId == "reviewer");
            var output = ReviewWalk.Output<ReviewerOutput>(child);
            var taskId = child is null ? (Guid?)null :
                ReviewPackTaskIdentity.ForAttempt(Id, child.Iteration, child.ItemKey!, child.Id, output?.Attempts ?? 1);
            var tasks = await db.AgentTasks.AsNoTracking().Where(row => row.ReviewerRunId == Id)
                .Select(row => new { row.Id, row.Status }).ToListAsync(Token);
            var reservations = await db.WorkspaceUseReservations.CountAsync(row => taskId != null && row.TaskId == taskId, Token);
            var events = await db.ReviewOutboxEvents.Where(row => row.RunId == Id).OrderBy(row => row.Sequence)
                .Select(row => new EventState(row.Id, row.Type)).ToArrayAsync(Token);
            return new RaceState(run.Status, run.WaitingOn, run.UpdatedAt, run.SteerPrompt, current, Project(parent), Project(child),
                output?.Attempts ?? 1, output?.Handle, taskId, tasks.Count, tasks.SingleOrDefault(t => t.Id == taskId)?.Status,
                reservations, events, nodes.Select(n => Project(n)!).ToArray());
        });

        private static NodeState? Project(ReviewNodeExecution? n) => n is null ? null :
            new(n.Id, n.Status, n.Outcome, n.Summary, n.OutputJson, n.StartedAt, n.CompletedAt);

        public async Task ResumeAsync(RaceState prior, bool fresh = false, bool alreadyCreated = false)
        {
            (await Pass("resume", fresh: fresh)).ShouldBe(1, _case);
            var resumed = await ReadAsync();
            resumed.Owner.IterationId.ShouldBe(prior.Owner.IterationId, _case);
            resumed.Owner.Version.ShouldNotBe(prior.Owner.Version, _case);
            resumed.AssertParked(prior, prior.TaskId!.Value.ToString("D"), _case);
            resumed.TaskStatus.ShouldBe(AgentTaskStatus.Queued, _case);
            Cuts.JournalCalls("resume").ShouldBe(alreadyCreated ? 0 : 1, _case);
            (await Pass("poll")).ShouldBe(1, _case);
            var polled = await ReadAsync();
            polled.AssertParked(prior, resumed.Handle, _case);
            polled.TaskId.ShouldBe(resumed.TaskId, _case);
            Cuts.JournalCalls("poll").ShouldBe(0, _case);
        }

        public async Task CheckOneClaimAsync(string id)
        {
            var queued = await ReadAsync();
            queued.Status.ShouldBe(ReviewRunStatus.Queued, id);
            var first = Cuts.Arm("first-claim", "claim-update");
            var second = Cuts.Arm("second-claim", "claim-update");
            Task<ReviewIterationClaim?> Claim(string actor) => Act(actor, () => InDbAsync(async db =>
            {
                using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(_host.Services, _host.Clock);
                return await executor.ClaimAsync(db, Id, emitEvents: false, Token);
            }));
            var one = Claim("first-claim");
            var two = Claim("second-claim");
            await ReachAsync(first, one);
            await ReachAsync(second, two);
            first.Release();
            var won = (await one).ShouldNotBeNull(id);
            second.Release();
            (await two).ShouldBeNull(id);
            var claimed = await ReadAsync();
            claimed.Owner.ShouldBe(won, id);
            claimed.Owner.Version.ShouldNotBe(queued.Owner.Version, id);
            claimed.Status.ShouldBe(ReviewRunStatus.Running, id);
            claimed.UpdatedAt.ShouldBe(_host.Clock.GetUtcNow().UtcDateTime, id);
        }

        public async Task CheckOneWalkingClaimAsync()
        {
            var queued = await ReadAsync();
            queued.Status.ShouldBe(ReviewRunStatus.Queued, _case);
            var first = Cuts.Arm("first-claim", "claim-update");
            var second = Cuts.Arm("second-claim", "claim-update");
            var runner = Cuts.Arm("first-claim", "runner");
            var one = Pass("first-claim");
            var two = Pass("second-claim");
            await ReachAsync(first, one);
            await ReachAsync(second, two);
            first.Release();
            await ReachAsync(runner, one);
            var claimed = await ReadAsync();
            claimed.AssertRunning(_case);
            claimed.Owner.Version.ShouldNotBe(queued.Owner.Version, _case);
            claimed.Owner.ShouldBe(Cuts.Request("first-claim").Claim, _case);
            second.Release();
            (await two).ShouldBe(0, _case + " only one queued poll claims and runs the child");
            Cuts.RunnerCalls("second-claim").ShouldBe(0, _case);
            (await ReadAsync()).AssertSame(claimed, _case);
            runner.Release();
            (await one).ShouldBe(1, _case);
            Cuts.RunnerCalls("first-claim").ShouldBe(1, _case);
        }

        public async Task ReplayParkAsync(ReviewIterationClaim ownership)
        {
            await using var scope = _host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = await db.ReviewRuns.Include(r => r.Iterations).Include(r => r.Nodes).SingleAsync(r => r.Id == Id, Token);
            var workflow = await scope.ServiceProvider.GetRequiredService<ReviewWorkflowService>().LoadPinnedAsync(db, run.WorkflowRevisionId, Token);
            var iteration = run.Iterations.Single(i => i.Id == ownership.IterationId);
            var walk = new ReviewWalk(scope.ServiceProvider, db, run, iteration, workflow, _host.Clock) { Claim = ownership };
            var parent = walk.Frontier().ShouldNotBeNull();
            var child = run.Nodes.Single(n => n.Iteration == iteration.Iteration && n.NodeId == "reviewer");
            run.Status = ReviewRunStatus.Queued;
            run.WaitingOn = ReviewWaitingOn.Bot;
            parent.Status = ReviewNodeStatus.Waiting;
            child.Status = ReviewNodeStatus.Waiting;
            child.Summary = "duplicate park must never commit";
            await Should.ThrowAsync<ReviewClaimLostException>(() => walk.ParkAdmissionAsync(parent, child, Token));
        }

        public async Task ChangeRunMetadataAsync()
        {
            ExpireLease();
            (await InDbAsync(db => db.ReviewRuns.Where(row => row.Id == Id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.UpdatedAt, _host.Clock.GetUtcNow().UtcDateTime)
                .SetProperty(row => row.SteerPrompt, "unrelated metadata"), Token))).ShouldBe(1, _case);
        }

        public static Guid StableId(ReviewAgentRequest request) =>
            ReviewPackTaskIdentity.ForAttempt(request.RunId, request.Iteration, request.GroupKey, request.NodeExecutionId!.Value, request.Attempt);

        public Task<Guid> CreateAsync(string actor, ReviewAgentRequest request, Guid? taskId = null) => Act(actor, async () =>
        {
            var taskGateway = _host.Services.GetRequiredService<IReviewTaskGateway>();
            var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ReviewAgentSettings>>().Value;
            var create = DelegationReviewAgentRunner.BuildCreateRequest(request, options);
            var binding = new ReviewPackTaskBinding(request.RunId, request.Iteration, request.GroupKey, request.NodeExecutionId!.Value, request.Attempt)
                { Claim = request.Claim };
            return await taskGateway.CreatePackReviewerAsync(create, _host.ProjectId, _host.RepoCheckout, taskId ?? StableId(request), binding, Token);
        });

        public Task<Guid> AddNonReviewerAsync(ReviewAgentRequest request) => InDbAsync(async db =>
        {
            var node = new ReviewNodeExecution
            {
                Id = Guid.NewGuid(), RunId = Id, Iteration = request.Iteration, NodeId = "non-reviewer", ItemKey = request.GroupKey,
                Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Running,
            };
            db.ReviewNodeExecutions.Add(node);
            await db.SaveChangesAsync(Token);
            return node.Id;
        });

        public async Task AssertNoTaskAsync(Guid taskId)
        {
            (await InDbAsync(db => db.AgentTasks.AnyAsync(row => row.Id == taskId, Token))).ShouldBeFalse(_case);
            (await InDbAsync(db => db.WorkspaceUseReservations.AnyAsync(row => row.TaskId == taskId, Token))).ShouldBeFalse(_case);
        }

        public Task<int> LaunchReservationsAsync(Guid taskId) =>
            InDbAsync(db => db.WorkspaceUseReservations.CountAsync(row => row.TaskId == taskId
                && row.Kind == WorkspaceReservationKind.Launch && row.Active, Token));

        private async Task<bool> CanTakeRunLockAsync()
        {
            await using var connection = await OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT 1 FROM \"ReviewRuns\" WHERE \"Id\" = @id FOR NO KEY UPDATE NOWAIT", connection);
            command.Parameters.AddWithValue("id", Id);
            try { return Equals(await command.ExecuteScalarAsync(Token), 1); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return false; }
        }

        public async Task CheckCreateLockOrderAsync(string mode)
        {
            if (mode == "lock-order")
            {
                await using var holder = await OpenAsync();
                await using var tx = await holder.BeginTransactionAsync(Token);
                await using var command = new NpgsqlCommand(
                    "SELECT pg_advisory_xact_lock(hashtext('antiphon.delegation.max-open-tasks'))", holder, tx);
                await command.ExecuteNonQueryAsync(Token);
                var gate = Cuts.Arm("old", "create-gate");
                var creator = Pass("old");
                var pid = await ReachAsync(gate, creator);
                gate.Release();
                await ConfirmBlockedAsync(pid, holder.ProcessID, creator);
                (await CanTakeRunLockAsync()).ShouldBeTrue(_case + " gate wait occurs before the review lock");
                await tx.RollbackAsync(Token);
                await creator;
                (await ReadAsync()).TaskCount.ShouldBe(1, _case);
                return;
            }

            var commit = Cuts.Arm("old", "create-commit");
            var acknowledged = Cuts.Arm("old", "create-committed");
            var pass = Pass("old");
            var createPid = await ReachAsync(commit, pass);
            var before = await ReadAsync();
            (await CanTakeRunLockAsync()).ShouldBeFalse(_case + " create must retain run lock through insert");
            var finishing = Cuts.Arm(mode == "close-after-create" ? "close" : "refresh", "run-lock");
            var finish = mode == "close-after-create" ? CloseAsync() : RefreshAsync();
            var finishPid = await ReachAsync(finishing, finish);
            finishing.Release();
            await ConfirmBlockedAsync(finishPid, createPid, finish);
            commit.Release();
            await ReachAsync(acknowledged, pass);
            await finish;
            var state = await ReadAsync();
            state.TaskCount.ShouldBe(1, _case);
            var retired = await InDbAsync(db => db.AgentTasks.Where(task => task.Id == before.TaskId)
                .Select(task => task.Status).SingleAsync(Token));
            retired.ShouldBe(AgentTaskStatus.Canceled, _case);
            if (mode == "close-after-create")
                state.Status.ShouldBe(ReviewRunStatus.Closed, _case);
            else
                state.Owner.IterationId.ShouldNotBe(before.Owner.IterationId, _case);
            acknowledged.Release();
            await pass;
            (await ReadAsync()).AssertSame(state, _case);
        }

        public async Task<JsonElement> DetailAsync() => await _client.GetFromJsonAsync<JsonElement>(_path, Token);

        public async Task<ReviewHub> ConnectHubAsync()
        {
            var socket = await _host.Server.CreateWebSocketClient().ConnectAsync(new Uri("ws://localhost/hubs/antiphon"), Token);
            var hub = new ReviewHub(socket, Id, Token);
            await hub.ConnectAsync();
            return hub;
        }

        public async Task DrainAsync(ReviewHub hub) => await hub.FenceAsync();
        public async Task NoInvalidationAsync(ReviewHub hub) =>
            (await hub.FenceAsync()).ShouldBe(0, _case + " no run-specific invalidation before commit or after a losing write");
        public async Task WaitForInvalidationAsync(ReviewHub hub) =>
            (await hub.FenceAsync()).ShouldBe(1, _case + " one run-specific invalidation after commit");

        public async ValueTask DisposeAsync()
        {
            await _deadline.CancelAsync();
            Cuts.ReleaseAll();
            foreach (var connection in _connections)
                await connection.DisposeAsync();
            foreach (var actor in _actors)
            {
                try { await actor; }
                catch (Exception) when (actor.IsFaulted || actor.IsCanceled) { }
            }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var closed = await _client.PostAsJsonAsync(_path + "/close", new { reason = "fixture cleanup" }, cleanup.Token);
            closed.EnsureSuccessStatusCode();
            _client.Dispose();
            _deadline.Dispose();
        }
    }

    internal sealed class ReviewHub(System.Net.WebSockets.WebSocket socket, Guid runId, CancellationToken ct) : IAsyncDisposable
    {
        private readonly Queue<JsonElement> _frames = new();
        private int _fence;

        public async Task ConnectAsync()
        {
            await SendAsync(new { protocol = "json", version = 1 });
            (await ReadAsync()).GetRawText().ShouldBe("{}");
        }

        private async Task SendAsync(object frame) =>
            await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame) + "\u001e").AsMemory(),
                System.Net.WebSockets.WebSocketMessageType.Text, true, ct);

        private async Task<JsonElement> ReadAsync()
        {
            var buffer = new byte[4096];
            while (_frames.Count == 0)
            {
                using var message = new MemoryStream();
                System.Net.WebSockets.ValueWebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    received.MessageType.ShouldBe(System.Net.WebSockets.WebSocketMessageType.Text);
                    message.Write(buffer.AsSpan(0, received.Count));
                } while (!received.EndOfMessage);
                foreach (var frame in System.Text.Encoding.UTF8.GetString(message.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var parsed = JsonDocument.Parse(frame);
                    _frames.Enqueue(parsed.RootElement.Clone());
                }
            }
            return _frames.Dequeue();
        }

        public async Task<int> FenceAsync()
        {
            var invocation = (++_fence).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await SendAsync(new { type = 1, invocationId = invocation, target = "JoinGroup", arguments = new[] { "review-park-fixture" } });
            var matching = 0;
            while (true)
            {
                var frame = await ReadAsync();
                if (frame.TryGetProperty("invocationId", out var reply) && reply.GetString() == invocation)
                    return matching;
                if (frame.TryGetProperty("target", out var target) && target.GetString() == ReviewService.RunChangedEvent
                    && frame.GetProperty("arguments")[0].TryGetProperty("runId", out var changed) && changed.GetGuid() == runId)
                    matching++;
            }
        }

        public ValueTask DisposeAsync()
        {
            socket.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task ReachCutAsync(Task reached, Task pass, string boundary, CancellationToken ct)
    {
        await Task.WhenAny(reached, pass).WaitAsync(ct);
        if (!reached.IsCompleted)
            await pass;
        reached.IsCompletedSuccessfully.ShouldBeTrue($"the real executor pass must reach {boundary}");
    }

    private static async Task<bool> TryCreateGateAsync(NpgsqlConnection probe, CancellationToken ct)
    {
        // Each probe is its own PostgreSQL transaction, like a second creator attempting admission.
        await using var command = new NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(hashtext('antiphon.delegation.max-open-tasks'))", probe);
        return Equals(await command.ExecuteScalarAsync(ct), true);
    }

    private sealed class AdmissionParkCut : SaveChangesInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
    {
        public Guid RunId { get; set; }
        public TaskCompletionSource<int> AdmissionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueAdmission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ParkCommitting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinuePark { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid? _parkTransaction;

        async ValueTask<InterceptionResult<int>> IDbCommandInterceptor.NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock(1017, 459)", StringComparison.Ordinal))
                await PauseAdmissionAsync(command, cancellationToken);
            return result;
        }

        async ValueTask<InterceptionResult<DbDataReader>> IDbCommandInterceptor.ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken)
        {
            if (command.CommandText.Contains("pg_try_advisory_xact_lock(1017, 459)", StringComparison.Ordinal))
                await PauseAdmissionAsync(command, cancellationToken);
            return result;
        }

        private async Task PauseAdmissionAsync(DbCommand command, CancellationToken ct)
        {
            if (RunId != Guid.Empty && AdmissionEntered.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID))
                await ContinueAdmission.Task.WaitAsync(ct);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context;
            if (RunId != Guid.Empty && db?.ChangeTracker.Entries<ReviewRun>().Any(entry => entry.Entity.Id == RunId
                    && entry.State == EntityState.Modified && entry.Entity.Status == ReviewRunStatus.Queued) == true
                && db.ChangeTracker.Entries<ReviewNodeExecution>().Any(entry => entry.Entity.RunId == RunId
                    && entry.State == EntityState.Modified && entry.Entity.NodeId == "review"
                    && entry.Entity.Status == ReviewNodeStatus.Waiting))
                _parkTransaction = db.Database.CurrentTransaction?.TransactionId;
            return ValueTask.FromResult(result);
        }

        async ValueTask<InterceptionResult> IDbTransactionInterceptor.TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken)
        {
            if (eventData.TransactionId == _parkTransaction && ParkCommitting.TrySetResult())
                await ContinuePark.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    [Test]
    [Arguments("https://github.com/acme/widgets", true)]
    [Arguments("https://github.com/acme/widgets.git/", true)]
    [Arguments("git@github.com:Acme/Widgets.git", true)]
    [Arguments("ssh://git@ghe.example.com/acme/widgets.git", true)]
    [Arguments("https://github.com/acme/widgets-two", false)]
    [Arguments("", false)]
    public async Task A_project_url_names_the_repo_in_any_git_url_form(string url, bool names)
    {
        DelegationReviewAgentRunner.RepoUrlNames(url, "acme/widgets").ShouldBe(names);
        await Task.CompletedTask;
    }

    private void Script() => Script(factory);

    private static void Script(Factory target)
    {
        target.Decisions.Categorise(externalContract: 0.1);
        target.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
    }

    private static async Task<string> CreateRunAsync(HttpClient client, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> RunPassAsync(HttpClient client, string id)
    {
        var path = $"/api/review-runs/{id}";
        var executor = factory.Services.GetServices<IHostedService>().OfType<ReviewWorkflowExecutor>().Single();
        using var deadline = new CancellationTokenSource(StepTimeout);
        try
        {
            var walked = await executor.RunPendingAsync(deadline.Token);
            var run = await client.GetFromJsonAsync<JsonElement>(path, deadline.Token);
            walked.ShouldBe(1, run.GetRawText());
            return run;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            using var diagnosticsDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string snapshot;
            try
            {
                snapshot = await client.GetStringAsync(path, diagnosticsDeadline.Token);
            }
            catch (Exception readError) when (readError is HttpRequestException or OperationCanceledException)
            {
                snapshot = $"Could not read the run snapshot ({readError.GetType().Name}).";
            }
            throw new TimeoutException($"Executor pass for review run {id} exceeded {StepTimeout}. {snapshot}", ex);
        }
    }

    private static void AssertParkedReviewer(JsonElement run, string reviewerStatus, string summary)
    {
        var snapshot = run.GetRawText();
        run.GetProperty("status").GetString().ShouldBe("Queued", snapshot);
        run.GetProperty("waitingOn").GetString().ShouldBe("Bot", snapshot);
        Node(run, "review").GetProperty("status").GetString().ShouldBe("Waiting", snapshot);
        var reviewer = Node(run, "reviewer");
        reviewer.GetProperty("status").GetString().ShouldBe(reviewerStatus, snapshot);
        reviewer.GetProperty("summary").GetString()!.ShouldContain(summary, customMessage: snapshot);
    }

    private static JsonElement Node(JsonElement run, string nodeId)
    {
        var node = run.GetProperty("nodes").EnumerateArray().LastOrDefault(n => n.GetProperty("nodeId").GetString() == nodeId);
        node.ValueKind.ShouldBe(JsonValueKind.Object, $"Missing {nodeId} node. {run.GetRawText()}");
        return node;
    }

    /// <summary>The real host and reviewer runner, with the code host, decisions, verifier and delegation seam scripted.</summary>
    public class Factory : AntiphonWebAppFactory
    {
        protected virtual string Checkout => RepoPath;
        protected virtual bool UseScriptedGateway => true;
        public virtual ScriptedCodeHost Host { get; } = new();
        public virtual ScriptedDecisions Decisions { get; } = new();
        public virtual ScriptedCompletions Completions { get; } = new();
        public ScriptedTaskGateway Tasks { get; } = new();
        public Guid ProjectId { get; } = Guid.NewGuid();

        private readonly Dictionary<bool, RaceFactory> _raceHosts = new();
        private ScratchGitRepo? _raceRepo;
        private DirectoryInfo? _raceArtifacts;
        private string? _raceHead;
        private string? _pushedHead;
        private int _raceNumber = 400;

        internal async Task<RaceWorld> RaceAsync(string id, bool kafka = false)
        {
            if (_raceRepo is null)
            {
                _raceRepo = await ScratchGitRepo.CreateSeededWithOriginAsync("review-admission-races", "fixture.txt", "Original reviewer fixture");
                using var checkout = new LibGit2Sharp.Repository(_raceRepo.Path);
                _raceHead = checkout.Head.Tip.Sha;
                await _raceRepo.CommitFileAsync("fixture.txt", "Pushed reviewer fixture");
                _pushedHead = checkout.Head.Tip.Sha;
            }
            if (!_raceHosts.TryGetValue(kafka, out var host))
            {
                _raceArtifacts ??= Directory.CreateTempSubdirectory("review-admission-artifacts-");
                host = new RaceFactory(_raceRepo.Path, _raceArtifacts.FullName, kafka);
                _raceHosts.Add(kafka, host);
            }
            await host.ResetAsync();
            host.Cuts.Reset();
            host.Decisions.Reset();
            var number = ++_raceNumber;
            var pr = host.Host.Open(number, "Atomic review park " + id, "dana", BaseSha, _raceHead!, Files, Diff);
            Script(host);
            await host.EnsureProjectAsync();
            var client = host.CreateClient();
            try
            {
                var runId = Guid.Parse(await CreateRunAsync(client, number));
                return new RaceWorld(host, client, pr, _pushedHead!, id, runId);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                foreach (var host in _raceHosts.Values)
                    await host.DisposeAsync();
            }
            finally
            {
                if (_raceArtifacts is not null)
                    ReadOnlyDirectory.Delete(_raceArtifacts.FullName);
                _raceRepo?.Dispose();
                await base.DisposeAsync();
            }
        }

        /// <summary>The project whose URL names the repo, so the runner has a checkout to dispatch into.</summary>
        public async Task EnsureProjectAsync()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.Projects.FindAsync(ProjectId) is not null)
                return;
            db.Projects.Add(new Project
            {
                Id = ProjectId,
                Name = "acme-delegated-" + ProjectId.ToString("N")[..6],
                GitRepositoryUrl = "git@github.com:acme/delegated.git",
                LocalRepositoryPath = Checkout,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            services.RemoveAll<IDecisionModel>();
            services.AddSingleton<IDecisionModel>(Decisions);
            services.RemoveAll<ICompletionModel>();
            services.AddSingleton<ICompletionModel>(Completions);
            if (UseScriptedGateway)
            {
                services.RemoveAll<IReviewTaskGateway>();
                services.AddSingleton<IReviewTaskGateway>(Tasks);
            }
            services.PostConfigure<ReviewCompletionSettings>(s =>
            {
                s.Providers["scripted-verifier"] = new ReviewCompletionProvider { Dialect = "scripted", Model = ScriptedCompletions.Model };
                s.Chains["completions-cheap"] = [new ReviewDecisionChainEntry { Provider = "scripted-verifier" }];
            });
            // Tests own the executor's passes so API reads always see the completed transition.
            services.PostConfigure<ReviewExecutorSettings>(s => s.Enabled = false);
        }
    }

    private sealed class RealGatewayFactory(string checkout, AdmissionParkCut cut) : Factory
    {
        protected override string Checkout => checkout;
        protected override bool UseScriptedGateway => false;

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            base.ApplyTestOverrides(services);
            DisableBackgroundDispatch(services);
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(cut));
            ConfigureLocalDelegation(services, checkout, SessionRunner);
        }
    }

    private static void DisableBackgroundDispatch(IServiceCollection services)
    {
        foreach (var service in services.Where(service => service.ServiceType == typeof(IHostedService)
            && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                || service.ImplementationType == typeof(SessionReconciliationHostedService)
                || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
            services.Remove(service);
    }

    private static void ConfigureLocalDelegation(IServiceCollection services, string checkout, ISessionRunnerClient runner)
    {
        services.RemoveAll<ISessionRunnerDirectory>();
        services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(runner));
        services.PostConfigure<ReviewAgentSettings>(settings => settings.Runner = "local");
        services.PostConfigure<SupervisionSettings>(settings => settings.CapacityRecovery.Enabled = false);
        services.PostConfigure<DelegationSettings>(settings =>
        {
            settings.Enabled = true;
            settings.AllowedRoots = [checkout];
        });
    }

    /// <summary>The delegation seam: records every head and task, and answers reads with the state the test set.</summary>
    public sealed class ScriptedTaskGateway : IReviewTaskGateway
    {
        private readonly ConcurrentDictionary<Guid, ReviewTaskState> _states = new();

        public ConcurrentQueue<(CreateAgentTaskRequest Request, Guid? ProjectId, string CallerDirectory, Guid Id)> Created { get; } = new();
        public ConcurrentQueue<(string RepoPath, ReviewHost Host, int? PrNumber, string HeadSha)> Heads { get; } = new();
        public ConcurrentQueue<(Guid Id, string Reason)> Cancelled { get; } = new();
        public Func<CancellationToken, Task>? BeforeCreate { get; set; }

        public void Reset()
        {
            _states.Clear();
            Created.Clear();
            Heads.Clear();
            Cancelled.Clear();
            BeforeCreate = null;
        }

        public void Finish(Guid id, AgentTaskStatus status, string? result, string? failure = null) =>
            _states[id] = _states[id] with
            {
                Status = status, Result = result, FailureReason = failure, InputTokens = 4000, OutputTokens = 600, CostUsd = 0.37m,
                CompletedAt = DateTime.UtcNow,
            };

        public Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct)
        {
            Heads.Enqueue((repoPath, host, prNumber, headSha));
            return Task.CompletedTask;
        }

        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct) =>
            CreateAsync(request, projectId, callerDirectory, Guid.NewGuid(), ct);

        public Task<Guid> CreatePackReviewerAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory,
            Guid id, ReviewPackTaskBinding binding, CancellationToken ct) =>
            CreateAsync(request, projectId, callerDirectory, id, ct);

        private async Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, Guid id, CancellationToken ct)
        {
            if (BeforeCreate is { } beforeCreate)
                await beforeCreate(ct);
            _states[id] = new ReviewTaskState(id, AgentTaskStatus.Queued, null, null, null, request.AgentKind ?? AgentKind.ClaudeCode,
                request.ModelLevel ?? AgentModelLevel.High, null, 0, 0, 0m, DateTime.UtcNow, null);
            Created.Enqueue((request, projectId, callerDirectory, id));
            return id;
        }

        public Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct) => Task.FromResult(_states.GetValueOrDefault(taskId));

        public Task CancelAsync(Guid taskId, string reason, CancellationToken ct)
        {
            Cancelled.Enqueue((taskId, reason));
            return Task.CompletedTask;
        }
    }
}
