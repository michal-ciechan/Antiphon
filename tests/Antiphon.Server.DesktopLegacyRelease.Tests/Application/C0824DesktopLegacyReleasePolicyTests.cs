using Antiphon.TestSupport;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0824 S4a test design, class LP: the desktop legacy release policy over real git, a real origin remote
/// and an isolated schema. Recipient evidence is the filesystem and git (directory, registration, local branch,
/// origin refs), never a DB flag alone, and every refusal case keeps one eligible control task that must retire.
/// <para>
/// Timeouts (R5, docs/test-performance-standards.md: budget near 2x measured p95; tracking card CARD-0824). S4a is a
/// desktop feature, so these cases run on Windows, where a git process costs about 115-140 ms under qualification load
/// against about 4 ms on server2 (Investigate 36b3dc05, docs/investigations/2026-11-04-s4a-windows-timeouts.md). The
/// rc/2026-11-05 Windows run 766e3df5 group 77 (the older cut file, more git processes per removal than master):
/// 620 rows, 611 passed, class median 0.9 s, p90 30 s; seven class-default cases failed at the old 45 s bound
/// (46.0-46.2 s), and the 180 s cases passed in 64-122 s (Failures_back_off backoff-doubles 122.4 s, Held_backlog
/// 98.6 s). So the class default is 90 s (the heaviest default case est. 33 s on master, 46+ s on the cut), the
/// tick-heavy cases are cut in work or given 240 s, and each budget below names its basis. Phases print as
/// C0824_V25 TRX lines (R4).
/// </para>
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Timeout(90_000)]
public sealed class C0824DesktopLegacyReleasePolicyTests
{
    private const string SystemIdentity = TaskWorktreeRetirementService.SystemCallerIdentity;
    private static readonly AgentTaskService.Caller Operator = new(null, null, "");

