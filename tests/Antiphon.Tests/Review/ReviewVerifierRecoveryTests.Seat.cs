using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewVerifierRecoveryTests
{
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Seat_fallback_reaches_one_durable_recipient_after_enqueue_failure_and_queue_restart(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            await AssertSeatFallbackAsync(schema.ConnectionString, root, ct);
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private static async Task AssertSeatFallbackAsync(string connection, string root, CancellationToken ct)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var model = new ScriptedCompletions { Prompted = (_, options, _) => Task.FromResult<CompletionResult?>(Malformed(options)) };
        var settings = CompletionSettings("scripted");
        settings.Value.Providers["fallback"].Dialect = ReviewCompletionDialects.Delegation;
        settings.Value.Providers["fallback"].WorkingDirectory = root;
        await using var services = CreateServices(connection, clock, model, settings, configure: collection =>
        {
            collection.AddSingleton<DelegationWorkspaceResolver>();
            collection.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
            collection.AddSingleton(Options.Create(new DelegationSettings { AllowedRoots = [root] }));
            collection.AddSingleton(Options.Create(new ReviewArtifactSettings { Path = Path.Combine(root, "artifacts") }));
            collection.AddSingleton<IReviewArtifactStore, FileReviewArtifactStore>();
            collection.AddSingleton<ILandingGit, LandingGit>();
            collection.AddSingleton<IRepositoryMutationLease, RepositoryMutationLease>();
            collection.AddSingleton<StartRefAvailability>();
            collection.AddScoped<AgentTaskService>();
            collection.AddSingleton<IReviewTaskGateway, AgentTaskReviewGateway>();
            collection.AddSingleton<ICompletionModel>(sp => new DelegationCompletionModel(
                sp.GetRequiredService<IReviewTaskGateway>(), settings,
                sp.GetRequiredService<ILogger<DelegationCompletionModel>>(), TimeSpan.FromMilliseconds(20)));
        });
        var id = await QueueAsync(services, clock, ct);
        using var executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(services);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var pass = executor.RunPendingAsync(deadline.Token);
        try
        {
            await using var observer = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
            var task = await WaitForSeatTaskAsync(observer, id, pass, deadline.Token);
            var running = await ReadAsync(services, id, ct);
            var verify = running.Nodes.Single(node => node.NodeId == Verify);
            (task.ReviewerRunId, task.ReviewerNodeId).ShouldBe(((Guid?)id, (Guid?)verify.Id));
            (task.Status, task.Workspace).ShouldBe((AgentTaskStatus.Queued, WorkspaceMode.ReadOnly));
            task.Goal.ShouldContain($"request verify-{id:N}-1");

            var attemptedInsert = false;
            var fault = new ThrowOnceSaveInterceptor(when: db =>
            {
                var matching = db.ChangeTracker.Entries<SessionQueuedMessage>()
                    .Any(entry => entry.State == EntityState.Added && entry.Entity.ExecutionTaskId == task.Id);
                attemptedInsert |= matching;
                return matching;
            });
            var faultedFactory = new SeatRecoveryAdapterFactory();
            var options = new BridgeQueueHarness.HarnessOptions
            {
                AlwaysOn = false,
                ConnectionString = connection,
                ClaudeDialogObservation = true,
                Delegation = new DelegationSettings { BriefInlineMaxBytes = 512 },
                ConfigureDbContext = builder => builder.AddInterceptors(fault),
                ConfigureServices = collection => collection.AddSingleton<IAgentProtocolAdapterFactory>(faultedFactory),
                PreserveDatabaseOnDispose = true,
            };
            var harness = await BridgeQueueHarness.CreateAsync(options);
            await BridgeQueueHarness.TempRootCleanup.FinishAsync(harness.TempRoot, preserveDatabase: false, async () =>
            {
                DateTime startedAt;
                await using (harness)
                {
                    faultedFactory.Adapter = harness.Adapter;
                    startedAt = await observer.AgentSessions.Where(session => session.Id == harness.SessionId)
                        .Select(session => session.StartedAt).SingleAsync(ct);
                    // Supply the seat selection boundary. The producer, durable task, queue and
                    // transcript confirmation are the production services around the fake TUI.
                    (await observer.AgentTasks.Where(row => row.Id == task.Id && row.Status == AgentTaskStatus.Queued)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.AgentId, harness.AgentId)
                            .SetProperty(row => row.AgentSessionId, harness.SessionId)
                            .SetProperty(row => row.Status, AgentTaskStatus.Dispatched)
                            .SetProperty(row => row.DispatchedAt, startedAt), ct)).ShouldBe(1);
                    await ResumeSeatBriefAsync(harness, startedAt, ct);
                    harness.Adapter.Attached.ShouldBeTrue();
                    attemptedInsert.ShouldBeTrue("production recovery reached the injected insert fault");
                    harness.Adapter.SubmittedBodies.ShouldBeEmpty();
                }

                (await observer.SessionQueuedMessages.CountAsync(row => row.AgentSessionId == harness.SessionId, ct))
                    .ShouldBe(0, "restart begins with durable assignment and no queue rows");
                var recoveredFactory = new SeatRecoveryAdapterFactory();
                await using var recovered = await BridgeQueueHarness.CreateAsync(options with
                {
                    AttachSessionId = harness.SessionId, AttachAgentId = harness.AgentId, PreserveDatabaseOnDispose = false,
                    ConfigureDbContext = null,
                    ConfigureServices = collection => collection.AddSingleton<IAgentProtocolAdapterFactory>(recoveredFactory),
                });
                recoveredFactory.Adapter = recovered.Adapter;
                await ResumeSeatBriefAsync(recovered, startedAt, ct);
                recovered.Adapter.Attached.ShouldBeTrue();
                await ResumeSeatBriefAsync(recovered, startedAt, ct);

                var receipts = await observer.SessionQueuedMessages.AsNoTracking()
                    .Where(row => row.ExecutionTaskId == task.Id).ToListAsync(ct);
                var receipt = receipts.ShouldHaveSingleItem("production recovery rebuilds the brief from the durable assignment");
                (receipt.DeliveryVerdict, receipt.DeliveryAttempts).ShouldBe((DeliveryVerdict.Delivered, 1));
                recovered.Adapter.SubmittedBodies.ShouldHaveSingleItem();
                var prompt = await observer.TranscriptEntries.AsNoTracking()
                    .SingleAsync(entry => entry.AgentSessionId == recovered.SessionId && entry.Kind == TranscriptKinds.UserPrompt, ct);
                var marker = DelegationReportFormatter.TaskMarker(task.Id);
                TypedBodySpill.TryReadOpeningTaskMarker(prompt.Text).ShouldBe(marker);
                PromptSubmissionMatch.IsCompleteIn(receipt.Body, prompt.Text!).ShouldBeTrue("the recipient received the complete queued brief");
                var deliveredBrief = prompt.Text!;
                var inboxStem = receipt.Id.ToString("D");
                if (DispatchBriefEvidence.TryReadPointerLocation(deliveredBrief, marker, out var location)
                    && location == TypedBodySpill.InboxRelativePath(inboxStem))
                {
                    var recipientDirectory = await observer.AgentSessions.Where(session => session.Id == recovered.SessionId)
                        .Select(session => session.Cwd).SingleAsync(ct);
                    deliveredBrief = await File.ReadAllTextAsync(TypedBodySpill.InboxAbsolutePath(recipientDirectory, inboxStem), ct);
                }

                var expected = Path.Combine(root, ".antiphon", $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
                DispatchBriefEvidence.AbsoluteSpillPath(deliveredBrief).ShouldBe(expected);
                deliveredBrief = await File.ReadAllTextAsync(expected, ct);
                PromptSubmissionMatch.IsCompleteIn(task.Goal, deliveredBrief)
                    .ShouldBeTrue("the task-bound brief contains the original verifier request");
            });

            var answer = $"""
                @abf 1 decision-response/1.0
                === response verify-{id:N}-1
                === answer facts_c1
                value: 0.1
                confidence: 0.8
                reason: trigger absent
                === answer worth_c1
                value: 0.9
                confidence: 0.8
                reason: material if true
                === end
                """;
            (await observer.AgentTasks.Where(row => row.Id == task.Id && row.Status == AgentTaskStatus.Dispatched)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, AgentTaskStatus.Succeeded)
                    .SetProperty(row => row.Result, answer).SetProperty(row => row.CostUsd, 0.003m), ct)).ShouldBe(1);

            (await pass).ShouldBe(1);
            var finished = await ReadAsync(services, id, ct);
            var node = finished.Nodes.Single(row => row.Id == verify.Id);
            node.Status.ShouldBe(ReviewNodeStatus.Succeeded, node.Summary);
            node.Transport.ShouldBe(ReviewTransport.Seat);
            ReviewWalk.Output<VerifyOutput>(node).ShouldNotBeNull().Decisions!.Single().Outcome.ShouldBe("dropped");
            finished.CostUsd.ShouldBe(0.0072m);
            (await observer.AgentTasks.CountAsync(row => row.ReviewerRunId == id, ct)).ShouldBe(1);
        }
        finally
        {
            if (!pass.IsCompleted)
            {
                await deadline.CancelAsync();
                try { await pass; }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            }
        }
    }

    private static async Task ResumeSeatBriefAsync(BridgeQueueHarness harness, DateTime startedAt, CancellationToken ct)
    {
        harness.Runtime.SetTestAcceptedStartedAt(harness.SessionId, startedAt);
        await using var scope = harness.Provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentSessionService>()
            .ResumeInterruptedLaunchAsync(harness.SessionId, harness.AgentId, ct);
    }

    private sealed class SeatRecoveryAdapterFactory : IAgentProtocolAdapterFactory
    {
        public FakeAgentProtocolAdapter? Adapter { get; set; }

        public IAgentProtocolAdapter Create(AgentKind kind) =>
            Adapter ?? throw new InvalidOperationException("The harness has not bound the fake recipient adapter.");
    }

    private static async Task<AgentTask> WaitForSeatTaskAsync(AppDbContext db, Guid runId, Task pass, CancellationToken ct)
    {
        while (!pass.IsCompleted)
        {
            if (await db.AgentTasks.AsNoTracking().SingleOrDefaultAsync(task => task.ReviewerRunId == runId, ct) is { } found)
                return found;
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }

        await pass;
        var node = await db.ReviewNodeExecutions.SingleAsync(node => node.RunId == runId && node.NodeId == Verify, ct);
        throw new InvalidOperationException($"Verify ended before creating a seat task: {node.Summary}");
    }
}
