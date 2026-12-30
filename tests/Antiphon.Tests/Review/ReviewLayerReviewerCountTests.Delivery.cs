using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewLayerReviewerCountTests
{
    private const string DeliveryRepo = "acme/reviewer-count-fixture";
    private const string Seed = "SEED-0001";
    private const string WorkingPrompt = "Fixture warm-up";
    private static DeliveryHost? _delivery;
    private static ScratchGitRepo? _repo;

    [After(Class)]
    public static async Task DisposeDeliveryHostAsync()
    {
        try
        {
            if (_delivery is not null)
                await _delivery.DisposeAsync();
        }
        finally
        {
            _repo?.Dispose();
        }
    }

    [Test]
    [Arguments("busy", 801)]
    [Arguments("already-eligible", 802)]
    [Arguments("task-committed-before-handle", 803)]
    public async Task C2338_Queued_reviewer_replicas_reach_their_recipients(string scenario, int number)
    {
        RemoteControlPtyLane.SkipIfUnavailable();
        using var scenarioSpan = TestTrace.Span("layered reviewer delivery", "variant", scenario);
        var host = await GetDeliveryHostAsync();
        using var steps = new StepClock();
        await steps.RunAsync(() => DeliverToReviewersAsync(host, scenario, number, steps));
    }

    private static async Task DeliverToReviewersAsync(DeliveryHost host, string scenario, int number, StepClock steps)
    {
        var ct = steps.Token;
        host.Code.Open(number, "Reviewer replicas", "author", host.BaseSha, host.HeadSha,
            [new("Lease.cs", CodeHostFileStatus.Modified, 1, 0)],
            "diff --git a/Lease.cs b/Lease.cs\n--- a/Lease.cs\n+++ b/Lease.cs\n@@ -1 +1,2 @@\n A();\n+B();\n");
        using var client = host.CreateClient();
        steps.Next("the review run to be created");
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = DeliveryRepo, prNumber = number }, ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(ct));
        var runId = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetGuid();
        var executor = host.Services.GetServices<IHostedService>().OfType<ReviewWorkflowExecutor>().Single();
        Guid? recoveredId = null;

        if (scenario == "task-committed-before-handle")
        {
            steps.Next("the walk to be cut after the first reviewer task");
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            host.Cut.Arm(runId, cut);
            await Should.ThrowAsync<OperationCanceledException>(async () => await executor.RunPendingAsync(cut.Token));
            host.Cut.Fired.ShouldBeTrue();
            var committed = (await TasksAsync(host, runId, ct)).ShouldHaveSingleItem();
            recoveredId = committed.Id;
            await using var db = host.CreateDb();
            var child = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(node => node.Id == committed.ReviewerNodeId, ct);
            ReviewWalk.Output<ReviewerOutput>(child)?.Handle.ShouldBeNull();
            executor = ActivatorUtilities.CreateInstance<ReviewWorkflowExecutor>(host.Services);
        }

        steps.Next("the walk to create both reviewer tasks");
        (await executor.RunPendingAsync(ct)).ShouldBe(1);
        var tasks = await TasksAsync(host, runId, ct);
        tasks.Count.ShouldBe(2, "each logical reviewer gets a distinct durable task");
        if (recoveredId is { } original)
            tasks.Select(task => task.Id).ShouldContain(original);
        tasks.Select(task => task.ReviewerNodeId).Distinct().Count().ShouldBe(2);
        await using (var db = host.CreateDb())
        {
            var ids = tasks.Select(task => task.ReviewerNodeId).ToArray();
            var children = await db.ReviewNodeExecutions.AsNoTracking().Where(node => ids.Contains(node.Id)).ToListAsync(ct);
            children.Select(node => node.ItemKey).Distinct().Count().ShouldBe(2);
        }

        for (var i = 0; i < tasks.Count && host.Launch.Count < tasks.Count; i++)
        {
            steps.Next($"dispatch {i + 1} of the reviewer tasks");
            using var dispatchSpan = TestTrace.Span("dispatch reviewer task");
            await using var dispatch = host.Services.CreateAsyncScope();
            var result = await dispatch.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(ct);
            result.Dispatched.ShouldBeGreaterThan(0);
        }

        var sessions = new HashSet<Guid>();
        while (host.Launch.TryDequeue(out var launch))
        {
            sessions.Add(launch.SessionId).ShouldBeTrue("each pass has its own recipient session");
            await using var db = host.CreateDb();
            var assigned = (await db.AgentTasks.AsNoTracking()
                .Where(task => task.ReviewerRunId == runId && task.AgentSessionId == launch.SessionId).ToListAsync(ct)).ShouldHaveSingleItem();
            await ReceiveReviewerAsync(host, assigned, launch, scenario == "busy", steps, $"reviewer {sessions.Count} of {tasks.Count}");
        }
        sessions.Count.ShouldBe(2);

        steps.Next("the walk to take both reports");
        (await executor.RunPendingAsync(ct)).ShouldBe(1);
        var completed = await TasksAsync(host, runId, ct);
        completed.Select(task => task.Id).ShouldBe(tasks.Select(task => task.Id));
        completed.ShouldAllBe(task => task.Status == AgentTaskStatus.Succeeded);
        await using var final = host.CreateDb();
        var taskIds = completed.Select(task => (Guid?)task.Id).ToArray();
        (await final.SessionQueuedMessages.AnyAsync(message => taskIds.Contains(message.ExecutionTaskId)
            && message.Status == QueuedMessageStatus.Pending, ct)).ShouldBeFalse();
        var reviewers = await final.ReviewNodeExecutions.AsNoTracking()
            .Where(node => node.RunId == runId && node.ItemKey != null).ToListAsync(ct);
        reviewers.Count.ShouldBe(2);
        reviewers.ShouldAllBe(node => node.Status == ReviewNodeStatus.Succeeded);
        host.Code.ReviewPostAttempts.ShouldBeEmpty();
    }

    private static async Task ReceiveReviewerAsync(DeliveryHost host, AgentTask task, RecipientLaunch launch, bool busy, StepClock steps, string reviewer)
    {
        var ct = steps.Token;
        steps.Next($"{reviewer}: its session to start and take the brief");
        using var recipientSpan = TestTrace.Span("receive reviewer task");
        var transcript = Path.Combine(host.RuntimeRoot, launch.SessionId.ToString("N") + ".jsonl");
        using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = SessionQueueTranscriptPump.RunAsync(transcript, launch.SessionId, pumpStop.Token, connectionString: host.Database);
        var queue = host.Services.GetRequiredService<SessionMessageQueueService>();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        try
        {
            await using var db = host.CreateDb();
            var node = await db.ReviewNodeExecutions.AsNoTracking().SingleAsync(row => row.Id == task.ReviewerNodeId, ct);
            var pack = await db.ReviewContextPacks.AsNoTracking().SingleAsync(row => row.RunId == task.ReviewerRunId
                && row.Iteration == node.Iteration && row.GroupKey == node.ItemKey, ct);
            task.Goal.ShouldContain($"reviewer group {pack.GroupKey} (");
            task.Goal.ShouldContain(pack.Hash[..12]);
            pack.Content.ShouldContain(Seed);
            var baseline = await db.TranscriptEntries.Where(entry => entry.AgentSessionId == launch.SessionId)
                .Select(entry => (long?)entry.Sequence).MaxAsync(ct) ?? 0;
            var spec = launch.Spec.WithNativeClaudeDialog();
            spec.Exe.ShouldBe(RemoteControlPtyLane.FakeClaudeExe);
            var env = new Dictionary<string, string>(spec.Env)
            {
                ["ANTIPHON_FAKE_TRANSCRIPT_PATH"] = transcript,
                ["ANTIPHON_FAKE_TASK_REPORT"] = ScriptedReviewer.Document([Seed], []) + DelegationReportFormatter.ReportToken(task.Id, "done"),
            };
            if (busy)
            {
                env["ANTIPHON_FAKE_NO_REPLY"] = "1";
                queue.BeforeDispatchBriefRowLock = async token =>
                {
                    queue.BeforeDispatchBriefRowLock = null;
                    await WarmupInputAsync(host.Runner, launch.SessionId, WorkingPrompt, token);
                    await WaitUntilAsync(async () =>
                    {
                        await using var state = host.CreateDb();
                        return await SessionMessageQueueStore.IsWorkingAsync(state, launch.SessionId, token);
                    }, token);
                };
            }

            using (TestTrace.Span("launch and ready reviewer PTY"))
            await using (var launchScope = host.Services.CreateAsyncScope())
                await launchScope.ServiceProvider.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
                    launch.SessionId, launch.AgentId, spec with { Env = env }, remoteControlName: null, resume: false, notes: null,
                    ct, acceptedGeneration: launch.Generation);

            var session = await db.AgentSessions.AsNoTracking().SingleAsync(row => row.Id == launch.SessionId, ct);
            SessionGeneration.Equal(session.StartedAt, launch.Generation).ShouldBeTrue();
            SessionGeneration.Equal((await host.Runner.GetAsync(launch.SessionId, ct)).AcceptedStartedAt, launch.Generation).ShouldBeTrue();
            if (busy)
            {
                steps.Next($"{reviewer}: the turn that kept it busy to end");
                var pending = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(row => row.ExecutionTaskId == task.Id, ct);
                (pending.Status, pending.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 0));
                (await SessionQueueTranscriptPump.FileUserPromptsAsync(transcript, ct)).ShouldBe([WorkingPrompt]);
                await WarmupInputAsync(host.Runner, launch.SessionId, "Fixture warm-up complete", ct);
                await WaitUntilAsync(async () =>
                {
                    await using var state = host.CreateDb();
                    return !await SessionMessageQueueStore.IsWorkingAsync(state, launch.SessionId, ct);
                }, ct);
                await queue.OnTurnEndAsync(launch.SessionId, ct);
                await queue.FlushIfIdleAsync(launch.SessionId, ct);
            }

            var reportToken = DelegationReportFormatter.ReportToken(task.Id, "done");
            steps.Next($"{reviewer}: the report in its transcript");
            using (TestTrace.Span("observe reviewer transcript"))
                await WaitUntilAsync(() => db.TranscriptEntries.AnyAsync(row => row.AgentSessionId == launch.SessionId
                    && row.Sequence > baseline && row.Kind == TranscriptKinds.AssistantText && row.Text != null && row.Text.Contains(reportToken), ct), ct);

            var childPrompt = (await SessionQueueTranscriptPump.FileUserPromptsAsync(transcript, ct))
                .Where(text => text.Contains(marker, StringComparison.Ordinal)).ShouldHaveSingleItem();
            var stored = await db.TranscriptEntries.AsNoTracking().SingleAsync(row => row.AgentSessionId == launch.SessionId
                && row.Sequence > baseline && row.Kind == TranscriptKinds.UserPrompt && row.Text != null && row.Text.Contains(marker), ct);
            stored.Text.ShouldBe(childPrompt);
            var brief = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(row => row.ExecutionTaskId == task.Id, ct);
            PromptSubmissionMatch.IsCompleteIn(brief.Body, childPrompt).ShouldBeTrue("the child received the full queued prompt");
            DispatchBriefEvidence.TryReadPointerLocation(childPrompt, TypedBodySpill.TryReadOpeningTaskMarker(childPrompt), out var spillPath)
                .ShouldBeTrue("the recipient received a pointer to the complete brief");
            var receivedGoal = await File.ReadAllTextAsync(Path.Combine(spec.Cwd, spillPath!), ct);
            PromptSubmissionMatch.IsCompleteIn(task.Goal, receivedGoal).ShouldBeTrue("the received prompt or spill contains the producer's full goal");
            receivedGoal.ShouldContain("--- context pack ---");
            PromptSubmissionMatch.IsCompleteIn(pack.Content, receivedGoal).ShouldBeTrue("the recipient saw the complete pack");
            brief.DeliveryAttempts.ShouldBe(1);
            brief.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);

            steps.Next($"{reviewer}: its task to settle");
            using (TestTrace.Span("settle reviewer from transcript"))
                await host.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(launch.SessionId, ct);
        }
        finally
        {
            queue.BeforeDispatchBriefRowLock = null;
            await pumpStop.CancelAsync();
            await pump;
        }
    }

    private static async Task WarmupInputAsync(DirectSessionRunnerClient runner, Guid sessionId, string body, CancellationToken ct)
    {
        await runner.SendInputAsync(sessionId, body, ct);
        await WaitUntilAsync(async () => (await runner.GetSnapshotAsync(sessionId, ct)).RawOutput.Contains(body, StringComparison.Ordinal), ct);
        await runner.SendInputAsync(sessionId, "\r", ct);
    }

    /// <summary>
    /// The limit is for one step and starts again with the next one. A slow host makes the case longer and does not fail it;
    /// a delivery that never comes ends it, and the failure names that delivery.
    /// </summary>
    private sealed class StepClock : IDisposable
    {
        private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);
        private readonly CancellationTokenSource _limit = new();
        private string _step = "";

        public CancellationToken Token => _limit.Token;

        public void Next(string step)
        {
            _step = step;
            _limit.CancelAfter(Limit);
        }

        public async Task RunAsync(Func<Task> steps)
        {
            try { await steps(); }
            catch (OperationCanceledException error) when (_limit.IsCancellationRequested)
            {
                throw new TimeoutException($"Waited {Limit.TotalSeconds:0} s for {_step}", error);
            }
        }

        public void Dispose() => _limit.Dispose();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
            await Task.Delay(100, ct);
    }

    private static async Task<List<AgentTask>> TasksAsync(DeliveryHost host, Guid runId, CancellationToken ct)
    {
        await using var db = host.CreateDb();
        return await db.AgentTasks.AsNoTracking().Where(task => task.ReviewerRunId == runId).OrderBy(task => task.Id).ToListAsync(ct);
    }

    private static async Task<DeliveryHost> GetDeliveryHostAsync()
    {
        if (_delivery is not null)
            return _delivery;
        using var fixtureSpan = TestTrace.Span("prepare reviewer delivery fixture");
        _repo = await ScratchGitRepo.CreateSeededWithOriginAsync("reviewer-count", "Lease.cs", "A();");
        using var git = new LibGit2Sharp.Repository(_repo.Path);
        var head = git.Head.Tip.Sha;
        _delivery = new DeliveryHost(_repo, head);
        await using var db = _delivery.CreateDb();
        db.Projects.Add(new Project
        {
            Id = _delivery.ProjectId, Name = "Reviewer count fixture", LocalRepositoryPath = _repo.Path,
            GitRepositoryUrl = _repo.BareOrigin!, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return _delivery;
    }

    private sealed class DeliveryHost : AntiphonWebAppFactory
    {
        private const string Definition = "reviewer-count-fixture";
        private readonly ScratchGitRepo _repo;
        public string BaseSha { get; } = new('a', 40);
        public string HeadSha { get; }
        public string RuntimeRoot { get; }
        public string Database => ConnectionString;
        public Guid ProjectId { get; } = Guid.NewGuid();
        public DirectSessionRunnerClient Runner { get; }
        public ScriptedCodeHost Code { get; } = new() { RefuseReusedNumbers = true };
        public ConcurrentQueue<RecipientLaunch> Launch { get; } = new();
        public HandleSaveCut Cut { get; } = new();

        public DeliveryHost(ScratchGitRepo repo, string head)
        {
            _repo = repo;
            HeadSha = head;
            RuntimeRoot = Path.Combine(repo.WorktreeRoot, "pty");
            Directory.CreateDirectory(RuntimeRoot);
            // Windows uses the bundled modern ConPTY. Before build 26300 the inbox conhost narrows
            // non-ASCII typed input to one byte for a .NET peer (FakeClaudeContractTests), so the
            // dispatch pointer's em dashes reached the fake as NUL. Postgres refuses NUL (22021),
            // the recipient's UserPrompt never reached the transcript and delivery never confirmed.
            Runner = new DirectSessionRunnerClient(RuntimeRoot,
                ptyBackend: OperatingSystem.IsWindows() ? "modern" : RemoteControlPtyLane.PinnedBackend);
            Code.Capabilities = Code.Capabilities with { CanReadFiles = true, SupportsCommitStatuses = false, CanPostReviews = false };
            Code.FileContents[(BaseSha, ".antiphon/review/models.yaml")] = "reviewerCounts: { deep: 2 }";
        }

        public AppDbContext CreateDb() =>
            new(TestDbFixture.CreateDbContextOptions(ConnectionString));

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            foreach (var hosted in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(hosted);
            services.RemoveAll<ISessionRunnerClient>();
            services.AddSingleton<ISessionRunnerClient>(Runner);
            services.RemoveAll<ISessionRunnerDirectory>();
            services.AddSingleton<ISessionRunnerDirectory>(new SingleRunnerDirectory(Runner));
            services.AddSingleton<IAgentTaskLaunchSink>(new CaptureRecipients(Launch));
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(Cut));
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Code);
            services.RemoveAll<IDecisionModel>();
            var decisions = new ScriptedDecisions();
            decisions.Categorise(externalContract: 0.1);
            for (var n = 1; n <= 7; n++)
                decisions.Yes($"applies_seed_{n:0000}", n == 1 ? 0.9 : 0.1);
            services.AddSingleton<IDecisionModel>(decisions);
            services.RemoveAll<ICompletionModel>();
            services.AddSingleton<ICompletionModel>(new ScriptedCompletions());
            services.PostConfigure<ReviewExecutorSettings>(settings => settings.Enabled = false);
            services.PostConfigure<ReviewSettings>(settings => settings.Layers.RepoBundle = true);
            services.PostConfigure<ReviewAgentSettings>(settings =>
            {
                settings.Runner = "local";
                settings.InlinePackMaxChars = 20_000;
                settings.Repos.Add(new ReviewAgentRepo { Repo = DeliveryRepo, ProjectId = ProjectId, LocalPath = _repo.Path });
            });
            services.PostConfigure<SessionStateSettings>(settings => settings.Enabled = false);
            services.PostConfigure<SupervisionSettings>(settings => settings.CapacityRecovery.Enabled = false);
            services.PostConfigure<DelegationSettings>(settings =>
            {
                settings.Enabled = true;
                settings.PoolEnabled = false;
                settings.AllowedRoots = [_repo.Path];
                // The native fake's composer only shows the viewport. Exercise the normal
                // spill-pointer delivery path while keeping full-brief and pack assertions.
                // Every backend this lane can confirm needs the low ceiling: a Windows runner with
                // the bundled ConPTY confirms ModernConPty, whose own 43,200-byte ceiling would type
                // the whole 147-line brief into a 30-row composer, where the guarded Enter is
                // refused (observation-unknown: no composer on screen).
                settings.BriefInlineMaxBytes = 900;
                settings.ModernPtyBriefInlineMaxBytes = 900;
                settings.UnixPtyBriefInlineMaxBytes = 900;
            });
            services.PostConfigure<AgentRegistrySettings>(settings =>
            {
                settings.DefaultDefinition = Definition;
                // Six launches. The product waits nine seconds from the start of each for a backend that the fake does not have.
                settings.ClaudeReadyQuietPeriodMs = 150;
                settings.ClaudeReadyMinTotalWaitMs = 0;
                settings.Definitions[Definition] = new AgentDefinition { Kind = "ClaudeCode", Exe = RemoteControlPtyLane.FakeClaudeExe };
            });
        }

        public override async ValueTask DisposeAsync()
        {
            try { await Runner.DisposeAsync(); }
            finally { await base.DisposeAsync(); }
        }
    }

    private sealed record RecipientLaunch(Guid SessionId, Guid AgentId, DateTime Generation, AgentLaunchSpec Spec);

    private sealed class CaptureRecipients(ConcurrentQueue<RecipientLaunch> launches) : IAgentTaskLaunchSink
    {
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec) =>
            launches.Enqueue(new(sessionId, agentId, acceptedGeneration, spec));
    }

    private sealed class HandleSaveCut : SaveChangesInterceptor
    {
        private Guid _runId;
        private CancellationTokenSource? _source;
        public bool Fired { get; private set; }

        public void Arm(Guid runId, CancellationTokenSource source)
        {
            _runId = runId;
            _source = source;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var waiting = eventData.Context?.ChangeTracker.Entries<ReviewNodeExecution>()
                .FirstOrDefault(entry => entry.Entity.RunId == _runId && entry.Entity.ItemKey != null
                    && entry.Entity.Status == ReviewNodeStatus.Waiting && entry.Entity.OutputJson != null);
            if (_source is { } source && waiting is not null)
            {
                _source = null;
                Fired = true;
                waiting.Entity.Status = ReviewNodeStatus.Running;
                waiting.Entity.OutputJson = null;
                source.Cancel();
                throw new OperationCanceledException(source.Token);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
