using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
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
    [ParallelLimiter<ProcessSpawnLimit>]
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
        public ScriptedCodeHost Host { get; } = new();
        public ScriptedDecisions Decisions { get; } = new();
        public ScriptedCompletions Completions { get; } = new();
        public ScriptedTaskGateway Tasks { get; } = new();
        public Guid ProjectId { get; } = Guid.NewGuid();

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
            foreach (var service in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(service);
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(cut));
            services.PostConfigure<ReviewAgentSettings>(settings => settings.Runner = "local");
            services.PostConfigure<DelegationSettings>(settings =>
            {
                settings.Enabled = true;
                settings.AllowedRoots = [checkout];
            });
        }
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