    [Test]
    [Arguments(AgentTaskSyncDebtState.Ready, "same", true)]
    [Arguments(AgentTaskSyncDebtState.Ready, "different", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "confirmed-null", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "confirmed-empty", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "source-null", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "both-null", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "both-empty", false)]
    [Arguments(AgentTaskSyncDebtState.Ready, "both-whitespace", false)]
    [Arguments(AgentTaskSyncDebtState.Pending, "same", false)]
    [Arguments(AgentTaskSyncDebtState.Held, "same", false)]
    [Arguments(AgentTaskSyncDebtState.Superseded, "different", true)]
    [Arguments(AgentTaskSyncDebtState.Superseded, "both-null", true)]
    [Arguments(AgentTaskSyncDebtState.Ready, "additional-held", false)]
    public async Task C1894_Only_confirmed_Ready_debt_is_paid(AgentTaskSyncDebtState state, string shape, bool paid)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync();
        var subject = await w.AddTaskAsync();
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(subject.Path);
        await using (var db = w.Db())
        {
            db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = subject.Id, Attempt = 1, SettlementEventId = Guid.NewGuid(),
                State = state,
                SourceSha = shape is "source-null" or "both-null" ? null
                    : shape == "both-empty" ? "" : shape == "both-whitespace" ? " " : new string('a', 40),
                ConfirmedSha = shape is "confirmed-null" or "both-null" ? null
                    : shape is "confirmed-empty" or "both-empty" ? ""
                    : shape == "both-whitespace" ? " " : new string(shape == "different" ? 'b' : 'a', 40),
                CreatedAt = w.Now, UpdatedAt = w.Now,
            });
            if (shape == "additional-held")
                db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
                {
                    Id = Guid.NewGuid(), TaskId = subject.Id, Attempt = 2, SettlementEventId = Guid.NewGuid(),
                    State = AgentTaskSyncDebtState.Held, CreatedAt = w.Now, UpdatedAt = w.Now,
                });
            await db.SaveChangesAsync();
        }
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        if (paid)
            await w.AssertRetiredAsync(subject, origin);
        else
        {
            var row = await w.RowAsync(tick.RunId, subject);
            row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
            row.ReasonCode.ShouldBe("sync_debt");
            await w.AssertIntactAsync(subject, before);
            w.AssertNoGit(subject);
        }
        tick.Retired.ShouldBe(paid ? 2 : 1);
    }

    /// <summary>V-6 (+ M-4 next-stage case): one tick files one system release and removes the tree.</summary>
    [Test]
    [Arguments(AgentTaskStatus.Succeeded, "pushed")]
    [Arguments(AgentTaskStatus.Failed, "base-only")]
    [Arguments(AgentTaskStatus.Canceled, "pushed")]
    [Arguments(AgentTaskStatus.Succeeded, "pushed-next-stage")]
    public async Task Eligible_terminal_task_gets_exactly_one_system_release(AgentTaskStatus status, string shape)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(t =>
        {
            t.Status = status;
            if (shape == "pushed-next-stage") t.NextStage = PipelineHandoffKind.Review;
        }, shape == "base-only" ? "base-only" : "pushed");
        var origin = await w.OriginRefsAsync();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(a, origin);
        var release = (await w.ReleasesAsync(a)).Single();
        release.CallerIdentity.ShouldBe(SystemIdentity);
        release.ReleaseReason.ShouldBe("CARD-0824 S4a terminal>=48h");
        release.DestinationFullRef.ShouldBe(shape == "base-only" ? "refs/heads/master" : a.FullRef);
        release.TargetFullRef.ShouldBe("refs/heads/master");
        if (shape == "pushed-next-stage")
            release.HandoffDispositionJson.ShouldContain("CARD-0824 S4a: terminal >= 48h; branch " + a.FullRef + " on origin at ");
        var attempts = await w.AttemptsAsync(a);
        attempts.Count.ShouldBe(1, "exactly one attempt");
        attempts[0].CommandIntentId.ShouldNotBeNull("the removal went through TryRetireAsync's command intent");

        await using (var db = w.Db())
        {
            var run = await db.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == tick.RunId);
            run.Scope.ShouldBe("desktop-legacy-release");
            run.Preview.ShouldBeFalse();
        }
        var row = await w.RowAsync(tick.RunId, a);
        row.Lane.ShouldBe("DesktopLegacyPolicy");
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Removed));
        row.RetirementId.ShouldBe(release.Id);
        row.Path.ShouldBe(a.Path);
        row.Branch.ShouldBe(a.Branch);
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var dto = await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>()
                .GetRunAsync(tick.RunId!.Value, 0, Operator, CancellationToken.None);
            dto.Rows.ShouldContain(c => c.TaskId == a.Id && c.Outcome == nameof(WorktreeResidueCandidateOutcome.Removed));
        }
        tick.Filed.ShouldBe(1);
        tick.Retired.ShouldBe(1);
    }

    /// <summary>
    /// V-7/G-11/G-12: CompletedAt at least 48 h old (exactly 48 h is eligible); a null CompletedAt is settling. CARD-0824
    /// S4a survivor PC-11: CompletedAt round-trips Postgres at microsecond precision, so the clock starts on a whole
    /// second and the "48h" case is exact; one microsecond inside the window is still settling.
    /// </summary>
    [Test]
    [Arguments("47h59m")]
    [Arguments("48h")]
    [Arguments("48h-minus-1us")]
    [Arguments("null")]
    public async Task Age_floor_is_48_hours(string age)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        w.Clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - w.Now.Ticks % TimeSpan.TicksPerSecond));
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(t =>
        {
            if (age == "null") t.CompletedAt = null;
            if (age == "48h-minus-1us") t.CompletedAt = w.Now.AddHours(-48).AddTicks(10);
        }, ageHours: age == "47h59m" ? 47 + 59 / 60.0 : 48);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        if (age == "48h")
        {
            await w.AssertRetiredAsync(a, origin);
            return;
        }
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe("settling");
        await w.AssertIntactAsync(a, before);
        w.AssertNoGit(a);
    }

    /// <summary>V-8/G-13: only a terminal task is released (Blocked is not terminal, §8).</summary>
    [Test]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    [Arguments(AgentTaskStatus.Blocked)]
    public async Task Non_terminal_task_is_never_released(AgentTaskStatus status)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(t => t.Status = status);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        (await w.RowAsync(tick.RunId, a)).ReasonCode.ShouldBe("live_owner");
        await w.AssertIntactAsync(a, before);
        w.AssertNoGit(a);
    }

    /// <summary>V-9/G-14..G-24: every server predicate keeps the tree, each with its one owner's reason.</summary>
    [Test]
    [Arguments("land-requested", "land_pending")]
    [Arguments("land-started", "land_pending")]
    [Arguments("land-request-pending", "land_pending")]
    [Arguments("landing-row", "recovery_debt")]
    [Arguments("sync-Pending", "sync_debt")]
    [Arguments("sync-Ready", "sync_debt")]
    [Arguments("sync-Held", "sync_debt")]
    [Arguments("path-shared", "path_shared")]
    [Arguments("live-session", "live_session")]
    [Arguments("child-open", "dependent_open")]
    [Arguments("startref-open", "dependent_open")]
    [Arguments("startref-queued", "dependent_open")]
    [Arguments("startref-queued-origin", "dependent_open")]
    [Arguments("startref-queued-heads", "dependent_open")]
    [Arguments("startref-queued-peeled", "dependent_open")]
    [Arguments("startref-queued-remotes", "dependent_open")]
    [Arguments("startref-queued-case", "dependent_open")]
    [Arguments("baseref-heads-peeled", "dependent_open")]
    [Arguments("basetask-queued", "dependent_open")]
    [Arguments("mutation", "mutation_excluded")]
    [Arguments("source-landing", "source_landing_excluded")]
    [Arguments("operator-release-active", "release_active_other")]
    public async Task Server_predicates_keep_the_tree(string predicate, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var sessionId = Guid.NewGuid();
        Guid? landingId = null;
        if (predicate == "source-landing")
        {
            // The FK needs a landing row; it belongs to a task with no tree (never a candidate).
            var owner = Guid.NewGuid();
            landingId = Guid.NewGuid();
            await using var db = w.Db();
            db.AgentTasks.Add(Bare(owner, w.Now));
            await db.SaveChangesAsync();
            db.AgentTaskLandings.Add(Landing(landingId.Value, owner, w.Now, active: false));
            await db.SaveChangesAsync();
        }
        if (predicate == "live-session")
        {
            await using var db = w.Db();
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
                Cwd = Path.Combine(w.Fixture.Root, "elsewhere"), Cols = 80, Rows = 24, CreatedAt = w.Now, StartedAt = w.Now, LastSeenAt = w.Now,
            });
            await db.SaveChangesAsync();
        }
        var a = await w.AddTaskAsync(t =>
        {
            switch (predicate)
            {
                case "land-requested": t.LandRequestedAt = w.Now; break;
                case "land-started": t.LandStartedAt = w.Now; break;
                case "live-session": t.AgentSessionId = sessionId; break;
                case "mutation": t.Role = AgentTaskRole.Mutation; break;
                case "source-landing": t.SourceLandingOperationId = landingId; break;
            }
        });
        await using (var db = w.Db())
        {
            switch (predicate)
            {
                case "land-request-pending":
                    db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
                    {
                        Id = Guid.NewGuid(), TaskId = a.Id, IsPending = true, State = LandRequestState.Queued,
                        ExpectedSourceSha = (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim(), RequestedAt = w.Now,
                    });
                    break;
                case "landing-row":
                    db.AgentTaskLandings.Add(Landing(Guid.NewGuid(), a.Id, w.Now, active: false));
                    break;
                case "sync-Pending" or "sync-Ready" or "sync-Held":
                    db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
                    {
                        Id = Guid.NewGuid(), TaskId = a.Id, Attempt = 1, SettlementEventId = Guid.NewGuid(),
                        State = Enum.Parse<AgentTaskSyncDebtState>(predicate["sync-".Length..]),
                        ReasonCode = "runner_sync_lease_busy", CreatedAt = w.Now, UpdatedAt = w.Now,
                    });
                    break;
                case "path-shared":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Working; t.WorktreePath = a.Path; }));
                    break;
                case "child-open":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Queued; t.ParentTaskId = a.Id; }));
                    break;
                case "startref-open":
                    // WorktreeBaseRef is the base a provisioned task was cut from (CARD-0508).
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Dispatched; t.WorktreeBaseRef = a.Branch; }));
                    break;
                case "startref-queued" or "startref-queued-origin" or "startref-queued-heads" or "startref-queued-peeled"
                    or "startref-queued-remotes" or "startref-queued-case":
                    // Review 1dcb8d90 D-1: a queued delegate --start-ref holds only WorktreeBaseRequestedRef until it is
                    // provisioned, and a branch-name start ref must still resolve locally then (CARD-0613). Review 4ed13efe
                    // A-3 (CARD-1701): every spelling git resolves to that branch names it; refs are case-insensitive in a
                    // Windows loose-ref store.
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t =>
                    {
                        t.Status = AgentTaskStatus.Queued;
                        t.WorktreeBaseRequestedRef = predicate switch
                        {
                            "startref-queued" => a.Branch,
                            "startref-queued-origin" => "origin/" + a.Branch,
                            "startref-queued-heads" => "heads/" + a.Branch,
                            "startref-queued-peeled" => a.Branch + "^{commit}",
                            "startref-queued-remotes" => "remotes/origin/" + a.Branch,
                            _ => a.Branch.ToUpperInvariant(),
                        };
                    }));
                    break;
                case "baseref-heads-peeled":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t =>
                    {
                        t.Status = AgentTaskStatus.Dispatched;
                        t.WorktreeBaseRef = "heads/" + a.Branch + "^0";
                    }));
                    break;
                case "basetask-queued":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t =>
                    {
                        t.Status = AgentTaskStatus.Queued;
                        t.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Task;
                        t.RequestedWorktreeBaseTaskId = a.Id;
                    }));
                    break;
            }
            await db.SaveChangesAsync();
        }
        if (predicate == "operator-release-active")
        {
            await using var scope = w.Host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == a.Id);
            await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().ReleaseAsync(a.Id,
                new ReleaseWorktreeRetirementRequest(task.ConcurrencyToken, (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim(),
                    null, true, "reviewed no further use"), Operator, CancellationToken.None);
        }
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        (await w.SnapshotAsync(a.Path)).ShouldBe(before, "the tree is byte-intact");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
        var releases = await w.ReleasesAsync(a);
        releases.ShouldNotContain(r => r.CallerIdentity == SystemIdentity, "no system release");
        if (predicate == "operator-release-active")
            releases.Single().State.ShouldBe(WorktreeRetirementState.Released, "the operator's release is left alone");
        else
            releases.ShouldBeEmpty();
        // The policy's own predicates hold before any git; the service-owned exclusions are reached by filing.
        if (predicate is not ("landing-row" or "mutation" or "source-landing" or "operator-release-active"))
            w.AssertNoGit(a);
        w.Fixture.Git.Trace.ShouldNotContain(x => x.Length > 0 && x[0] == "update-ref" && x.Contains(a.FullRef));
    }

    /// <summary>
    /// CARD-0824 S4a survivors PC-21e and X-13b (V-9/G-18/G-20/G-21): a dependent whose base is spelled
    /// <c>refs/heads/&lt;branch&gt;</c> (DelegationWorktreeService accepts that start ref), and a Running session linked
    /// to the task only through an event row (the task row names no session), each keep the tree before any git.
    /// </summary>
    [Test]
    [Arguments("startref-queued-refs-heads", "dependent_open")]
    [Arguments("startref-open-refs-heads", "dependent_open")]
    [Arguments("live-session-event-linked", "live_session")]
    public async Task Full_ref_dependents_and_event_linked_sessions_keep_the_tree(string predicate, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync();
        await using (var db = w.Db())
        {
            switch (predicate)
            {
                case "startref-queued-refs-heads":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Queued; t.WorktreeBaseRequestedRef = a.FullRef; }));
                    break;
                case "startref-open-refs-heads":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Dispatched; t.WorktreeBaseRef = a.FullRef; }));
                    break;
                default:
                    var sessionId = Guid.NewGuid();
                    db.AgentSessions.Add(new AgentSession
                    {
                        Id = sessionId, DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
                        Cwd = Path.Combine(w.Fixture.Root, "elsewhere"), Cols = 80, Rows = 24, CreatedAt = w.Now, StartedAt = w.Now, LastSeenAt = w.Now,
                    });
                    await db.SaveChangesAsync();
                    db.AgentTaskEvents.Add(new AgentTaskEvent
                    {
                        Id = Guid.NewGuid(), AgentTaskId = a.Id, AgentSessionId = sessionId, Type = AgentTaskEventType.Dispatched,
                        Detail = "c0824 event-linked session", At = w.Now,
                    });
                    break;
            }
            await db.SaveChangesAsync();
        }
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        await w.AssertIntactAsync(a, before);
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
        w.AssertNoGit(a);
    }

    /// <summary>V-10/G-25..G-28/G-32: a dirty or unpushed tree is never released; the Held row is the evidence.</summary>
    [Test]
    [Arguments("tracked-modified", "source_dirty")]
    [Arguments("untracked", "source_dirty")]
    [Arguments("staged", "source_dirty")]
    [Arguments("unpushed-commit", "unpushed")]
    [Arguments("origin-branch-deleted", "unpushed")]
    [Arguments("origin-unreachable", "remote_unverified")]
    public async Task Dirty_or_unpushed_tree_is_never_released(string shape, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(shape: shape == "unpushed-commit" ? "pushed-then-commit" : "pushed");
        switch (shape)
        {
            case "tracked-modified": await File.WriteAllTextAsync(Path.Combine(a.Path, a.Id8 + ".txt"), "changed\n"); break;
            case "untracked": await File.WriteAllTextAsync(Path.Combine(a.Path, "new.txt"), "new\n"); break;
            case "staged":
                await File.WriteAllTextAsync(Path.Combine(a.Path, "staged.txt"), "staged\n");
                await w.Fixture.RequiredAsync(a.Path, "add", "--", "staged.txt");
                break;
            case "origin-branch-deleted": await w.Fixture.RequiredAsync(w.Fixture.Repository, "push", "origin", "--delete", a.Branch); break;
            case "origin-unreachable":
                // Origin unreachable for this task only (the control shares the repository): its ls-remote fails.
                w.Fixture.Git.BeforeCommand = (_, args) => Task.FromResult<LandingGitResult?>(
                    args.Count > 0 && args[0] == "ls-remote" && args.Contains(a.FullRef)
                        ? new LandingGitResult(128, "", "fatal: 'origin' does not appear to be a git repository") : null);
                break;
        }
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        var head = (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        row.Branch.ShouldBe(a.Branch);
        row.Path.ShouldBe(a.Path);
        await w.AssertIntactAsync(a, before);
        (await w.BranchExistsAsync(a)).ShouldBeTrue("the local branch is kept");
        (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim().ShouldBe(head);
    }

    /// <summary>
    /// Debug 52410842 (the N-2b Windows red): git status exits 0 with an empty listing when it cannot open a
    /// directory (past MAX_PATH without core.longpaths, or unreadable) and only warns on stderr. The clean proof
    /// must not take that as clean: the tree is held and nothing is removed. The real Linux shape is an unreadable
    /// untracked directory; the Windows long-path shape is CP-25's N-2b, whose status this pins to core.longpaths.
    /// </summary>
    [Test]
    [Arguments("long-path-config")]
    public Task Status_that_cannot_read_the_whole_tree_holds_it(string shape) =>
        AssertStatusReadHoldsTree(shape);

    [Test]
    [NativeLinuxOnly("POSIX permissions; the Windows long-path shape is the native N-2b case")]
    public Task Status_that_cannot_read_a_posix_directory_holds_it() =>
        AssertStatusReadHoldsTree("unreadable-directory");

    private async Task AssertStatusReadHoldsTree(string shape)
    {
        if (shape == "unreadable-directory" && OperatingSystem.IsWindows())
            Skip.Test("POSIX permissions; the Windows long-path shape is the native N-2b case");
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync();
        var hidden = Path.Combine("src", "hidden");
        Directory.CreateDirectory(Path.Combine(a.Path, hidden));
        await File.WriteAllTextAsync(Path.Combine(a.Path, hidden, "unsaved.txt"), "unsaved\n");
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        var locked = new[] { Path.Combine(a.Path, hidden), Path.Combine(WorktreeSetAside.SetAsidePath(a.Path), hidden) };
        if (shape == "unreadable-directory")
            File.SetUnixFileMode(locked[0], UnixFileMode.None);

        DesktopLegacyReleasePolicyService.TickResult tick;
        try { tick = await w.TickAsync(); }
        finally
        {
            if (shape == "unreadable-directory" && !OperatingSystem.IsWindows())
                foreach (var dir in locked.Where(Directory.Exists))
                    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(shape == "unreadable-directory" ? "status_untrusted" : "source_dirty");
        await w.AssertIntactAsync(a, before);
        File.Exists(Path.Combine(a.Path, hidden, "unsaved.txt")).ShouldBeTrue("the untracked file is kept");
        (await w.BranchExistsAsync(a)).ShouldBeTrue("the local branch is kept");
        var status = w.Fixture.Git.Commands.Where(c => LandingGit.PathsEqual(c.Directory, a.Path)
            && DesktopLegacyWorld.Subcommand(c.Arguments) == "status").ToList();
        status.ShouldNotBeEmpty("the pre-check read the tree's status");
        status.ShouldAllBe(c => c.Arguments.Take(2).SequenceEqual(new[] { "-c", "core.longpaths=true" }),
            "git for Windows sees a path past MAX_PATH only with core.longpaths");
    }

    /// <summary>
    /// CARD-1714 item 2 (Debug 52410842, N-2): a tree with an entry the no-follow delete cannot open (past MAX_PATH
    /// on Windows) is HELD with nothing moved, never set aside, unregistered and then stuck Partial. The limit is
    /// lowered through the seam so Linux runs the real walk; the native case is CP-25's
    /// Long_path_ignored_tree_is_held_not_partial. The control, every path under the limit, retires as before.
    /// A name Win32 cannot open holds the tree the same way.
    /// </summary>
    [Test]
    [Arguments("worktree_path_too_long")]
    [Arguments("worktree_path_unsupported_name")]
    public async Task Path_past_the_delete_limit_holds_the_tree_not_partial(string reason)
    {
        const int limit = 400;
        await using var w = await DesktopLegacyWorld.CreateAsync(configure: s => s.AddSingleton(new WorktreePathLimit(limit)));
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync();
        // Ignored build output: status sees nothing, so only the length guard stands between it and the delete.
        var deep = Path.Combine(a.Path, "obj");
        var named = reason == "worktree_path_unsupported_name";
        while (!named && deep.Length < limit + 40) deep = Path.Combine(deep, "segment-" + new string('d', 40));
        Directory.CreateDirectory(deep);
        // Only the extended-length form names the file nul on Windows, so the snapshots are taken without the file.
        var file = (named && OperatingSystem.IsWindows() ? @"\\?\" : "") + Path.Combine(deep, named ? "nul" : "build.out");
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        await File.WriteAllTextAsync(file, "disposable\n");

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        (await File.ReadAllTextAsync(file)).ShouldBe("disposable\n");
        File.Delete(file);
        (await w.SnapshotAsync(a.Path)).ShouldBe(before, "the tree is byte-intact");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue("the registration is intact");
        (await w.BranchExistsAsync(a)).ShouldBeTrue("the local branch is kept");
        Directory.Exists(WorktreeSetAside.SetAsidePath(a.Path)).ShouldBeFalse("nothing was set aside");
        (await w.RetryCursorAsync(a))!.NotBefore.ShouldNotBeNull("the hold backs off");
        w.Fixture.Git.Trace.ShouldNotContain(x => x.Contains("--force"));
    }

    private static long CheckoutBytes(DesktopLegacyWorld.Handle task, params string[] extra)
    {
        string[] files = ["keep.txt", "fixture-owner.txt", ".gitignore", task.Id8 + ".txt", .. extra];
        var bytes = files.Sum(name => new FileInfo(Path.Combine(task.Path, name)).Length);
        bytes.ShouldBeGreaterThan(0L);
        return bytes;
    }

    private static async Task AssertMeasurementsAsync(DesktopLegacyWorld w, DesktopLegacyReleasePolicyService.TickResult tick,
        int retired, params (Guid TaskId, string? RunnerId, long Bytes)[] measured)
    {
        var log = (RecordingLogger<DesktopLegacyReleasePolicyService>)w.Host.Services
            .GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>();
        var summary = log.Entries.Single(e => Equals(e.State.GetValueOrDefault("RunId"), tick.RunId)).State;
        summary.Keys.ShouldContain("MeasuredRetirements");
        summary.Keys.ShouldContain("RemovedPayloadBytes");
        summary["MeasuredRetirements"].ShouldBe(measured.Length);
        summary["RemovedPayloadBytes"].ShouldBe(measured.Sum(m => m.Bytes));
        tick.Retired.ShouldBe(retired);
        summary["Retired"].ShouldBe(retired);
        await using var db = w.Db();
        (await db.WorktreeResidueRuns.SingleAsync(r => r.Id == tick.RunId)).Removed.ShouldBe(retired);
        var details = log.Entries.Where(e => Equals(e.State.GetValueOrDefault("ReleaseRunId"), tick.RunId))
            .Select(e => e.State).ToList();
        var rows = await w.RowsAsync(tick.RunId);
        foreach (var (task, runner, bytes) in measured)
        {
            var row = rows.Single(r => r.TaskId == task);
            row.Outcome.ShouldBe("Removed");
            row.RunnerId.ShouldBe(runner);
            var detail = details.Where(d => Equals(d.GetValueOrDefault("TaskId"), task)).ShouldHaveSingleItem();
            detail.Keys.ShouldNotContain("RunId");
            detail.Keys.ShouldContain("RunnerId");
            detail.Keys.ShouldContain("RemovedPayloadBytes");
            detail["RunnerId"].ShouldBe(runner);
            detail["RemovedPayloadBytes"].ShouldBe(bytes);
        }
        details.Count.ShouldBe(measured.Length);
    }

    /// <summary>V-11/G-33/G-34: ignored files go through the CARD-0665 gate (evidence retained, protected refused).</summary>
    [Test]
    [Arguments("evidence-allowlisted")]
    [Arguments("protected")]
    public async Task Ignored_content_goes_through_the_evidence_step(string shape)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(configure: DesktopDisk.Configure);
        const string runner = "fixture-runner";
        w.Retention.Value.Runners.Add(runner);
        var mirror = Directory.CreateDirectory(Path.Combine(w.Fixture.Root, "mirror")).FullName;
        var sentinel = Path.Combine(mirror, "sentinel");
        File.WriteAllText(sentinel, "remote copy");
        var control = await w.AddTaskAsync(t => { t.RunnerId = runner; t.RemoteWorktreePath = mirror; }, ageHours: 60);
        var a = await w.AddTaskAsync();
        var relative = shape == "protected" ? "bin-test/.claude/settings.local.json" : ".antiphon/task-" + a.Id8 + ".md";
        var classifier = w.Host.Services.GetRequiredService<WorktreeIgnoredContentClassifier>();
        var verdict = classifier.Classify([relative, "bin-test/a.dll", "obj/a.tmp"]);
        verdict.Disposable.ToArray().ShouldBe(["bin-test/a.dll", "obj/a.tmp"]);
        foreach (var output in verdict.Disposable)
        {
            var path = Path.Combine(a.Path, output);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [42]);
        }
        if (shape == "protected") verdict.Protected.ShouldContain(relative);
        else verdict.Evidence.ShouldContain(relative, "the path is in Evidence, not Disposable");
        var file = Path.Combine(a.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var bytes = Encoding.UTF8.GetBytes("c0824 evidence " + a.Id8 + "\n");
        await File.WriteAllBytesAsync(file, bytes);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        var controlBytes = CheckoutBytes(control);
        var subjectBytes = CheckoutBytes(a, relative, "bin-test/a.dll", "obj/a.tmp");

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        (await w.ReleasesAsync(control)).Single().CallerIdentity.ShouldBe(SystemIdentity);
        (await w.RowAsync(tick.RunId, control)).ReasonCode.ShouldBe("runner_mirror_owned_by_retention");
        (await OwnerAsync(w, control)).RemoteWorktreePath.ShouldBe(mirror);
        File.ReadAllText(sentinel).ShouldBe("remote copy");
        var row = await w.RowAsync(tick.RunId, a);
        if (shape == "evidence-allowlisted")
        {
            row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Removed));
            await w.AssertRetiredAsync(a, origin);
            var copies = Directory.Exists(w.RetainedRoot)
                ? Directory.GetFiles(w.RetainedRoot, "*", SearchOption.AllDirectories) : [];
            var retained = copies.Where(p => Path.GetFileName(p) == Path.GetFileName(file)
                && p.Contains(a.Id.ToString("N"), StringComparison.Ordinal)).ToList();
            retained.Count.ShouldBe(1, "the evidence was retained before the tree was deleted");
            (await File.ReadAllBytesAsync(retained[0])).ShouldBe(bytes);
            copies.ShouldNotContain(p => Path.GetFileName(p) == "a.dll" || Path.GetFileName(p) == "a.tmp");
            (await w.ReleasesAsync(a)).Single().CallerIdentity.ShouldBe(SystemIdentity);
            await AssertMeasurementsAsync(w, tick, 2, (control.Id, runner, controlBytes), (a.Id, null, subjectBytes));
            return;
        }
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
        row.ReasonCode.ShouldBe("ignored_content_preserved");
        (await w.SnapshotAsync(a.Path)).ShouldBe(before);
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
        (await File.ReadAllBytesAsync(file)).ShouldBe(bytes);
        var release = (await w.ReleasesAsync(a)).Single();
        release.Active.ShouldBeTrue();
        var retry = await w.RetryCursorAsync(a);
        retry!.NotBefore.ShouldNotBeNull("the backoff cursor is stamped");
        retry.NotBefore.Value.ShouldBeGreaterThan(w.Now);
        await AssertMeasurementsAsync(w, tick, 1, (control.Id, runner, controlBytes));
    }

    /// <summary>V-12/G-29..G-31: the guarded removal re-proves every fact after the policy filed.</summary>
    [Test]
    [Arguments("dirty-after-filing", "source_dirty")]
    [Arguments("commit-after-filing", "source_changed")]
    [Arguments("origin-rewound-after-filing", "remote_no_longer_contains_source")]
    public async Task Removal_re_proves_every_fact_after_filing(string change, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 60);
        var control = await w.AddTaskAsync(ageHours: 50);
        var origin = await w.OriginRefsAsync();
        var fired = false;
        w.Host.RetirementCut.Cut = "release-after";
        w.Host.RetirementCut.Pause = async () =>
        {
            if (fired) return;
            fired = true;
            w.Host.RetirementCut.Cut = null;
            switch (change)
            {
                case "dirty-after-filing": await File.WriteAllTextAsync(Path.Combine(a.Path, "late.txt"), "late\n"); break;
                case "commit-after-filing": await w.CommitAsync(a, "late.txt"); break;
                case "origin-rewound-after-filing":
                    await w.Fixture.RequiredAsync(w.Fixture.Repository, "push", "--force", "origin", "master:" + a.FullRef);
                    origin = await w.OriginRefsAsync();
                    break;
            }
        };

        var tick = await w.TickAsync();

        fired.ShouldBeTrue("the cut fired on the refused task's release save");
        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
        row.ReasonCode.ShouldBe(reason);
        Directory.Exists(a.Path).ShouldBeTrue("the directory is present");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue("the registration is present");
        (await w.BranchExistsAsync(a)).ShouldBeTrue("the branch is present");
        var release = (await w.ReleasesAsync(a)).Single();
        release.Active.ShouldBeTrue();
        release.CallerIdentity.ShouldBe(SystemIdentity);
        var attempt = (await w.AttemptsAsync(a)).Single();
        attempt.CommandIntentId.ShouldNotBeNull();
        attempt.DirectoryRemoved.ShouldNotBe(true);
        (await w.RetryCursorAsync(a))!.NotBefore.ShouldNotBeNull("the cursor is stamped");

        if (change != "dirty-after-filing") return;
        // T-D-4: the attempt removed nothing, so the next due tick reopens it once the tree is clean again.
        File.Delete(Path.Combine(a.Path, "late.txt"));
        w.Clock.Advance(TimeSpan.FromMinutes(61));
        await w.TickAsync();
        await w.AssertRetiredAsync(a, origin);
        (await w.AttemptsAsync(a)).Count.ShouldBe(2);
    }

    /// <summary>V-13/G-46/G-47 (T-D-6): a retention-owned runner's mirror is never touched; the desktop half retires.</summary>
    [Test]
    [Arguments("listed")]
    [Arguments("unlisted")]
    [Arguments("runner-unreachable")]
    public async Task Retention_owned_runner_mirror_is_never_touched(string runner)
    {
        PhoneHomeTestHost? host = null;
        await using var w = await DesktopLegacyWorld.CreateAsync(configure: services =>
            services.AddSingleton(sp => new RemoteWorkspaceService(host!.Directory, sp.GetRequiredService<ILandingGit>(),
                NullLogger<RemoteWorkspaceService>.Instance)));
        host = await PhoneHomeTestHost.StartAsync(w.Clock, w.Host.Schema.ConnectionString);
        try
        {
            var peer = await host.ConnectPeerAsync();
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            peer.Reply = frame => frame.Operation == PhoneHomeOperation.WorkspaceRemove
                ? new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                    JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceRemoveResponse(true, null), PhoneHomeFraming.Json))
                : null;
            if (runner == "listed") w.Retention.Value.Runners.Add(host.AllowedRunnerId);
            var mirror = "/work/worktrees/task-" + Guid.NewGuid().ToString("N")[..8];
            var a = await w.AddTaskAsync(t => { t.RunnerId = host.AllowedRunnerId; t.RemoteWorktreePath = mirror; });
            var origin = await w.OriginRefsAsync();
            if (runner == "runner-unreachable") await peer.DisposeAsync();

            var tick = await w.TickAsync();

            await w.AssertRetiredAsync(a, origin);
            await using var db = w.Db();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == a.Id);
            var row = await w.RowAsync(tick.RunId, a);
            switch (runner)
            {
                case "listed":
                    peer.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(0, "a retention-owned mirror is never touched");
                    task.RemoteWorktreePath.ShouldBe(mirror);
                    row.ReasonCode.ShouldBe("runner_mirror_owned_by_retention");
                    break;
                case "unlisted":
                    peer.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(1);
                    peer.Incoming.Single(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == PhoneHomeOperation.WorkspaceRemove)
                        .Payload!.Value.Deserialize<PhoneHomeWorkspaceRemoveRequest>(PhoneHomeFraming.Json)!.Path.ShouldBe(mirror);
                    task.RemoteWorktreePath.ShouldBeNull();
                    row.ReasonCode.ShouldBe("removed");
                    break;
                default:
                    task.RemoteWorktreeResidue.ShouldBe(mirror);
                    break;
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>V-14/G-35/G-42/G-44/G-45: only an ordinary card-task leaf of this task is a candidate.</summary>
    [Test]
    [Arguments("ws-01", "slot_managed")]
    [Arguments("ws-01-d2", "slot_managed")]
    [Arguments("card-task-other", "leaf_mismatch")]
    [Arguments("card-task-rc-suffix", "leaf_mismatch")]
    [Arguments("canonical-checkout", "leaf_mismatch")]
    [Arguments("canonical-checkout-named", "main_worktree")]
    [Arguments("master-branch", "outside_scope")]
    [Arguments("rc-branch", "outside_scope")]
    [Arguments("rc-candidate-dir", "outside_root")]
    [Arguments("nested-under-root", "outside_root")]
    [Arguments("outside-root-normalized", "outside_root")]
    public async Task Only_ordinary_card_task_leaves_are_candidates(string shape, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var id = Guid.NewGuid();
        var id8 = id.ToString("N")[..8];
        DesktopLegacyWorld.Handle a;
        switch (shape)
        {
            case "ws-01" or "ws-01-d2" or "card-task-other" or "card-task-rc-suffix":
                var leaf = shape switch
                {
                    "card-task-other" => "card-task-" + Guid.NewGuid().ToString("N")[..8],
                    "card-task-rc-suffix" => "card-task-" + id8 + "-rc",
                    _ => shape,
                };
                a = await w.AddTaskAsync(id: id, path: Path.Combine(w.Root, leaf));
                break;
            case "canonical-checkout":
                a = await w.AddTaskAsync(id: id, shape: "none", path: w.Fixture.Repository);
                break;
            case "canonical-checkout-named":
                var clone = Path.Combine(w.Root, "card-task-" + id8);
                await w.Fixture.RequiredAsync(w.Fixture.Root, "clone", "--no-hardlinks", "--", w.Fixture.Remote, clone);
                a = await w.AddTaskAsync(id: id, shape: "none", path: clone);
                break;
            case "master-branch":
                a = await w.AddTaskAsync(t => t.WorktreeBranch = "master", id: id, shape: "base-only");
                break;
            case "rc-branch":
                await w.Fixture.RequiredAsync(w.Fixture.Repository, "branch", "rc/2026-11-04", "master");
                a = await w.AddTaskAsync(t => t.WorktreeBranch = "rc/2026-11-04", id: id, shape: "base-only");
                break;
            case "nested-under-root":
                // CARD-0824 S4a survivor X-11: normalized, absolute, the right leaf, but not a direct child of the root.
                a = await w.AddTaskAsync(id: id, path: Path.Combine(w.Root, "nested", "card-task-" + id8));
                break;
            case "outside-root-normalized":
                a = await w.AddTaskAsync(id: id, path: Path.Combine(w.Fixture.Root, "elsewhere", "card-task-" + id8));
                break;
            default:
                a = await w.AddTaskAsync(id: id, shape: "none",
                    path: w.Root + "/../releases/candidates/rc-2026-11-04-" + new string('a', 12));
                break;
        }
        var origin = await w.OriginRefsAsync();
        var before = shape == "canonical-checkout" ? "" : await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        (await w.ReleasesAsync(a)).ShouldBeEmpty();
        if (shape != "canonical-checkout")
            (await w.SnapshotAsync(a.Path)).ShouldBe(before, "any directory involved is intact");
        Directory.Exists(w.Fixture.Repository).ShouldBeTrue();
        if (shape is not ("canonical-checkout" or "canonical-checkout-named" or "master-branch" or "rc-branch"))
            w.AssertNoGit(a);
        w.Fixture.Git.Trace.ShouldNotContain(x => x.Length > 1 && x[0] == "worktree" && x[1] == "remove"
            && x.Any(p => p.Contains(a.Path, StringComparison.Ordinal)));
        w.Fixture.Git.Trace.ShouldNotContain(x => x.Length > 0 && x[0] == "update-ref" && x.Contains("-d") && x.Contains(a.FullRef));
    }

    /// <summary>V-15/G-43: a leased runner slot keeps the task's desktop half; a released one does not.</summary>
    [Test]
    [Arguments("leased")]
    [Arguments("released")]
    public async Task Leased_runner_slot_keeps_the_desktop_half(string slot)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(t =>
        {
            t.RemoteWorkspaceSlotId = "ws-03";
            t.RemoteWorkspaceSlotGeneration = 1;
            t.RemoteWorkspaceSlotReleasedAt = slot == "released" ? w.Now.AddHours(-40) : null;
        });
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        if (slot == "released")
        {
            await w.AssertRetiredAsync(a, origin);
            return;
        }
        (await w.RowAsync(tick.RunId, a)).ReasonCode.ShouldBe("slot_leased");
        await w.AssertIntactAsync(a, before);
        w.AssertNoGit(a);
    }

    /// <summary>V-16/G-38..G-41: `..`, relative and link escapes are refused; the outside target is never touched.</summary>
    [Test]
    [Arguments("dotdot", "outside_root")]
    [Arguments("relative", "outside_root")]
    [Arguments("symlink-leaf", "reparse_point")]
    [Arguments("symlink-ancestor", "outside_root")]
    [Arguments("symlink-inside-tree", "ignored_reparse_point")]
    [Arguments("symlink-leaf-after-filing", "worktree_confinement_changed")]
    public async Task Path_escapes_are_refused(string escape, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var id = Guid.NewGuid();
        var id8 = id.ToString("N")[..8];
        // The escape target: a real worktree outside the root, holding a marker file.
        var outsideParent = Path.Combine(w.Fixture.Root, "outside");
        var target = escape == "dotdot" ? Path.Combine(w.Fixture.Root, "card-task-" + id8) : Path.Combine(outsideParent, "card-task-" + id8);
        await w.Fixture.RequiredAsync(w.Fixture.Repository, "worktree", "add", "-b", "outside/" + id8, target, "master");
        await File.WriteAllTextAsync(Path.Combine(target, "marker.txt"), "outside\n");
        var targetBefore = await w.SnapshotAsync(target);
        DesktopLegacyWorld.Handle a;
        var leafPath = Path.Combine(w.Root, "card-task-" + id8);
        switch (escape)
        {
            case "dotdot":
                a = await w.AddTaskAsync(id: id, shape: "none", path: w.Root + "/x/../../card-task-" + id8);
                break;
            case "relative":
                a = await w.AddTaskAsync(id: id, shape: "none", path: "trees/card-task-" + id8);
                break;
            case "symlink-leaf":
                Directory.CreateSymbolicLink(leafPath, target);
                a = await w.AddTaskAsync(id: id, shape: "none", path: leafPath);
                break;
            case "symlink-ancestor":
                Directory.CreateSymbolicLink(Path.Combine(w.Root, "link"), outsideParent);
                a = await w.AddTaskAsync(id: id, shape: "none", path: Path.Combine(w.Root, "link", "card-task-" + id8));
                break;
            case "symlink-inside-tree":
                a = await w.AddTaskAsync(id: id);
                Directory.CreateDirectory(Path.Combine(a.Path, "obj"));
                Directory.CreateSymbolicLink(Path.Combine(a.Path, "obj", "link"), target);
                break;
            default:
                // Older than the control, so the cut fires on this task's release save.
                a = await w.AddTaskAsync(id: id, ageHours: 70);
                break;
        }
        var swapped = false;
        if (escape == "symlink-leaf-after-filing")
        {
            w.Host.RetirementCut.Cut = "release-after";
            w.Host.RetirementCut.Pause = () =>
            {
                if (swapped) return Task.CompletedTask;
                swapped = true;
                w.Host.RetirementCut.Cut = null;
                Directory.Move(a.Path, Path.Combine(w.Fixture.Root, "moved-" + id8));
                Directory.CreateSymbolicLink(a.Path, target);
                return Task.CompletedTask;
            };
        }
        var origin = await w.OriginRefsAsync();
        var registrationBefore = await w.RegisteredAsync(target);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.ReasonCode.ShouldBe(reason);
        (await w.SnapshotAsync(target)).ShouldBe(targetBefore, "the outside target is byte-intact");
        (await w.RegisteredAsync(target)).ShouldBe(registrationBefore);
        if (escape is "symlink-inside-tree" or "symlink-leaf-after-filing")
        {
            row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
            if (escape == "symlink-leaf-after-filing") swapped.ShouldBeTrue();
            return;
        }
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        (await w.ReleasesAsync(a)).ShouldBeEmpty("no release");
    }

    /// <summary>V-17/G-37: a control character in the leaf or branch is refused before any pattern (built with escapes).</summary>
    [Test]
    [Arguments("leaf", "\n")]
    [Arguments("leaf", "\r")]
    [Arguments("leaf", "\u2028")]
    [Arguments("leaf", "\t")]
    [Arguments("leaf", "\u0085")]
    [Arguments("branch", "\n")]
    public async Task Control_character_names_are_refused(string where, string suffix)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var id = Guid.NewGuid();
        var id8 = id.ToString("N")[..8];
        var a = await w.AddTaskAsync(id: id, shape: "none",
            path: Path.Combine(w.Root, "card-task-" + id8 + (where == "leaf" ? suffix : "")),
            branch: "feat/card-task-" + id8 + (where == "branch" ? suffix : ""));
        var origin = await w.OriginRefsAsync();
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe("name_control_character");
        (await w.ReleasesAsync(a)).ShouldBeEmpty();
        w.AssertNoGit(a);
    }

    /// <summary>V-18/G-2/G-3: the kill switch and Execute are re-read before each row of a running tick.</summary>
    [Test]
    [Arguments("enabled")]
    [Arguments("execute")]
    public async Task Switch_off_stops_the_tick_at_the_next_row(string setting)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var tasks = new List<DesktopLegacyWorld.Handle>();
        for (var i = 0; i < 5; i++) tasks.Add(await w.AddTaskAsync(ageHours: 60 - i));
        var origin = await w.OriginRefsAsync();
        var snapshots = new Dictionary<Guid, string>();
        foreach (var t in tasks) snapshots[t.Id] = await w.SnapshotAsync(t.Path);
        var flipped = false;

        var tick = await w.TickAsync(onRow: _ =>
        {
            if (flipped) return;
            flipped = true;
            var current = w.Settings.Value;
            w.Settings.Value = new WorktreeLegacyReleaseSettings
            {
                Enabled = setting != "enabled", Execute = setting != "execute", PauseBetweenSeconds = 0,
                MinTerminalHours = current.MinTerminalHours, MaxReleasesPerTick = current.MaxReleasesPerTick,
            };
        });

        var expected = setting == "enabled" ? "tick_stopped_disabled" : "tick_stopped_execute_off";
        await w.AssertRetiredAsync(tasks[0], origin);
        foreach (var t in tasks.Skip(1)) await w.AssertIntactAsync(t, snapshots[t.Id]);
        var rows = await w.RowsAsync(tick.RunId);
        rows.Count(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Removed)).ShouldBe(1, "exactly 1 retired");
        rows.Count(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Deferred)).ShouldBe(1);
        rows.Single(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Deferred)).ReasonCode.ShouldBe(expected);
        tick.Stopped.ShouldBe(expected);
    }

    /// <summary>V-19/G-1: disabled at tick start writes no run, files nothing and runs zero git.</summary>
    [Test]
    public async Task Disabled_at_start_does_nothing()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.Enabled = false);
        var a = await w.AddTaskAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        tick.RunId.ShouldBeNull();
        tick.Stopped.ShouldBe("disabled");
        await using (var db = w.Db())
        {
            (await db.WorktreeResidueRuns.CountAsync()).ShouldBe(0, "no run row");
            (await db.WorktreeResidueRunCandidates.CountAsync()).ShouldBe(0);
        }
        await w.AssertIntactAsync(a, before);
        w.Fixture.Git.Trace.ShouldBeEmpty("zero git commands");
    }

    /// <summary>
    /// V-20/G-7/G-8/G-10: the count cap (oldest first) and the time budget bound a tick. The count case runs cap
    /// <see cref="TickCap"/> over <see cref="TickCountTrees"/> trees, not the default 25 over 30: the bound (oldest
    /// first, the cap binds, the trees over it cost no git, the next tick retires them) holds for any cap smaller than
    /// the trees, and 30 trees took about 2536 git processes (15.9 s on server2, est. 355 s on Windows; the cut run
    /// 766e3df5 timed it out at 181 s). Five trees are about 470 processes, est. 66 s on Windows, so 180 s keeps 2x.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    [Arguments("count")]
    [Arguments("time")]
    public async Task Tick_is_bounded(string bound)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s =>
        {
            s.MaxTickMinutes = 20;
            if (bound == "count") s.MaxReleasesPerTick = TickCap;
        });
        var count = bound == "count" ? TickCountTrees : 4;
        var tasks = new List<DesktopLegacyWorld.Handle>();
        // Distinct CompletedAt; added newest first so the insert order is not the age order.
        for (var i = 0; i < count; i++) tasks.Add(await w.AddTaskAsync(ageHours: 49 + i));
        var oldest = tasks.OrderByDescending(t => tasks.IndexOf(t)).ToList();
        var origin = await w.OriginRefsAsync();

        if (bound == "time")
        {
            var tick = await w.TickAsync(onRow: _ => w.Clock.Advance(TimeSpan.FromMinutes(11)));
            var rows = await w.RowsAsync(tick.RunId);
            rows.Count(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Removed)).ShouldBe(2);
            rows.Single(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Deferred)).ReasonCode.ShouldBe("tick_budget_exhausted");
            tick.Stopped.ShouldBe("tick_budget_exhausted");
            return;
        }

        w.ClearTrace();
        var first = await w.TickAsync();
        foreach (var t in oldest.Take(TickCap)) await w.AssertRetiredAsync(t, origin);
        foreach (var t in oldest.Skip(TickCap))
        {
            (await w.ReleasesAsync(t)).ShouldBeEmpty($"the {TickCountTrees - TickCap} newest are untouched");
            Directory.Exists(t.Path).ShouldBeTrue();
            w.AssertNoGit(t);
        }
        first.Retired.ShouldBe(TickCap);
        var second = await w.TickAsync();
        second.Retired.ShouldBe(TickCountTrees - TickCap);
        foreach (var t in oldest.Skip(TickCap)) await w.AssertRetiredAsync(t, origin);
    }

    /// <summary>V-20 count case: the cap and the trees it is tested against (two over the cap).</summary>
    private const int TickCap = 3;
    private const int TickCountTrees = 5;

    /// <summary>V-21/G-4..G-6 (+ M-8): the preview and a dry-run tick file nothing and run only read-only git.</summary>
    [Test]
    [Arguments("preview")]
    [Arguments("execute-false")]
    public async Task Preview_and_dry_run_write_nothing(string mode)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.Execute = mode != "execute-false");
        var eligible = new List<DesktopLegacyWorld.Handle>();
        for (var i = 0; i < 3; i++) eligible.Add(await w.AddTaskAsync(ageHours: 60 - i));
        var dirty = await w.AddTaskAsync(ageHours: 50);
        await File.WriteAllTextAsync(Path.Combine(dirty.Path, "dirty.txt"), "dirty\n");
        var slot = await w.AddTaskAsync(path: Path.Combine(w.Root, "ws-01"), ageHours: 50);
        var all = eligible.Append(dirty).Append(slot).ToList();
        var snapshots = new Dictionary<Guid, string>();
        foreach (var t in all) snapshots[t.Id] = await w.SnapshotAsync(t.Path);

        foreach (var enabled in mode == "preview" ? new[] { true, false } : [true])
        {
            w.Settings.Value.Enabled = enabled;
            w.ClearTrace();
            var tick = await w.TickAsync(preview: mode == "preview");

            await using (var db = w.Db())
            {
                (await db.TaskWorktreeRetirements.CountAsync()).ShouldBe(0, "zero release rows");
                (await db.TaskWorktreeRetirementAttempts.CountAsync()).ShouldBe(0, "zero attempt rows");
                (await db.WorktreeResidueRuns.AsNoTracking().SingleAsync(r => r.Id == tick.RunId)).Preview.ShouldBe(mode == "preview");
            }
            foreach (var t in all) (await w.SnapshotAsync(t.Path)).ShouldBe(snapshots[t.Id]);
            string[] allowed = ["status", "rev-parse", "show-ref", "ls-remote", "merge-base"];
            foreach (var command in w.Fixture.Git.Trace)
                (allowed.Contains(DesktopLegacyWorld.Subcommand(command) ?? "") || (command.Length > 1 && command[0] == "worktree" && command[1] == "list"))
                    .ShouldBeTrue("only read-only git: " + string.Join(' ', command));
            var rows = await w.RowsAsync(tick.RunId);
            rows.Where(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Preview)).Select(r => r.TaskId)
                .ShouldBe(eligible.Select(t => (Guid?)t.Id), ignoreOrder: true);
            rows.ShouldAllBe(r => r.Outcome != nameof(WorktreeResidueCandidateOutcome.Preview) || r.ReasonCode == "would_release");
            rows.Single(r => r.TaskId == dirty.Id).ReasonCode.ShouldBe("source_dirty");
            rows.Single(r => r.TaskId == slot.Id).ReasonCode.ShouldBe("slot_managed");
        }
    }

    /// <summary>V-22/G-49: a replayed, concurrent or swept tick files one release, one attempt, one command.</summary>
    [Test]
    [Arguments("sequential")]
    [Arguments("concurrent")]
    [Arguments("residue-sweep-first")]
    public async Task Double_run_is_idempotent(string mode)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 60);
        var b = await w.AddTaskAsync(ageHours: 55);
        var origin = await w.OriginRefsAsync();
        var runs = new List<Guid?>();
        switch (mode)
        {
            case "sequential":
                runs.Add((await w.TickAsync()).RunId);
                runs.Add((await w.TickAsync()).RunId);
                break;
            case "concurrent":
                var both = await OverlapTicksAsync(w, a, duringScan: false);
                runs.AddRange(both.Select(t => t.RunId));
                // Both saw A before it was filed. The first reused the second's release under contention.
                (await w.RowAsync(both[0].RunId, a)).ReasonCode.ShouldBe("repository_lease_required");
                (await w.RowAsync(both[1].RunId, a)).ReasonCode.ShouldBe("removed");
                break;
            default:
                var swept = false;
                w.Host.RetirementCut.Cut = "release-after";
                w.Host.RetirementCut.Pause = async () =>
                {
                    if (swept) return;
                    swept = true;
                    w.Host.RetirementCut.Cut = null;
                    await using var scope = w.Host.Services.CreateAsyncScope();
                    var sweepDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var sweep = new WorktreeResidueSweepService(
                        new WorktreeResidueSweepStore(sweepDb), new EfUnitOfWork(sweepDb),
                        scope.ServiceProvider.GetRequiredService<IWorktreeManager>(),
                        Options.Create(new WorktreeResidueSettings { Execute = true, MinSettledMinutes = 0, MaxActionsPerRun = 25 }),
                        Options.Create(new GitSettings { WorktreeBasePath = w.Root }),
                        w.Clock, NullLogger<WorktreeResidueSweepService>.Instance,
                        scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>());
                    await sweep.RunAsync(CancellationToken.None);
                };
                runs.Add((await w.TickAsync()).RunId);
                swept.ShouldBeTrue();
                break;
        }

        foreach (var t in new[] { a, b })
        {
            await w.AssertRetiredAsync(t, origin);
            var attempts = await w.AttemptsAsync(t);
            attempts.Count.ShouldBe(1, "one attempt per task");
            attempts.Count(x => x.CommandIntentId is not null).ShouldBe(1, "one command intent");
        }
        foreach (var run in runs)
            (await w.RowsAsync(run)).ShouldNotContain(r => r.ReasonCode == "release_conflict" || r.ReasonCode == "cleanup_command_slot_spent");
    }

    [Test]
    public async Task Concurrent_ticks_that_both_defer_the_same_tree_retire_it_on_the_next_tick()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 60);
        var b = await w.AddTaskAsync(ageHours: 55);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);

        var both = await OverlapTicksAsync(w, a, duringScan: true);

        // The second tick respects A's active command. The first cannot reacquire while B owns the lease.
        var release = (await w.ReleasesAsync(a)).Single();
        foreach (var tick in both)
        {
            var row = await w.RowAsync(tick.RunId, a);
            (row.Outcome, row.ReasonCode, row.RetirementId).ShouldBe(("Deferred", "repository_lease_required", release.Id));
        }
        (await w.SnapshotAsync(a.Path)).ShouldBe(before);
        (await w.RetryCursorAsync(a)).ShouldBeNull();
        var yielded = (await w.AttemptsAsync(a)).Single();
        yielded.CommandIntentId.ShouldNotBeNull();
        yielded.Residue.ShouldBe("retirement_yielded_to_waiter");
        await w.AssertRetiredAsync(b, origin);

        // A yielded before moving anything. The next tick opens one fresh attempt on the same release.
        var next = await w.TickAsync();
        var removed = await w.RowAsync(next.RunId, a);
        (removed.ReasonCode, removed.RetirementId).ShouldBe(("removed", release.Id));
        await w.AssertRetiredAsync(a, origin);
        var attempts = await w.AttemptsAsync(a);
        attempts.Count.ShouldBe(2);
        attempts[0].Id.ShouldBe(yielded.Id);
        attempts[1].CommandIntentId.ShouldNotBeNull();
        attempts[1].CommandIntentId.ShouldNotBe(yielded.CommandIntentId);
        (await w.AttemptsAsync(b)).ShouldHaveSingleItem();
    }

    private static async Task<DesktopLegacyReleasePolicyService.TickResult[]> OverlapTicksAsync(
        DesktopLegacyWorld w, DesktopLegacyWorld.Handle a, bool duringScan)
    {
        await using var scope = w.Host.Services.CreateAsyncScope();
        var firstPolicy = scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyService>();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task PauseAsync()
        {
            paused.SetResult();
            return resume.Task;
        }
        if (duringScan)
        {
            var previous = w.Fixture.Git.AfterCommand;
            w.Fixture.Git.AfterCommand = async (directory, args, result) =>
            {
                if (previous is not null) await previous(directory, args, result);
                if (!LandingGit.PathsEqual(directory, a.Path) || !args.Contains("--stage")) return;
                // The eligibility check also lists the index, before the command exists.
                if ((await w.ReleasesAsync(a)).SingleOrDefault()?.CommandIntentId is null) return;
                w.Fixture.Git.AfterCommand = previous;
                await PauseAsync();
            };
        }
        else
            firstPolicy.DesktopBoundaryAsync = (stage, id, _) =>
                stage == "before:legacy-action" && id == a.Id ? PauseAsync() : Task.CompletedTask;

        var first = firstPolicy.RunTickAsync(default);
        await Task.WhenAny(first, paused.Task);
        if (first.IsCompleted) await first;
        paused.Task.IsCompleted.ShouldBeTrue("the first tick reached A");

        // Keep the second tick's lease (A when filing, B during A's scan) until the first tick finishes.
        w.Host.RetirementCut.Cut = "intent-after";
        w.Host.RetirementCut.Pause = () =>
        {
            w.Host.RetirementCut.Pause = null;
            resume.SetResult();
            return first;
        };
        var second = w.TickAsync();
        await Task.WhenAny(second, resume.Task);
        var missedCut = resume.TrySetResult(); // Always release and join the first tick if the second failed early.
        var both = await Task.WhenAll(first, second);
        missedCut.ShouldBeFalse("the second tick reached command intent under the lease");
        return both;
    }

    /// <summary>
    /// CARD-2782. Both ticks read the row cursor as absent, and neither inserts until both have. The second insert
    /// keeps that stored row, including the outcome written after the insert.
    /// </summary>
    [Test]
    public async Task Concurrent_absent_cursor_reads_keep_the_stored_row()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var task = await w.AddTaskAsync(ageHours: 1, shape: "none");
        var key = DesktopLegacyReleasePolicyService.RowCursorKey(task.Id);
        var arrived = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, CancellationToken, Task> beforeInsert = async (candidateKey, ct) =>
        {
            candidateKey.ShouldBe(key);
            if (Interlocked.Increment(ref arrived) == 2)
                release.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        };

        var both = await Task.WhenAll(
            Task.Run(() => w.TickAsync(beforeAbsentCursorInsert: beforeInsert)),
            Task.Run(() => w.TickAsync(beforeAbsentCursorInsert: beforeInsert)));

        arrived.ShouldBe(2, "both ticks read the cursor as absent before either inserted it");
        foreach (var run in both)
        {
            var row = await w.RowAsync(run.RunId, task);
            row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
            row.ReasonCode.ShouldBe("settling");
        }
        await using var db = w.Db();
        var cursor = await db.WorktreeResidueCandidateCursors.AsNoTracking().SingleAsync(c => c.CandidateKey == key);
        cursor.LastOutcomeKey.ShouldBe(DesktopLegacyReleasePolicyService.Lane + "|Held|settling");
        // timestamptz keeps microseconds; the fake clock is finer.
        cursor.LastEvaluatedAt.ShouldBe(new DateTime(w.Now.Ticks - w.Now.Ticks % 10, w.Now.Kind));
    }

    /// <summary>V-23/G-50/G-51/G-53: a crash at each handoff recovers exactly once.</summary>
    [Test]
    [Arguments("after-release-save")]
    [Arguments("after-intent-before-git")]
    [Arguments("after-move-aside")]
    public async Task Crash_at_each_handoff_recovers_once(string cut)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync();
        var origin = await w.OriginRefsAsync();
        var fired = false;
        if (cut == "after-move-aside")
        {
            var common = await w.Fixture.Git.CommonDirectoryAsync(w.Fixture.Repository, CancellationToken.None);
            var observe = w.Fixture.Git.BeforeObservedCommand;
            w.Fixture.Git.BeforeObservedCommand = async args =>
            {
                if (!fired && args.Count > 2 && args[0] == "worktree" && args[1] == "remove" && args[2] == "--registration-only")
                {
                    fired = true;
                    WorktreeSetAside.Read(common, a.Path).ShouldNotBeNull("the set-aside record exists at the cut");
                    Directory.Exists(a.Path).ShouldBeFalse("the tree was moved aside");
                    throw new InvalidOperationException("c0824 crash after move-aside");
                }
                if (observe is not null) await observe(args);
            };
        }
        else
        {
            w.Host.RetirementCut.Cut = cut == "after-release-save" ? "release-after" : "intent-after";
            w.Host.RetirementCut.Pause = () =>
            {
                if (fired) return Task.CompletedTask;
                fired = true;
                w.Host.RetirementCut.Cut = null;
                throw new InvalidOperationException("c0824 crash at " + cut);
            };
        }

        var first = await w.TickAsync();

        fired.ShouldBeTrue();
        (await w.RowAsync(first.RunId, a)).Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Deferred));
        Directory.Exists(a.Path).ShouldBeTrue("no unregistered directory: the tree is in place after tick 1");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue();
        (await w.ReleasesAsync(a)).Count.ShouldBe(1);

        w.Clock.Advance(TimeSpan.FromMinutes(61));
        await w.TickAsync();

        await w.AssertRetiredAsync(a, origin);
        var attempts = await w.AttemptsAsync(a);
        attempts.Count.ShouldBe(cut == "after-release-save" ? 1 : 2);
        attempts.Count(x => x.CommandIntentId is not null).ShouldBe(attempts.Count);
    }

    /// <summary>
    /// V-24/G-54..G-59: a failing task backs off per task and never starves the others. Timeout (R5): the Windows cut
    /// run 766e3df5 passed these in 64-122 s (backoff-doubles 122.4 s, on the cut's heavier file); 240 s keeps 2x.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    [Arguments("retry-succeeds")]
    [Arguments("backoff-doubles")]
    [Arguments("exhausted")]
    [Arguments("throws")]
    [Arguments("lease-busy")]
    public async Task Failures_back_off_per_task_and_never_starve_others(string failure)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s =>
        {
            // Review 1dcb8d90 D-2: every pre-check counts against the cap whatever its outcome, so the two cases that need
            // A, B and C all reached in one tick run with a cap of 3.
            s.MaxReleasesPerTick = failure is "throws" or "lease-busy" ? 3 : 2;
            s.MaxRefusedAttempts = failure == "exhausted" ? 3 : failure == "backoff-doubles" ? 10 : 5;
        });
        var a = await w.AddTaskAsync(ageHours: 70);
        var b = await w.AddTaskAsync(ageHours: 60);
        var c = await w.AddTaskAsync(ageHours: 50);
        var origin = await w.OriginRefsAsync();
        var failures = failure switch { "retry-succeeds" => 1, "backoff-doubles" or "exhausted" => int.MaxValue, _ => 0 };
        w.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (failures > 0 && args.Count > 3 && args[1] == "remove" && args[2] == "--registration-only" && args[3] == a.Path)
            {
                failures--;
                return Task.FromResult<LandingGitResult?>(new LandingGitResult(1, "", "c0824 injected unregister failure"));
            }
            return Task.FromResult<LandingGitResult?>(null);
        };

        switch (failure)
        {
            case "retry-succeeds":
            {
                var before = await w.SnapshotAsync(a.Path);
                var t1 = await w.TickAsync();
                var rowA = await w.RowAsync(t1.RunId, a);
                rowA.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
                rowA.ReasonCode.ShouldBe("worktree_remove_failed");
                (await w.SnapshotAsync(a.Path)).ShouldBe(before, "A is restored and intact");
                await w.AssertRetiredAsync(b, origin);
                (await w.ReleasesAsync(c)).ShouldBeEmpty("cap 2: A's attempt counts, B is the second");

                w.Clock.Advance(TimeSpan.FromMinutes(30));
                w.ClearTrace();
                var t2 = await w.TickAsync();
                (await w.RowAsync(t2.RunId, a)).ReasonCode.ShouldBe("refused_recheck_pending");
                w.AssertNoGit(a);
                await w.AssertRetiredAsync(c, origin);

                w.Clock.Advance(TimeSpan.FromMinutes(31));
                await w.TickAsync();
                await w.AssertRetiredAsync(a, origin);
                (await w.AttemptsAsync(a)).Count.ShouldBe(2);
                break;
            }
            case "backoff-doubles":
            {
                var deltas = new List<double>();
                for (var i = 0; i < 7; i++)
                {
                    var tick = await w.TickAsync();
                    (await w.RowAsync(tick.RunId, a)).Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
                    var cursor = (await w.RetryCursorAsync(a))!;
                    deltas.Add(Math.Round((cursor.NotBefore!.Value - w.Now).TotalMinutes));
                    if (i == 1)
                    {
                        await w.AssertRetiredAsync(b, origin);
                        await w.AssertRetiredAsync(c, origin);
                    }
                    w.Clock.Advance(cursor.NotBefore!.Value - w.Now + TimeSpan.FromMinutes(1));
                }
                deltas.ShouldBe([60, 120, 240, 480, 960, 1440, 1440]);
                break;
            }
            case "exhausted":
            {
                for (var i = 0; i < 3; i++)
                {
                    var tick = await w.TickAsync();
                    (await w.RowAsync(tick.RunId, a)).Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
                    w.Clock.Advance(TimeSpan.FromHours(25));
                }
                (await w.AttemptsAsync(a)).Count.ShouldBe(3);
                w.ClearTrace();
                var held = await w.TickAsync();
                (await w.RowAsync(held.RunId, a)).ReasonCode.ShouldBe("retry_exhausted");
                w.Clock.Advance(TimeSpan.FromHours(48));
                await w.TickAsync();
                (await w.AttemptsAsync(a)).Count.ShouldBe(3, "no attempt 4");
                w.AssertNoGit(a);
                Directory.Exists(a.Path).ShouldBeTrue();
                break;
            }
            case "throws":
            {
                w.Host.LandCutInterceptor = new ThrowOnRelease(a.Id);
                var tick = await w.TickAsync();
                var rowA = await w.RowAsync(tick.RunId, a);
                rowA.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Deferred));
                rowA.ReasonCode.ShouldBe("release_failed");
                await w.AssertRetiredAsync(b, origin);
                await w.AssertRetiredAsync(c, origin);
                Directory.Exists(a.Path).ShouldBeTrue();
                (await w.ReleasesAsync(a)).ShouldBeEmpty();
                break;
            }
            default:
            {
                var snapshots = new Dictionary<Guid, string>();
                foreach (var t in new[] { a, b, c }) snapshots[t.Id] = await w.SnapshotAsync(t.Path);
                await using (await w.Harness.LeaseAsync())
                {
                    var tick = await w.TickAsync();
                    foreach (var t in new[] { a, b, c })
                    {
                        var row = await w.RowAsync(tick.RunId, t);
                        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Deferred));
                        row.ReasonCode.ShouldBe("repository_lease_required");
                        (await w.SnapshotAsync(t.Path)).ShouldBe(snapshots[t.Id], "nothing removed");
                    }
                    var cursor = await w.RetryCursorAsync(a);
                    (cursor?.LastOutcomeKey ?? "").ShouldNotStartWith("retry|", Case.Sensitive, "A's refused count stays 0");
                }
                await w.TickAsync();
                await w.AssertRetiredAsync(a, origin);
                await w.AssertRetiredAsync(b, origin);
                break;
            }
        }
    }

    /// <summary>
    /// Review 4ed13efe A-1 (CARD-1701): a tree whose pre-check passes but whose FILING the service refuses (here
    /// <c>mutation_excluded</c>) backs off like a pre-check hold, 60 min doubling to 24 h, and is not pre-checked inside
    /// its backoff. A change of the task's facts resets the backoff to 60 min. Before the fix the pre-check's 'passed'
    /// record reset the repeat count, so the tree was pre-checked and refused every 60 min forever.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task Refused_filing_backs_off_and_resets_when_the_facts_change()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(t => t.Role = AgentTaskRole.Mutation, ageHours: 70);
        var origin = await w.OriginRefsAsync();
        var snapshot = await w.SnapshotAsync(a.Path);

        async Task<double> RefusedAsync(string when)
        {
            w.ClearTrace();
            await w.TickAsync();
            w.Prechecked(a).ShouldBeTrue($"{when}: the due tree is pre-checked");
            var cursor = (await w.CheckCursorAsync(a)).ShouldNotBeNull();
            cursor.LastOutcomeKey.ShouldStartWith("check|held|", Case.Sensitive, when);
            cursor.LastOutcomeKey.ShouldEndWith("|mutation_excluded", Case.Sensitive, when);
            return Math.Round((cursor.NotBefore!.Value - w.Now).TotalMinutes);
        }

        var deltas = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            deltas.Add(await RefusedAsync($"refusal {i + 1}"));
            if (i == 0) await w.AssertRetiredAsync(control, origin);
            // One minute before the backoff ends the tree is neither pre-checked nor filed.
            w.Clock.Advance(TimeSpan.FromMinutes(deltas[^1] - 1));
            w.ClearTrace();
            await w.TickAsync();
            w.AssertNoGit(a);
            w.Clock.Advance(TimeSpan.FromMinutes(2));
        }
        deltas.ShouldBe([60, 120, 240, 480, 960, 1440, 1440]);

        // An eighth refusal; inside its 24 h backoff the task's facts change: the stale state is void and the backoff
        // restarts at 60 min.
        (await RefusedAsync("refusal 8")).ShouldBe(1440);
        w.Clock.Advance(TimeSpan.FromHours(1));
        w.ClearTrace();
        await w.TickAsync();
        w.AssertNoGit(a);
        await using (var db = w.Db())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == a.Id);
            task.CompletedAt = task.CompletedAt!.Value.AddHours(-1);
            await db.SaveChangesAsync();
        }
        (await RefusedAsync("after the facts changed")).ShouldBe(60);

        (await w.ReleasesAsync(a)).ShouldBeEmpty("a refused filing files nothing");
        (await w.SnapshotAsync(a.Path)).ShouldBe(snapshot, "the tree is byte-intact");
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
    }

    /// <summary>
    /// Review 4ed13efe A-2/M7c (CARD-1701): a missing directory is recorded once as settled and never re-checked while the
    /// task's facts stand, even when a clean pushed tree later appears at the path. "stat": the tick's own stat finds
    /// the path absent; "precheck": a non-directory stands at the path and the budgeted pre-check settles it. Dropping
    /// only the settled record would pre-check and release the tree that appeared.
    /// </summary>
    [Test]
    [Arguments("stat")]
    [Arguments("precheck")]
    public async Task Settled_missing_directory_is_never_re_checked(string where)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(shape: "none", ageHours: 70);
        if (where == "precheck") await File.WriteAllTextAsync(a.Path, "not a directory\n");
        var origin = await w.OriginRefsAsync();

        w.ClearTrace();
        var first = await w.TickAsync();
        var row = await w.RowAsync(first.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe("directory_absent");
        w.Prechecked(a).ShouldBeFalse("a missing directory or a file has no status pre-check");
        await w.AssertRetiredAsync(control, origin);

        // A clean tree pushed to its own origin branch now stands at the recorded path.
        if (where == "precheck") File.Delete(a.Path);
        await w.CreateTreeAsync(a, "pushed");
        var snapshot = await w.SnapshotAsync(a.Path);
        for (var tick = 2; tick <= 3; tick++)
        {
            w.Clock.Advance(TimeSpan.FromHours(25));
            w.ClearTrace();
            var later = await w.TickAsync();
            w.AssertNoGit(a);
            (await w.RowsAsync(later.RunId)).ShouldNotContain(r => r.TaskId == a.Id, $"tick {tick}: the settled row is not rewritten");
        }
        await w.AssertIntactAsync(a, snapshot);
    }

    /// <summary>
    /// CARD-1701 Mutation f303b3ec survivors D3/D5/D6 (Review 4ed13efe A-3): a queued dependent's start ref spelled with a
    /// <c>~</c> revision suffix, an <c>@{u}</c> upstream or <c>@{0}</c> reflog suffix (each resolves only through the local
    /// branch's ref, config or reflog), or the full remote-tracking ref, names the branch and keeps the tree before any git.
    /// Kept apart from <see cref="Server_predicates_keep_the_tree"/> so the CARD-0824 S4a witness branch merges cleanly.
    /// </summary>
    [Test]
    [Arguments("startref-queued-tilde")]
    [Arguments("startref-queued-upstream")]
    [Arguments("startref-queued-reflog")]
    [Arguments("startref-queued-refs-remotes")]
    public async Task Revision_suffixed_and_remote_tracking_start_refs_keep_the_tree(string predicate)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync();
        await using (var db = w.Db())
        {
            db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t =>
            {
                t.Status = AgentTaskStatus.Queued;
                t.WorktreeBaseRequestedRef = predicate switch
                {
                    "startref-queued-tilde" => a.Branch + "~0",
                    "startref-queued-upstream" => a.Branch + "@{u}",
                    "startref-queued-reflog" => a.Branch + "@{0}",
                    _ => "refs/remotes/origin/" + a.Branch,
                };
            }));
            await db.SaveChangesAsync();
        }
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        w.ClearTrace();

        var tick = await w.TickAsync();

        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe("dependent_open");
        await w.AssertIntactAsync(a, before);
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
        (await w.ReleasesAsync(a)).ShouldBeEmpty();
        w.AssertNoGit(a);
    }

    /// <summary>
    /// CARD-1701 Mutation f303b3ec survivor D7: an executing pass that files a release resets the held state an earlier
    /// pre-check recorded, even when the removal is deferred (the G-59 repository lease is busy). A tree held twice
    /// (60, 120 min), then cleaned and filed, then dirtied again backs off 60 min, not 240.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    public async Task Filed_release_resets_an_earlier_hold()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 70);
        var dirt = Path.Combine(a.Path, "new.txt");

        async Task<double> HeldAsync(string when)
        {
            w.ClearTrace();
            await w.TickAsync();
            w.Prechecked(a).ShouldBeTrue($"{when}: the due tree is pre-checked");
            // A repeated Held row with the same reason is not rewritten; the check cursor carries the hold.
            var cursor = (await w.CheckCursorAsync(a)).ShouldNotBeNull();
            cursor.LastOutcomeKey.ShouldStartWith("check|held|", Case.Sensitive, when);
            cursor.LastOutcomeKey.ShouldEndWith("|source_dirty", Case.Sensitive, when);
            return Math.Round((cursor.NotBefore!.Value - w.Now).TotalMinutes);
        }

        await File.WriteAllTextAsync(dirt, "new\n");
        (await HeldAsync("hold 1")).ShouldBe(60);
        w.Clock.Advance(TimeSpan.FromMinutes(61));
        (await HeldAsync("hold 2")).ShouldBe(120);
        w.Clock.Advance(TimeSpan.FromMinutes(121));

        // Clean: the due tree is pre-checked and filed, and the removal is deferred under the busy repository lease.
        File.Delete(dirt);
        await using (await w.Harness.LeaseAsync())
        {
            var filed = await w.TickAsync();
            filed.Filed.ShouldBe(1);
            var row = await w.RowAsync(filed.RunId, a);
            row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Deferred));
            row.ReasonCode.ShouldBe("repository_lease_required");
        }

        await File.WriteAllTextAsync(dirt, "new again\n");
        (await HeldAsync("hold after the filing")).ShouldBe(60, "the backoff restarts after a release stood");
        Directory.Exists(a.Path).ShouldBeTrue();
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
    }

    /// <summary>
    /// V-25/G-9: a first enable over a large backlog costs at most the cap in pre-checks. Review 1dcb8d90 D-2: a missing
    /// directory is settled on the first tick (one Held row, no git, no cap) and never re-checked.
    /// The cap is <see cref="BacklogCap"/>, not the default 25: every pre-check under the cap is a real removal, so the
    /// tick costs in proportion to the cap, while the bound itself (the cap binds, the two trees over it and the 293
    /// missing directories cost no git) holds for any cap smaller than the real trees. The backlog stays 300 rows.
    /// Timeout (R5): whole-test max 28.5 s (execute, 5 class runs on server2, 2026-11-04); on Windows the execute case
    /// is est. 93-98 s (627 git processes at about 140 ms, Investigate 36b3dc05; the cut's cap-25 body timed out at
    /// 181 s and preview-first passed in 80.2 s in run 766e3df5), p95 about 118 s, so 240 s.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    [Arguments("preview-first")]
    [Arguments("execute")]
    public async Task First_enable_on_a_large_backlog_is_bounded(string mode)
    {
        var phases = new BacklogPhases(mode);
        DesktopLegacyWorld w;
        using (phases.Begin(TestPhaseKind.FixtureSetup, "world")) w = await DesktopLegacyWorld.CreateAsync(s => s.MaxReleasesPerTick = BacklogCap);
        await using var _ = w;
        var real = new List<DesktopLegacyWorld.Handle>();
        using (phases.Begin(TestPhaseKind.FixtureSetup, "seed-real"))
            for (var i = 0; i < BacklogCap + 2; i++) real.Add(await w.AddTaskAsync(ageHours: 24 * 30 + BacklogCap + 2 - i));
        List<DesktopLegacyWorld.Handle> absent;
        using (phases.Begin(TestPhaseKind.FixtureSetup, "seed-absent"))
            absent = await w.AddAbsentTasksAsync(BacklogAbsent, 24 * 3);
        var oldest = real.Take(BacklogCap).ToList();
        var origin = await w.OriginRefsAsync();
        w.ClearTrace();

        if (mode == "preview-first")
        {
            DesktopLegacyReleasePolicyService.TickResult preview;
            using (phases.Begin(TestPhaseKind.OurCode, "preview-tick")) preview = await w.TickAsync(preview: true);
            var rows = await w.RowsAsync(preview.RunId);
            rows.Count.ShouldBe(300);
            rows.Where(r => r.ReasonCode == "would_release").Select(r => r.TaskId).ShouldBe(oldest.Select(t => (Guid?)t.Id), ignoreOrder: true);
            rows.Count(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Deferred) && r.ReasonCode == "over_cap").ShouldBe(2);
            rows.Where(r => r.ReasonCode == "directory_absent").Select(r => r.TaskId).ShouldBe(absent.Select(t => (Guid?)t.Id), ignoreOrder: true);
            await using (var scope = w.Host.Services.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
                var paged = 0;
                for (var page = 0; page < 6; page++)
                {
                    var dto = await service.GetRunAsync(preview.RunId!.Value, page, Operator, CancellationToken.None);
                    dto.TotalRows.ShouldBe(300);
                    paged += dto.Rows.Count;
                }
                paged.ShouldBe(300);
            }
            await using (var db = w.Db()) (await db.TaskWorktreeRetirements.CountAsync()).ShouldBe(0);
            w.AssertNoGit(real.Skip(BacklogCap).Concat(absent));
            return;
        }

        var clock = Stopwatch.StartNew();
        DesktopLegacyReleasePolicyService.TickResult first;
        using (phases.Begin(TestPhaseKind.OurCode, "tick-1")) first = await w.TickAsync();
        clock.Elapsed.ShouldBeLessThan(BacklogTickBudget, "the bounded tick's wall time");
        first.Retired.ShouldBe(BacklogCap);
        foreach (var t in oldest) await w.AssertRetiredAsync(t, origin);
        w.AssertNoGit(real.Skip(BacklogCap).Concat(absent));
        (await w.RowsAsync(first.RunId)).Count(r => r.ReasonCode == "directory_absent").ShouldBe(BacklogAbsent);
        DesktopLegacyReleasePolicyService.TickResult second;
        using (phases.Begin(TestPhaseKind.OurCode, "tick-2")) second = await w.TickAsync();
        second.Retired.ShouldBe(2);
        foreach (var t in real.Skip(BacklogCap)) await w.AssertRetiredAsync(t, origin);
        var rows2 = await w.RowsAsync(second.RunId);
        rows2.ShouldNotContain(r => r.ReasonCode == "directory_absent", "a settled missing directory is not rewritten");
        rows2.Count.ShouldBe(2, "the second tick writes only its two removals");
        await using (var db = w.Db())
        {
            var ids = absent.Select(t => t.Id).ToList();
            (await db.TaskWorktreeRetirements.CountAsync(r => ids.Contains(r.TaskId))).ShouldBe(0, "never a release for an absent path");
        }
    }

    /// <summary>V-25: the cap and the 300-row backlog it is tested against (cap + 2 real trees, the rest missing).</summary>
    private const int BacklogCap = 5;
    private const int BacklogAbsent = 300 - (BacklogCap + 2);

    /// <summary>
    /// V-25 tick-1 wall-time budget (R5, about 2x measured p95). At cap 25 the tick took 19.6 s alone (server2, load
    /// average 120) and 61.4 s in the rc/2026-11-05 cut run (load 34-70), past the old 60 s bound. At cap 5, five
    /// class runs on server2 (load 15-60, 2026-11-04, commit bd49924a) measured tick-1 at 8.5, 11.3, 11.7, 13.2 and
    /// 16.9 s (p95 = max 16.9 s), so 35 s. Provisional (n=5): each run prints its phases as C0824_V25 TRX lines.
    /// Windows: tick-1 is about 305 git processes at about 140 ms each under qualification load plus 3-7 s DB, est.
    /// 46-50 s (Investigate 36b3dc05; run 766e3df5 measured 115-140 ms a process against about 4 ms on server2), so
    /// <see cref="WindowsBacklogTickSeconds"/>.
    /// </summary>
    private static readonly TimeSpan BacklogTickBudget =
        TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? WindowsBacklogTickSeconds : LinuxBacklogTickSeconds);

    private const int LinuxBacklogTickSeconds = 35;
    private const int WindowsBacklogTickSeconds = 100;

    /// <summary>
    /// V-25 phase record (R4): each phase is a <see cref="TestTiming"/> span and one <c>C0824_V25</c> StdOut line in
    /// the TRX, so a slow run names the phase that cost it.
    /// </summary>
    private sealed class BacklogPhases(string mode)
    {
        public IDisposable Begin(TestPhaseKind kind, string operation) => new Phase(mode, operation, TestTiming.BeginPhase(kind, operation));

        private sealed class Phase(string mode, string operation, IDisposable span) : IDisposable
        {
            private readonly Stopwatch _clock = Stopwatch.StartNew();

            public void Dispose()
            {
                span.Dispose();
                Console.WriteLine($"C0824_V25 mode={mode} phase={operation} ms={_clock.ElapsedMilliseconds}");
            }
        }
    }

    /// <summary>V-26/R-3/G-52: a caller-filed release keeps the CARD-1446 one-command rule (no T-D-4 reopen).</summary>
    [Test]
    public async Task Caller_filed_release_keeps_one_command()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        // Contained in the merge target, the operator release's destination.
        var a = await w.AddTaskAsync(shape: "base-only");
        var failed = false;
        w.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (!failed && args.Count > 3 && args[1] == "remove" && args[2] == "--registration-only" && args[3] == a.Path)
            {
                failed = true;
                return Task.FromResult<LandingGitResult?>(new LandingGitResult(1, "", "c0824 injected unregister failure"));
            }
            return Task.FromResult<LandingGitResult?>(null);
        };
        await using var scope = w.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == a.Id);
        var dto = await service.ReleaseAsync(a.Id, new ReleaseWorktreeRetirementRequest(task.ConcurrencyToken,
            (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim(), null, true, "reviewed no further use"), Operator, CancellationToken.None);
        var release = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == dto.Id);
        release.CallerIdentity.ShouldBe("operator");

        var first = await service.TryRetireAsync(release, null, CancellationToken.None);
        first.Residue.ShouldBe("worktree_remove_failed");
        failed.ShouldBeTrue();
        w.Clock.Advance(TimeSpan.FromHours(2));
        var second = await service.TryRetireAsync(release, null, CancellationToken.None);

        second.Residue.ShouldBe("cleanup_command_slot_spent");
        (await w.AttemptsAsync(a)).Count.ShouldBe(1, "no attempt 2");
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    /// <summary>
    /// Review 1dcb8d90 D-2 (T-D-7/G-9/G-58): a held backlog costs at most the cap in pre-checks per tick. A missing
    /// directory is settled once (one row, no git, never re-checked). A held tree backs off (60 min doubling) and the
    /// next tick pre-checks the next never-checked trees, so an eligible tree behind six held ones (cap 2) is reached
    /// on tick 4 and no tick writes more than two rows per cap. The pause follows only the one real removal, and once
    /// the cap no longer binds, a tree inside its doubled backoff is still not pre-checked.
    /// Timeout (R5): 53.7 s serial on server2 (Investigate 36b3dc05); the Windows cut run 766e3df5 passed it in
    /// 98.6 s, so 240 s keeps 2x.
    /// </summary>
    [Test]
    [Timeout(240_000)]
    public async Task Held_backlog_is_bounded_per_tick_and_reaches_every_candidate()
    {
        var hook = new PauseHook(TimeSpan.FromSeconds(5));
        await using var w = await DesktopLegacyWorld.CreateAsync(s => { s.MaxReleasesPerTick = 2; s.PauseBetweenSeconds = 5; },
            services => services.AddSingleton<TimeProvider>(hook));
        hook.Inner = w.Clock;
        var pauses = 0;
        hook.OnPause = () => pauses++;
        var absent = await w.AddAbsentTasksAsync(1000, 24 * 30);
        var absentIds = absent.Select(t => (Guid?)t.Id).ToHashSet();
        // dirty[0] is the oldest held tree; the eligible tree is the newest candidate of all.
        var dirty = new List<DesktopLegacyWorld.Handle>();
        for (var i = 0; i < 6; i++)
        {
            var d = await w.AddTaskAsync(ageHours: 24 * 10 - i);
            await File.WriteAllTextAsync(Path.Combine(d.Path, "dirty.txt"), "dirty\n");
            dirty.Add(d);
        }
        var eligible = await w.AddTaskAsync(ageHours: 49);
        var origin = await w.OriginRefsAsync();
        var snapshots = new Dictionary<Guid, string>();
        foreach (var d in dirty) snapshots[d.Id] = await w.SnapshotAsync(d.Path);
        var reached = 0;

        for (var tick = 1; tick <= 4; tick++)
        {
            w.ClearTrace();
            var result = await w.TickAsync();
            var rows = await w.RowsAsync(result.RunId);
            var prechecked = dirty.Where(d => w.Fixture.Git.Commands.Any(c => DesktopLegacyWorld.Subcommand(c.Arguments) == "status"
                && LandingGit.PathsEqual(c.Directory, d.Path))).ToList();
            prechecked.Count.ShouldBeLessThanOrEqualTo(2, $"tick {tick}: at most the cap in pre-checks");
            if (tick <= 3)
                prechecked.ShouldBe(dirty.Skip(2 * (tick - 1)).Take(2).ToList(), $"tick {tick} continues where the last one stopped");
            else
                prechecked.ShouldBe([dirty[0]], "tick 4: the eligible tree first, then the least recently checked held tree");
            w.AssertNoGit(absent);
            rows.Count(r => absentIds.Contains(r.TaskId)).ShouldBe(tick == 1 ? 1000 : 0, $"tick {tick}: a missing directory is recorded once");
            rows.Where(r => absentIds.Contains(r.TaskId)).ShouldAllBe(r => r.ReasonCode == "directory_absent");
            if (tick > 1) rows.Count.ShouldBeLessThanOrEqualTo(4, $"tick {tick}: no unbounded row growth (2 x cap)");
            if (reached == 0 && !Directory.Exists(eligible.Path)) reached = tick;
            w.Clock.Advance(TimeSpan.FromMinutes(61));
        }

        reached.ShouldBe(4, "ceil(6 held / cap 2) + 1 ticks");
        pauses.ShouldBe(1, "one pause: after the removal on tick 4, never after a hold");

        // Tick 5, 61 min after tick 4, cap no longer binding: dirty[0] (held again on tick 4) is inside its doubled
        // 120 min backoff; the other five are due and pre-checked once each.
        w.Settings.Value.MaxReleasesPerTick = 25;
        w.ClearTrace();
        var late = await w.TickAsync();
        dirty.Where(d => w.Fixture.Git.Commands.Any(c => DesktopLegacyWorld.Subcommand(c.Arguments) == "status"
                && LandingGit.PathsEqual(c.Directory, d.Path))).ToList()
            .ShouldBe(dirty.Skip(1).ToList(), "a held tree inside its backoff is not pre-checked");
        var lateRows = await w.RowsAsync(late.RunId);
        lateRows.ShouldNotContain(r => r.TaskId == dirty[0].Id, "an unchanged Held row is not rewritten");
        lateRows.Where(r => dirty.Skip(1).Select(d => (Guid?)d.Id).Contains(r.TaskId)).Select(r => r.ReasonCode)
            .ShouldBe(Enumerable.Repeat("source_dirty", 5));
        await using (var db = w.Db())
        {
            var key = DesktopLegacyReleasePolicyService.CheckCursorKey(dirty[0].Id);
            var cursor = await db.WorktreeResidueCandidateCursors.AsNoTracking().SingleAsync(c => c.CandidateKey == key);
            (cursor.NotBefore!.Value - cursor.LastEvaluatedAt).ShouldBe(TimeSpan.FromMinutes(120), "the second hold doubles 60 min");
        }
        await w.AssertRetiredAsync(eligible, origin);
        foreach (var d in dirty) await w.AssertIntactAsync(d, snapshots[d.Id]);
    }

    /// <summary>Review 1dcb8d90 A-2 (G-2): the kill switch flipped during the pause stops the tick before the next row.</summary>
    [Test]
    public async Task Switch_off_during_the_pause_stops_before_the_next_row()
    {
        var hook = new PauseHook(TimeSpan.FromSeconds(5));
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.PauseBetweenSeconds = 5,
            services => services.AddSingleton<TimeProvider>(hook));
        hook.Inner = w.Clock;
        var tasks = new List<DesktopLegacyWorld.Handle>();
        for (var i = 0; i < 3; i++) tasks.Add(await w.AddTaskAsync(ageHours: 60 - i));
        var origin = await w.OriginRefsAsync();
        var snapshots = new Dictionary<Guid, string>();
        foreach (var t in tasks) snapshots[t.Id] = await w.SnapshotAsync(t.Path);
        var paused = 0;
        hook.OnPause = () =>
        {
            paused++;
            w.Settings.Value = new WorktreeLegacyReleaseSettings
            {
                Enabled = false, Execute = true, PauseBetweenSeconds = 5, MinTerminalHours = 48, MaxReleasesPerTick = 25,
            };
        };

        var tick = await w.TickAsync();

        paused.ShouldBe(1, "one pause, after the first removal");
        await w.AssertRetiredAsync(tasks[0], origin);
        foreach (var t in tasks.Skip(1)) await w.AssertIntactAsync(t, snapshots[t.Id]);
        var rows = await w.RowsAsync(tick.RunId);
        rows.Single(r => r.Outcome == nameof(WorktreeResidueCandidateOutcome.Deferred)).ReasonCode.ShouldBe("tick_stopped_disabled");
        tick.Stopped.ShouldBe("tick_stopped_disabled");
    }

    /// <summary>Review 1dcb8d90 A-3 (V-21): a dry run reports a caller-filed release as held, never would_release.</summary>
    [Test]
    [Arguments("preview")]
    [Arguments("execute-false")]
    public async Task Dry_run_holds_a_caller_filed_release(string mode)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.Execute = mode != "execute-false");
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync();
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == a.Id);
            await scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().ReleaseAsync(a.Id,
                new ReleaseWorktreeRetirementRequest(task.ConcurrencyToken, (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim(),
                    null, true, "reviewed no further use"), Operator, CancellationToken.None);
        }

        var tick = await w.TickAsync(preview: mode == "preview");

        var rows = await w.RowsAsync(tick.RunId);
        rows.Single(r => r.TaskId == control.Id).ReasonCode.ShouldBe("would_release");
        var row = rows.Single(r => r.TaskId == a.Id);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe("release_active_other");
        (await w.ReleasesAsync(a)).Single().State.ShouldBe(WorktreeRetirementState.Released);
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    /// <summary>
    /// CARD-0824 S4a survivor X-26: a clean, pushed tree whose HEAD is detached at its branch tip passes the policy
    /// pre-check (which never reads symbolic-ref), so the guarded removal's identity check is its only guard. Before or
    /// after filing, the removal refuses <c>detached_head</c> and the tree, registration and branch stay.
    /// </summary>
    [Test]
    [Arguments("before-filing")]
    [Arguments("after-filing")]
    public async Task Detached_head_tree_is_never_released(string when)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 60);
        var control = await w.AddTaskAsync(ageHours: 50);
        var origin = await w.OriginRefsAsync();
        var head = (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim();
        var fired = false;
        if (when == "before-filing")
            await w.Fixture.RequiredAsync(a.Path, "checkout", "--detach");
        else
        {
            w.Host.RetirementCut.Cut = "release-after";
            w.Host.RetirementCut.Pause = async () =>
            {
                if (fired) return;
                fired = true;
                w.Host.RetirementCut.Cut = null;
                await w.Fixture.RequiredAsync(a.Path, "checkout", "--detach");
            };
        }

        var tick = await w.TickAsync();

        if (when == "after-filing") fired.ShouldBeTrue("the cut fired on the detached task's release save");
        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
        row.ReasonCode.ShouldBe("detached_head");
        Directory.Exists(a.Path).ShouldBeTrue("the directory is present");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue("the registration is present");
        (await w.BranchExistsAsync(a)).ShouldBeTrue("the branch is present");
        (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim().ShouldBe(head);
        (await w.ReadAsync(a.Path, "rev-parse", "--abbrev-ref", "HEAD")).Trim().ShouldBe("HEAD", "HEAD is still detached");
        (await w.ReleasesAsync(a)).Single().State.ShouldNotBe(WorktreeRetirementState.Complete);
    }

    /// <summary>
    /// CARD-0824 S4a survivor M-2 (I-8): a server fact that appears after the tick's selection, before the candidate's
    /// action, holds the tree. Of these facts only the pre-act re-read sees them (the service re-checks none at filing).
    /// </summary>
    [Test]
    [Arguments("late-sync-debt", "sync_debt")]
    [Arguments("late-dependent", "dependent_open")]
    [Arguments("late-path-shared", "path_shared")]
    [Arguments("late-slot-lease", "slot_leased")]
    public async Task Fact_that_appears_after_selection_holds_the_tree(string fact, string reason)
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        // The control is older, so it acts first; its row is the moment between a's selection and a's action.
        var control = await w.AddTaskAsync(ageHours: 60);
        var a = await w.AddTaskAsync(ageHours: 49);
        var origin = await w.OriginRefsAsync();
        var before = await w.SnapshotAsync(a.Path);
        var seeded = false;

        var tick = await w.TickAsync(onRow: id =>
        {
            if (seeded || id != control.Id) return;
            seeded = true;
            using var db = w.Db();
            switch (fact)
            {
                case "late-sync-debt":
                    db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
                    {
                        Id = Guid.NewGuid(), TaskId = a.Id, Attempt = 1, SettlementEventId = Guid.NewGuid(),
                        State = AgentTaskSyncDebtState.Pending, ReasonCode = "runner_sync_lease_busy", CreatedAt = w.Now, UpdatedAt = w.Now,
                    });
                    break;
                case "late-dependent":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Queued; t.WorktreeBaseRequestedRef = a.Branch; }));
                    break;
                case "late-path-shared":
                    db.AgentTasks.Add(Bare(Guid.NewGuid(), w.Now, t => { t.Status = AgentTaskStatus.Working; t.WorktreePath = a.Path; }));
                    break;
                default:
                    var task = db.AgentTasks.Single(t => t.Id == a.Id);
                    task.RemoteWorkspaceSlotId = "ws-03";
                    task.RemoteWorkspaceSlotGeneration = 1;
                    break;
            }
            db.SaveChanges();
        });

        seeded.ShouldBeTrue("the fact was seeded after the control's row");
        await w.AssertRetiredAsync(control, origin);
        var row = await w.RowAsync(tick.RunId, a);
        row.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Held));
        row.ReasonCode.ShouldBe(reason);
        await w.AssertIntactAsync(a, before);
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
    }

    /// <summary>
    /// CARD-0824 S4a survivor PC-58 (G-58): backed-off rows consume no cap. Two held trees back off on tick 1 (cap 2);
    /// on tick 2, still inside their backoff, the eligible tree behind them is pre-checked and removed.
    /// </summary>
    [Test]
    public async Task Backed_off_rows_ahead_of_an_eligible_tree_consume_no_cap()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.MaxReleasesPerTick = 2);
        var dirty = new List<DesktopLegacyWorld.Handle>();
        for (var i = 0; i < 2; i++)
        {
            var d = await w.AddTaskAsync(ageHours: 70 - i);
            await File.WriteAllTextAsync(Path.Combine(d.Path, "dirty.txt"), "dirty\n");
            dirty.Add(d);
        }
        var eligible = await w.AddTaskAsync(ageHours: 49);
        var origin = await w.OriginRefsAsync();

        var first = await w.TickAsync();
        foreach (var d in dirty) (await w.RowAsync(first.RunId, d)).ReasonCode.ShouldBe("source_dirty");
        (await w.RowAsync(first.RunId, eligible)).ReasonCode.ShouldBe("over_cap");
        Directory.Exists(eligible.Path).ShouldBeTrue();

        w.Clock.Advance(TimeSpan.FromMinutes(5));
        var second = await w.TickAsync();

        second.BackedOff.ShouldBe(2, "as many backed-off rows as the cap");
        await w.AssertRetiredAsync(eligible, origin);
        (await w.RowsAsync(second.RunId)).ShouldNotContain(r => r.ReasonCode == "over_cap");
    }

    /// <summary>
    /// CARD-0824 S4a survivor M-5 (T-D-7): due re-checks go least recently checked first. With cap 1, A is checked on
    /// tick 1 and B on tick 2; on tick 3 both are due and A, checked longest ago (and now clean), goes first.
    /// </summary>
    [Test]
    public async Task Due_rechecks_go_least_recently_checked_first()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.MaxReleasesPerTick = 1);
        var a = await w.AddTaskAsync(ageHours: 70);
        var b = await w.AddTaskAsync(ageHours: 60);
        foreach (var d in new[] { a, b }) await File.WriteAllTextAsync(Path.Combine(d.Path, "dirty.txt"), "dirty\n");
        var origin = await w.OriginRefsAsync();

        var t1 = await w.TickAsync();
        (await w.RowAsync(t1.RunId, a)).ReasonCode.ShouldBe("source_dirty");
        (await w.RowAsync(t1.RunId, b)).ReasonCode.ShouldBe("over_cap");
        w.Clock.Advance(TimeSpan.FromMinutes(10));
        var t2 = await w.TickAsync();
        (await w.RowAsync(t2.RunId, b)).ReasonCode.ShouldBe("source_dirty", "tick 2 checks B (A is backed off)");

        File.Delete(Path.Combine(a.Path, "dirty.txt"));
        var bBefore = await w.SnapshotAsync(b.Path);
        w.Clock.Advance(TimeSpan.FromMinutes(61));
        w.ClearTrace();
        var t3 = await w.TickAsync();

        await w.AssertRetiredAsync(a, origin);
        (await w.RowAsync(t3.RunId, b)).ReasonCode.ShouldBe("over_cap");
        w.Fixture.Git.Commands.ShouldNotContain(c => DesktopLegacyWorld.Subcommand(c.Arguments) == "status"
            && LandingGit.PathsEqual(c.Directory, b.Path), "B, checked more recently, waits");
        (await w.SnapshotAsync(b.Path)).ShouldBe(bBefore);
    }

    /// <summary>
    /// CARD-0824 S4a survivor PC-52 (R-3/G-52): a caller-filed release whose command removed nothing (dirty at removal,
    /// no set-aside marker) is still never reopened: the second pass is cleanup_command_slot_spent with one attempt.
    /// </summary>
    [Test]
    public async Task Caller_filed_release_refused_with_nothing_moved_is_not_reopened()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(shape: "base-only");
        await using var scope = w.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == a.Id);
        var dto = await service.ReleaseAsync(a.Id, new ReleaseWorktreeRetirementRequest(task.ConcurrencyToken,
            (await w.ReadAsync(a.Path, "rev-parse", "HEAD")).Trim(), null, true, "reviewed no further use"), Operator, CancellationToken.None);
        var release = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == dto.Id);
        release.CallerIdentity.ShouldBe("operator");
        var dirt = Path.Combine(a.Path, "dirty.txt");
        await File.WriteAllTextAsync(dirt, "dirty\n");

        var first = await service.TryRetireAsync(release, null, CancellationToken.None);
        first.Residue.ShouldBe("source_dirty");
        var common = await w.Fixture.Git.CommonDirectoryAsync(w.Fixture.Repository, CancellationToken.None);
        WorktreeSetAside.Read(common, a.Path).ShouldBeNull("nothing was moved aside");
        File.Delete(dirt);
        w.Clock.Advance(TimeSpan.FromHours(2));
        // A later pass is a new request: a fresh scope that reads the spent attempt's command intent from the database.
        await using var retry = w.Host.Services.CreateAsyncScope();
        var retryDb = retry.ServiceProvider.GetRequiredService<AppDbContext>();
        var second = await retry.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>().TryRetireAsync(
            await retryDb.TaskWorktreeRetirements.SingleAsync(r => r.Id == dto.Id), null, CancellationToken.None);

        second.Residue.ShouldBe("cleanup_command_slot_spent");
        (await w.AttemptsAsync(a)).Count.ShouldBe(1, "no attempt 2");
        Directory.Exists(a.Path).ShouldBeTrue();
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
    }

    /// <summary>
    /// CARD-0824 S4a T-D-4 retry: a reopened attempt skips the policy pre-check and relies on the guarded removal alone.
    /// Attempt 1 is refused (a tracked change after filing); the change is undone and the tree dirtied again with an
    /// untracked file; the due retry is Refused source_dirty by the removal, and the tree, registration and branch stay.
    /// </summary>
    [Test]
    public async Task Reopened_attempt_re_proves_a_tree_dirtied_after_the_refusal()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(ageHours: 60);
        var origin = await w.OriginRefsAsync();
        var tracked = a.Id8 + ".txt";
        var fired = false;
        w.Host.RetirementCut.Cut = "release-after";
        w.Host.RetirementCut.Pause = async () =>
        {
            if (fired) return;
            fired = true;
            w.Host.RetirementCut.Cut = null;
            await File.WriteAllTextAsync(Path.Combine(a.Path, tracked), "changed\n");
        };

        var t1 = await w.TickAsync();
        fired.ShouldBeTrue();
        var row1 = await w.RowAsync(t1.RunId, a);
        row1.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused));
        row1.ReasonCode.ShouldBe("source_dirty");

        await w.Fixture.RequiredAsync(a.Path, "checkout", "--", tracked);
        await File.WriteAllTextAsync(Path.Combine(a.Path, "later.txt"), "later\n");
        var before = await w.SnapshotAsync(a.Path);
        w.Clock.Advance(TimeSpan.FromMinutes(61));
        var t2 = await w.TickAsync();

        var row2 = await w.RowAsync(t2.RunId, a);
        row2.Outcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Refused), "the reopened attempt reached the guarded removal");
        row2.ReasonCode.ShouldBe("source_dirty");
        (await w.AttemptsAsync(a)).Count.ShouldBe(2, "the retry reopened the attempt");
        (await w.SnapshotAsync(a.Path)).ShouldBe(before, "the tree is byte-intact");
        (await w.RegisteredAsync(a.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(a)).ShouldBeTrue();
        (await w.OriginRefsAsync()).ShouldBe(origin);
    }

    /// <summary>A-2: the 5 s pause flips the settings at the moment it starts and then elapses at once.</summary>
    private sealed class PauseHook(TimeSpan pause) : TimeProvider
    {
        public TimeProvider Inner { get; set; } = TimeProvider.System;
        public Action? OnPause { get; set; }
        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();
        public override long GetTimestamp() => Inner.GetTimestamp();
        public override long TimestampFrequency => Inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => Inner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != pause || OnPause is null) return Inner.CreateTimer(callback, state, dueTime, period);
            OnPause();
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private static void AlignClock(DesktopLegacyWorld w) =>
        w.Clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - w.Now.Ticks % TimeSpan.TicksPerSecond));

    private static DesktopLegacyReleasePolicyService ObserveChecks(IServiceProvider services, List<Guid> checks)
    {
        var policy = services.GetRequiredService<DesktopLegacyReleasePolicyService>();
        policy.DesktopBoundaryAsync = (stage, id, _) =>
        {
            if (stage == "before:legacy-precheck") checks.Add(id);
            return Task.CompletedTask;
        };
        return policy;
    }

    [Test]
    public async Task C2672_Cadence()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s =>
        {
            s.Execute = false;
            s.MaxReleasesPerTick = 51;
            s.RefusedRecheckMinutes = 1;
        }, DesktopDisk.Configure);
        AlignClock(w);
        var checks = new List<Guid>();
        async Task<WorktreeResidueRun> WakeAsync(int minutes, int free, int expectedStarts)
        {
            w.Clock.Advance(TimeSpan.FromMinutes(minutes));
            DesktopDisk.Sample(w.Host.Services, free);
            checks.Clear();
            await using (var scope = w.Host.Services.CreateAsyncScope())
            {
                ObserveChecks(scope.ServiceProvider, checks);
                await scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyJob>().RunAsync(default);
            }
            await using var db = w.Db();
            var runs = await db.WorktreeResidueRuns.Where(r => !r.Preview && r.Scope == DesktopLegacyReleasePolicyService.Scope)
                .OrderBy(r => r.StartedAt).ToListAsync();
            runs.Count.ShouldBe(expectedStarts, $"scheduled starts at {w.Now:O}");
            return runs.Last();
        }

        (await w.TickAsync(preview: true)).RunId.ShouldNotBeNull();
        await using (var db = w.Db())
        {
            db.WorktreeResidueRuns.Add(new() { Id = Guid.NewGuid(), StartedAt = w.Now, Scope = "other" });
            await db.SaveChangesAsync();
        }
        var first = await WakeAsync(0, 70, 1);
        await using (var db = w.Db())
            (await db.WorktreeResidueRuns.Where(r => r.Id == first.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.FinishedAt, (DateTime?)null))).ShouldBe(1);
        await w.Host.RestartServicesAsync();
        (await WakeAsync(30, 70, 1)).Id.ShouldBe(first.Id, "unfinished starts survive restart");

        var leaves = new List<Guid>();
        await using (var db = w.Db())
        {
            for (var i = 0; i < 50; i++)
            {
                var id = Guid.NewGuid();
                var leaf = "card-task-" + id.ToString("N")[..8];
                var path = Directory.CreateDirectory(Path.Combine(w.Root, leaf)).FullName;
                leaves.Add(id);
                db.AgentTasks.Add(Bare(id, w.Now, t =>
                {
                    t.RepoPath = w.Fixture.Repository;
                    t.WorktreePath = path;
                    t.WorktreeBranch = "feat/" + leaf;
                    t.CompletedAt = w.Now.AddHours(-60);
                    t.Result = "done";
                }));
            }
            await db.SaveChangesAsync();
        }
        var checkout = await w.AddTaskAsync();
        var before = await w.SnapshotAsync(checkout.Path);
        var origin = await w.OriginRefsAsync();
        var normal = await WakeAsync(30, 70, 2);
        checks.Count.ShouldBe(50, "healthy prechecks");
        checks.Order().ShouldBe(leaves.Order());
        (normal.ActionBudget, normal.Held, normal.Deferred).ShouldBe((50, 50, 1));
        var rows = await w.RowsAsync(normal.Id);
        rows.Count(r => r.Outcome == "Held" && r.ReasonCode == "main_worktree").ShouldBe(50);
        rows.Single(r => r.TaskId == checkout.Id).ReasonCode.ShouldBe("over_cap");
        DesktopDisk.AssertLog(w.Host.Services, normal, "ordinary", 50, 0, 0);

        var pressure = await WakeAsync(30, 59, 3);
        (await w.ReleasesAsync(checkout)).Count.ShouldBe(0, "pressure cannot enable execution");
        pressure.Execute.ShouldBeFalse();
        (pressure.ActionBudget, pressure.Held).ShouldBe((51, 50));
        checks.Count.ShouldBe(51);
        checks.First().ShouldBe(checkout.Id);
        checks.Skip(1).Order().ShouldBe(leaves.Order());
        (await w.RowAsync(pressure.Id, checkout)).ReasonCode.ShouldBe("would_release");
        DesktopDisk.AssertLog(w.Host.Services, pressure, "pressure", 1, 50, 0);
        (await WakeAsync(30, 70, 3)).Id.ShouldBe(pressure.Id);
        checks.ShouldBeEmpty();

        (await w.TickAsync()).RunId.ShouldNotBeNull("direct tick inside the window");
        async Task<WorktreeResidueCandidateCursor[]> CursorsAsync()
        {
            await using var db = w.Db();
            return await db.WorktreeResidueCandidateCursors.OrderBy(c => c.CandidateKey).ToArrayAsync();
        }
        var cursors = await CursorsAsync();
        cursors.ShouldNotBeEmpty();
        w.Settings.Value.Execute = true;
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var preview = await w.TickAsync(preview: true);
        (await w.RowAsync(preview.RunId, checkout)).ReasonCode.ShouldBe("would_release");
        JsonSerializer.Serialize(await CursorsAsync()).ShouldBe(JsonSerializer.Serialize(cursors));
        await w.AssertIntactAsync(checkout, before);
        (await w.BranchExistsAsync(checkout)).ShouldBeTrue();
        (await w.AttemptsAsync(checkout)).ShouldBeEmpty();
        (await w.OriginRefsAsync()).ShouldBe(origin);
    }

    [Test]
    public async Task C2672_LeaseDeferral()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync(s => s.MaxReleasesPerTick = 1, DesktopDisk.Configure);
        AlignClock(w);
        var a = await w.AddTaskAsync(ageHours: 60);
        var b = await w.AddTaskAsync();
        var bBytes = CheckoutBytes(b);
        var origin = await w.OriginRefsAsync();
        async Task AssertDeferredAsync(Guid? runId, string reason)
        {
            var cursor = await w.CheckCursorAsync(a);
            cursor.ShouldNotBeNull("busy work must leave the unseen queue");
            cursor.LastEvaluatedAt.ShouldBe(w.Now, "every deferral including resume");
            cursor.LastOutcomeKey!.ShouldStartWith("check|checked|0|");
            cursor.LastOutcomeKey.ShouldEndWith("|passed");
            cursor.NotBefore.ShouldBeNull();
            (await w.RetryCursorAsync(a)).ShouldBeNull("no refusal debt");
            var row = await w.RowAsync(runId, a);
            (row.Outcome, row.ReasonCode).ShouldBe(("Deferred", reason));
        }

        Guid id;
        DesktopLegacyReleasePolicyService.TickResult first;
        await using (await w.Harness.LeaseAsync())
        {
            first = await w.TickAsync();
            await AssertDeferredAsync(first.RunId, "repository_lease_required");
            (await w.RowAsync(first.RunId, b)).ReasonCode.ShouldBe("over_cap");
            first.Filed.ShouldBe(1);
            id = (await w.ReleasesAsync(a)).Single().Id;
            (await w.AttemptsAsync(a)).ShouldBeEmpty();
            await using var db = w.Db();
            DesktopDisk.AssertLog(w.Host.Services, await db.WorktreeResidueRuns.SingleAsync(r => r.Id == first.RunId),
                "ordinary", 1, 0, 1);
        }

        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await w.TickAsync();
        (await w.RowAsync(second.RunId, a)).ReasonCode.ShouldBe("over_cap");
        await w.AssertRetiredAsync(b, origin);
        (await w.CheckCursorAsync(b)).ShouldBeNull();
        await AssertMeasurementsAsync(w, second, 1, (b.Id, null, bBytes));
        await AssertMeasurementsAsync(w, first, 0);
        var probe = new WorkspaceAdmissionWaitProbe();
        w.Host.CommandInterceptor = probe;
        await w.Host.RestartServicesAsync();
        w.Host.RetirementCut.Cut = "registration-result";
        w.Host.RetirementCut.Pause = () =>
        {
            w.Host.RetirementCut.Pause = null;
            probe.Refuse = true;
            return Task.CompletedTask;
        };
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var third = await w.TickAsync();
        probe.Refuse.ShouldBeTrue("the journal cut fired");
        await AssertDeferredAsync(third.RunId, "workspace_admission_busy");
        var attempt = (await w.AttemptsAsync(a)).Single();
        attempt.RetirementId.ShouldBe(id);
        attempt.CommandIntentId.ShouldNotBeNull();
        attempt.DirectoryRemoved.ShouldBe(true);
        attempt.RegistrationRemoved.ShouldBe(true);
        attempt.BranchRemoved.ShouldBe(true);
        Directory.Exists(a.Path).ShouldBeFalse();
        (await w.RegisteredAsync(a.Path)).ShouldBeFalse();
        (await w.BranchExistsAsync(a)).ShouldBeFalse();
        (await w.ReleasesAsync(a)).Single().State.ShouldBe(WorktreeRetirementState.CommandStarted);
        await AssertMeasurementsAsync(w, third, 0);

        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var checks = new List<Guid>();
        DesktopLegacyReleasePolicyService.TickResult resume;
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            resume = await ObserveChecks(scope.ServiceProvider, checks).RunTickAsync(default);
            await AssertDeferredAsync(resume.RunId, "workspace_admission_busy");
        }
        checks.ShouldBeEmpty();
        await AssertMeasurementsAsync(w, resume, 0);
        probe.Refuse = false;
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var preview = await w.TickAsync(preview: true);
        (await w.RowAsync(preview.RunId, a)).ReasonCode.ShouldBe("would_release");
        await AssertMeasurementsAsync(w, preview, 0);
        w.Settings.Value.Execute = false;
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var dry = await w.TickAsync();
        (await w.RowAsync(dry.RunId, a)).ReasonCode.ShouldBe("would_release");
        await AssertMeasurementsAsync(w, dry, 0);
        w.Settings.Value.Execute = true;
        w.Clock.Advance(TimeSpan.FromSeconds(1));
        var finished = await w.TickAsync();
        (await w.RowAsync(finished.RunId, a)).RetirementId.ShouldBe(id);
        finished.Retired.ShouldBe(1);
        await w.AssertRetiredAsync(a, origin);
        var final = (await w.AttemptsAsync(a)).Single();
        (final.Id, final.CommandIntentId).ShouldBe((attempt.Id, attempt.CommandIntentId));
        await AssertMeasurementsAsync(w, finished, 1);
        new[] { first, second, third, resume, preview, dry, finished }.Select(t => t.RunId).Distinct().Count().ShouldBe(7);
    }

    private static string RescueRef(DesktopLegacyWorld.Handle task) => $"refs/heads/rescue/{task.Id:D}";

    private static string LocalTip(DesktopLegacyWorld.Handle task)
    {
        using var repo = new LibGit2Sharp.Repository(task.Path);
        return repo.Head.Tip.Sha;
    }

    private static void Publish(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, string destination)
    {
        using var repo = new LibGit2Sharp.Repository(w.Fixture.Repository);
        repo.Network.Push(repo.Network.Remotes["origin"], task.FullRef + ":" + destination);
    }

    private static async Task<AgentTask> OwnerAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task)
    {
        await using var db = w.Db();
        return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
    }

    private static void AssertMissingReportReceipt(TaskWorktreeRetirement release, string destination)
    {
        release.MissingReportReviewed.ShouldBeFalse();
        release.ReportDigest.ShouldBeNull();
        release.ResultPreservationPath.ShouldBeNull();
        release.DeliverablePreservationPath.ShouldBeNull();
        release.HandoffDispositionJson.ShouldBe("[]");
        release.ReleaseReason.ShouldContain("report missing");
        release.ReleaseReason.ShouldContain(destination);
        release.CallerIdentity.ShouldBe(SystemIdentity);
        release.CallerSessionId.ShouldBeNull();
        release.CallerTaskId.ShouldBeNull();
    }

    private static async Task AssertCompletedAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task,
        string origin, Guid? runId, Guid releaseId)
    {
        await w.AssertRetiredAsync(task, origin);
        var row = await w.RowAsync(runId, task);
        row.Outcome.ShouldBe("Removed");
        row.RetirementId.ShouldBe(releaseId);
        var attempt = (await w.AttemptsAsync(task)).Single();
        attempt.RetirementId.ShouldBe(releaseId);
        attempt.CommandIntentId.ShouldNotBeNull();
        attempt.SweepRunId.ShouldBe(runId);
    }

    [Test]
    public async Task C2672_NoReport()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        AlignClock(w);
        var a = await w.AddTaskAsync(t => t.Result = null, ageHours: 48);
        var owner = await OwnerAsync(w, a);
        var head = LocalTip(a);
        Publish(w, a, RescueRef(a));
        var origin = await w.OriginRefsAsync();
        Guid id;
        await using (await w.Harness.LeaseAsync())
        {
            var tick = await w.TickAsync();
            tick.Filed.ShouldBe(1, "published blank task at 48 hours");
            var receipt = (await w.ReleasesAsync(a)).Single();
            id = receipt.Id;
            receipt.DestinationFullRef.ShouldBe(a.FullRef, "own branch takes precedence over rescue");
            AssertMissingReportReceipt(receipt, a.FullRef);
            receipt.State.ShouldBe(WorktreeRetirementState.Released);
            receipt.TaskAttempt.ShouldBe(owner.Attempt);
            receipt.ReleasedTaskRevision.ShouldBe(owner.ConcurrencyToken);
            receipt.SourceSha.ShouldBe(head);
            receipt.TargetFullRef.ShouldBe("refs/heads/master");
            var current = await OwnerAsync(w, a);
            current.Result.ShouldBeNull();
            current.NextStage.ShouldBeNull();
            current.ConcurrencyToken.ShouldBe(owner.ConcurrencyToken);

            await using var scope = w.Host.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
            service.SnapshotStillValid(receipt, current).ShouldBeTrue();
            (await service.EvaluateEligibilityAsync(current, receipt, default)).Authorized.ShouldBeTrue();
            string? replay;
            try
            {
                replay = (await service.ReleaseSystemAsync(a.Id,
                    new(owner.ConcurrencyToken, head, receipt.ReleaseReason, []), default)).Id.ToString();
            }
            catch (ConflictException ex) { replay = ex.Code; }
            replay.ShouldBe(id.ToString(), "idempotent before claim");
        }
        var retired = await w.TickAsync();
        (await w.TickAsync()).Retired.ShouldBe(0);
        await AssertCompletedAsync(w, a, origin, retired.RunId, id);
    }

    private static async Task AssertHeldAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task,
        WorktreeResidueRunCandidate row, string reason, string before, string label)
    {
        (await w.ReleasesAsync(task)).Count.ShouldBe(0, label);
        (row.Outcome, row.ReasonCode).ShouldBe(("Held", reason), label);
        (await w.SnapshotAsync(task.Path)).ShouldBe(before, label);
        (await w.RegisteredAsync(task.Path)).ShouldBeTrue(label);
        (await w.BranchExistsAsync(task)).ShouldBeTrue(label);
    }

    private static async Task AssertPendingAsync(DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, string before)
    {
        (await w.ReleasesAsync(task)).Single().Active.ShouldBeTrue();
        (await w.SnapshotAsync(task.Path)).ShouldBe(before);
        (await w.RegisteredAsync(task.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(task)).ShouldBeTrue();
    }

    [Test]
    public async Task C2672_NoReportHolds()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        AlignClock(w);
        var late = await w.AddTaskAsync(t => t.Result = null, ageHours: 72);
        var original = await OwnerAsync(w, late);
        var before = await w.SnapshotAsync(late.Path);
        var control = await w.AddTaskAsync(shape: "base-only", ageHours: 60);
        Publish(w, control, RescueRef(control));
        var outside = Path.Combine(w.Fixture.Root, "deliverable");
        var cases = new Dictionary<string, Action<AgentTask>>
        {
            ["stage"] = t => t.NextStage = PipelineHandoffKind.Review,
            ["result file"] = t => t.ResultFilePath = outside,
            ["path"] = t => t.DeliverablePath = outside,
            ["bundle"] = t => t.DeliverableBundleDir = outside,
            ["pdf"] = t => t.DeliverablePdfPath = outside,
            ["ref"] = t => t.DeliverableRef = "refs/heads/deliverable",
            ["files"] = t => t.DeliverableFileCount = 1,
            ["young"] = t => t.CompletedAt = w.Now.AddHours(-48).AddTicks(10),
        };
        var held = new Dictionary<string, (DesktopLegacyWorld.Handle Task, string Snapshot)>();
        foreach (var (label, set) in cases)
        {
            var task = await w.AddTaskAsync(t => { t.Result = null; set(t); });
            held[label] = (task, await w.SnapshotAsync(task.Path));
        }
        var origin = await w.OriginRefsAsync();
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
            var declared = held["ref"].Task;
            var owner = await OwnerAsync(w, declared);
            var automatic = await Should.ThrowAsync<ConflictException>(() => service.ReleaseSystemAsync(declared.Id,
                new(owner.ConcurrencyToken, LocalTip(declared), "published"), default));
            automatic.Code.ShouldBe("handoff_pending");
            var manual = await Should.ThrowAsync<ConflictException>(() => service.ReleaseAsync(late.Id,
                new(original.ConcurrencyToken, LocalTip(late), null, true, "manual",
                    [new(null, WorktreeHandoffDispositionKind.MissingReviewed, null, null, "disposition")],
                    MissingReportReviewed: false), Operator, default));
            manual.Code.ShouldBe("handoff_pending");
            (await w.ReleasesAsync(late)).ShouldBeEmpty();
        }

        var fired = false;
        w.Host.RetirementCut.Cut = "release-after";
        w.Host.RetirementCut.Pause = async () =>
        {
            await using var db = w.Db();
            if (!await db.TaskWorktreeRetirements.AnyAsync(r => r.TaskId == late.Id)) return;
            w.Host.RetirementCut.Pause = null;
            fired = await db.AgentTasks.Where(t => t.Id == late.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Result, "late report")) == 1;
        };
        var checks = new List<Guid>();
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var tick = await ObserveChecks(scope.ServiceProvider, checks).RunTickAsync(default);
            fired.ShouldBeTrue("late report after a committed SYSTEM filing");
            (await w.AttemptsAsync(late)).Count(a => a.CommandIntentId != null).ShouldBe(0);
            var rows = (await w.RowsAsync(tick.RunId)).ToDictionary(r => r.TaskId!.Value);
            foreach (var (label, item) in held)
            {
                checks.Count(id => id == item.Task.Id).ShouldBe(0, label);
                await AssertHeldAsync(w, item.Task, rows[item.Task.Id], label == "young" ? "settling" : "report_missing",
                    item.Snapshot, label);
            }
            rows[late.Id].ReasonCode.ShouldBe("release_stale");
        }
        await w.AssertRetiredAsync(control, origin);
        (await w.ReleasesAsync(control)).Single().DestinationFullRef.ShouldBe("refs/heads/master");
        var receipt = (await w.ReleasesAsync(late)).Single();
        receipt.CommandIntentId.ShouldBeNull();
        receipt.MissingReportReviewed.ShouldBeFalse();
        w.Clock.Advance(TimeSpan.FromHours(25));
        await using (var scope = w.Host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
            (await service.TryRetireAsync(receipt, null, default)).Residue.ShouldBe("release_stale");
            var changed = await OwnerAsync(w, late);
            changed.Result.ShouldBe("late report");
            changed.ConcurrencyToken.ShouldBe(original.ConcurrencyToken);
            foreach (var label in new[] { "report", "stage", "ref" })
            {
                if (label != "report")
                {
                    changed.Result = null;
                    changed.NextStage = null;
                    cases[label](changed);
                }
                service.SnapshotStillValid(receipt, changed).ShouldBeFalse(label);
                (await service.EvaluateEligibilityAsync(changed, receipt, default)).Authorized.ShouldBeFalse(label);
            }
        }
        (await w.AttemptsAsync(late)).ShouldBeEmpty();
        await AssertPendingAsync(w, late, before);
        (await w.OriginRefsAsync()).ShouldBe(origin);
    }

    [Test]
    public async Task C2672_LateDeliverable()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var late = await w.AddTaskAsync(t => t.Result = null, ageHours: 60);
        var control = await w.AddTaskAsync(t => t.Result = null);
        const string output = "bin-test/a.dll";
        var classifier = w.Host.Services.GetRequiredService<WorktreeIgnoredContentClassifier>();
        classifier.Classify([output]).Disposable.ShouldContain(output);
        byte[] bytes = [42];
        foreach (var task in new[] { late, control })
        {
            Directory.CreateDirectory(Path.Combine(task.Path, "bin-test"));
            await File.WriteAllBytesAsync(Path.Combine(task.Path, output), bytes);
        }
        var deliverable = Path.Combine(late.Path, output);
        var origin = await w.OriginRefsAsync();
        await using var scope = w.Host.Services.CreateAsyncScope();
        var retirement = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        retirement.DesktopBoundaryAsync = async (site, id, ct) =>
        {
            if (site != "unsafe:retire-action" || id != late.Id) return;
            retirement.DesktopBoundaryAsync = null;
            // After the owner read, change only the declaration. The bytes and revision stay put.
            await using var db = w.Db();
            await db.AgentTasks.Where(t => t.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.DeliverablePath, deliverable), ct);
        };

        var tick = await scope.ServiceProvider.GetRequiredService<DesktopLegacyReleasePolicyService>()
            .RunTickAsync(default);

        var owner = await OwnerAsync(w, late);
        owner.DeliverablePath.ShouldBe(deliverable);
        var receipt = (await w.ReleasesAsync(late)).Single();
        owner.ConcurrencyToken.ShouldBe(receipt.ReleasedTaskRevision);
        AssertMissingReportReceipt(receipt, late.FullRef);
        var row = await w.RowAsync(tick.RunId, late);
        row.Outcome.ShouldBe("Refused", "a newly declared deliverable invalidates blank SYSTEM authority");
        row.ReasonCode.ShouldBe("retirement_receipt_mismatch");
        row.RetirementId.ShouldBe(receipt.Id);
        (await File.ReadAllBytesAsync(deliverable)).ShouldBe(bytes);
        (await w.RegisteredAsync(late.Path)).ShouldBeTrue();
        (await w.BranchExistsAsync(late)).ShouldBeTrue();
        await w.AssertRetiredAsync(control, origin);
    }

    [Test]
    public async Task C2672_Rescue()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var a = await w.AddTaskAsync(t => t.NextStage = PipelineHandoffKind.Review, "unpushed", ageHours: 60);
        var b = await w.AddTaskAsync(t => t.Result = "  ", "pushed-then-commit");
        var heads = new Dictionary<Guid, string>();
        foreach (var task in new[] { a, b })
        {
            heads[task.Id] = LocalTip(task);
            Publish(w, task, RescueRef(task));
        }
        var origin = await w.OriginRefsAsync();
        var tick = await w.TickAsync();
        tick.Filed.ShouldBe(2, "exact rescue for missing and behind source");
        foreach (var task in new[] { a, b })
        {
            var release = (await w.ReleasesAsync(task)).Single();
            release.DestinationFullRef.ShouldBe(RescueRef(task));
            release.SourceFullRef.ShouldBe(task.FullRef);
            release.SourceSha.ShouldBe(heads[task.Id]);
            release.TargetFullRef.ShouldBe("refs/heads/master");
            release.RemoteName.ShouldBe("origin");
            release.RemoteFingerprint.ShouldBe(w.Harness.Fingerprint);
            release.CallerIdentity.ShouldBe(SystemIdentity);
            if (task == a)
            {
                var handoff = JsonSerializer.Deserialize<WorktreeHandoffDispositionDto[]>(
                    release.HandoffDispositionJson, JsonSerializerOptions.Web)!.Single();
                handoff.Kind.ShouldBe(WorktreeHandoffDispositionKind.Superseded);
                handoff.NextStage.ShouldBe(PipelineHandoffKind.Review);
                handoff.Reason.ShouldContain(RescueRef(a));
                handoff.Reason.ShouldContain(heads[a.Id]);
            }
            else AssertMissingReportReceipt(release, RescueRef(b));
            await AssertCompletedAsync(w, task, origin, tick.RunId, release.Id);
        }
        tick.Retired.ShouldBe(2);
    }

    [Test]
    public async Task C2672_RescueRefusals()
    {
        await using var w = await DesktopLegacyWorld.CreateAsync();
        var rewound = await w.AddTaskAsync(shape: "unpushed", ageHours: 72);
        Publish(w, rewound, RescueRef(rewound));
        var before = await w.SnapshotAsync(rewound.Path);
        var control = await w.AddTaskAsync(ageHours: 60);
        var held = new Dictionary<string, (DesktopLegacyWorld.Handle Task, string Snapshot, string Reason)>();
        var faults = new Dictionary<string, LandingGitResult>();
        var seed = w.Fixture.SeedSha;
        foreach (var label in new[] { "none", "foreign", "short", "wrong tip", "behind", "dirty", "failed", "duplicate", "malformed" })
        {
            const string target = "containing-target";
            var task = label == "behind"
                ? await w.AddTaskAsync(t => t.MergeTargetRef = target, "pushed-then-commit")
                : await w.AddTaskAsync(shape: "unpushed");
            var head = LocalTip(task);
            head.ShouldNotBe(seed);
            var name = RescueRef(task);
            var exact = $"{head}\t{name}\n";
            var master = $"{seed}\trefs/heads/master\n";
            var reason = "unpushed";
            switch (label)
            {
                case "foreign": Publish(w, task, RescueRef(control)); break;
                case "short":
                    faults[task.FullRef] = new(0, master + $"{head}\trefs/heads/rescue/{task.Id8}\n", "");
                    break;
                case "wrong tip":
                    using (var remote = new LibGit2Sharp.Repository(w.Fixture.Remote))
                        remote.Refs.Add(name, new LibGit2Sharp.ObjectId(seed));
                    break;
                case "behind": Publish(w, task, "refs/heads/" + target); break;
                case "dirty":
                    Publish(w, task, name);
                    await File.WriteAllTextAsync(Path.Combine(task.Path, "untracked"), "x");
                    reason = "source_dirty";
                    break;
                case "failed":
                    faults[task.FullRef] = new(128, master + exact, "listing failed");
                    reason = "remote_unverified";
                    break;
                case "duplicate":
                    faults[task.FullRef] = new(0, master + exact + $"{seed}\t{name}\n", "");
                    reason = "remote_unverified";
                    break;
                case "malformed":
                    faults[task.FullRef] = new(0, master + exact + $"bad\t{name}\textra\n", "");
                    reason = "remote_unverified";
                    break;
            }
            held[label] = (task, await w.SnapshotAsync(task.Path), reason);
        }

        var hits = new HashSet<string>();
        w.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (DesktopLegacyWorld.Subcommand(args) == "ls-remote" && args.FirstOrDefault(faults.ContainsKey) is { } source)
            {
                hits.Add(source);
                return Task.FromResult<LandingGitResult?>(faults[source]);
            }
            return Task.FromResult<LandingGitResult?>(null);
        };
        var fired = false;
        var origin = await w.OriginRefsAsync();
        w.Host.RetirementCut.Cut = "release-after";
        w.Host.RetirementCut.Pause = async () =>
        {
            if ((await w.ReleasesAsync(rewound)).Count == 0) return;
            w.Host.RetirementCut.Pause = null;
            using (var remote = new LibGit2Sharp.Repository(w.Fixture.Remote))
            {
                remote.Refs.Add(RescueRef(rewound), new LibGit2Sharp.ObjectId(seed), true);
                remote.Refs.Add(rewound.FullRef, new LibGit2Sharp.ObjectId(LocalTip(rewound)));
            }
            origin = await w.OriginRefsAsync();
            fired = true;
        };
        var tick = await w.TickAsync();
        w.Fixture.Git.BeforeCommand = null;
        fired.ShouldBeTrue("exact rescue reached the committed release cut");
        hits.Order().ShouldBe(faults.Keys.Order());
        var rows = (await w.RowsAsync(tick.RunId)).ToDictionary(r => r.TaskId!.Value);
        foreach (var (label, item) in held)
            await AssertHeldAsync(w, item.Task, rows[item.Task.Id], item.Reason, item.Snapshot, label);

        var row = rows[rewound.Id];
        row.Outcome.ShouldBe("Refused");
        row.ReasonCode.ShouldBe("remote_no_longer_contains_source");
        var receipt = (await w.ReleasesAsync(rewound)).Single();
        receipt.DestinationFullRef.ShouldBe(RescueRef(rewound));
        row.RetirementId.ShouldBe(receipt.Id);
        var attempt = (await w.AttemptsAsync(rewound)).Single();
        attempt.CommandIntentId.ShouldNotBeNull();
        attempt.DirectoryRemoved.ShouldBe(false);
        attempt.RegistrationRemoved.ShouldBe(false);
        attempt.BranchRemoved.ShouldBe(false);
        (await w.RetryCursorAsync(rewound))!.NotBefore!.Value.ShouldBeGreaterThan(w.Now);
        await AssertPendingAsync(w, rewound, before);
        await w.AssertRetiredAsync(control, origin);

        // Bypass selection to exercise the filing transaction's own destination allowlist.
        var direct = await w.AddTaskAsync(shape: "base-only");
        var owner = await OwnerAsync(w, direct);
        await using var scope = w.Host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var foreign = await Should.ThrowAsync<ConflictException>(() => service.ReleaseSystemAsync(direct.Id,
            new(owner.ConcurrencyToken, LocalTip(direct), "system", DestinationFullRef: RescueRef(rewound)), default));
        foreign.Code.ShouldBe("remote_unverified");
        (await w.ReleasesAsync(direct)).ShouldBeEmpty();
        (await w.OriginRefsAsync()).ShouldBe(origin);
    }

    private static AgentTask Bare(Guid id, DateTime now, Action<AgentTask>? seed = null)
    {
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "C0824 S4a other", Goal = "fixture", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, CompletedAt = now,
        };
        seed?.Invoke(task);
        return task;
    }

    private static AgentTaskLanding Landing(Guid id, Guid taskId, DateTime now, bool active) => new()
    {
        Id = id, TaskId = taskId, SchemaVersion = 1, Active = active,
        RepositoryPath = "/c0824/repo", WorktreePath = "/c0824/trees/x", CommonDirectory = "/c0824/repo",
        GitDirectory = "/c0824/repo/.git", SourceFullRef = "refs/heads/feat/x", TargetFullRef = "refs/heads/master",
        OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
        RecoveryRefPrefix = $"refs/antiphon/land/{taskId:N}/{id:N}", CreatedAt = now, UpdatedAt = now,
    };

    /// <summary>V-24 "throws": the insert of one task's release fails.</summary>
    private sealed class ThrowOnRelease(Guid taskId) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context?.ChangeTracker.Entries<TaskWorktreeRetirement>()
                    .Any(e => e.State == EntityState.Added && e.Entity.TaskId == taskId) == true)
                throw new DbUpdateException("c0824 injected release insert failure");
            return ValueTask.FromResult(result);
        }
    }
}
