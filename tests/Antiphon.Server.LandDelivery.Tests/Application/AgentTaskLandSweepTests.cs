using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Git = LibGit2Sharp;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0331 S2: the sweep re-enqueues pending lands this process does not hold.
/// Isolated schema, fake clock, real queue. Only the tree cases run Git.
/// </summary>
[Category("Integration")]
[ClassDataSource<AgentTaskLandSweepTests.CarrierHistory>(Shared = SharedType.PerClass)]
public class AgentTaskLandSweepTests(AgentTaskLandSweepTests.CarrierHistory history)
{
    private readonly MockEventBus _events = new();

    // One object database, immutable tips. Distinct commit messages make picked copies
    // differ by SHA even when they share both the original parent and the original tree.
    public sealed class CarrierHistory : IDisposable
    {
        internal readonly string Root = Directory.CreateTempSubdirectory("carrier-").FullName;
        internal readonly Dictionary<string, (string Reviewed, string Published, string Target)> Tips = new();
        internal readonly List<string> Missing = [];

        public CarrierHistory()
        {
            using var repo = new Git.Repository(Git.Repository.Init(Root));
            var author = new Git.Signature("fixture", "fixture@example.invalid", DateTimeOffset.UnixEpoch);
            var objects = repo.ObjectDatabase;
            var number = 0;
            Git.Commit Change(Git.Commit? parent, string file, string text)
            {
                var tree = parent is null ? new Git.TreeDefinition() : Git.TreeDefinition.From(parent.Tree);
                using var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                tree.Add(file, objects.CreateBlob(bytes), Git.Mode.NonExecutableFile);
                return objects.CreateCommit(author, author, $"change {++number}", objects.CreateTree(tree),
                    parent is null ? [] : [parent], false);
            }

            // Three identical context lines make both appends have the same patch id.
            const string before = "x\nx\nx\n", after = before + "x\n";
            var start = Change(null, "lines", before);
            var x = Change(start, "lines", after);
            var picked = Change(start, "lines", after);
            var revert = Change(picked, "lines", before);
            var xy = Change(x, "second", "y\n");
            var onlyY = Change(revert, "second", "y\n");
            var both = Change(picked, "second", "y\n");
            Tips["picked-reverted"] = (xy.Sha, onlyY.Sha, Change(onlyY, "lines", after).Sha);
            Tips["fully-picked"] = (xy.Sha, both.Sha, Change(both, "lines", before).Sha);
            Tips["same-line-twice"] = (Change(x, "lines", after + "x\n").Sha, picked.Sha, picked.Sha);
            Tips["x-revert-x"] = (Change(Change(x, "lines", before), "lines", after).Sha, revert.Sha, revert.Sha);
            var edited = Change(start, "config", "a:\nb: 2\n");
            Tips["whitespace"] = (Change(start, "config", "a:\n  b: 2\n").Sha, edited.Sha, edited.Sha);
            var many = start;
            for (var i = 0; i < 8; i++)
            {
                many = Change(many, "number", $"{i}\n");
                Missing.Add(many.Sha);
            }
            Tips["many-missing"] = (many.Sha, picked.Sha, picked.Sha);
        }

        public void Dispose() => GitFixtureCleanup.Delete(Root);
    }

    [Test]
    [ParallelLimiter<GitProcessSpawnLimit>]
    [Arguments("picked-reverted")]
    [Arguments("whitespace")]
    [Arguments("same-line-twice")]
    [Arguments("x-revert-x")]
    [Arguments("fully-picked")]
    [Arguments("many-missing")]
    public Task Carrier_tree_at_publication_decides_closure(string scenario) => CheckCarrierAsync(scenario, history);

    [Test]
    [Arguments("first-parent")]
    [Arguments("merge")]
    [Arguments("all-picked")]
    [Arguments("partial-pick")]
    [Arguments("unrelated-reset")]
    [Arguments("edited")]
    [Arguments("reviewed-merge")]
    [Arguments("bad-cherry")]
    [Arguments("short-cherry")]
    [Arguments("failed-cherry")]
    [Arguments("failed-tree")]
    [Arguments("unreadable-tree")]
    [Arguments("new-carrier")]
    [Arguments("different-owner-tip")]
    [Arguments("not-ancestor")]
    [Arguments("indirect-ancestor")]
    [Arguments("missing-patch")]
    [Arguments("unknown-patches")]
    [Arguments("unreadable")]
    [Arguments("wrong-target")]
    [Arguments("invalid-receipt")]
    [Arguments("replacement")]
    [Arguments("another-attempt")]
    public Task Carrier_publication_closes_only_the_proven_pending_recovery(string scenario) => CheckCarrierAsync(scenario);

