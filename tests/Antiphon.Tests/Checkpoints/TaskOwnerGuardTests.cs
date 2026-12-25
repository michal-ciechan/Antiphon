using System.Collections.Concurrent;
using System.Net;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Every ownership decision rule, tested once on the real <see cref="TaskOwnerGuard"/> with a
/// scripted owner reader and a clock whose delays complete at once. The executor's obedience
/// to these answers is CheckpointTaskOwnershipTests; the HTTP shape is HttpTaskOwnerReaderTests.
/// </summary>
[Category("Unit")]
public sealed class TaskOwnerGuardTests
{
    private static readonly string Task = FakeOwnerReader.TaskId.ToString("D");
    private static readonly string Session = FakeOwnerReader.SessionId.ToString("D");
    private static readonly string Other = FakeOwnerReader.OtherTaskId.ToString("D");
    private static readonly TimeSpan SixSeconds = TimeSpan.FromSeconds(6);

    private sealed class Lines
    {
        public ConcurrentQueue<string> All { get; } = new();
        public void Add(string line) => All.Enqueue(line);
    }

    // The executor's guard: it watches the task and attempt the starter pinned.
    private static TaskOwnerGuard Executor(FakeOwnerReader reader, FastOwnerClock clock, string? task = null,
        int? attempt = null, string? session = null, bool notApplicable = false, TimeSpan? budget = null, Lines? log = null) =>
        new(reader, launchTaskId: null, new TaskOwnerGuardOptions
        {
            ExpectedTaskId = task ?? Task,
            ExpectedSessionId = session,
            ExpectedAttempt = attempt,
            AssignmentNotApplicable = notApplicable,
            Log = log is null ? null : log.Add,
        }, clock.Delay, clock.Now, budget ?? SixSeconds);

    // The starter's guard: it knows only the launch environment (task id and session).
    private static TaskOwnerGuard Starter(FakeOwnerReader reader, FastOwnerClock clock, string? launchTaskId,
        string? session = null, TimeSpan? budget = null, Lines? log = null) =>
        new(reader, launchTaskId, new TaskOwnerGuardOptions { ExpectedSessionId = session, Log = log is null ? null : log.Add },
            clock.Delay, clock.Now, budget ?? SixSeconds);

    private static AssignmentRead Fault(string fault, int status = 0) => fault switch
    {
        "Http" => AssignmentRead.HttpStatus((HttpStatusCode)status),
        _ => AssignmentRead.Failed(Enum.Parse<OwnerReadFault>(fault)),
    };

    // ---- start admission ------------------------------------------------------------------

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task admission_pins_the_task_and_attempt_from_the_assignment_not_the_launch_identity(bool staleLaunchId)
    {
        var reader = new FakeOwnerReader { DefaultAssignment = AssignmentRead.Assigned(FakeOwnerReader.TaskId, 2) };
        var clock = new FastOwnerClock();
        using var guard = Starter(reader, clock, staleLaunchId ? Other : Task, Session);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeTrue();

        guard.TaskId.ShouldBe(Task);
        guard.Attempt.ShouldBe(2);
        guard.SessionId.ShouldBe(Session);
        guard.Bound.ShouldBeTrue();
        guard.Reason.ShouldBeNull();
        reader.AssignmentReads.ShouldBe(1, "one assignment read supplies both identity and state");
        reader.AssignmentTimeouts.ShouldAllBe(timeout => timeout == TaskOwnerGuard.AssignmentAttempt);
        reader.TaskReads.ShouldBe(0);
    }

