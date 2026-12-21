using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using System.Data.Common;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1719. A Failed task with a clean, origin-equal mirror loses its runner seat after the
/// janitor idle bound. A dirty, unpushed or unknown mirror keeps the seat and one attention
/// row. Blocked, standing and warm-pool sessions are left alone. Release uses the generation-bound
/// runner slot command. The qualified terminal-seat coordinator stays off in this harness,
/// which is the production default of TerminalRunnerSeatRelease:AutomaticEnabled.
/// </summary>
[Category("Integration")]
[NotInParallel]
public sealed class GhostSeatReleaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unresolved_input_keeps_the_recipient_until_matching_prompt_and_idle(bool recorded)
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        await world.SeedFailedAsync(30, recorded ? Mirror("equal", false) : null, null);
        var body = await world.InterruptInputAsync(enqueue: true);
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty("Sent without a verdict still owns its recipient");
        await world.ConfirmInputAsync(body);
        world.Advance(TimeSpan.FromMinutes(9));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
    }

    [Test]
    public async Task Delivery_owns_the_gate_before_its_first_queue_write()
    {
        await using var world = await World.StartAsync(runner: MirrorRunner.Create());
        await world.SeedFailedAsync(30, null, null);
        var gate = world.Queue.GetLock(world.SessionId);
        await gate.WaitAsync();
        try { await world.RetireAsync(); }
        finally { gate.Release(); }
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem();
    }

    [Test]
    public async Task Release_keeps_the_recipient_gate_until_the_runner_answers()
    {
        await using var world = await World.StartAsync(runner: MirrorRunner.Create());
        await world.SeedFailedAsync(30, null, null);
        var gate = world.Queue.GetLock(world.SessionId);
        bool? held = null;
        world.Client.ReleaseSlotOverride = () =>
        {
            held = !gate.Wait(0);
            if (held == false) gate.Release();
            throw new HttpRequestException("lost release reply");
        };
        await world.RetireAsync();
        held.ShouldBe(true);
        gate.CurrentCount.ShouldBe(1);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Release_audit_cannot_stop_a_successor_generation(bool lostReply)
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), null);
        world.Client.ReleaseSlotOverride = async () =>
        {
            // The runner stopped the old generation. Its successor is registered on the
            // server before the acknowledgement, or before the next runner inventory.
            await world.ReplaceGenerationAsync();
            if (lostReply) throw new HttpRequestException("release acknowledgement lost");
            return new SessionRunnerSessionDto(world.SessionId, null, task.CreatedAt, "Exited",
                0, AgentExitReason.KilledByRequest, 0, AcceptedStartedAt: task.CreatedAt);
        };

        await world.RetireAsync();
        world.Directory.Runner.Releases.ShouldHaveSingleItem();
        if (lostReply)
        {
            (await world.PendingReleaseIntentsAsync()).ShouldHaveSingleItem();
            await world.ReconcileAsync();
        }
        (await world.PendingReleaseIntentsAsync()).ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.AgentStatusAsync()).ShouldBe(AgentStatus.Idle);
    }

    [Test]
    public async Task Lost_ghost_reply_requires_inventory_from_the_original_registration_store()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), null);
        world.Client.ReleaseSlotOverride = () => throw new HttpRequestException("release acknowledgement lost");
        await world.RetireAsync();
        world.Directory.Runner.Releases.ShouldHaveSingleItem();
        (await world.PendingReleaseIntentsAsync()).ShouldBe([world.SessionId]);

        // After restart, server2 registers a different store with an empty inventory.
        var replacement = MirrorRunner.Create();
        replacement.Client = new FakeSessionRunnerClient();
        replacement.StoreId.ShouldNotBe(world.Directory.Runner.StoreId);
        await world.ReconcileAsync(new SlotDirectory(replacement.Client, replacement));
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.PendingReleaseIntentsAsync()).ShouldBe([world.SessionId]);
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(0);

        // The same empty list from the original store can settle the lost reply.
        await world.ReconcileAsync();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.PendingReleaseIntentsAsync()).ShouldBeEmpty();
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
    }

    [Test]
    [Arguments("legacy")]
    [Arguments("store")]
    [Arguments("generation")]
    public async Task Conflicting_pending_intent_cannot_authorize_a_ghost_command(string conflict)
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), null);
        var store = conflict == "store" ? Guid.NewGuid() : world.Directory.Runner.StoreId;
        var generation = conflict == "generation" ? task.CreatedAt.AddHours(-1) : task.CreatedAt;
        var message = conflict == "legacy" ? "operator release"
            : FormattableString.Invariant($"[ghost-seat-v1 {store:N} {generation:O}]\nearlier attempt");
        await world.PendingIntentAsync(message);
        world.Client.ReleaseSlotOverride = () => throw new HttpRequestException("release acknowledgement lost");

        await world.RetireAsync();
        var sent = world.Directory.Runner.Releases.Count;
        await world.ReplaceGenerationAsync();
        await world.ReconcileAsync();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        sent.ShouldBe(0, "a conflicting pending obligation must veto the command before sending");
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(0);
    }

    [Test]
    public async Task Ghost_acknowledgement_does_not_claim_another_generation_added_in_flight()
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), null);
        world.Client.ReleaseSlotOverride = async () =>
        {
            await world.PendingIntentAsync(FormattableString.Invariant(
                $"[ghost-seat-v1 {world.Directory.Runner.StoreId:N} {task.CreatedAt.AddHours(1):O}]\nother attempt"));
            return new SessionRunnerSessionDto(world.SessionId, null, task.CreatedAt, "Exited",
                0, AgentExitReason.KilledByRequest, 0, AcceptedStartedAt: task.CreatedAt);
        };
        await world.RetireAsync();
        world.Directory.Runner.Releases.ShouldHaveSingleItem();
        (await world.PendingReleaseIntentsAsync()).ShouldBe([world.SessionId]);
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Five_unprovable_seats_cannot_starve_the_next_candidate(bool throws)
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        for (var i = 0; i < 6; i++)
            await world.SeedFailedAsync(30, Mirror("equal", false), null);
        var pull = runner.Transcript;
        var unprovable = new HashSet<Guid>();
        runner.Transcript = async id =>
        {
            if (unprovable.Count < 5) unprovable.Add(id);
            if (!unprovable.Contains(id)) return await pull(id);
            if (throws) throw new IOException("reader unavailable");
            return (await pull(id)) with { Readiness = null };
        };

        await world.RetireAsync();
        unprovable.Count.ShouldBe(5);
        runner.Reads.Count.ShouldBe(5);
        runner.Releases.ShouldBeEmpty();
        // Longer than the mirror cooldown. A fixed order plus cooldown still starves the sixth.
        world.Advance(TimeSpan.FromMinutes(2));
        await world.RetireAsync();
        runner.Reads.Count.ShouldBeLessThanOrEqualTo(10);
        unprovable.ShouldNotContain(runner.Releases.ShouldHaveSingleItem().Seat.SessionId);
    }

    [Test]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Grok, false)]
    [Arguments(AgentKind.Codex, true)]
    public async Task Native_tailers_prove_the_idle_bound_and_preserve_unstamped_heartbeat(AgentKind kind, bool heartbeat)
    {
        var runner = MirrorRunner.Create();
        var boundary = new CandidateReadBoundary { FailHeartbeat = heartbeat };
        await using var world = await World.StartAsync(boundary, runner);
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), null, kind: kind);
        using var temp = new ReportTempWorkspace();
        await using var native = new GhostNativeSeat(temp.Path, world.SessionId, task.CreatedAt, kind);
        await native.StartAsync(heartbeat ? Now.UtcDateTime : null);
        await world.BindTranscriptAsync(native);
        await world.ActivityAsync("session", 9);
        await world.RetireAsync();
        runner.Releases.ShouldBeEmpty();
        if (heartbeat)
        {
            native.Snapshot().CodexTokenCountAt.ShouldBe(Now.UtcDateTime);
            boundary.FailedStamps.ShouldBe(1);
            world.Advance(TimeSpan.FromMinutes(9));
            await world.RetireAsync();
            runner.Releases.ShouldBeEmpty();
            boundary.FailedStamps.ShouldBe(2);
        }
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        runner.Releases.ShouldHaveSingleItem().Seat.SessionId.ShouldBe(world.SessionId);
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task Native_reader_refuses_unread_partial_and_malformed_suffixes(AgentKind kind)
    {
        using var temp = new ReportTempWorkspace();
        await using var native = new GhostNativeSeat(temp.Path, Guid.NewGuid(), Now.UtcDateTime, kind);
        await native.StartAsync();
        native.Snapshot().Readiness.ShouldNotBeNull().Status.ShouldBe("Ready");
        await File.AppendAllTextAsync(native.FilePath, "{");
        native.Snapshot().Readiness.ShouldNotBeNull().Status.ShouldNotBe("Ready");
        await native.PollAsync();
        native.Snapshot().Readiness.ShouldNotBeNull().Status.ShouldNotBe("Ready");
        await File.AppendAllTextAsync(native.FilePath, "malformed}\n");
        await native.PollAsync();
        native.Snapshot().Readiness.ShouldNotBeNull().Status.ShouldNotBe("Ready");
    }

    [Test]
    public async Task Reply_cannot_reuse_a_prior_clean_observation_after_the_workspace_changed()
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        var task = await world.SeedFailedAsync(300, Mirror("equal", false), null, AgentTaskStatus.Blocked);
        runner.Answer = runner.Answer with { Dirty = true };
        await world.ReplyAndFailAtCeilingAsync(task.Id, previouslyObserved: true);
        world.Advance(TimeSpan.FromMinutes(10));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        runner.Reads.ShouldHaveSingleItem();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Duplicate_pull_with_fresh_Codex_heartbeat_and_failed_stamp_keeps_the_seat()
    {
        var runner = MirrorRunner.Create();
        var boundary = new CandidateReadBoundary { FailHeartbeat = true };
        await using var world = await World.StartAsync(boundary, runner);
        await world.SeedFailedAsync(30, null, null);
        var pull = runner.Transcript;
        runner.Transcript = async id => (await pull(id)) with { CodexTokenCountAt = Now.UtcDateTime };
        await world.RetireAsync();
        boundary.FailedStamps.ShouldBe(1);
        world.Client.SlotReleases.ShouldBeEmpty();
        boundary.FailHeartbeat = false;
        world.Advance(TimeSpan.FromMinutes(10));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem();
    }

    [Test]
    public async Task Missing_local_object_never_fetches_or_pins_the_advertised_tip()
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        await world.SeedFailedAsync(30, null, null);
        var fingerprint = runner.Git.EndpointFingerprint;
        runner.Git.EndpointFingerprint = new string('f', 64);
        await world.RetireAsync();
        runner.Reads.ShouldBeEmpty();
        runner.Git.EndpointFingerprint = fingerprint;
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        runner.Reads.ShouldHaveSingleItem().RemoteSha.ShouldBe(runner.Tip);
        runner.Git.Fetches.ShouldBeEmpty();
        world.Client.SlotReleases.ShouldHaveSingleItem();
    }

    [Test]
    public async Task Replied_debug_task_failed_at_ceiling_releases_its_idle_clean_runner_seat()
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        var task = await world.SeedFailedAsync(300, null, null, AgentTaskStatus.Blocked);
        await world.ReplyAndFailAtCeilingAsync(task.Id);
        world.Advance(TimeSpan.FromMinutes(9));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        runner.Reads.ShouldBeEmpty();

        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId,
            "a deadline failure has no settlement mirror record, but this runner can prove clean equality");
        var read = runner.Reads.ShouldHaveSingleItem();
        read.Publish.ShouldBeFalse();
        read.Branch.ShouldBe(task.WorktreeBranch);
        read.RemoteSha.ShouldBe(runner.Tip);
        read.Seat.ShouldBe(new GhostSeatBinding(world.SessionId, task.Id, task.RemoteWorktreePath!,
            runner.StoreId, task.CreatedAt));
        var released = runner.Releases.ShouldHaveSingleItem().Seat;
        released.Revision.ShouldNotBeNull();
        released.ShouldBe(read.Seat! with { Revision = released.Revision });
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.AgentStatusAsync()).ShouldBe(AgentStatus.Stopped);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Failed);
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);
        (await world.HeldAsync()).ShouldBeEmpty();
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(1);
        world.Client.KillCalls.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task Old_runner_cannot_authorize_release_with_an_unbound_clean_answer()
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        await world.SeedFailedAsync(30, Mirror("equal", false), null);
        runner.EchoSeat = false;
        await world.RetireAsync();
        runner.Reads.ShouldHaveSingleItem();
        world.Client.SlotReleases.ShouldBeEmpty();
        (await world.PendingReleaseIntentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Failed_without_settlement_evidence_waits_for_positive_read_only_proof()
    {
        var runner = MirrorRunner.Create();
        await using var world = await World.StartAsync(runner: runner);
        var task = await world.SeedFailedAsync(45, null, AgentTaskFailureCode.AuthenticationRequired);
        var fullRef = "refs/heads/" + task.WorktreeBranch;
        runner.Git.RemoteRefs.Remove(fullRef);
        await world.RetireAsync();
        runner.Reads.ShouldBeEmpty("a missing origin ref must not be compared with the dispatch baseline");
        runner.Git.RemoteRefs[fullRef] = runner.Tip;
        var transcript = runner.Transcript;
        runner.Transcript = async id => (await transcript(id)) with { AcceptedStartedAt = Now.UtcDateTime };
        world.Advance(TimeSpan.FromMinutes(11));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty("a replacement session cannot inherit this release");
        runner.Transcript = transcript;
        runner.Reads.Clear();
        var clean = runner.Answer;
        foreach (var held in new[] { clean with { Dirty = true }, clean with { Relation = "descends" },
            clean with { Tip = new string('c', 40) }, clean with { Refusal = "inspection_unavailable" } })
        {
            world.Advance(TimeSpan.FromMinutes(11));
            runner.Answer = held;
            await world.RetireAsync();
            world.Client.SlotReleases.ShouldBeEmpty();
            (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        }
        runner.Answer = clean;
        world.Advance(TimeSpan.FromMinutes(11));
        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId);
        runner.Reads.Count.ShouldBe(5);
        runner.Reads.ShouldAllBe(request => !request.Publish);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task Unconfirmed_failed_seat_flags_thirty_minutes_without_open_work_on_its_existing_attention_row()
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(29, null, null);
        (await world.HeldAsync()).ShouldHaveSingleItem().Evidence.ShouldNotContain("no open task");
        world.Advance(TimeSpan.FromMinutes(2));
        var item = (await world.HeldAsync()).ShouldHaveSingleItem();
        item.Title.ShouldBe("session state unknown: release unconfirmed");
        item.Evidence.ShouldContain("no open task");
        item.Evidence.ShouldContain("31 min");
        item.Evidence.ShouldContain("server2");
        await world.SeedOlderOpenOwnerAsync(task, AgentTaskStatus.Blocked);
        (await world.HeldAsync()).ShouldHaveSingleItem().Evidence.ShouldNotContain("no open task");
    }

    [Test]
    [Arguments("transcript")]
    [Arguments("session")]
    [Arguments("codex")]
    public async Task Completed_followup_resets_idle_until_ten_minutes_after_last_activity(string activity)
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        await world.ActivityAsync(activity, minutesAgo: 9);

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty("V-1: a completed followup restarts the idle clock");
        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(1, "V-1: release at the activity idle bound");
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task Failed_owner_temporarily_blocked_during_candidate_read_keeps_the_seat()
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        boundary.BeforeRead = () => world.ChangeStatusAsync(task.Id, AgentTaskStatus.Blocked);
        boundary.OnRead = () => world.ChangeStatusAsync(task.Id, AgentTaskStatus.Failed);

        await world.RetireAsync();

        boundary.BeforeCalls.ShouldBe(1, "G05: change status after owner and busy snapshots, before candidate SQL");
        boundary.Calls.ShouldBe(1, "restore Failed only after the candidate SQL snapshot is fixed");
        boundary.MaterializedStatuses.ShouldBe([AgentTaskStatus.Blocked]);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Failed,
            "later guards see Failed, so they cannot mask a missing candidate-status guard");
        world.Client.SlotReleases.ShouldBeEmpty("G05: the materialized Blocked candidate cannot authorize release");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        world.Stopper.Killed.ShouldBeEmpty();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId,
            "a fresh Failed snapshot releases the otherwise eligible seat on the next sweep");
    }

    [Test]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    [Arguments(AgentTaskStatus.Blocked)]
    public async Task Older_open_owner_closed_after_busy_snapshot_keeps_the_seat_for_this_sweep(AgentTaskStatus status)
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var failed = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        var older = await world.SeedOlderOpenOwnerAsync(failed, status);
        boundary.OnRead = () => world.ChangeStatusAsync(older, AgentTaskStatus.Succeeded);

        await world.RetireAsync();

        boundary.Calls.ShouldBe(1, "G07: the newer Failed task remains the current owner and reaches candidate loading");
        boundary.MaterializedStatuses.ShouldBe([AgentTaskStatus.Failed]);
        (await world.StatusAsync(older)).ShouldBe(AgentTaskStatus.Succeeded,
            "the later open-task query cannot mask a missing busy-snapshot guard");
        world.Client.SlotReleases.ShouldBeEmpty("G07: an agent busy in this sweep's snapshot keeps its seat");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        world.Stopper.Killed.ShouldBeEmpty();

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldHaveSingleItem().SessionId.ShouldBe(world.SessionId,
            "the next sweep observes the closed older owner and releases the eligible seat");
    }

    [Test]
    [Arguments("dirty")]
    [Arguments("unpushed")]
    [Arguments("unknown")]
    public async Task Mirror_changed_after_candidate_read_keeps_the_seat(string shape)
    {
        var boundary = new CandidateReadBoundary();
        await using var world = await World.StartAsync(boundary);
        var task = await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        boundary.OnRead = () => world.ChangeMirrorAsync(task.Id, shape switch
        {
            "dirty" => Mirror("equal", true),
            "unpushed" => Mirror("descends", false),
            _ => null,
        });

        await world.RetireAsync();

        boundary.Calls.ShouldBe(1, "V-2: change the record after the candidate snapshot was taken");
        world.Client.SlotReleases.ShouldBeEmpty("V-2: stale clean evidence cannot authorize release");
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task One_sweep_releases_at_most_five_seats_and_the_next_sweep_drains_the_remainder()
    {
        await using var world = await World.StartAsync();
        for (var i = 0; i < 7; i++)
            await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(5, "V-3: runner API calls are bounded per sweep");
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(7, "V-3: deferred seats remain eligible next sweep");
        world.Client.SlotReleases.Select(r => r.SessionId).Distinct().Count().ShouldBe(7);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    public async Task C2078_Repeated_ghost_sweeps_keep_only_one_intent_for_a_lost_reply()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        world.Client.ReleaseSlotOverride = () => throw new HttpRequestException("runner response lost");
        for (var i = 0; i < 3; i++)
            await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(3);

        world.Directory.Offline = true;
        await world.SeedFailedAsync(30, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);
        var neverSent = world.SessionId;
        for (var i = 0; i < 3; i++)
        {
            world.Advance(TimeSpan.FromSeconds(5));
            await world.RetireAsync();
        }

        world.Client.SlotReleases.Count.ShouldBe(3, "no request reached the offline runner");
        world.Directory.OfflineResolves.ShouldBe(6, "both seats reached release on all three offline sweeps");
        var intents = await world.PendingReleaseIntentsAsync();
        intents.ShouldBe([world.Client.SlotReleases[0].SessionId],
            "both lost replies and offline sweeps preserve only the one outstanding obligation");
        intents.ShouldNotContain(neverSent);

        world.Directory.Offline = false;
        world.Client.ReleaseSlotOverride = null;
        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(5, "the next eligible sweep releases both seats");
        (await world.PendingReleaseIntentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Held_attention_describes_conditional_release_and_preservation()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(9, Mirror("equal", false), AgentTaskFailureCode.CompletedWithoutProgress);

        var row = (await world.HeldAsync()).ShouldHaveSingleItem();
        row.Evidence.ShouldContain("10 idle minutes");
        row.Evidence.ShouldContain("dirty, unpushed or unknown");
        row.Evidence.ShouldNotContain("never killed");
        row.Evidence.ShouldContain("mirror=clean-equal");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Automatic_coordinator_owns_both_hold_and_release_without_force_fallback(bool held)
    {
        await using var f = await RunnerSeatReleaseFixture.CreateAsync(AgentTaskStatus.Failed);
        await f.EditAsync((task, agent) =>
        {
            task.CompletedAt = f.Now.AddMinutes(-30);
            task.CompletionProgressEvidenceJson = Evidence(task.Id, Mirror("equal", false));
            agent.PoolIdleSince = f.Now.AddMinutes(-30);
        });
        if (held)
            f.Wire.Qualified = f.Wire.Qualified with { Status = TerminalSeatQualificationStatus.Working, Token = null };
        using (var scope = f.Harness.Provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IOptions<TerminalRunnerSeatReleaseOptions>>()
                .Value.AutomaticEnabled.ShouldBeTrue();
            scope.ServiceProvider.GetRequiredService<TerminalRunnerSeatReleaseService>()
                .OwnsAutomaticPath(await f.TaskAsync()).ShouldBeTrue();
        }

        await f.SweepAsync(janitor: true);
        await f.SweepAsync(janitor: true);

        f.Wire.ForceCommands.ShouldBe(0, "V-5: the ghost janitor never falls through the coordinator");
        f.Wire.ConditionalCommands.ShouldBe(held ? 0 : 1, "V-5: no gap and no double release");
        f.RecordedStops.Killed.ShouldBeEmpty();
        await using var db = f.Db();
        var release = await db.RunnerSeatReleases.SingleAsync();
        if (held)
            release.ReasonCode.ShouldBe("Working");
        else
        {
            release.State.ShouldBe(RunnerSeatReleaseState.Confirmed);
            release.OutcomeCode.ShouldBe(nameof(TerminalSeatReleaseOutcome.Released));
        }
    }

    [Test]
    public async Task Clean_equal_failed_seat_is_released_after_the_idle_bound()
    {
        await using var world = await World.StartAsync();
        var task = await world.SeedFailedAsync(idleMinutes: 9, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);

        world.Advance(TimeSpan.FromMinutes(1));
        await world.RetireAsync();

        world.Client.SlotReleases.Count.ShouldBe(1);
        world.Client.SlotReleases[0].SessionId.ShouldBe(world.SessionId);
        world.Client.KillCalls.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(1);

        await world.RetireAsync();
        world.Client.SlotReleases.Count.ShouldBe(1);
    }

    [Test]
    public async Task Other_failed_code_with_a_clean_equal_mirror_is_released_after_the_bound()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 10, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.AuthenticationRequired);

        await world.RetireAsync();

        world.Client.SlotReleases.Count.ShouldBe(1);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Stopped);
    }

    [Test]
    public async Task Dirty_mirror_keeps_the_seat_and_one_attention_item()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: true),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=dirty");
        (await world.IncidentCountAsync(AgentIncidentKind.RunnerSlotForceReleased)).ShouldBe(0);
    }

    [Test]
    public async Task Unpushed_mirror_keeps_the_seat_and_one_attention_item()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("descends", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress);

        await world.RetireAsync();
        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=unpushed");
    }

    [Test]
    [Arguments("absent")]
    [Arguments("inspection")]
    public async Task Unknown_mirror_keeps_the_seat(string shape)
    {
        await using var world = await World.StartAsync();
        var mirror = shape == "inspection"
            ? Mirror("equal", dirty: false, inspection: "inspection_unavailable")
            : null;
        await world.SeedFailedAsync(idleMinutes: 30, mirror: mirror,
            failure: AgentTaskFailureCode.CompletedWithoutProgress);
        if (shape == "absent") world.Directory.Runner.Git.RemoteRefs.Clear();

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        var rows = await world.HeldAsync();
        rows.Count.ShouldBe(1);
        rows[0].Evidence.ShouldContain("mirror=unknown");
    }

    [Test]
    public async Task Blocked_task_is_untouched()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: false),
            failure: null, status: AgentTaskStatus.Blocked);

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.TaskStatusAsync()).ShouldBe(AgentTaskStatus.Blocked);
        (await world.HeldAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Standing_agent_is_untouched()
    {
        await using var world = await World.StartAsync();
        await world.SeedFailedAsync(idleMinutes: 30, mirror: Mirror("equal", dirty: false),
            failure: AgentTaskFailureCode.CompletedWithoutProgress, alwaysOn: true);

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Warm_pooled_session_is_unchanged()
    {
        await using var world = await World.StartAsync();
        await world.SeedWarmOnlyAsync(idleMinutes: 15);
        await world.SeedTranscriptAsync();

        await world.RetireAsync();

        world.Client.SlotReleases.ShouldBeEmpty();
        world.Client.KillCalls.ShouldBe(0);
        world.Stopper.Killed.ShouldBeEmpty();
        (await world.SessionStatusAsync()).ShouldBe(SessionStatus.Running);
        (await world.AgentStatusAsync()).ShouldBe(AgentStatus.Idle);
    }

    private static RemoteSyncEvidence Mirror(string relation, bool dirty, string? inspection = null) =>
        new(1, RemoteSettlementSyncState.Synchronized, ObservedSha: new string('a', 40),
            ConfirmedSha: new string('a', 40), MirrorSha: new string('a', 40),
            MirrorRelation: relation, MirrorDirty: dirty, MirrorInspection: inspection);

    private static string? Evidence(Guid taskId, RemoteSyncEvidence? mirror) =>
        mirror is null ? null : TaskProgressJson.SerializeEvidence(new CompletionProgressEvidence(
            1, CompletionProgressAssessment.NoAttributedProgress, "runner_reported_commit_not_pushed",
            RemoteSync: mirror with { FullRef = "refs/heads/" + RemoteWorkspaceService.OwnedBranch(taskId) }));

    internal sealed class World : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly ServiceProvider _provider;
        private readonly string _connectionString;
        private readonly FakeTimeProvider _clock;
        public FakeSessionRunnerClient Client { get; }
        public SlotDirectory Directory { get; }
        public RecordingSessionStopper Stopper { get; }
        public Guid SessionId { get; private set; }
        public Guid AgentId { get; private set; }
        private Guid _taskId;

        private World(IsolatedTestSchema schema, ServiceProvider provider, string connectionString,
            FakeTimeProvider clock, FakeSessionRunnerClient client, SlotDirectory directory, RecordingSessionStopper stopper)
        {
            _schema = schema;
            _provider = provider;
            _connectionString = connectionString;
            _clock = clock;
            Client = client;
            Directory = directory;
            Stopper = stopper;
        }

        public static async Task<World> StartAsync(CandidateReadBoundary? boundary = null, MirrorRunner? runner = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var clock = new FakeTimeProvider(Now);
            var timers = new JumpingClock(clock);
            var client = new FakeSessionRunnerClient();
            runner ??= MirrorRunner.Create();
            var directory = new SlotDirectory(client, runner);
            var stopper = new RecordingSessionStopper { StopsSessionsIn = schema.ConnectionString };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(schema.ConnectionString).AddInterceptors(timers.DbInterceptor);
                if (boundary is not null) o.AddInterceptors(boundary);
            });
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton<TimeProvider>(timers);
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new DelegationSettings
            {
                PoolReservedForCallerMinutes = 2,
                PoolIdleRetireMinutes = 60,
                PoolMaxIdlePerDirectory = 3,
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
            services.AddSingleton<ISessionRunnerDirectory>(directory);
            runner.Client = client;
            services.AddMemoryCache(options => options.Clock = new CacheClock(clock));
            services.AddSingleton<ISessionRunnerClient>((IPhoneHomeRunnerClient)(object)runner);
            services.AddSingleton<ITaskProgressGit>(runner.Git);
            services.AddSingleton(Options.Create(new SessionStateSettings()));
            services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
            services.AddSingleton<SessionStateStore>();
            services.AddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
            services.AddSingleton<SessionRuntimeActionCoordinator>();
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-c1719-wt"),
            });
            services.AddSingleton(new SeatOccupancyState());
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();
            var provider = services.BuildServiceProvider();
            return new World(schema, provider, schema.ConnectionString, clock, client, directory, stopper);
        }

        public async Task RetireAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            await dispatcher.RetireIdleWarmAgentsAsync(CancellationToken.None);
        }

        public async Task PendingIntentAsync(string message)
        {
            await using var db = Open();
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(), SessionId = SessionId, Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
                Severity = AlertSeverity.Warning, FailureReason = "pending:server2", Message = message,
                CreatedAt = _clock.GetUtcNow().UtcDateTime.AddMinutes(-15),
            });
            await db.SaveChangesAsync();
        }

        public async Task BindTranscriptAsync(GhostNativeSeat native)
        {
            Directory.Runner.InspectedTranscript = Directory.Runner.Transcript = _ => Task.FromResult(native.Snapshot());
            await using var db = Open();
            var snapshot = native.Snapshot();
            snapshot.Entries.Select(e => e.Kind).ShouldBe([TranscriptKinds.UserPrompt, TranscriptKinds.TurnEnd]);
            var rows = await db.TranscriptEntries.Where(e => e.AgentSessionId == SessionId)
                .OrderBy(e => e.Sequence).ToListAsync();
            foreach (var (row, entry) in rows.Zip(snapshot.Entries))
            {
                row.Uuid = entry.Uuid;
                row.Text = entry.Text;
                row.Role = entry.Role;
            }
            await db.SaveChangesAsync();
        }

        public async Task DeliverAsync(GhostNativeSeat native)
        {
            const string body = "Please verify this result.";
            await using var db = Open();
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = SessionId, Body = body,
                CreatedAt = _clock.GetUtcNow().UtcDateTime, Sequence = 1,
            });
            await db.SaveChangesAsync();
            var runtime = _provider.GetRequiredService<AgentSessionRuntime>();
            var adapter = new FakeAgentProtocolAdapter
            {
                AcceptedStartedAt = native.Snapshot().AcceptedStartedAt, DialogGuardEnabled = true, ClaudeComposerChrome = true,
                BeforeInput = (input, ct) => native.Runtime.SendInputAsync(SessionId, input, ct),
                OnSubmitted = async submitted =>
                {
                    await native.AppendPromptAsync(submitted);
                    await runtime.CatchUpTranscriptAsync(SessionId, default);
                },
            };
            runtime.Register(SessionId, adapter);
            var timers = (JumpingClock)_provider.GetRequiredService<TimeProvider>();
            await timers.DriveAsync(Queue.FlushSessionAsync(SessionId, default));
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == SessionId);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
            row.LastDeliveryGeneration.ShouldBe(native.Snapshot().AcceptedStartedAt);
            var receipt = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == SessionId && t.Sequence == 3);
            receipt.Kind.ShouldBe(TranscriptKinds.UserPrompt);
            receipt.Text.ShouldBe(body);
            native.Runtime.GetWorkingVerdict(SessionId).ShouldBe(TranscriptWorkingState.WorkingVerdict.Working);
        }

        public async Task ReplaceGenerationAsync()
        {
            await using var db = Open();
            await db.AgentSessions.Where(s => s.Id == SessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.StartedAt, Now.UtcDateTime));
        }

        public async Task ReconcileAsync(SlotDirectory? directory = null)
        {
            await using var db = Open();
            await RunnerSlotService.ReconcilePendingReleasesAsync(directory ?? Directory, new RunnerSlotStore(db),
                new EfUnitOfWork(db), default, _clock);
        }

        public SessionMessageQueueService Queue => _provider.GetRequiredService<SessionMessageQueueService>();

        public async Task<string> InterruptInputAsync(bool enqueue)
        {
            await using var db = Open();
            if (enqueue)
            {
                db.SessionQueuedMessages.Add(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = SessionId, Body = "Please verify this result.",
                    CreatedAt = _clock.GetUtcNow().UtcDateTime, Sequence = 1,
                });
                await db.SaveChangesAsync();
            }
            var generation = (await db.AgentSessions.SingleAsync(s => s.Id == SessionId)).StartedAt;
            var adapter = new FakeAgentProtocolAdapter
            {
                AcceptedStartedAt = generation, DialogGuardEnabled = true, ClaudeComposerChrome = true,
                ThrowOnSend = new InputDeliveryUncertainException(SessionId),
            };
            _provider.GetRequiredService<AgentSessionRuntime>().Register(SessionId, adapter);
            await Queue.FlushSessionAsync(SessionId, default);
            var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == SessionId);
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            row.DeliveryAttempts.ShouldBe(1);
            row.LastDeliveryGeneration.ShouldBe(generation);
            row.LastDeliveryBaselineSequence.ShouldBe(2);
            row.DeliveryVerdict.ShouldBeNull();
            return row.Body;
        }

        public async Task ConfirmInputAsync(string body)
        {
            await ActivityAsync("reply", 0, body);
            await Queue.FlushSessionAsync(SessionId, default);
            await using var db = Open();
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == SessionId);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            row.DeliveryAttempts.ShouldBe(1);
        }

        public async Task ReplyAndFailAtCeilingAsync(Guid id, bool previouslyObserved = false)
        {
            await using var scope = _provider.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            await dispatcher.Replies!.AnswerAsync(id, "Continue", CancellationToken.None);
            (await TaskStatusAsync()).ShouldBe(AgentTaskStatus.Working);
            await using var db = Open();
            await ConfirmInputAsync(await InterruptInputAsync(enqueue: false));
            (await dispatcher.FailOverdueTasksAsync(CancellationToken.None)).ShouldBe(1);
            var failed = await db.AgentTasks.SingleAsync(t => t.Id == id);
            failed.FailureReason.ShouldNotBeNull();
            failed.FailureReason.ShouldContain("240-minute ceiling for role Debug");
            if (!previouslyObserved) failed.CompletionProgressEvidenceJson.ShouldBeNull();
            (await AgentStatusAsync()).ShouldBe(AgentStatus.Idle);
            (await dispatcher.ReleaseUnownedPoolDelegatesAsync(CancellationToken.None)).ShouldBe(0);
            Stopper.Killed.ShouldBeEmpty();
        }

        public async Task<AgentTask> SeedFailedAsync(
            int idleMinutes, RemoteSyncEvidence? mirror, AgentTaskFailureCode? failure,
            AgentTaskStatus status = AgentTaskStatus.Failed, bool alwaysOn = false,
            AgentKind kind = AgentKind.ClaudeCode, string? root = null)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            SessionId = Guid.NewGuid();
            AgentId = Guid.NewGuid();
            _taskId = Guid.NewGuid();
            var cardId = Guid.NewGuid();
            var directory = root is null ? "/work/worktrees/" + RemoteWorkspaceService.MirrorName(_taskId)
                : Path.Combine(root, RemoteWorkspaceService.MirrorName(_taskId));
            await using var db = Open();
            var projectId = Guid.NewGuid();
            var boardId = Guid.NewGuid();
            var columnId = Guid.NewGuid();
            db.Projects.Add(new Project { Id = projectId, Name = "c1719-" + projectId.ToString("N"), CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "c1719", CreatedAt = now, UpdatedAt = now });
            db.BoardColumns.Add(new BoardColumn
            {
                Id = columnId,
                BoardId = boardId,
                Name = "Doing",
                StateKey = "doing",
                CardStatus = CardStatus.InProgress,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.Cards.Add(new Card
            {
                Id = cardId,
                BoardId = boardId,
                BoardColumnId = columnId,
                Identifier = "C1719-" + cardId.ToString("N")[..8],
                Title = "CARD-1719",
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "fake",
                AgentKind = kind,
                Status = SessionStatus.Running,
                RunnerId = "server2",
                RunnerStoreId = Guid.NewGuid(),
                RunnerCwd = directory,
                Cwd = directory,
                Cols = 120,
                Rows = 30,
                CreatedAt = now.AddMinutes(-idleMinutes - 1),
                StartedAt = now.AddMinutes(-idleMinutes - 1),
                LastSeenAt = now.AddMinutes(-idleMinutes),
            });
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = RemoteWorkspaceService.MirrorName(_taskId),
                Slug = RemoteWorkspaceService.MirrorName(_taskId),
                WorkingDirectory = directory,
                Details = "Ghost seat delegate.",
                Status = AgentStatus.Idle,
                Kind = kind,
                ModelLevel = AgentModelLevel.Medium,
                PoolClaudeEffort = ClaudeLaunchArgs.Effort(AgentModelLevel.Medium),
                IsPoolDelegate = true,
                AlwaysOn = alwaysOn,
                PoolIdleSince = now.AddMinutes(-idleMinutes),
                PersistentSessionId = SessionId.ToString("D"),
                LaunchEnvJson = "{}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            var task = new AgentTask
            {
                Id = _taskId,
                RootTaskId = _taskId,
                Title = "CARD-1719 ghost",
                Goal = "the ghost seat",
                Role = AgentTaskRole.Code,
                AgentKind = kind,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = directory,
                WorktreePath = directory,
                WorktreeBranch = RemoteWorkspaceService.OwnedBranch(_taskId),
                RunnerId = "server2",
                AgentId = AgentId,
                AgentSessionId = SessionId,
                Status = status,
                CardId = cardId,
                FailureCode = failure,
                FailureReason = "runner_reported_commit_not_pushed",
                CompletionProgressEvidenceJson = Evidence(_taskId, mirror),
                Attempt = 1,
                CreatedAt = now.AddMinutes(-idleMinutes - 1),
                DispatchedAt = now.AddMinutes(-idleMinutes),
                CompletedAt = status == AgentTaskStatus.Blocked ? null : now.AddMinutes(-idleMinutes),
            };
            var runner = Directory.Runner;
            var session = db.AgentSessions.Local.Single();
            var agent = db.Agents.Local.Single();
            session.RunnerStoreId = runner.StoreId;
            task.Role = AgentTaskRole.Debug;
            task.RemoteWorktreePath = directory;
            var fullRef = "refs/heads/" + task.WorktreeBranch;
            runner.Git.RemoteRefs[fullRef] = runner.Tip;
            task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new(1, task.CreatedAt, task.CreatedAt,
                new("/repo", "/repo/.git", task.Id, directory, fullRef, root is null ? new string('a', 40) : runner.Tip,
                    new(ProgressRemoteState.Missing, EndpointFingerprint: runner.Git.EndpointFingerprint)), null));
            if (status == AgentTaskStatus.Blocked)
            {
                agent.Status = AgentStatus.Running;
                agent.PoolIdleSince = null;
                task.FailureReason = null;
            }
            Client.GetOverride = (id, _) => Task.FromResult(new SessionRunnerSessionDto(
                id, 431, session.StartedAt, "Running", null, AgentExitReason.Unknown, 0,
                AcceptedStartedAt: session.StartedAt));
            runner.InspectedTranscript = runner.Transcript = async id =>
            {
                await using var read = Open();
                var accepted = (await read.AgentSessions.SingleAsync(s => s.Id == id)).StartedAt;
                var rows = await read.TranscriptEntries.Where(t => t.AgentSessionId == id)
                    .OrderBy(t => t.Sequence).ToListAsync();
                var entries = rows.Select(t => new SessionRunnerTranscriptEvent(id, t.Sequence, t.Kind,
                    t.Uuid, t.ParentUuid, null, t.Role, t.Text, t.ToolName, t.ToolInput, t.ToolUseId, t.ToolIsError,
                    t.StopReason)).ToList();
                return new(id, entries, entries.Last().Sequence, AcceptedStartedAt: accepted,
                    Readiness: new("Ready", "c2094", entries.Count, entries.Count));
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            await SeedTranscriptAsync();
            return task;
        }

        public async Task SeedWarmOnlyAsync(int idleMinutes)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            SessionId = Guid.NewGuid();
            AgentId = Guid.NewGuid();
            var directory = "/work/worktrees/task-warm";
            await using var db = Open();
            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                RunnerId = "server2",
                RunnerStoreId = Guid.NewGuid(),
                RunnerCwd = directory,
                Cwd = directory,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = "task-warm",
                Slug = "task-warm",
                WorkingDirectory = directory,
                Details = "Warm pool delegate.",
                Status = AgentStatus.Idle,
                Kind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                PoolClaudeEffort = ClaudeLaunchArgs.Effort(AgentModelLevel.Medium),
                IsPoolDelegate = true,
                PoolIdleSince = now.AddMinutes(-idleMinutes),
                PoolReservedForRootTaskId = Guid.NewGuid(),
                PersistentSessionId = SessionId.ToString("D"),
                LaunchEnvJson = "{}",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedTranscriptAsync()
        {
            var at = _clock.GetUtcNow().UtcDateTime.AddMinutes(-20);
            await using var db = Open();
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 1,
                Kind = TranscriptKinds.UserPrompt,
                Text = "Keep working",
                CreatedAt = at,
            });
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 2,
                Kind = TranscriptKinds.TurnEnd,
                StopReason = "end_turn",
                CreatedAt = at.AddMinutes(1),
            });
            await db.SaveChangesAsync();
        }

        public void Advance(TimeSpan elapsed) => _clock.Advance(elapsed);

        public async Task ActivityAsync(string activity, int minutesAgo, string prompt = "operator followup")
        {
            await using var db = Open();
            var at = _clock.GetUtcNow().UtcDateTime.AddMinutes(-minutesAgo);
            if (activity == "session")
            {
                await db.AgentSessions.Where(s => s.Id == SessionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(s => s.LastSeenAt, at));
                return;
            }
            if (activity == "codex")
            {
                await db.AgentSessions.Where(s => s.Id == SessionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(s => s.CodexTokenCountAt, at));
                return;
            }
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = SessionId,
                Sequence = 3, Kind = TranscriptKinds.UserPrompt, Text = prompt, CreatedAt = at.AddSeconds(-1) });
            db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = SessionId,
                Sequence = 4, Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = at });
            await db.SaveChangesAsync();
        }

        public async Task ChangeMirrorAsync(Guid taskId, RemoteSyncEvidence? mirror)
        {
            var evidence = Evidence(taskId, mirror);
            await using var db = Open();
            await db.AgentTasks.Where(t => t.Id == taskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CompletionProgressEvidenceJson, evidence));
        }

        public async Task<Guid> SeedOlderOpenOwnerAsync(AgentTask failed, AgentTaskStatus status)
        {
            await using var db = Open();
            var older = new AgentTask
            {
                Id = Guid.NewGuid(), Title = "older open owner", Goal = "keep the agent busy",
                AgentId = AgentId, AgentSessionId = SessionId, Status = status,
                CreatedAt = failed.CreatedAt.AddMinutes(-1),
                DispatchedAt = failed.DispatchedAt!.Value.AddMinutes(-1),
            };
            db.AgentTasks.Add(older);
            await db.SaveChangesAsync();
            return older.Id;
        }

        public async Task ChangeStatusAsync(Guid taskId, AgentTaskStatus status)
        {
            await using var db = Open();
            await db.AgentTasks.Where(t => t.Id == taskId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status));
        }

        public async Task<AgentTaskStatus> StatusAsync(Guid taskId)
        {
            await using var db = Open();
            return await db.AgentTasks.Where(t => t.Id == taskId).Select(t => t.Status).SingleAsync();
        }

        public async Task<SessionStatus> SessionStatusAsync()
        {
            await using var db = Open();
            return (await db.AgentSessions.SingleAsync(s => s.Id == SessionId)).Status;
        }

        public async Task<AgentTaskStatus> TaskStatusAsync()
        {
            await using var db = Open();
            return (await db.AgentTasks.SingleAsync(t => t.Id == _taskId)).Status;
        }

        public async Task<AgentStatus> AgentStatusAsync()
        {
            await using var db = Open();
            return (await db.Agents.SingleAsync(a => a.Id == AgentId)).Status;
        }

        public async Task<int> IncidentCountAsync(AgentIncidentKind kind)
        {
            await using var db = Open();
            return await db.AgentIncidents.CountAsync(i => i.Kind == kind && i.SessionId == SessionId);
        }

        public async Task<Guid?[]> PendingReleaseIntentsAsync()
        {
            await using var db = Open();
            return await db.AgentIncidents.Where(i => i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
                    && i.FailureReason == "pending:server2")
                .Select(i => i.SessionId).ToArrayAsync();
        }

        public async Task<List<AttentionItemDto>> HeldAsync()
        {
            await using var db = Open();
            var attention = await new AttentionService(new AttentionStore(db),
                new AttentionServiceTests.FakeRunnerClient(),
                Options.Create(new SupervisionSettings()),
                Options.Create(new DelegationSettings { PoolIdleRetireMinutes = 60 }),
                _clock,
                NullLogger<AttentionService>.Instance,
                attention: Options.Create(new AttentionSettings { SeatWatchEnabled = true }))
                .GetAsync(CancellationToken.None, includeProgressProbe: false);
            return attention.Items.Where(i => i.Kind == AttentionKind.FailedTaskSessionHeld).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
        }

        private AppDbContext Open() => new(TestDbFixture.CreateDbContextOptions(_connectionString));
    }

    // A real database read returns the old candidate snapshot while another writer commits
    // new settlement evidence. No production hook or timing race is needed for this witness.
    internal sealed class CandidateReadBoundary : DbCommandInterceptor, IMaterializationInterceptor
    {
        public Func<Task>? BeforeRead { get; set; }
        public Func<Task>? OnRead { get; set; }
        public int BeforeCalls { get; private set; }
        public int Calls { get; private set; }
        public List<AgentTaskStatus> MaterializedStatuses { get; } = [];
        private bool _captureMaterialization;
        public bool FailHeartbeat { get; set; }
        public int FailedStamps { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (FailHeartbeat && command.CommandText.Contains("SET \"CodexTokenCountAt\""))
            {
                FailedStamps++;
                throw new IOException("simulated heartbeat write failure");
            }
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (BeforeRead is { } callback && IsCandidateRead(command))
            {
                BeforeRead = null;
                BeforeCalls++;
                await callback();
            }
            return result;
        }

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (_captureMaterialization && entity is AgentTask task)
                MaterializedStatuses.Add(task.Status);
            return entity;
        }

        // ListTasksByIdsAsync binds "ids". Earlier retire queries do too, so this is the
        // AgentTasks primary-key read (the old dispatcher local was "ownerIds").
        private static bool IsCandidateRead(DbCommand command)
        {
            var sql = command.CommandText;
            if (!sql.Contains("\"AgentTasks\"", StringComparison.Ordinal)
                || !sql.Contains(".\"Id\"", StringComparison.Ordinal))
                return false;
            return command.Parameters.Cast<DbParameter>()
                .Any(p => ParameterStem(p.ParameterName) is "ids" or "ownerIds");
        }

        private static string ParameterStem(string name)
        {
            var core = name.TrimStart('@');
            if (core.StartsWith("__", StringComparison.Ordinal))
                core = core[2..];
            var end = 0;
            while (end < core.Length && char.IsLetter(core[end]))
                end++;
            return core[..end];
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            _captureMaterialization = IsCandidateRead(command);
            if (OnRead is { } callback && _captureMaterialization)
            {
                OnRead = null;
                Calls++;
                await callback();
            }
            return result;
        }
    }

    private sealed class CacheClock(TimeProvider clock) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }

    public class MirrorRunner : System.Reflection.DispatchProxy
    {
        internal static MirrorRunner Create() =>
            (MirrorRunner)(object)Create<IPhoneHomeRunnerClient, MirrorRunner>();

        internal FakeSessionRunnerClient Client { get; set; } = null!;
        internal FakeTaskProgressGit Git { get; } = new();
        internal Guid StoreId { get; } = Guid.NewGuid();
        internal string Tip { get; set; } = new('b', 40);
        internal Func<PhoneHomeWorkspacePublishRequest, Task<PhoneHomeWorkspacePublishResponse>>? Inspect { get; set; }
        internal List<PhoneHomeWorkspacePublishRequest> Reads { get; } = [];
        internal PhoneHomeWorkspacePublishResponse Answer { get; set; } = new(new string('b', 40), "equal", true, false, false, null);
        internal bool EchoSeat { get; set; } = true;
        internal List<GhostSlotReleaseRequest> Releases { get; } = [];
        internal Func<Guid, Task<SessionRunnerTranscriptDto>> Transcript { get; set; } = null!;
        internal Func<Guid, Task<SessionRunnerTranscriptDto>> InspectedTranscript { get; set; } = null!;

        private async Task<PhoneHomeWorkspacePublishResponse> InspectAsync(PhoneHomeWorkspacePublishRequest read)
        {
            if (!EchoSeat || read.Seat is not { } seat) return Answer;
            var snapshot = await InspectedTranscript(seat.SessionId);
            var revision = snapshot.Readiness is { BindingId: { } binding } ready
                ? new GhostSeatRevision(0, binding, ready.ParsedThrough, snapshot.LastSequence) : null;
            return Answer with { Seat = seat with { Revision = revision } };
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_" + nameof(IPhoneHomeRunnerClient.RegistrationStoreId))
                return StoreId;
            if (method.Name == nameof(IPhoneHomeRunnerClient.PublishWorkspaceAsync))
            {
                var read = (PhoneHomeWorkspacePublishRequest)args![0]!;
                Reads.Add(read);
                if (Inspect is not null) return Inspect(read);
                return InspectAsync(read);
            }
            if (method.Name == nameof(IPhoneHomeRunnerClient.ReleaseGhostSlotAsync))
            {
                var release = (GhostSlotReleaseRequest)args![0]!;
                Releases.Add(release);
                return Client.ReleaseSlotAsync(release.Seat.SessionId, release.Reason, (CancellationToken)args[1]!);
            }
            if (method.Name == nameof(ISessionRunnerClient.GetTranscriptAsync))
                return Transcript((Guid)args![0]!);
            return method.Invoke(Client, args);
        }
    }

    internal sealed class SlotDirectory(FakeSessionRunnerClient client, MirrorRunner runner) : ISessionRunnerDirectory
    {
        public MirrorRunner Runner { get; } = runner;
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerDescriptor?>(new("server2", "server2", "linux", null,
                true, true, false, 6, new("UnixPty", "unix", "test", false, [],
                    Features: [RunnerCapabilityFeatures.WorkspacePublishV1, RunnerCapabilityFeatures.GhostSeatReleaseV2], RunnerStoreId: Runner.StoreId)));
        public bool Offline { get; set; }
        public int OfflineResolves { get; private set; }
        public ISessionRunnerClient Local => client;
        public ISessionRunnerClient Resolve(string? runnerId)
        {
            if (!Offline)
                return (IPhoneHomeRunnerClient)(object)Runner;
            OfflineResolves++;
            throw new ServiceUnavailableException("Runner is offline.", PhoneHomeProblemTypes.Unavailable);
        }
        public IReadOnlyList<string> KnownRunnerIds => ["server2"];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
        public Guid? GetLiveStoreId(string? runnerId) => Runner.StoreId;
    }
}
