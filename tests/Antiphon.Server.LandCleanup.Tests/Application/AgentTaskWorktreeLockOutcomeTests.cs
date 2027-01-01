using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class AgentTaskWorktreeLockOutcomeTests
{
    [Test] [Arguments(true, "modern")] [Arguments(false, "modern")]
    [Arguments(true, "inbox")] [Arguments(false, "inbox")]
    public Task C443_BusyRecipientGetsOutcomeWhenIdle(bool owners, string backend) => DeliverAsync(true, owners, backend);
    [Test] [Arguments(true, "modern")] [Arguments(false, "modern")]
    [Arguments(true, "inbox")] [Arguments(false, "inbox")]
    public Task C443_EligibleRecipientGetsOutcome(bool owners, string backend) => DeliverAsync(false, owners, backend);

    [Test] [Arguments(true, "modern")] [Arguments(false, "modern")]
    [Arguments(true, "inbox")] [Arguments(false, "inbox")]
    public Task C443_BusyRecipientGetsUnlandedSiblingWarning(bool owners, string backend) => DeliverAsync(true, owners, backend, sibling: true);
    [Test] [Arguments(true, "modern")] [Arguments(false, "modern")]
    [Arguments(true, "inbox")] [Arguments(false, "inbox")]
    public Task C443_EligibleRecipientGetsUnlandedSiblingWarning(bool owners, string backend) => DeliverAsync(false, owners, backend, sibling: true);

    [Test] [Arguments(true, "modern")] [Arguments(false, "modern")]
    [Arguments(true, "inbox")] [Arguments(false, "inbox")]
    public Task C443_D9_RecipientGetsSummarizedSiblingsAndDiagnostics(bool busy, string backend) =>
        DeliverAsync(busy, true, backend, sibling: true, siblingCount: 4, longBranches: true);

    /// <summary>
    /// The harness-built land service must use <see cref="GitSettings.WorktreeBaseInspectionTimeoutSeconds"/>
    /// (5). A missing <c>IOptions&lt;GitSettings&gt;</c> uses that same default (CARD-1749).
    /// The long sibling's first Git command is held until the inspection deadline cancels it, so the
    /// deadline itself is measured: at least 4.5 s from the call (the old 2 s fallback is far below),
    /// and the sibling is reported as an inspection timeout, never silently dropped. A wall-clock race
    /// against real Git children (a 3 s stall plus every later spawn inside 5 s) failed on a loaded
    /// Windows desktop (rc run f2de5b30, group 24).
    /// </summary>
    [Test]
    [Timeout(120_000)]
    public async Task HarnessBuiltLandKeepsLongSiblingInsideProductionInspectionDeadline()
    {
        new GitSettings().WorktreeBaseInspectionTimeoutSeconds.ShouldBe(5);
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        h.LandGitSettings.WorktreeBaseInspectionTimeoutSeconds.ShouldBe(5);
        await AddUnlandedSiblingAsync(h, 1, longBranches: true);
        var verified = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "HEAD")).Trim();
        var call = new System.Diagnostics.Stopwatch();
        TimeSpan? cancelledAt = null;
        var held = 0;
        h.Fixture.Git.BeforeCommandAsync = async (_, _, ct) =>
        {
            if (Interlocked.Exchange(ref held, 1) != 0) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelledAt = call.Elapsed; }
        };
        await using var scope = h.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var land = scope.ServiceProvider.GetRequiredService<AgentTaskLandService>();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == h.Fixture.TaskId);
        call.Start();
        var (siblings, warnings) = await land.CollectUnlandedSiblingsAsync(
            task, h.Fixture.Repository, CancellationToken.None, verified);
        cancelledAt.ShouldNotBeNull();
        cancelledAt.Value.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(4.5));
        siblings.ShouldBeEmpty();
        warnings.ShouldContain(w => w.Contains("sibling inspection unknown (inspection_timeout)", StringComparison.Ordinal));
    }

    private static async Task DeliverAsync(bool busy, bool owners, string backend, bool sibling = false,
        int siblingCount = 1, bool longBranches = false)
    {
        BridgeQueueHarness? receiver = null;
        DeliveryWorkers? workers = null;
        GuardedRemovalHarness? producerHarness = null;
        string? siblingWarning = null;
        try
        {
            var h = producerHarness = await GuardedRemovalHarness.CreateAsync(async producer => {
                receiver = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false,
                    ConnectionString = producer.Schema.ConnectionString, ConfigureServices = services => {
                        services.AddSingleton<CompletionNoteFlushQueue>(); services.AddSingleton<SpecialistFailureQueue>();
                        services.AddSingleton(sp => new PtyDeliveryProfile(sp.GetRequiredService<IServiceScopeFactory>(),
                            NullLogger<PtyDeliveryProfile>.Instance, backendOverride: backend, windowsBuild: 19041));
                        services.AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>(); } });
                // Off Windows every selector resolves to UnixPty. CARD-1224 measured that
                // arm at 86_400 bytes and stopped the inbox fall-through. Windows still
                // splits modern (86_400) from inbox (1_024). The outcome body stays inside
                // LandNotificationPayload's own 1_024-byte envelope.
                var expectedSingleWrite = OperatingSystem.IsWindows()
                    ? (backend == "modern" ? 86_400 : 1_024)
                    : 86_400;
                (await receiver.Provider.GetRequiredService<PtyDeliveryProfile>().RefreshAsync(default))
                    .SingleWriteMaxBytes.ShouldBe(expectedSingleWrite);
                producer.Messages = receiver.Queue;
                await using var db = producer.CreateContext();
                var task = await db.AgentTasks.SingleAsync(t => t.Id == producer.Fixture.TaskId);
                task.ParentSessionId = receiver.SessionId; task.ReplyTo = AgentTaskReplyTo.Session;
                await db.SaveChangesAsync();
                workers = new(receiver); await workers.StartAsync();
            });
            var bridge = receiver!;
            if (sibling) siblingWarning = await AddUnlandedSiblingAsync(h.H, siblingCount, longBranches);
            // This class proves outcome delivery and the sibling summary, not the inspection deadline
            // (the test above measures that). Four long siblings cost a dozen Git children; on a loaded
            // Windows desktop they outran the 5 s product budget and the summary lost tokens (rc f2de5b30).
            if (sibling) h.H.LandGitSettings = new GitSettings { WorktreeBaseInspectionTimeoutSeconds = 60 };
            // Successful admission does not create a notification; this cut precedes the Outcome.
            await using (var db = h.H.CreateContext())
                (await db.AgentTaskLandNotifications.AnyAsync(n => n.TaskId == h.Context.TaskId)).ShouldBeFalse();
            var baselineSubmissions = bridge.Adapter.SubmittedBodies.Count;
            await using (var db = h.H.CreateContext())
                (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == bridge.SessionId && m.Status == QueuedMessageStatus.Pending)).ShouldBeFalse();
            if (busy) await StoreAwareTranscript.SetWorkingAsync(bridge.Provider, bridge.ConnectionString, bridge.SessionId, working: true);
            h.Diagnostics.Owners = owners;
            h.Diagnostics.OwnerName = new string('n', 80); h.Diagnostics.OwnerPath = new string('p', 512);
            h.Probe.Code = null; // Captured failed cleanup, no retry nomination.
            var publication = (await h.H.OperationAsync())!;
            await h.H.RunAsync();
            WorktreeCleanupAttempt capture;
            AgentTaskLandNotification original;
            await using (var db = h.H.CreateContext())
            {
                capture = await db.WorktreeCleanupAttempts.AsNoTracking().SingleAsync(a => a.Id == h.Context.AttemptId);
                original = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.RequestId == h.Context.RequestId && n.Kind == LandNotificationKind.Outcome);
                capture.FinalizedAt.ShouldNotBeNull(); capture.TerminalEventId.ShouldBe(original.SourceEventId);
                var terminal = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.Id == original.SourceEventId);
                if (siblingWarning is not null && siblingCount == 1) terminal.Detail.ShouldContain(siblingWarning);
                else if (siblingWarning is not null)
                {
                    terminal.Detail.ShouldContain("unlanded-sibling=");
                    // The sibling query has no ordering contract. Require every complete
                    // task/branch token, including when the database returns a different order.
                    foreach (var token in siblingWarning["unlanded-sibling=".Length..].Split(','))
                        terminal.Detail.ShouldContain(token);
                }
                System.Text.Encoding.UTF8.GetByteCount(original.Body).ShouldBeLessThanOrEqualTo(1024);
                original.ParentSessionId.ShouldBe(bridge.SessionId); original.Body.ShouldContain(capture.Id.ToString("N"));
                original.Body.ShouldContain(owners ? h.Diagnostics.OwnerName : "InsufficientPrivileges");
                original.Body.ShouldContain("Git unregister_exit_128 exit=128");
                original.Body.ShouldContain("DeleteAccessOpen=");
                if (owners) original.Body.ShouldContain("PID=4321");
                capture.CaptureState.ShouldBe(WorktreeCleanupCaptureState.Captured);
                if (owners) capture.Summary!.Length.ShouldBe(600);
                var after = await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == publication.Id);
                after.RemoteConfirmedAt.ShouldBe(publication.RemoteConfirmedAt); after.VerifiedSourceSha.ShouldBe(publication.VerifiedSourceSha);
            }
            await UntilAsync(async () => {
                await using var db = h.H.CreateContext();
                return await db.AgentTaskLandNotifications.AnyAsync(n => n.Id == original.Id && n.QueueMessageId != null);
            });
            if (busy)
            {
                bridge.Adapter.SubmittedBodies.Count.ShouldBe(baselineSubmissions);
                await using (var db = h.H.CreateContext())
                    (await db.TranscriptEntries.CountAsync(p => p.AgentSessionId == bridge.SessionId && p.Kind == TranscriptKinds.UserPrompt
                        && p.Text!.Contains(capture.Id.ToString("N")))).ShouldBe(0);
                await StoreAwareTranscript.SetWorkingAsync(bridge.Provider, bridge.ConnectionString, bridge.SessionId, working: false);
                // Model the turn-end wakeup after publishing idle to the loaded store. The standing
                // completion worker still owns delivery; the fixture never calls a direct flush.
                bridge.Provider.GetRequiredService<CompletionNoteFlushQueue>().TryEnqueue(bridge.SessionId);
            }
            await UntilAsync(async () => {
                await using var db = h.H.CreateContext();
                return await db.AgentTaskLandNotifications.AnyAsync(n => n.Id == original.Id && n.State == LandNotificationState.Confirmed);
            });
            await using (var db = h.H.CreateContext())
            {
                var confirmed = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == original.Id);
                confirmed.Body.ShouldBe(original.Body); confirmed.ContentDigest.ShouldBe(original.ContentDigest);
                confirmed.ConfirmingPromptSequence.ShouldNotBeNull();
                var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(p => p.AgentSessionId == bridge.SessionId
                    && p.Sequence == confirmed.ConfirmingPromptSequence && p.Kind == TranscriptKinds.UserPrompt);
                PromptSubmissionMatch.Normalize(prompt.Text!).ShouldBe(PromptSubmissionMatch.Normalize(original.Body));
                if (siblingWarning is not null && siblingCount == 1) prompt.Text!.ShouldContain(siblingWarning);
                else if (siblingWarning is not null)
                {
                    var summary = original.Body.Split('\n').Single(line => line.StartsWith("unlanded-sibling="));
                    summary.ShouldStartWith($"unlanded-sibling={siblingCount} siblings, showing first ");
                    var countAndNames = summary.Split("showing first ")[1].Split(": ", 2);
                    var shown = int.Parse(countAndNames[0]);
                    shown.ShouldBeGreaterThan(0); shown.ShouldBeLessThan(siblingCount);
                    var names = countAndNames[1].Split(',');
                    names.Length.ShouldBe(shown);
                    var expectedTokens = siblingWarning["unlanded-sibling=".Length..].Split(',');
                    foreach (var token in names) expectedTokens.ShouldContain(token);
                    prompt.Text!.ShouldContain(summary);
                }
                else prompt.Text!.ShouldNotContain("unlanded-sibling=");
                bridge.Adapter.SubmittedBodies.Skip(baselineSubmissions).ShouldBe([original.Body]);
                (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == original.Id)).ShouldBe(1);
                var queued = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == confirmed.QueueMessageId);
                queued.Body.ShouldBe(original.Body); queued.AgentSessionId.ShouldBe(bridge.SessionId);
            }
        }
        finally
        {
            if (workers is not null) await workers.DisposeAsync();
            if (receiver is not null) await receiver.DisposeAsync();
            if (producerHarness is not null) await producerHarness.DisposeAsync();
        }
    }

    private static async Task<string> AddUnlandedSiblingAsync(LandingSafetyHarness producer, int count, bool longBranches)
    {
        // Valid long refs exceed MAX_PATH under this fixture's temporary root on Windows.
        if (longBranches) await producer.Fixture.RequiredAsync(producer.Fixture.Repository, "config", "core.longpaths", "true");
        await using var db = producer.CreateContext();
        var project = new Project { Id = Guid.NewGuid(), Name = "C443 sibling warning" };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "C443 sibling warning" };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Work" };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id,
            Identifier = "CARD-0443", Title = "C443 sibling warning" };
        db.Projects.Add(project); db.Boards.Add(board); db.BoardColumns.Add(column); db.Cards.Add(card);
        var task = await db.AgentTasks.SingleAsync(t => t.Id == producer.Fixture.TaskId);
        task.CardId = card.Id;
        var tokens = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            var branch = $"feat/card-task-{DelegationReportFormatter.Short(id)}";
            if (longBranches) branch += new string('s', 189 - branch.Length);
            var path = Path.Combine(producer.Fixture.Root, "trees", $"sibling-{i}");
            await producer.Fixture.RequiredAsync(producer.Fixture.Repository, "worktree", "add", "-b", branch, path, producer.Fixture.SeedSha);
            await File.WriteAllTextAsync(Path.Combine(path, "unlanded-plan.md"), "same-card work remains unlanded\n");
            await producer.Fixture.RequiredAsync(path, "add", "unlanded-plan.md");
            await producer.Fixture.RequiredAsync(path, "commit", "-m", "unlanded sibling");
            db.AgentTasks.Add(new AgentTask { Id = id, RootTaskId = id, CardId = card.Id,
                Title = "Unlanded sibling", Goal = "retain plan", Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
                WorkingDirectory = path, RepoPath = producer.Fixture.Repository, WorktreePath = path,
                WorktreeBranch = branch, ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow });
            tokens.Add($"{DelegationReportFormatter.Short(id)}:{branch}");
        }
        await db.SaveChangesAsync();
        return $"unlanded-sibling={string.Join(",", tokens)}";
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!await predicate()) await Task.Delay(100, budget.Token);
    }

    private sealed class DeliveryWorkers(BridgeQueueHarness receiver) : IAsyncDisposable
    {
        private readonly AgentTaskLandNotificationHostedService _notes = new(receiver.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AgentTaskLandNotificationHostedService>.Instance) { PassInterval = TimeSpan.FromMilliseconds(200) };
        private readonly CompletionNoteWorkHostedService _completion = new(receiver.Provider.GetRequiredService<IServiceScopeFactory>(),
            receiver.Provider.GetRequiredService<CompletionNoteFlushQueue>(), receiver.Provider.GetRequiredService<SpecialistFailureQueue>(),
            TimeProvider.System, NullLogger<CompletionNoteWorkHostedService>.Instance);
        public async Task StartAsync() { await _notes.StartAsync(default); await _completion.StartAsync(default); }
        public async ValueTask DisposeAsync()
        {
            await _notes.StopAsync(default); await _completion.StopAsync(default);
            _notes.Dispose(); _completion.Dispose();
        }
    }
}