    [Test]
    [Arguments("Timeout", 0, "request timed out")]
    [Arguments("Transport", 0, "transport failed")]
    [Arguments("Http", 500, "HTTP 500")]
    [Arguments("Http", 408, "HTTP 408")]
    [Arguments("Http", 429, "HTTP 429")]
    public async Task admission_retries_a_transient_assignment_failure(string fault, int status, string text)
    {
        var reader = new FakeOwnerReader().QueueAssignments(Fault(fault, status));
        var clock = new FastOwnerClock();
        var log = new Lines();
        using var guard = Starter(reader, clock, Other, Session, log: log);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeTrue();

        guard.TaskId.ShouldBe(Task);
        reader.AssignmentReads.ShouldBe(2);
        clock.Delays.ShouldBe([TimeSpan.FromSeconds(3)]);
        log.All.ShouldContain("current assignment read failed: " + text);
    }

    [Test]
    public async Task admission_refuses_when_transient_failures_outlast_the_budget()
    {
        var reader = new FakeOwnerReader { DefaultAssignment = AssignmentRead.Failed(OwnerReadFault.Timeout) };
        using var guard = Starter(reader, new FastOwnerClock(), Other, Session);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        guard.AssignmentFailure.ShouldBe("current assignment could not be verified (owner deadline expired)");
        reader.AssignmentReads.ShouldBe(2, "a 6 s budget allows two 3 s attempts");
        guard.Ended.IsCancellationRequested.ShouldBeTrue();
        guard.Settled.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    [Arguments("Http", 403, "HTTP 403")]
    [Arguments("Http", 404, "HTTP 404")]
    [Arguments("Invalid", 0, "invalid assignment response")]
    [Arguments("unassigned", 0, "credential has no current assignment")]
    public async Task admission_refuses_a_final_assignment_answer_at_once(string answer, int status, string text)
    {
        var reader = new FakeOwnerReader
        {
            DefaultAssignment = answer == "unassigned" ? AssignmentRead.Bare("unassigned") : Fault(answer, status),
        };
        using var guard = Starter(reader, new FastOwnerClock(), Task, Session);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        guard.AssignmentFailure.ShouldBe("current assignment could not be verified (" + text + ")");
        reader.AssignmentReads.ShouldBe(1);
        guard.Settled.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    public async Task admission_of_an_ended_owner_is_a_settlement()
    {
        var reader = new FakeOwnerReader { DefaultAssignment = AssignmentRead.Bare("ended") };
        using var guard = Starter(reader, new FastOwnerClock(), Task, Session);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-ended");
        guard.AssignmentFailure.ShouldBeNull();
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.AssignmentReads.ShouldBe(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_session_credential_keeps_the_launch_task_and_checks_it_by_the_task_route(bool hasLaunchId)
    {
        var reader = new FakeOwnerReader { DefaultAssignment = AssignmentRead.Bare("not-applicable") };
        using var starter = Starter(reader, new FastOwnerClock(), hasLaunchId ? Task : null, Session);

        (await starter.AdmitStarterAsync(CancellationToken.None)).ShouldBeTrue();

        starter.AssignmentNotApplicable.ShouldBeTrue();
        starter.TaskId.ShouldBe(hasLaunchId ? Task : null);
        starter.Attempt.ShouldBeNull();
        reader.AssignmentReads.ShouldBe(1);
        reader.TaskReads.ShouldBe(hasLaunchId ? 1 : 0, "a bound launch task is checked live before admission");

        // The executor then watches that task by the task route, never the assignment route.
        var executorReader = new FakeOwnerReader();
        using var executor = new TaskOwnerGuard(executorReader, null, new TaskOwnerGuardOptions
        {
            ExpectedTaskId = starter.TaskId, ExpectedSessionId = Session, AssignmentNotApplicable = true,
        }, new FastOwnerClock().Delay);
        (await executor.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        executorReader.AssignmentReads.ShouldBe(0);
        executorReader.TaskReads.ShouldBe(hasLaunchId ? 1 : 0);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task admission_refuses_a_missing_endpoint_or_credential(bool endpoint, bool credential)
    {
        var reader = new FakeOwnerReader { HasAssignmentEndpoint = endpoint, HasCredential = credential };
        using var guard = Starter(reader, new FastOwnerClock(), Task, Session);

        (await guard.AdmitStarterAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        guard.AssignmentFailure.ShouldBe("current assignment could not be verified (missing or invalid task API or credential)");
        reader.AssignmentReads.ShouldBe(0);
    }

    [Test]
    public async Task without_any_owner_identity_the_run_is_unbound_and_never_reads()
    {
        var reader = new FakeOwnerReader { HasCredential = false };
        using var starter = Starter(reader, new FastOwnerClock(), launchTaskId: null);
        (await starter.AdmitStarterAsync(CancellationToken.None)).ShouldBeTrue();
        starter.Bound.ShouldBeFalse();

        using var executor = new TaskOwnerGuard(reader, null, new TaskOwnerGuardOptions(), new FastOwnerClock().Delay);
        (await executor.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        await executor.WatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
        executor.Reason.ShouldBeNull();
        reader.AssignmentReads.ShouldBe(0);
        reader.TaskReads.ShouldBe(0);

        // A run that carries an owner identity but no task to watch cannot be verified.
        using var orphan = new TaskOwnerGuard(new FakeOwnerReader(), null,
            new TaskOwnerGuardOptions { ExpectedSessionId = Session }, new FastOwnerClock().Delay);
        (await orphan.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        orphan.Reason.ShouldBe("owner-unverified");
    }

    // ---- a pinned assignment attempt ------------------------------------------------------

    [Test]
    [Arguments("unassigned", "credential has no current assignment")]
    [Arguments("not-applicable", "credential has no current assignment")]
    [Arguments("forbidden", "HTTP 403")]
    [Arguments("unauthorized", "HTTP 401")]
    public async Task a_pinned_attempt_never_seen_live_is_unverified_without_retry(string response, string text)
    {
        var reader = new FakeOwnerReader
        {
            DefaultAssignment = response switch
            {
                "forbidden" => AssignmentRead.HttpStatus(HttpStatusCode.Forbidden),
                "unauthorized" => AssignmentRead.HttpStatus(HttpStatusCode.Unauthorized),
                _ => AssignmentRead.Bare(response),
            },
        };
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), attempt: 1, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        guard.Settled.IsCancellationRequested.ShouldBeFalse();
        reader.AssignmentReads.ShouldBe(1);
        log.All.ShouldContain("owner read failed: " + text);
    }

    [Test]
    [Arguments("unassigned")]
    [Arguments("unauthorized")]
    public async Task a_pinned_attempt_revoked_after_a_live_read_is_replaced(string response)
    {
        var reader = new FakeOwnerReader().QueueAssignments(AssignmentRead.Assigned(FakeOwnerReader.TaskId, 1),
            response == "unassigned" ? AssignmentRead.Bare("unassigned") : AssignmentRead.HttpStatus(HttpStatusCode.Unauthorized));
        using var guard = Executor(reader, new FastOwnerClock(), attempt: 1);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-replaced");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.AssignmentReads.ShouldBe(2);
    }

    [Test]
    [Arguments("successor")]
    [Arguments("new-attempt")]
    public async Task a_successor_task_or_newer_attempt_replaces_the_owner(string transition)
    {
        var reader = new FakeOwnerReader
        {
            DefaultAssignment = transition == "successor"
                ? AssignmentRead.Assigned(FakeOwnerReader.OtherTaskId, 1)
                : AssignmentRead.Assigned(FakeOwnerReader.TaskId, 2),
        };
        using var guard = Executor(reader, new FastOwnerClock(), attempt: 1);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-replaced");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.AssignmentReads.ShouldBe(1);
        reader.TaskReads.ShouldBe(0);
    }

    [Test]
    public async Task an_older_attempt_in_the_response_is_uncertain()
    {
        var reader = new FakeOwnerReader { DefaultAssignment = AssignmentRead.Assigned(FakeOwnerReader.TaskId, 1) };
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), attempt: 2, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        reader.AssignmentReads.ShouldBe(3, "retried for the 6 s budget");
        log.All.ShouldContain("owner read failed: older assignment attempt in response");
    }

    [Test]
    public async Task a_pinned_attempt_reads_only_the_assignment_route_with_the_twelve_second_deadline()
    {
        var reader = new FakeOwnerReader();
        using var guard = Executor(reader, new FastOwnerClock(), attempt: 1);
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();

        reader.QueueAssignments(AssignmentRead.Bare("ended"));
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-ended");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.AssignmentTimeouts.ShouldBe([TaskOwnerGuard.OwnerReadDeadline, TaskOwnerGuard.OwnerReadDeadline]);
        TaskOwnerGuard.OwnerReadDeadline.ShouldBe(TimeSpan.FromSeconds(12));
        reader.TaskReads.ShouldBe(0);

        // An API that forms no assignment endpoint cannot verify a pinned attempt.
        var invalid = new FakeOwnerReader { HasAssignmentEndpoint = false };
        var log = new Lines();
        using var unverifiable = Executor(invalid, new FastOwnerClock(), attempt: 1, log: log);
        (await unverifiable.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        unverifiable.Reason.ShouldBe("owner-unverified");
        invalid.AssignmentReads.ShouldBe(0);
        log.All.ShouldContain("owner read failed: invalid task API");
    }

    // ---- the task route -------------------------------------------------------------------

    [Test]
    [Arguments("Succeeded")]
    [Arguments("Failed")]
    [Arguments("Canceled")]
    public async Task a_settled_task_ends_the_owner(string status)
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Of(status, FakeOwnerReader.SessionId, "Running") };
        using var guard = Executor(reader, new FastOwnerClock(), session: Session);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-ended");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.TaskReads.ShouldBe(1);
        reader.TaskIds.ShouldBe([Task]);
        reader.TaskTimeouts.ShouldBe([TaskOwnerGuard.OwnerReadDeadline]);
    }

    [Test]
    [Arguments("Stopped")]
    [Arguments("Failed")]
    [Arguments("Stopping")]
    public async Task a_stopped_bound_session_ends_an_unsettled_task(string sessionStatus)
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Of("Working", FakeOwnerReader.SessionId, sessionStatus) };
        using var guard = Executor(reader, new FastOwnerClock(), session: Session);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-ended");
        reader.TaskReads.ShouldBe(1);
    }

    [Test]
    [Arguments("Dispatched", "Running")]
    [Arguments("Working", "Starting")]
    [Arguments("Blocked", "Created")]
    public async Task an_active_task_on_a_live_session_is_owned_and_pins_its_session(string taskStatus, string sessionStatus)
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Of(taskStatus, FakeOwnerReader.SessionId, sessionStatus) };
        using var guard = Executor(reader, new FastOwnerClock(), session: null);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();

        guard.Reason.ShouldBeNull();
        guard.SessionId.ShouldBe(Session);
        guard.Ended.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    [Arguments("task-identity", "invalid task identity or status in response")]
    [Arguments("session-object", "invalid session identity or status in response")]
    [Arguments("expected-session", "session identity mismatch")]
    [Arguments("missing-session", "missing session identity in response")]
    [Arguments("unknown-task", "unknown task status Paused")]
    [Arguments("unknown-session", "unknown session status Hibernating")]
    public async Task a_mismatched_identity_or_unknown_status_is_unverified_after_the_budget(string shape, string text)
    {
        var reader = new FakeOwnerReader
        {
            DefaultTask = shape switch
            {
                "task-identity" => TaskDetailRead.Failed(text),
                "session-object" => TaskDetailRead.Of("Working", FakeOwnerReader.SessionId, null) with { SessionFailure = text },
                "expected-session" => TaskDetailRead.Of("Working", FakeOwnerReader.OtherTaskId, "Running"),
                "missing-session" => TaskDetailRead.Of("Working", null, "Running"),
                "unknown-task" => TaskDetailRead.Of("Paused", FakeOwnerReader.SessionId, "Running"),
                _ => TaskDetailRead.Of("Working", FakeOwnerReader.SessionId, "Hibernating"),
            },
        };
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), session: Session, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        reader.TaskReads.ShouldBe(3, "retried for the 6 s budget");
        log.All.ShouldContain("owner read failed: " + text);
    }

    [Test]
    public async Task a_malformed_field_after_a_settled_status_does_not_hide_the_settlement()
    {
        var reader = new FakeOwnerReader
        {
            DefaultTask = TaskDetailRead.Of("Canceled", null, null) with { BoundSessionFailure = "InvalidOperationException: synthetic" },
        };
        using var guard = Executor(reader, new FastOwnerClock(), session: Session);
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        guard.Reason.ShouldBe("owner-ended");

        var log = new Lines();
        var active = new FakeOwnerReader { DefaultTask = reader.DefaultTask with { TaskStatus = "Working" } };
        using var uncertain = Executor(active, new FastOwnerClock(), session: Session, log: log);
        (await uncertain.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        uncertain.Reason.ShouldBe("owner-unverified");
        log.All.ShouldContain("owner read failed: InvalidOperationException: synthetic");
    }

    [Test]
    public async Task slow_recovery_within_the_budget_keeps_the_owner()
    {
        var failure = TaskDetailRead.Failed("http 500");
        var reader = new FakeOwnerReader().QueueTasks(failure, failure, failure, failure);
        var clock = new FastOwnerClock();
        using var guard = Executor(reader, clock, session: Session, budget: TaskOwnerGuard.DefaultUncertaintyBudget);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();

        guard.Reason.ShouldBeNull();
        reader.TaskReads.ShouldBe(5);
        reader.TaskTimeouts.ShouldAllBe(timeout => timeout == TimeSpan.FromSeconds(12));
        clock.Delays.ShouldAllBe(delay => delay == TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task each_failed_read_is_logged_a_recovery_keeps_working_and_persistent_failure_stops()
    {
        var failure = TaskDetailRead.Failed("http 500");
        var reader = new FakeOwnerReader().QueueTasks(failure);
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), session: Session, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeTrue();
        log.All.ShouldBe(["owner read failed: http 500"]);
        guard.Ended.IsCancellationRequested.ShouldBeFalse();

        reader.QueueTasks(failure, failure, failure);
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        guard.Reason.ShouldBe("owner-unverified");
        reader.TaskReads.ShouldBe(5);
        log.All.Last().ShouldBe("owner-unverified");
    }

    [Test]
    [Arguments("api")]
    [Arguments("credential")]
    [Arguments("task-id")]
    public async Task an_incomplete_owner_configuration_is_unverified_without_a_read(string missing)
    {
        var reader = new FakeOwnerReader { HasApi = missing != "api", HasCredential = missing != "credential" };
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), task: missing == "task-id" ? "not-a-guid" : Task, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        reader.TaskReads.ShouldBe(0);
        log.All.ShouldContain("owner read failed: missing task API, token, or valid task id");
    }

    // ---- the uncertainty budget -----------------------------------------------------------

    [Test]
    public async Task uncertainty_for_the_whole_budget_ends_unverified_without_settling()
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Failed("http 500") };
        var clock = new FastOwnerClock();
        var log = new Lines();
        using var guard = Executor(reader, clock, session: Session, budget: TaskOwnerGuard.DefaultUncertaintyBudget, log: log);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();

        guard.Reason.ShouldBe("owner-unverified");
        guard.Ended.IsCancellationRequested.ShouldBeTrue();
        guard.Settled.IsCancellationRequested.ShouldBeFalse("uncertainty does not cancel running work");
        reader.TaskReads.ShouldBe(61, "a first failure, then one read every 3 s for 3 minutes");
        clock.Delays.Count.ShouldBe(60);
        log.All.Last().ShouldBe("owner-unverified");
    }

    [Test]
    public async Task after_unverified_each_check_reads_once_and_only_a_definitive_answer_changes_the_reason()
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Failed("http 500") };
        var log = new Lines();
        using var guard = Executor(reader, new FastOwnerClock(), session: Session, log: log);
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        guard.Reason.ShouldBe("owner-unverified");
        reader.TaskReads.ShouldBe(3);

