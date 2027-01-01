using System.Reflection;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0220 S3: a dispatch that dies before a session exists must fail ONE task, tell the caller,
/// and leave the rest of the tick running.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public class AgentTaskDispatchFailureTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C467_V14_LandReceiptCannotDisarmMissingReportReminder(bool landNote)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Guid.NewGuid(); var taskId = Guid.NewGuid(); var rowId = Guid.NewGuid(); var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession { Id = session, Status = SessionStatus.Running, Cwd = Path.GetTempPath(), CreatedAt = now, LastSeenAt = now });
        db.AgentTasks.Add(new AgentTask { Id = taskId, RootTaskId = taskId, Title = "C467 missing report", Goal = "consumer exclusion",
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Failed, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = session, FailureReason = "owned pre-dispatch failure", CreatedAt = now.AddMinutes(-10),
            CompletedAt = now.AddMinutes(-10), NextCheckAt = now.AddMinutes(-1) });
        db.SessionQueuedMessages.Add(new SessionQueuedMessage { Id = rowId, AgentSessionId = session, SourceTaskId = taskId,
            SourceLandNotificationId = landNote ? Guid.NewGuid() : null, Body = "existing immutable note", Origin = QueuedMessageOrigin.Delegation,
            Status = QueuedMessageStatus.Sent, SentAt = now.AddMinutes(-5), CreatedAt = now.AddMinutes(-6), DeliveryAttempts = 1 });
        await db.SaveChangesAsync();
        var (dispatcher, provider) = CreateHarness(connection: schema.ConnectionString);
        await using (provider) await dispatcher.RemindUnacknowledgedFailuresAsync(CancellationToken.None);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        stored.CheckCount.ShouldBe(landNote ? 1 : 0);
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == rowId)).Body.ShouldBe("existing immutable note");
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceTaskId == taskId && m.Id != rowId)).ShouldBe(landNote ? 1 : 0);
    }

    [Test]
    public async Task a_dispatch_that_throws_before_a_session_exists_tells_the_caller()
    {
        using var notGit = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);

        var (dispatcher, _) = CreateHarness();
        var task = await SeedQueuedWorktreeTaskAsync(
            notGit.Path,
            parentSessionId: parentSessionId,
            replyTo: AgentTaskReplyTo.Session);
        await DrainOtherQueuedAsync(task.Id);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.DispatchedAt.ShouldBeNull();
        stored.FailureReason.ShouldNotBeNull();
        stored.FailureReason.ShouldStartWith("Dispatch failed before a session existed:");

        var note = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parentSessionId)
            .ToListAsync();
        note.ShouldHaveSingleItem();
        note[0].Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        note[0].NoteHeader.ShouldNotBeNull();
        note[0].NoteHeader!.ShouldStartWith($"[task {DelegationReportFormatter.Short(task.Id)} failed]");
    }

    // CARD-0619. The two-argument ValidationException puts the field only on Errors.
    // A path that is not a git tree is that shape; the stored failure and the caller note both name it.
    [Test]
    public async Task a_field_only_validation_refusal_names_the_field_for_the_caller()
    {
        using var notGit = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);

        var (dispatcher, _) = CreateHarness();
        var task = await SeedQueuedWorktreeTaskAsync(
            notGit.Path,
            parentSessionId: parentSessionId,
            replyTo: AgentTaskReplyTo.Session);
        await DrainOtherQueuedAsync(task.Id);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.FailureReason.ShouldNotBeNull();
        stored.FailureReason.ShouldContain("repoPath");
        stored.FailureReason.ShouldContain("Path must be a git working tree.");

        var note = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == parentSessionId && m.SourceTaskId == task.Id)
            .ToListAsync();
        note.ShouldHaveSingleItem();
        note[0].Body.ShouldContain("repoPath");
        note[0].Body.ShouldContain("Path must be a git working tree.");
    }

    // The clock only ends a hang. Nothing here waits for it: the held repository has a one second budget of its own, and the
    // healthy one has the product's limit, so a busy host cannot time it out as well.
    [Test]
    [Timeout(120_000)]
    public async Task a_git_timeout_fails_one_task_not_the_tick(CancellationToken ct)
    {
        // CARD-1415: Git for Windows sh did not wait on sleep unless usr\bin was on PATH.
        // The hook waits on the test's signal using shell builtins.
        using var hold = ShellHold.Create();
        using var slow = new ScratchGitRepo("card0220-slow");
        using var healthy = new ScratchGitRepo("card0220-ok");
        await slow.CommitFileAsync("README.md", "slow\n");
        await healthy.CommitFileAsync("README.md", "ok\n");

        var hooks = Path.Combine(slow.Path, HeldHooks);
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "post-checkout");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\n" + hold.ReadCommand + "\nexit 0\n");
        // Git ignores non-executable hooks on Unix, which would skip the timeout boundary.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        await slow.GitAsync("config", "core.hooksPath", hooks);

        var (dispatcher, _) = CreateHarness(shortBudgetForHeldRepository: true);
        var slowTask = await SeedQueuedWorktreeTaskAsync(
            slow.Path, createdAt: DateTime.UtcNow.AddSeconds(-2));
        var healthyTask = await SeedQueuedWorktreeTaskAsync(
            healthy.Path, createdAt: DateTime.UtcNow.AddSeconds(-1));
        await DrainOtherQueuedAsync(slowTask.Id, healthyTask.Id);

        var result = await dispatcher.TickAsync(ct);

        result.Failures.ShouldBe(1);
        result.Dispatched.ShouldBe(1);

        await using var verify = CreateContext();
        var failed = await verify.AgentTasks.SingleAsync(t => t.Id == slowTask.Id);
        failed.Status.ShouldBe(AgentTaskStatus.Failed);
        failed.DispatchedAt.ShouldBeNull();
        failed.FailureReason.ShouldNotBeNull();
        failed.FailureReason.ShouldContain("timed out");

        var dispatched = await verify.AgentTasks.SingleAsync(t => t.Id == healthyTask.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        dispatched.DispatchedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task a_dispatch_failure_owns_a_durable_obligation()
    {
        using var notGit = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);

        var (dispatcher, _) = CreateHarness();
        var task = await SeedQueuedWorktreeTaskAsync(
            notGit.Path,
            parentSessionId: parentSessionId,
            replyTo: AgentTaskReplyTo.Session);
        await DrainOtherQueuedAsync(task.Id);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.DispatchedAt.ShouldBeNull();
        stored.CheckCount.ShouldBe(0);
        stored.NextCheckAt.ShouldBeNull();
        stored.CompletedAt.ShouldNotBeNull();
        var failedEvent = await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Failed);
        var obligation = await verify.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == task.Id);
        obligation.SourceEventId.ShouldBe(failedEvent.Id);
        obligation.Kind.ShouldBe(LandNotificationKind.DeliveryFailure);
        obligation.Body.ShouldContain("Dispatch failed before a session existed:");
    }

    [Test]
    public async Task a_lost_failure_note_is_re_sent_on_the_ramp()
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);
        var task = await SeedFailedNeverDispatchedAsync(parentSessionId);
        await DrainOtherQueuedAsync();

        await using (var beforeDb = CreateContext())
            (await beforeDb.AgentTaskLandNotifications.CountAsync(n => n.TaskId == task.Id)).ShouldBe(0);
        var before = DateTime.UtcNow;
        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.CheckCount.ShouldBe(1);
        (await verify.AgentTaskLandNotifications.CountAsync(n => n.TaskId == task.Id)).ShouldBe(0, "historical no-outbox rows keep the reminder path");
        stored.NextCheckAt.ShouldNotBeNull();
        // After reminder #1 the check sweep's own NextInterval(checkNumber: 1) is 5 minutes.
        // The plan's test list said 10; that would skip a ramp step and miss the ~5.6h budget.
        stored.NextCheckAt!.Value.ShouldBe(before.AddMinutes(5), TimeSpan.FromMinutes(1));

        var notes = await NotesForAsync(verify, task.Id);
        notes.ShouldHaveSingleItem();
        notes[0].Origin.ShouldBe(QueuedMessageOrigin.Delegation);
        notes[0].NoteHeader.ShouldNotBeNull();
        notes[0].NoteHeader!.ShouldStartWith($"[task {DelegationReportFormatter.Short(task.Id)} failed]");
        notes[0].NoteHeader.ShouldContain("reminder 1/10");

        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("Failure reminder #1 queued: first note absent");
    }

    [Test]
    public async Task a_parked_failure_note_is_re_sent()
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);
        var task = await SeedFailedNeverDispatchedAsync(parentSessionId);
        await SeedDelegationNoteAsync(
            parentSessionId, task.Id, QueuedMessageStatus.Pending, deliveryAttempts: 3);
        await DrainOtherQueuedAsync();

        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var notes = await NotesForAsync(verify, task.Id);
        notes.Count.ShouldBe(2, "the parked original stays; a new reminder is queued");
        notes.ShouldContain(n => n.NoteHeader != null && n.NoteHeader.Contains("reminder 1/10"));
        (await verify.AgentTasks.SingleAsync(t => t.Id == task.Id)).CheckCount.ShouldBe(1);

        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("first note parked");
    }

    [Test]
    public async Task a_pending_note_is_not_duplicated()
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);
        var task = await SeedFailedNeverDispatchedAsync(parentSessionId);
        await SeedDelegationNoteAsync(
            parentSessionId, task.Id, QueuedMessageStatus.Pending, deliveryAttempts: 0);
        await DrainOtherQueuedAsync();

        var before = DateTime.UtcNow;
        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await NotesForAsync(verify, task.Id)).ShouldHaveSingleItem();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.CheckCount.ShouldBe(0, "an in-flight look must not spend a reminder");
        stored.NextCheckAt.ShouldNotBeNull();
        stored.NextCheckAt!.Value.ShouldBe(before.AddMinutes(5), TimeSpan.FromMinutes(1));
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning)).ShouldBe(0);
    }

    [Test]
    public async Task a_sent_note_disarms_the_reminder()
    {
        await AssertDisarmAsync(async (parent, task) =>
            await SeedDelegationNoteAsync(parent, task, QueuedMessageStatus.Sent));
    }

    [Test]
    public async Task a_status_poll_disarms_the_reminder()
    {
        await AssertDisarmAsync((_, _) => Task.CompletedTask, lastPolledResultAt: DateTime.UtcNow);
    }

    [Test]
    public async Task a_read_disarms_the_reminder()
    {
        await AssertDisarmAsync((_, _) => Task.CompletedTask, readAt: DateTime.UtcNow);
    }

    [Test]
    public async Task a_dropped_note_disarms()
    {
        await AssertDisarmAsync(async (parent, task) =>
            await SeedDelegationNoteAsync(parent, task, QueuedMessageStatus.Canceled));
    }

    [Test]
    public async Task a_gone_caller_disarms_the_reminder()
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId, SessionStatus.Stopped);
        var task = await SeedFailedNeverDispatchedAsync(parentSessionId);
        await DrainOtherQueuedAsync();

        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.NextCheckAt.ShouldBeNull();
        (await NotesForAsync(verify, task.Id)).ShouldBeEmpty();
    }

    [Test]
    public async Task the_reminder_budget_ends_and_says_so()
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);
        var task = await SeedFailedNeverDispatchedAsync(parentSessionId, checkCount: 9);
        await DrainOtherQueuedAsync();

        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.CheckCount.ShouldBe(10);
        stored.NextCheckAt.ShouldBeNull();

        var notes = await NotesForAsync(verify, task.Id);
        notes.ShouldHaveSingleItem();
        notes[0].NoteHeader.ShouldContain("reminder 10/10");
        notes[0].NoteHeader.ShouldContain("final reminder");
        notes[0].Body.ShouldContain("final reminder");

        var warning = await verify.AgentTaskEvents.SingleAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("final reminder — the 10-reminder budget is spent");
    }

    [Test]
    public async Task a_reminder_is_never_armed_for_a_board_only_task()
    {
        using var notGit = new TempWorkspace();
        var (dispatcher, _) = CreateHarness();
        var task = await SeedQueuedWorktreeTaskAsync(notGit.Path, replyTo: AgentTaskReplyTo.None);
        await DrainOtherQueuedAsync(task.Id);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.Status.ShouldBe(AgentTaskStatus.Failed);
        stored.DispatchedAt.ShouldBeNull();
        stored.NextCheckAt.ShouldBeNull();
        stored.CheckCount.ShouldBe(0);
        (await NotesForAsync(verify, task.Id)).ShouldBeEmpty();
    }

    private static async Task AssertDisarmAsync(
        Func<Guid, Guid, Task> seed,
        DateTime? lastPolledResultAt = null,
        DateTime? readAt = null)
    {
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(parentSessionId);
        var task = await SeedFailedNeverDispatchedAsync(
            parentSessionId, lastPolledResultAt: lastPolledResultAt, readAt: readAt);
        await seed(parentSessionId, task.Id);
        await DrainOtherQueuedAsync();

        var (dispatcher, _) = CreateHarness();
        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.NextCheckAt.ShouldBeNull();
        var notes = await NotesForAsync(verify, task.Id);
        notes.ShouldNotContain(n => n.NoteHeader != null && n.NoteHeader.Contains("reminder "));
        (await verify.AgentTaskEvents.CountAsync(
            e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning)).ShouldBe(0);
    }

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) CreateHarness(
        bool shortBudgetForHeldRepository = false, string? connection = null)
    {
        var stopper = new RecordingSessionStopper();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection ?? TestDbFixture.ConnectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            MaxConcurrentTasks = 512,
        }));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper>(stopper);
        services.AddSingleton<DelegationWorkspaceResolver>();
        var git = new GitSettings { WorktreeBasePath = Directory.CreateTempSubdirectory("antiphon-0220-wt").FullName };
        services.AddDelegationWorktreeGraph(git);
        if (shortBudgetForHeldRepository)
            services.Replace(ServiceDescriptor.Singleton<IWorktreeManager>(sp => HeldRepositoryWorktrees.Create(
                ordinary: ActivatorUtilities.CreateInstance<WorktreeManager>(sp),
                held: ActivatorUtilities.CreateInstance<WorktreeManager>(sp,
                    Options.Create(new GitSettings { WorktreeBasePath = git.WorktreeBasePath, WorktreeAddTimeoutSeconds = 1 })))));
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        var provider = services.BuildServiceProvider();
        return (provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(), provider);
    }

    private static async Task SeedParentSessionAsync(
        Guid parentSessionId, SessionStatus status = SessionStatus.Running)
    {
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = parentSessionId,
            DefinitionName = "card0220-parent",
            AgentKind = AgentKind.ClaudeCode,
            Status = status,
            Cwd = Path.GetTempPath(),
            Cols = 120,
            Rows = 30,
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            StartedAt = DateTime.UtcNow.AddHours(-1),
            LastSeenAt = DateTime.UtcNow,
            EndedAt = status is SessionStatus.Stopped or SessionStatus.Failed
                ? DateTime.UtcNow.AddMinutes(-5)
                : null,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<AgentTask> SeedFailedNeverDispatchedAsync(
        Guid parentSessionId,
        int checkCount = 0,
        DateTime? lastPolledResultAt = null,
        DateTime? readAt = null)
    {
        var id = Guid.NewGuid();
        var failedAt = DateTime.UtcNow.AddMinutes(-10);
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "card-0231 never dispatched",
            Goal = "exercise an unacknowledged pre-dispatch failure",
            Role = AgentTaskRole.Code,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = Path.GetTempPath(),
            ParentSessionId = parentSessionId,
            ReplyTo = AgentTaskReplyTo.Session,
            Status = AgentTaskStatus.Failed,
            FailureReason = "Dispatch failed before a session existed: the directory is not a git repo",
            CreatedAt = failedAt,
            CompletedAt = failedAt,
            DispatchedAt = null,
            NextCheckAt = DateTime.UtcNow.AddMinutes(-1),
            CheckCount = checkCount,
            LastPolledResultAt = lastPolledResultAt,
            ReadAt = readAt,
        };
        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task SeedDelegationNoteAsync(
        Guid sessionId,
        Guid taskId,
        QueuedMessageStatus status,
        int deliveryAttempts = 0)
    {
        await using var db = CreateContext();
        var next = await db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .MaxAsync(m => (long?)m.Sequence) ?? 0;
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Body = $"[task {DelegationReportFormatter.Short(taskId)} failed] original note",
            NoteHeader = $"[task {DelegationReportFormatter.Short(taskId)} failed]",
            Status = status,
            Sequence = next + 1,
            Origin = QueuedMessageOrigin.Delegation,
            ConversationKey = $"task:{taskId:N}",
            SourceTaskId = taskId,
            CreatedAt = DateTime.UtcNow.AddMinutes(-8),
            DeliveryAttempts = deliveryAttempts,
            SentAt = status == QueuedMessageStatus.Sent ? DateTime.UtcNow.AddMinutes(-7) : null,
            CanceledAt = status == QueuedMessageStatus.Canceled ? DateTime.UtcNow.AddMinutes(-1) : null,
        });
        await db.SaveChangesAsync();
    }

    private static Task<List<SessionQueuedMessage>> NotesForAsync(AppDbContext db, Guid taskId) =>
        db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.SourceTaskId == taskId && m.Origin == QueuedMessageOrigin.Delegation)
            .OrderBy(m => m.Sequence)
            .ToListAsync();

    private static async Task<AgentTask> SeedQueuedWorktreeTaskAsync(
        string repoPath,
        Guid? parentSessionId = null,
        AgentTaskReplyTo replyTo = AgentTaskReplyTo.None,
        DateTime? createdAt = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "card-0220 dispatch",
            Goal = "exercise a pre-session dispatch failure",
            Role = AgentTaskRole.Code,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repoPath,
            RepoPath = repoPath,
            ParentSessionId = parentSessionId,
            ReplyTo = replyTo,
            Status = AgentTaskStatus.Queued,
            CreatedAt = createdAt ?? DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task DrainOtherQueuedAsync(params Guid[] keep)
    {
        await using var db = CreateContext();
        var leftovers = await db.AgentTasks
            .Where(t => t.Status == AgentTaskStatus.Queued && !keep.Contains(t.Id))
            .ToListAsync();
        foreach (var leftover in leftovers)
        {
            leftover.Status = AgentTaskStatus.Canceled;
            leftover.CompletedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync();
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private const string HeldHooks = ".git-hooks-hold";

    /// <summary>Two real managers: the one with the short budget serves the repository whose hook holds git, the other all the rest.</summary>
    public class HeldRepositoryWorktrees : DispatchProxy
    {
        private IWorktreeManager _ordinary = null!;
        private IWorktreeManager _held = null!;

        internal static IWorktreeManager Create(IWorktreeManager ordinary, IWorktreeManager held)
        {
            var proxy = DispatchProxy.Create<IWorktreeManager, HeldRepositoryWorktrees>();
            ((HeldRepositoryWorktrees)(object)proxy)._ordinary = ordinary;
            ((HeldRepositoryWorktrees)(object)proxy)._held = held;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Invoke(
            args is [string path, ..] && Directory.Exists(Path.Combine(path, HeldHooks)) ? _held : _ordinary,
            BindingFlags.DoNotWrapExceptions, binder: null, args, culture: null);
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-0220-notgit").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