    private async Task CheckCarrierAsync(string scenario, CarrierHistory? real = null)
    {
        var published = real?.Tips[scenario].Published ?? Published;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        await using var caller = scenario == "all-picked"
            ? await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = false, ConnectionString = schema.ConnectionString })
            : null;
        if (caller is not null) await caller.MarkWorkingAsync();
        // The tracked request timestamp must round-trip through PostgreSQL on the owner.
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var now = clock.GetUtcNow().UtcDateTime;
        var owner = await SeedPendingAsync(db, startedAt: now, attempt: 1);
        owner.LandRequestedAt = now.AddDays(-2);
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, RequestedAt = owner.LandRequestedAt.Value,
            State = LandRequestState.NeedsResolution, Attempt = 1, SchemaVersion = 2, LastProgressAt = now,
            ExpectedSourceSha = real?.Tips[scenario].Reviewed ?? (scenario is "first-parent" or "merge" ? Published : Reviewed),
            RecoveryMode = LandRecoveryMode.AdoptReviewedSource,
            RecoveryPatchesContained = scenario switch { "missing-patch" => false, "unknown-patches" => null, _ => true },
            RecoveryUncontainedPatches = scenario == "missing-patch" ? new string('b', 40) : "",
            RepositoryPathSnapshot = owner.RepoPath, SourceFullRefSnapshot = "refs/heads/" + owner.WorktreeBranch,
            TargetFullRefSnapshot = "refs/heads/master", ParentSessionId = caller?.SessionId,
            ReplyTo = caller is null ? AgentTaskReplyTo.None : AgentTaskReplyTo.Session,
        };
        owner.CurrentLandRequestId = request.Id;
        db.AgentTaskLandRequests.Add(request);
        var carrier = await SeedPendingAsync(db);
        carrier.Role = AgentTaskRole.Merge;
        carrier.LandRequestedAt = null;
        var op = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = carrier.Id, RepositoryPath = carrier.RepoPath!,
            CommonDirectory = "common", WorktreePath = carrier.WorktreePath!, GitDirectory = "git",
            SourceFullRef = "refs/heads/" + carrier.WorktreeBranch, OriginalSourceSha = published,
            TargetFullRef = scenario == "wrong-target" ? "refs/heads/other" : "refs/heads/master",
            TargetBeforeSha = new string('b', 40), VerifiedSourceSha = published,
            RemoteFingerprint = new string('c', 64), RemoteConfirmedAt = now, VerifiedAt = now,
            SourcePinned = true, TargetPinned = true, VerificationPassed = true,
            ObservedRemoteTargetSha = published, ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
            Phase = LandPhase.Complete, Publication = LandPublicationOutcome.Landed,
        };
        op.DestinationFullRef = op.TargetFullRef;
        op.RecoveryRefPrefix = $"refs/antiphon/land/{carrier.Id:N}/{op.Id:N}";
        if (scenario == "invalid-receipt") op.ConfirmationMethod = null;
        if (scenario == "new-carrier")
        {
            var other = (AgentTaskLanding)db.Entry(op).CurrentValues.ToObject();
            other.Id = Guid.NewGuid();
            other.Active = false;
            other.OriginalSourceSha = other.VerifiedSourceSha = other.ObservedRemoteTargetSha = First;
            other.RecoveryRefPrefix = $"refs/antiphon/land/{carrier.Id:N}/{other.Id:N}";
            other.RemoteConfirmedAt = now.AddMinutes(-1);
            db.AgentTaskLandings.Add(other);
        }
        else db.AgentTaskLandings.Add(op);
        await db.SaveChangesAsync();
        var replacementId = Guid.NewGuid();
        var git = new CarrierGit(scenario, owner.WorktreeBranch!, async () =>
        {
            db.Database.CurrentTransaction.ShouldBeNull();
            if (scenario == "unreadable") clock.Advance(TimeSpan.FromMinutes(5));
            if (scenario is not ("replacement" or "another-attempt")) return;
            await using var other = CreateContext(schema);
            var previous = await other.AgentTaskLandRequests.SingleAsync();
            var current = await other.AgentTasks.SingleAsync(t => t.Id == owner.Id);
            if (scenario == "another-attempt")
            {
                previous.Attempt++;
                current.LandAttempt++;
                await other.SaveChangesAsync();
                return;
            }
            previous.IsPending = false;
            previous.State = LandRequestState.Superseded;
            await other.SaveChangesAsync();
            current.CurrentLandRequestId = replacementId;
            current.LandRequestedAt = now;
            other.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = replacementId, TaskId = owner.Id, RequestedAt = now, State = LandRequestState.Queued,
            });
            await other.SaveChangesAsync();
        }, real);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, clock, git: git);
        var census = new AgentTaskStore(db);
        (await census.LoadListCandidatesAsync(null, null, false, null, true, default)).Single().Id.ShouldBe(owner.Id);

        await land.SweepAsync(default);

        if (scenario is "wrong-target" or "invalid-receipt")
        {
            git.Leases.ShouldBe(0);
            git.Calls.ShouldBe(0);
        }
        if (scenario is "not-ancestor" or "new-carrier" or "unreadable")
        {
            git.Leases.ShouldBe(1);
            var calls = git.Calls;
            calls.ShouldBeGreaterThan(0);
            clock.Advance(TimeSpan.FromSeconds(5));
            await CreateLand(db, queue, clock, git: git).SweepAsync(default);
            git.Leases.ShouldBe(1);
            git.Calls.ShouldBe(calls);
            if (scenario == "new-carrier")
            {
                db.AgentTaskLandings.Add(op);
                await db.SaveChangesAsync();
            }
            else clock.Advance(TimeSpan.FromMinutes(5));
            await CreateLand(db, queue, clock, git: git).SweepAsync(default);
            git.Leases.ShouldBe(2);
            git.Calls.ShouldBeGreaterThan(calls);
        }
        queue.PendingCount.ShouldBe(0);
        var pending = await census.LoadListCandidatesAsync(null, null, false, null, true, default);
        if (scenario == "edited")
        {
            await new AgentTaskLandMonitorService(new AgentTaskLandMonitorStore(db), new EfUnitOfWork(db),
                new EfRowLocks(db), clock, Options.Create(new DelegationSettings()), _events).SweepAsync(default);
        }
        var stored = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == request.Id);
        if (scenario is "first-parent" or "merge" or "all-picked" or "new-carrier" or "fully-picked")
        {
            stored.State.ShouldBe(LandRequestState.Superseded);
            stored.IsPending.ShouldBeFalse();
            pending.ShouldBeEmpty();
            (await new AgentTaskLandMonitorStore(db).ListPendingRequestIdsAsync(default)).ShouldBeEmpty();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == owner.Id);
            task.Status.ShouldBe(AgentTaskStatus.Succeeded);
            task.LandVerifyFilter.ShouldBeNull();
            await land.SweepAsync(default);
            var terminal = await db.AgentTaskEvents.AsNoTracking().SingleAsync();
            terminal.Id.ShouldBe(stored.TerminalEventId!.Value);
            terminal.Type.ShouldBe(AgentTaskEventType.LandSuperseded);
            terminal.IsLandTerminal.ShouldBeTrue();
            terminal.AgentTaskId.ShouldBe(owner.Id);
            terminal.LandRequestId.ShouldBe(request.Id);
            terminal.Detail.ShouldContain(published);
            terminal.Detail.ShouldContain(carrier.Id.ToString("N"));
            var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync();
            note.SourceEventId.ShouldBe(terminal.Id);
            note.Kind.ShouldBe(LandNotificationKind.Outcome);
            if (caller is null) note.State.ShouldBe(LandNotificationState.NotRequired);
            else await AssertCallerReceiptAsync(db, caller, note);
            return;
        }
        if (scenario == "replacement")
            (await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == replacementId)).State.ShouldBe(LandRequestState.Queued);
        else
        {
            stored.State.ShouldBe(LandRequestState.NeedsResolution);
            stored.IsPending.ShouldBeTrue();
            if (scenario == "many-missing")
                stored.ReconciliationError.ShouldBe($"Reviewed commits missing from refs/heads/master: {string.Join(",", history.Missing.Take(5))}, ... and 3 more");
            else if (real is not null)
            {
                var reason = stored.ReconciliationError.ShouldNotBeNull();
                reason.ShouldContain("tree");
                reason.ShouldContain(published);
                reason.ShouldNotContain("unreadable");
            }
            if (scenario is "unreadable" or "failed-cherry" or "bad-cherry" or "short-cherry" or "failed-tree" or "unreadable-tree")
                stored.ReconciliationError.ShouldNotBeNull().ShouldContain("unreadable");
            if (scenario == "another-attempt") stored.Attempt.ShouldBe(2);
            if (scenario is "partial-pick" or "edited" or "unrelated-reset" or "reviewed-merge")
            {
                var reason = stored.ReconciliationError.ShouldNotBeNull();
                reason.ShouldContain(Reviewed);
                if (scenario is "edited" or "unrelated-reset") reason.ShouldContain(First);
                else reason.ShouldNotContain(First);
            }
        }
        pending.Single().CurrentLandRequestId.ShouldBe(scenario == "replacement" ? replacementId : request.Id);
        stored.TerminalEventId.ShouldBeNull();
        (await db.AgentTaskEvents.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskLandNotifications.AnyAsync()).ShouldBeFalse();
    }

    private static async Task AssertCallerReceiptAsync(AppDbContext db, BridgeQueueHarness caller, AgentTaskLandNotification note)
    {
        note.ParentSessionId.ShouldBe(caller.SessionId);
        note.State.ShouldBe(LandNotificationState.Queued);
        note.Body.ShouldContain("LandSuperseded");
        note.Body.ShouldContain(Published);
        var notifier = new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db),
            caller.Queue, new CompletionNoteFlushQueue(), caller.Runtime, caller.Clock);
        await notifier.ReconcileAsync(note.Id, default);
        await caller.Queue.FlushIfIdleAsync(caller.SessionId, default);
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.SourceLandNotificationId == note.Id);
        row.AgentSessionId.ShouldBe(caller.SessionId);
        row.Status.ShouldBe(QueuedMessageStatus.Pending);
        row.DeliveryAttempts.ShouldBe(0);
        caller.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync()).ConfirmedAt.ShouldBeNull();

        await caller.MarkIdleAsync(stopReason: "end_turn");
        await caller.Queue.OnTurnEndAsync(caller.SessionId, default);
        await notifier.ReconcileAsync(note.Id, default);
        var receipt = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync();
        receipt.QueueMessageId.ShouldBe(row.Id);
        receipt.State.ShouldBe(LandNotificationState.Confirmed);
        var prompt = await db.TranscriptEntries.SingleAsync(p => p.AgentSessionId == caller.SessionId
            && p.Sequence == receipt.ConfirmingPromptSequence && p.Kind == TranscriptKinds.UserPrompt);
        PromptSubmissionMatch.IsConfirmedBy(note.Body, prompt.Text).ShouldBeTrue();
        caller.Adapter.SubmittedBodies.Count.ShouldBe(1);
    }

    private static readonly string First = new('1', 40);
    private static readonly string Reviewed = new('a', 40);
    private static readonly string Published = new('d', 40);

    private sealed class CarrierGit(string scenario, string branch, Func<Task> duringWalk, CarrierHistory? real)
        : LandingGit, IRepositoryMutationLease
    {
        private readonly LandingGitFixture.FixtureGit? _git = real is null ? null : new(real.Root, Guid.NewGuid());
        private readonly string _target = scenario == "unrelated-reset" ? Published : new('e', 40);
        private readonly string _other = new('f', 40);
        public int Calls { get; private set; }
        public int Leases { get; private set; }

        public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> args, CancellationToken ct)
        {
            Calls++;
            // Stand in for the two remote tips only. Git reads the actual graph, patches and trees.
            if (real is not null)
            {
                var tips = real.Tips[scenario];
                if (args[0] == "fetch") return new(0, "", "");
                if (args[0] == "rev-parse" && args[^1].EndsWith("^{commit}", StringComparison.Ordinal))
                    return new(0, args[^1].Contains(branch, StringComparison.Ordinal) ? tips.Published : tips.Target, "");
                return await _git!.RunAsync(real.Root, args, ct);
            }
            switch (args[0])
            {
                case "merge-tree":
                    return scenario == "failed-tree" ? new(128, "", "git_exit_128") : new(0, _other, "");
                case "rev-parse" when args[^1].EndsWith("^{tree}", StringComparison.Ordinal):
                    return scenario == "unreadable-tree" ? new(128, "", "git_exit_128") : new(0, _other, "");
                case "fetch":
                    return new(0, "", "");
                case "rev-parse":
                    if (args[^1].Contains(branch, StringComparison.Ordinal))
                        return new(0, scenario == "different-owner-tip" ? _other : Published, "");
                    return new(0, _target, "");
                case "merge-base":
                    return new(scenario == "not-ancestor" || args[^2] != Published || args[^1] != _target ? 1 : 0, "", "");
                case "rev-list" when args[^1] == $"{_target}..{Published}":
                    return new(0, "", "");
                case "rev-list" when args[^1] == $"{_target}..{Reviewed}":
                    var parents = scenario == "reviewed-merge" ? $"{First} {_other}" : First;
                    return new(0, $"{Reviewed} {parents}\n{First} {_other}\n", "");
                case "cherry" when args[^2] == _target && args[^1] == Reviewed:
                    return scenario switch
                    {
                        "partial-pick" => new(0, $"- {First}\n+ {Reviewed}\n", ""),
                        "edited" or "unrelated-reset" => new(0, $"+ {First}\n+ {Reviewed}\n", ""),
                        "reviewed-merge" or "short-cherry" => new(0, $"- {First}\n", ""),
                        "bad-cherry" => new(0, $"- {First}\n? {Reviewed}\n", ""),
                        "failed-cherry" => new(128, "", "git_exit_128"),
                        _ => new(0, $"- {First}\n- {Reviewed}\n", ""),
                    };
                case "cherry" when args[^2] == _target && args[^1] == Published:
                    return new(0, "", "");
                case "rev-list":
                    await duringWalk();
                    return scenario switch
                    {
                        "unreadable" => new(128, "", "git_exit_128"),
                        "merge" => new(0, $"{_target} {_other} {Published}\n", ""),
                        "unrelated-reset" => new(0, $"{Published} {_other}\n{_other}\n", ""),
                        "indirect-ancestor" => new(0, $"{_target} {_other}\n", ""),
                        _ => new(0, $"{_target} {Published}\n{Published} {_other}\n{_other}\n", ""),
                    };
                default: throw new InvalidOperationException(args[0]);
            }
        }

        public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct)
        {
            _ = owner;
            Leases++;
            return Task.FromResult<RepositoryLease?>(new Lease(repository));
        }
        public bool Owns(RepositoryLease lease, string commonDirectory) => lease.CommonDirectory == commonDirectory;
        private sealed class Lease(string repository) : RepositoryLease
        {
            public override string CommonDirectory => repository;
            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task a_pending_row_that_is_not_active_is_enqueued_with_no_event()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db);

        await land.SweepAsync(CancellationToken.None);

        queue.IsActive(task.Id).ShouldBeTrue();
        queue.PendingCount.ShouldBe(1);
        queue.TryDequeue(out var request).ShouldBeTrue();
        request.TaskId.ShouldBe(task.Id);
        request.VerifyFilter.ShouldBe("/*/Antiphon.Tests.Application/*/*");
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldNotBeNull();
        stored.LandStartedAt.ShouldBeNull();
    }

    [Test]
    public async Task an_interrupted_attempt_warns_once_nulls_started_at_and_enqueues_once_across_two_passes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var started = new DateTime(2026, 9, 3, 11, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero));
        var land = CreateLand(db, queue, clock);
        var task = await SeedPendingAsync(db, startedAt: started, attempt: 1);

        await land.SweepAsync(CancellationToken.None);
        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(1);
        var warning = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Warning);
        warning.Detail.ShouldContain("Land attempt 1");
        warning.Detail.ShouldContain(started.ToString("u"));
        warning.Detail.ShouldContain("did not finish (server restarted); re-running.");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandStartedAt.ShouldBeNull();
        stored.LandRequestedAt.ShouldNotBeNull();
        stored.LandAttempt.ShouldBe(1);
    }

    [Test]
    public async Task a_pending_hint_is_replaced_by_the_durable_request()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db);
        queue.TryEnqueue(task.Id, "already").ShouldBeTrue();

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(1);
        queue.TryDequeue(out var request).ShouldBeTrue();
        request.VerifyFilter.ShouldBe("/*/Antiphon.Tests.Application/*/*");
        request.RequestId.ShouldNotBeNull();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task a_blocked_pending_row_is_skipped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db, status: AgentTaskStatus.Blocked);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldNotBeNull();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task three_interrupted_attempts_refuse_and_do_not_enqueue()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var started = new DateTime(2026, 9, 3, 11, 0, 0, DateTimeKind.Utc);
        var land = CreateLand(db, queue, settings: new DelegationSettings { LandMaxAttempts = 3 });
        var task = await SeedPendingAsync(db, startedAt: started, attempt: 3);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandStartedAt.ShouldBeNull();
        stored.LandAttempt.ShouldBe(3);
        var refused = await db.AgentTaskEvents.AsNoTracking()
            .SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRefused);
        refused.Detail.ShouldContain("3 times");
        refused.Detail.ShouldContain(started.ToString("u"));
    }

    [Test]
    public async Task a_canceled_row_with_the_column_set_is_cleared_and_not_enqueued()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue);
        var task = await SeedPendingAsync(db, status: AgentTaskStatus.Canceled);

        await land.SweepAsync(CancellationToken.None);

        queue.PendingCount.ShouldBe(0);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.LandRequestedAt.ShouldBeNull();
        stored.LandVerifyFilter.ShouldBeNull();
        stored.LandStartedAt.ShouldBeNull();
        (await db.AgentTaskEvents.CountAsync(e =>
            e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.LandRefused)).ShouldBe(0);
    }

    [Test]
    public async Task drain_keeps_replay_closed_when_the_scoped_service_throws()
    {
        var queue = new AgentTaskLandQueue();
        var id = Guid.NewGuid();
        queue.TryEnqueue(id, null).ShouldBeTrue();
        var hosted = new AgentTaskLandHostedService(
            queue, new ThrowingScopeFactory(), NullLogger<AgentTaskLandHostedService>.Instance);
        using var cts = new CancellationTokenSource();
        await hosted.StartAsync(cts.Token);
        queue.IsActive(id).ShouldBeTrue("a failed durable scan cannot consume a volatile hint");
        queue.TryDequeue(out _).ShouldBeFalse();
        queue.Capture(DateTime.UtcNow).Waiting.ShouldBeEmpty();
        await hosted.StopAsync(CancellationToken.None);
        cts.Cancel();
    }

    private static async Task<AgentTask> SeedPendingAsync(
        AppDbContext db,
        AgentTaskStatus status = AgentTaskStatus.Succeeded,
        DateTime? startedAt = null,
        int attempt = 0)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "land sweep task",
            Goal = "Land me.",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "C:/tmp/land-sweep",
            RepoPath = "C:/tmp/land-sweep",
            WorktreePath = "C:/tmp/land-sweep-tree",
            WorktreeBranch = $"feat/card-task-{DelegationReportFormatter.Short(id)}",
            Status = status,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            LandRequestedAt = DateTime.UtcNow.AddMinutes(-2),
            LandVerifyFilter = "/*/Antiphon.Tests.Application/*/*",
            LandStartedAt = startedAt,
            LandAttempt = attempt,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private AgentTaskLandService CreateLand(
        AppDbContext db,
        AgentTaskLandQueue queue,
        TimeProvider? clock = null,
        DelegationSettings? settings = null,
        CarrierGit? git = null)
    {
        clock ??= TimeProvider.System;
        var manager = new WorktreeManager(
            Options.Create(new GitSettings
            {
                WorktreeBasePath = Path.GetTempPath(),
                WorktreeStaleAfterDays = 7,
                WorktreeJanitorIntervalHours = 24,
            }),
            clock,
            NullLogger<WorktreeManager>.Instance);
        var worktrees = new DelegationWorktreeService(
            manager,
            new GitService(NullLogger<GitService>.Instance),
            NullLogger<DelegationWorktreeService>.Instance,
            new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance));
        var tasks = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
            _events,
            new RecordingSessionStopper(),
            clock,
            NullLogger<AgentTaskService>.Instance);
        return new AgentTaskLandService(
            new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db),
            worktrees,
            tasks,
            queue,
            null!,
            _events,
            clock,
            Options.Create(settings ?? new DelegationSettings()),
            NullLogger<AgentTaskLandService>.Instance,
            leases: git, landingGit: git, gitSettings: Options.Create(new GitSettings()));
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new ThrowingScope();

        private sealed class ThrowingScope : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType) =>
                throw new InvalidOperationException("scope down");
            public void Dispose() { }
        }
    }
}