        reader.QueueTasks(TaskDetailRead.Of("Working", FakeOwnerReader.SessionId, "Running"));
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse("a live read does not lift uncertainty");
        guard.Reason.ShouldBe("owner-unverified");
        reader.TaskReads.ShouldBe(4);

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        reader.TaskReads.ShouldBe(5);
        log.All.Count(line => line == "owner read failed: http 500").ShouldBe(4);
        guard.Settled.IsCancellationRequested.ShouldBeFalse();

        reader.QueueTasks(TaskDetailRead.Of("Canceled", FakeOwnerReader.SessionId, "Running"));
        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        guard.Reason.ShouldBe("owner-ended");
        guard.Settled.IsCancellationRequested.ShouldBeTrue("a late settlement cancels running work");

        (await guard.EnsureLiveAsync(CancellationToken.None)).ShouldBeFalse();
        reader.TaskReads.ShouldBe(6, "a settled owner is not read again");
    }

    [Test]
    public async Task the_watch_keeps_polling_after_unverified_and_stops_at_settlement()
    {
        var failure = TaskDetailRead.Failed("http 500");
        var reader = new FakeOwnerReader().QueueTasks(failure, failure, failure, failure, failure,
            TaskDetailRead.Of("Canceled", FakeOwnerReader.SessionId, "Running"));
        var clock = new FastOwnerClock();
        var log = new Lines();
        using var guard = Executor(reader, clock, session: Session, log: log);

        await guard.WatchAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));

        guard.Reason.ShouldBe("owner-ended");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        reader.TaskReads.ShouldBe(6);
        var lines = log.All.ToList();
        lines.IndexOf("owner-unverified").ShouldBeLessThan(lines.IndexOf("owner-ended"));
        clock.Delays.ShouldAllBe(delay => delay <= TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task a_borrowed_reader_outlives_the_guard()
    {
        var reader = new FakeOwnerReader();
        new TaskOwnerGuard(reader, null, new TaskOwnerGuardOptions()).Dispose();
        reader.Disposed.ShouldBeFalse();
        await System.Threading.Tasks.Task.CompletedTask;
    }

    // ---- the scripted guard used by the executor wiring tests keeps these token rules ------

    [Test]
    [Arguments("real")]
    [Arguments("scripted")]
    public async Task uncertainty_ends_without_settling_and_a_later_settlement_settles(string kind)
    {
        var reader = new FakeOwnerReader { DefaultTask = TaskDetailRead.Failed("http 500") };
        var scripted = new ScriptedOwnerGuard();
        using var real = Executor(reader, new FastOwnerClock(), session: Session);
        ITaskOwnerGuard guard = kind == "real" ? real : scripted;

        if (kind == "real")
            (await guard.EnsureLiveAsync(OwnerCheck.Launch, CancellationToken.None)).ShouldBeFalse();
        else
            scripted.End("owner-unverified");
        guard.Reason.ShouldBe("owner-unverified");
        guard.Ended.IsCancellationRequested.ShouldBeTrue();
        guard.Settled.IsCancellationRequested.ShouldBeFalse();
        (await guard.EnsureLiveAsync(OwnerCheck.Launch, CancellationToken.None)).ShouldBeFalse();

        if (kind == "real")
        {
            reader.QueueTasks(TaskDetailRead.Of("Canceled", FakeOwnerReader.SessionId, "Running"));
            await guard.EnsureLiveAsync(OwnerCheck.Launch, CancellationToken.None);
        }
        else
            scripted.End("owner-ended");
        guard.Reason.ShouldBe("owner-ended");
        guard.Settled.IsCancellationRequested.ShouldBeTrue();
        (await guard.EnsureLiveAsync(OwnerCheck.Launch, CancellationToken.None)).ShouldBeFalse();
    }
}
