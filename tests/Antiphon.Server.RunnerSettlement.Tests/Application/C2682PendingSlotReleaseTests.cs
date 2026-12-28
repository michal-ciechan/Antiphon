using System.Reflection;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Scratch = Antiphon.SessionRunner.Tests.C0824SlotScratch;
using State = Antiphon.Server.Domain.Entities.AgentTaskSyncDebtState;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Timeout(35_000)] // CARD-2682, C0824 loaded server rig p95 17.2s.
public sealed class C2682PendingSlotReleaseTests
{
    [Test]
    public async Task PendingReleaseDefaultsOff(CancellationToken ct)
    {
        const string key = "Delegation:ReleaseWorkspaceSlotsWhileSyncPending";
        var values = new Dictionary<string, string?> { ["Delegation:WorkspaceSlotsEnabled"] = "true" };
        DelegationSettings Bind()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            using var provider = new ServiceCollection().AddDelegationSettings(config).BuildServiceProvider();
            return provider.GetRequiredService<IOptions<DelegationSettings>>().Value;
        }

        await using var world = await World.CreateAsync();
        var e = world.New();
        values.ContainsKey(key).ShouldBeFalse();
        e.Settings = Bind();
        e.Settings.WorkspaceSlotsEnabled.ShouldBeTrue();
        await e.SeedAsync(ct);
        (await e.ReleaseAsync(ct)).ShouldBe(0, "an upgrade alone must keep Pending custody");
        e.Sent.ShouldBeEmpty();
        await e.AssertStampAsync(false, ct);
        await e.RecoverAsync(ct);
        (await e.ReleaseAsync(ct)).ShouldBe(1, "ordinary release after Ready");
        await e.AssertStampAsync(true, ct);

        values[key] = "";
        Should.Throw<InvalidOperationException>(() => Bind());
        values[key] = "true";
        Bind().ReleaseWorkspaceSlotsWhileSyncPending.ShouldBeTrue();
    }

    [Test]
    public async Task PushedTip(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        var rolledBack = world.New();
        await rolledBack.SeedAsync(ct, rollback: true);
        (await rolledBack.SweepAsync(ct)).ShouldBe(0, "settlement rollback");
        foreach (var kind in new[] { "descendant", "baseline", "unfetched", "ref" })
        {
            var e = world.New(refOnly: kind == "ref");
            if (kind == "baseline") e.Debt.SourceSha = e.Debt.BaselineSha;
            if (kind == "unfetched")
            {
                e.Owner.Status = AgentTaskStatus.Failed;
                e.Debt.DesktopBeforeSha = null;
                e.Debt.ReasonCode = WorkspaceAdmissionBusyException.ProblemCode;
            }
            e.Lease.Held = true;
            await e.SeedAsync(ct);
            if (kind == "descendant")
            {
                (await e.SweepAsync(ct)).ShouldBe(1);
                var busy = await e.ReadDebtAsync(ct);
                busy.State.ShouldBe(State.Pending);
                busy.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
                busy.NextAttemptAt.ShouldBe(e.Now.AddMinutes(1));
            }
            var before = await e.ReadDebtAsync(ct);
            var count = await e.ReleaseAsync(ct);
            e.Sent.Count.ShouldBe(1, kind);
            e.Sent.Single().ShouldBe(new("ws-02", 5, e.Owner.Id, true));
            count.ShouldBe(1);
            await e.AssertStampAsync(true, ct);
            JsonSerializer.Serialize(await e.ReadDebtAsync(ct)).ShouldBe(JsonSerializer.Serialize(before));
            (await e.ReleaseAsync(ct)).ShouldBe(0);
            e.Sent.Count.ShouldBe(1);
            if (kind == "descendant")
            {
                e.Lease.Held = false;
                e.Clock.Advance(TimeSpan.FromMinutes(1));
                await e.RecoverAsync(ct);
            }
        }
    }

    [Test]
    public async Task AllDebts(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        foreach (var older in new[] { State.Held, State.Pending })
        {
            var e = world.New();
            e.Owner.Attempt = e.Debt.Attempt = 2;
            var old = new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(), TaskId = e.Owner.Id, Attempt = 1, State = older,
                SettlementEventId = Guid.NewGuid(), CreatedAt = e.Now, UpdatedAt = e.Now,
            };
            await e.SeedAsync(ct, extra: old);
            await e.ReleaseAsync(ct);
            e.Sent.Count.ShouldBe(older == State.Held ? 1 : 0, "older " + older);
            await e.AssertStampAsync(older == State.Held, ct);
        }

        var bad = new Dictionary<string, Action<Episode>>
        {
            ["missing event"] = e => e.Debt.SettlementEventId = Guid.Empty,
            ["attempt"] = e => e.Debt.Attempt++,
            ["runner"] = e => e.Debt.RunnerId = "other",
            ["remote"] = e => e.Debt.RemoteWorktreePath += "-d1",
            ["desktop"] = e => e.Debt.WorktreePath += "-other",
            ["repository"] = e => e.Debt.RepositoryPath += "-other",
            ["ref"] = e => e.Debt.FullRef = e.Owner.WorktreeBranch,
            ["owner"] = e => e.ChangeBaseline(b => b with { OwnerTaskId = Guid.NewGuid() }),
            ["branch"] = e =>
            {
                e.Owner.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(Guid.NewGuid());
                e.Debt.FullRef = "refs/heads/" + e.Owner.WorktreeBranch;
                e.ChangeBaseline(b => b with { FullRef = e.Debt.FullRef });
            },
            ["fingerprint"] = e => e.Debt.EndpointFingerprint = new string('f', 64),
            ["missing fingerprint"] = e =>
            {
                e.Debt.EndpointFingerprint = null;
                e.ChangeBaseline(b => b with { Remote = b.Remote with { EndpointFingerprint = null } });
            },
            ["missing source"] = e => e.Debt.SourceSha = null,
            ["short source"] = e => e.Debt.SourceSha = "deadbeef",
            ["baseline"] = e => e.Debt.BaselineSha = new string('c', 40),
            ["short baseline"] = e =>
            {
                e.Debt.BaselineSha = "123";
                e.ChangeBaseline(b => b with { LocalSha = "123" });
            },
            ["registration"] = e => e.ChangeBaseline(b => b with { RegisteredCheckout = e.Owner.RepoPath }),
            ["mode"] = e => e.Owner.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly,
            ["binding"] = e => e.Owner.TaskRefWorkspaceBindingId = Guid.NewGuid(),
            ["canceled"] = e => e.Owner.Status = AgentTaskStatus.Canceled,
            ["shared"] = e => e.Owner.Workspace = WorkspaceMode.Shared,
            ["mutation"] = e => e.Owner.Role = AgentTaskRole.Mutation,
            ["ref version"] = e => e.ChangeSnapshot(s => s with { Version = 2 }),
            ["ref path"] = e => e.ChangeSnapshot(s => s with { RemoteWorktreePath = "/work/worktrees/ws-02-d4" }),
            ["ref token"] = e => e.ChangeSnapshot(s => s with { TaskRevision = Guid.NewGuid() }),
            ["ref binding"] = e => e.ChangeSnapshot(s => s with { BindingId = Guid.NewGuid() }),
            ["ref baseline"] = e => e.ChangeSnapshot(s => s with { BaselineJson = "{}" }),
            ["ref missing"] = e => e.Debt.WorkspaceSnapshotJson = null,
        };
        await world.RequireVetoesAsync(bad, ct);
    }

    [Test]
    public async Task SeparateMirror(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        var good = world.New();
        good.Owner.RemoteWorktreePath = good.Debt.RemoteWorktreePath = "/work/worktrees/ws-02";
        await good.SeedAsync(ct);
        (await good.ReadTaskAsync(ct)).ObservedPlatform.ShouldBe(RunnerPlatformWire.Linux);
        (await good.ReleaseAsync(ct)).ShouldBe(1, "ordinary Linux slot");
        good.Owner.RemoteWorkspaceSlotReleasedAt = good.Now;
        SettlementSyncWorkspaceSnapshot.CanRelease(good.Owner, good.Debt).ShouldBeFalse("no outstanding lease");
        await world.RequireVetoesAsync(new()
        {
            ["windows"] = e => e.Owner.ObservedPlatform = RunnerPlatformWire.Windows,
            ["unknown"] = e => e.Owner.ObservedPlatform = null,
            ["conflict"] = e => e.Owner.RequiredPlatform = RequiredPlatform.Windows,
            ["desktop"] = e => e.Debt.RunnerId = e.Owner.RunnerId = "Desktop",
            ["local"] = e => e.Debt.RunnerId = e.Owner.RunnerId = "local",
            ["direct"] = e =>
            {
                e.Debt.WorktreePath = e.Owner.WorktreePath = e.Debt.RemoteWorktreePath;
                e.ChangeBaseline(b => b with { RegisteredCheckout = e.Owner.WorktreePath });
            },
            ["missing slot"] = e => e.Owner.RemoteWorkspaceSlotId = null,
            ["generation"] = e => e.Owner.RemoteWorkspaceSlotGeneration = 0,
            ["missing generation"] = e => e.Owner.RemoteWorkspaceSlotGeneration = null,
            ["wrong leaf"] = e => e.Owner.RemoteWorkspaceSlotId = "ws-03",
            ["malformed slot"] = e => e.Owner.RemoteWorkspaceSlotId = "ws-02-d3",
            ["bad suffix"] = e => e.Owner.RemoteWorktreePath = e.Debt.RemoteWorktreePath = "/work/worktrees/ws-02-d3x",
            ["relative"] = e => e.Owner.RemoteWorktreePath = e.Debt.RemoteWorktreePath = "worktrees/ws-02",
            ["parent"] = e => e.Owner.RemoteWorktreePath = e.Debt.RemoteWorktreePath = "/other/ws-02",
        }, ct);
    }

    [Test]
    public async Task Custody(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        var good = world.New();
        await good.SeedAsync(ct);
        await using (var db = world.Open())
        {
            var release = good.Reconciler(db);
            var lease = new TerminalSlotRelease("remote", world.StoreId, "ws-02", 5, good.Owner.Id, 1,
                good.Owner.ConcurrencyToken, good.Preparation, good.Owner.WorktreeBranch!, good.Owner.RemoteWorktreePath!);
            var decision = await release.CheckTerminalAsync(new(lease, 1, Guid.NewGuid()), ct);
            decision.Permitted.ShouldBeFalse();
            decision.Reason.ShouldBe(WorkspaceSlotReleaseService.TaskLiveCode);
            var refused = await Should.ThrowAsync<ConflictException>(() => release.ReleaseTerminalAsync("remote", "ws-02",
                new(lease.TaskId, 5, lease.Revision, "test"), "test", new EfSetBasedWriter(db),
                (_, _) => throw new InvalidOperationException(), ct));
            refused.Code.ShouldBe(WorkspaceSlotReleaseService.TaskLiveCode);
        }
        (await good.ReleaseAsync(ct)).ShouldBe(1, "automatic release only");
        var occupied = world.New();
        occupied.Seat.Status = SessionStatus.Running;
        await occupied.SeedAsync(ct);
        await occupied.ReleaseAsync(ct);
        occupied.Sent.Count.ShouldBe(0, "linked running seat");
        var kill = world.New();
        kill.Seat.Status = SessionStatus.Failed;
        await kill.SeedAsync(ct, extra: new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = kill.Seat.Id, Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            CreatedAt = kill.Now, FailureReason = RunnerSlotIntentMarkers.KillGeneration + "1",
        });
        var child = world.New();
        var childId = Guid.NewGuid();
        await child.SeedAsync(ct, extra: new AgentTask
        {
            Id = childId, RootTaskId = childId, FollowUpOfTaskId = child.Owner.Id,
            Status = AgentTaskStatus.Queued, CreatedAt = child.Now,
        });
        var live = world.New();
        live.Owner.Status = AgentTaskStatus.Blocked;
        await live.SeedAsync(ct);
        var ambiguous = world.New();
        await ambiguous.SeedAsync(ct, missingLease: true, extra: ambiguous.Binding(Guid.NewGuid(), Guid.NewGuid()));
        var legacy = world.New();
        await legacy.SeedAsync(ct, missingLease: true);
        var switched = world.New();
        await switched.SeedAsync(ct, store: Guid.NewGuid());
        var stuck = world.New();
        await stuck.SeedAsync(ct);
        foreach (var reason in new[] { WorkspaceSlotCodes.UnknownSlot, WorkspaceSlotCodes.GenerationMismatch,
                     WorkspaceSlotCodes.UnknownSlot, "released" })
        {
            stuck.Answer = reason;
            (await stuck.ReleaseAsync(ct)).ShouldBe(0);
        }
        stuck.Sent.Select(s => s.TaskId).ShouldBe(Enumerable.Repeat(stuck.Owner.Id, 3));
        (await stuck.WarningsAsync(WorkspaceSlotCodes.ReleaseStuck, ct)).ShouldBe(1);
        foreach (var e in new[] { occupied, kill, child, live, ambiguous, legacy, switched, stuck })
            await e.AssertStampAsync(false, ct);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(60_000)] // Includes the real Git release and successor lease (CARD-1722 floor).
    public async Task Receipt(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        foreach (var outcome in new[] { "released", "already_free", "quarantined" })
        {
            var e = world.New();
            await e.SeedAsync(ct);
            var before = JsonSerializer.Serialize(await e.ReadDebtAsync(ct));
            var requests = 0;
            foreach (var refusal in new[] { "deferred", "offline", "unknown" })
            {
                e.Answer = refusal;
                await e.ReleaseAsync(ct);
                e.Sent.Count.ShouldBe(++requests, refusal + " request");
                await e.AssertStampAsync(false, ct);
            }
            e.Answer = outcome;
            (await e.ReleaseAsync(ct)).ShouldBe(1);
            await e.AssertStampAsync(true, ct);
            (await e.WarningsAsync(WorkspaceSlotCodes.Quarantined, ct)).ShouldBe(outcome == "quarantined" ? 1 : 0);
            JsonSerializer.Serialize(await e.ReadDebtAsync(ct)).ShouldBe(before);
        }
        if (OperatingSystem.IsLinux()) await LostReplyAsync(world, ct);
    }

    private static async Task LostReplyAsync(World world, CancellationToken ct)
    {
        using var scratch = Scratch.Create();
        await using var host = await PhoneHomeTestHost.StartAsync(new FakeTimeProvider());
        await using var peer = await host.ConnectPeerAsync(capabilities: new RunnerCapabilitiesDto(
            "InboxConhost", "inbox", "test", false, Features: [RunnerCapabilityFeatures.WorkspaceSlotV1]));
        host.Directory.MarkRecovered(host.Directory.SnapshotLive(host.AllowedRunnerId));
        var settings = new PhoneHomeSettings
        {
            Enabled = true, RunnerId = host.AllowedRunnerId, AllowedCwd = scratch.Work, RunnerRepository = scratch.Clone,
            StoreIdPath = scratch.Root + "/store-id", CapacityStatePath = scratch.Root + "/capacity",
            WorkspaceSlots = Scratch.Settings(),
        };
        File.WriteAllText(settings.StoreIdPath, host.StoreId.ToString("D"));
        var service = scratch.Service();
        // Trace only this disposable local origin. Count actual Git starts, including
        // Git helpers. Starter.Argv also contains reads answered in process.
        var trace = Path.Combine(scratch.Root, "git-events.jsonl");
        service.GitEnvironmentForTest = new Dictionary<string, string> { ["GIT_TRACE2_EVENT"] = trace };
        int Starts() => File.Exists(trace) ? File.ReadLines(trace).Count(line =>
            line.Contains("\"event\":\"start\"", StringComparison.Ordinal)) : 0;
        using var pool = scratch.Pool(service: service);
        var runner = new PhoneHomeCommandDispatcher(new C1514Runtime(), settings, time: scratch.Clock);
        runner.UseWorkspace(service);

        async Task<PhoneHomeWorkspaceMirrorResponse> MirrorAsync(WorkspaceSlotLeaseRequest request)
        {
            var body = new PhoneHomeWorkspaceMirrorRequest(request.Branch, request.Sha, "task-" + request.TaskId.ToString("N")[..8],
                Binding: new(request.TaskId, 1, request.PreparationId, host.AllowedRunnerId, host.StoreId.ToString("D")), Slot: true);
            var reply = await runner.DispatchAsync(new(PhoneHomeFrameKind.Request, peer.Epoch, Guid.NewGuid(),
                PhoneHomeOperation.WorkspaceMirror, JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json)), ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            return reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!;
        }

        var request = scratch.RequestA();
        var a = await MirrorAsync(request);
        var setupStarts = Starts();
        var e = world.New();
        e.Owner.Id = e.Owner.RootTaskId = e.Debt.TaskId = request.TaskId;
        e.Owner.WorktreeBranch = request.Branch;
        e.Debt.FullRef = "refs/heads/" + request.Branch;
        e.Owner.WorktreeBaseSha = e.Debt.DesktopBeforeSha = e.Debt.BaselineSha = e.Debt.SourceSha = request.Sha;
        e.ChangeBaseline(b => b with { OwnerTaskId = request.TaskId, FullRef = e.Debt.FullRef,
            LocalSha = request.Sha, Remote = b.Remote with { Sha = request.Sha } });
        e.Owner.RunnerId = e.Debt.RunnerId = host.AllowedRunnerId;
        e.Owner.RemoteWorktreePath = e.Debt.RemoteWorktreePath = a.Path;
        e.Owner.RemoteWorkspaceSlotId = a.SlotId;
        e.Owner.RemoteWorkspaceSlotGeneration = a.Generation;
        e.Preparation = request.PreparationId;
        await e.SeedAsync(ct, store: host.StoreId);
        var before = JsonSerializer.Serialize(await e.ReadDebtAsync(ct));
        var releases = new List<PhoneHomeFrame>();
        var loseReply = false;
        peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease) return null;
            var reply = await runner.DispatchAsync(frame, ct);
            releases.Add(reply);
            return loseReply ? new(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: PhoneHomeProblemTypes.Unavailable, StatusCode: 503) : reply;
        };

        scratch.Processes.Holders = path => path == a.Path ? [new WorkspaceSlotHolder(4242, "dotnet", "cwd")] : [];
        (await e.ReleaseAsync(ct, host.Directory)).ShouldBe(0);
        releases.Single().Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseResponse>(PhoneHomeFraming.Json)!
            .Outcome.ShouldBe("deferred");
        await e.AssertStampAsync(false, ct);
        var waiting = pool.Ledger().Slots.Single();
        waiting.TaskId.ShouldBe(request.TaskId);
        waiting.SettledRelease.ShouldBeTrue();
        scratch.Processes.Holders = _ => [];
        scratch.Clock.SetUtcNow(waiting.NextLingerAt!.Value);
        loseReply = true;
        (await e.ReleaseAsync(ct, host.Directory)).ShouldBe(0);
        await e.AssertStampAsync(false, ct);
        pool.Ledger().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Free);
        var reopened = scratch.Service();
        reopened.GitEnvironmentForTest = service.GitEnvironmentForTest;
        using var current = scratch.Pool(service: reopened);
        runner = new PhoneHomeCommandDispatcher(new C1514Runtime(), settings, time: scratch.Clock);
        runner.UseWorkspace(reopened);
        var settlement = current.Ledger().Settlements!.Single();
        settlement.TaskId.ShouldBe(request.TaskId);
        settlement.Outcome.ShouldBe("released");
        var b = await MirrorAsync(scratch.RequestB());
        b.SlotId.ShouldBe(a.SlotId);
        b.Generation.ShouldBe(a.Generation + 1);
        b.Path.ShouldBe(a.Path);
        Scratch.Plant(b.Path, "successor.txt", "untouched");

        loseReply = false;
        peer.ReplyAsync = frame => Task.FromResult<PhoneHomeFrame?>(new(PhoneHomeFrameKind.Result, frame.Epoch,
            frame.RequestId, frame.Operation, JsonSerializer.SerializeToElement(
                new PhoneHomeWorkspaceSlotReleaseResponse("released", b.SlotId!, b.Generation!.Value), PhoneHomeFraming.Json)));
        (await e.ReleaseAsync(ct, host.Directory)).ShouldBe(0, "wrong identity");
        await e.AssertStampAsync(false, ct);
        peer.ReplyAsync = async frame =>
        {
            var reply = await runner.DispatchAsync(frame, ct);
            releases.Add(reply);
            return reply;
        };
        (await e.ReleaseAsync(ct, host.Directory)).ShouldBe(1);
        releases.Last().ErrorDetail.ShouldBe(WorkspaceSlotCodes.GenerationMismatch);
        await e.AssertStampAsync(true, ct);
        var live = current.Ledger().Slots.Single();
        live.State.ShouldBe(WorkspaceSlotStates.Leased);
        live.TaskId.ShouldBe(Scratch.TaskB);
        live.LeaseGeneration.ShouldBe(b.Generation!.Value);
        File.ReadAllText(Path.Combine(b.Path, "successor.txt")).ShouldBe("untouched");
        Console.WriteLine("C2682 Git starts setup={0} product={1} teardown=0", setupStarts, Starts() - setupStarts);
        JsonSerializer.Serialize(await e.ReadDebtAsync(ct)).ShouldBe(before);
        await e.RecoverAsync(ct);
    }

    [Test]
    public async Task DrainRedirect(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        var e = world.New();
        await e.RedirectAndSettleAsync(false, ct);
        (await e.ReleaseAsync(ct)).ShouldBe(0);
        e.Sent.ShouldBeEmpty("the old runner already released its slot");
        await e.RecoverAsync(ct);
        e.Git.Advances.ShouldBe(1);
        (await e.ReadTaskAsync(ct)).RemoteWorktreePath.ShouldBe(e.Debt.RemoteWorktreePath);
    }

    [Test]
    public async Task DrainRedirectConflict(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        var e = world.New();
        await e.RedirectAndSettleAsync(true, ct);
        (await e.SweepAsync(ct)).ShouldBe(0);
        var held = await e.ReadDebtAsync(ct);
        Unconfirmed(held, State.Held, "the old stamp cannot authorize a different live path");
        held.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged);
        e.Git.Reads.ShouldBe(0);
    }

    [Test]
    public async Task CheckoutReuse(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        foreach (var label in new[] { "live", "released", "baseline", "unfetched", "unstamped", "conflict",
                     "foreign", "ancestry", "endpoint", "postcondition", "missing-slot", "windows" })
        {
            var e = world.New();
            if (label == "baseline") e.Debt.SourceSha = e.Debt.BaselineSha;
            await e.SeedAsync(ct, edit: x =>
            {
                if (label != "live") x.Stamp();
                switch (label)
                {
                    case "unstamped": x.Owner.RemoteWorkspaceSlotReleasedAt = null; break;
                    case "conflict": x.Owner.RemoteWorktreePath = "/work/worktrees/ws-02-d4"; break;
                    case "missing-slot": x.Owner.RemoteWorkspaceSlotId = null; break;
                    case "windows": x.Owner.ObservedPlatform = RunnerPlatformWire.Windows; break;
                }
            });
            e.Git.Fault = label;
            if (label is "live" or "released" or "baseline" or "unfetched")
            {
                await e.RecoverAsync(ct);
                e.Git.Fetches.ShouldBe(label == "unfetched" ? 1 : 0);
                e.Git.Advances.ShouldBe(label == "baseline" ? 0 : 1);
            }
            else
            {
                await e.SweepAsync(ct);
                var result = await e.ReadDebtAsync(ct);
                Unconfirmed(result, label == "postcondition" ? State.Pending : State.Held, label);
                e.Git.Advances.ShouldBe(label == "postcondition" ? 1 : 0);
                if (label == "postcondition") result.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.PostconditionUnavailable);
                if (label == "foreign") result.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.TipNotReported);
                if (label == "ancestry") result.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.Diverged);
                if (label == "endpoint") result.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.EndpointChanged);
            }
        }
    }

    [Test]
    public async Task RefOnlyReuse(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        foreach (var label in new[] { "live", "released", "path", "revision", "unpublished", "token", "unstamped" })
        {
            var e = world.New(refOnly: true);
            await e.SeedAsync(ct, edit: x =>
            {
                if (label != "live") x.Stamp();
                switch (label)
                {
                    case "path": x.ChangeSnapshot(s => s with { RemoteWorktreePath = "/work/worktrees/ws-02-d4" }); break;
                    case "revision": x.RefBinding!.Revision++; break;
                    case "unpublished": x.RefBinding!.PreparationState = TaskRefWorkspacePreparationState.Planned; break;
                    case "token": x.Owner.ConcurrencyToken = Guid.NewGuid(); break;
                    case "unstamped": x.Owner.RemoteWorkspaceSlotReleasedAt = null; break;
                }
            });
            if (label is "live" or "released")
            {
                await e.RecoverAsync(ct);
                e.Git.Advances.ShouldBe(1);
                Directory.Exists(e.Owner.WorktreePath).ShouldBeFalse();
            }
            else
            {
                (await e.SweepAsync(ct)).ShouldBe(0, label);
                e.Git.Reads.ShouldBe(0);
                Unconfirmed(await e.ReadDebtAsync(ct), State.Held, label);
            }
        }
    }

    [Test]
    public async Task ReleaseDuringClaim(CancellationToken ct)
    {
        await using var world = await World.CreateAsync();
        foreach (var cut in new[] { "synced", "claimed", "ref-synced", "before-lease" })
        {
            var e = world.New(refOnly: cut is "ref-synced" or "before-lease");
            await e.SeedAsync(ct);
            (await e.SweepAsync(ct, cut == "ref-synced" ? "synced" : cut, async () =>
            {
                (await e.ReleaseAsync(ct)).ShouldBe(1);
            })).ShouldBe(1);
            var first = await e.ReadDebtAsync(ct);
            if (cut == "before-lease")
            {
                Unconfirmed(first, State.Pending, cut);
                e.Stages.ShouldContain("under-lease");
                first.ReasonCode.ShouldBe("ref_only_binding_state_changed");
                first.NextAttemptAt.ShouldBe(e.Now.AddMinutes(1));
                await e.AdvanceToRetryAsync(1, ct);
                await e.RecoverAsync(ct);
            }
            else e.AssertReady(first);
            first.Revision.ShouldBe(e.Debt.Revision + 2);
            first.Attempts.ShouldBe(1);
            e.Events.PublishedEvents.Count.ShouldBe(cut == "before-lease" ? 2 : 1);
            await e.AssertStampAsync(true, ct, first.UpdatedAt);
        }

        foreach (var drift in new[] { "slot", "generation", "attempt", "ref-token", "ref-revision", "baseline",
                     "no-stamp", "ref-conflict" })
        {
            var e = world.New(refOnly: drift.StartsWith("ref-", StringComparison.Ordinal));
            await e.SeedAsync(ct);
            (await e.SweepAsync(ct, drift is "ref-revision" or "ref-conflict" ? "before-lease" : "synced",
                () => e.UpdateAsync((db, task) =>
                {
                    if (drift != "ref-conflict") Episode.Stamp(task, e.Now);
                    switch (drift)
                    {
                        case "slot": task.RemoteWorkspaceSlotId = "ws-03"; break;
                        case "generation": task.RemoteWorkspaceSlotGeneration++; break;
                        case "attempt": task.Attempt++; break;
                        case "ref-token": task.ConcurrencyToken = Guid.NewGuid(); break;
                        case "ref-revision":
                        case "ref-conflict": db.TaskRefWorkspaceBindings.Single(b => b.TaskId == task.Id).Revision++; break;
                        case "baseline": task.ProgressBaselineJson = null; break;
                        case "no-stamp": task.RemoteWorkspaceSlotReleasedAt = null; break;
                    }
                }, ct))).ShouldBe(1);
            var row = await e.ReadDebtAsync(ct);
            Unconfirmed(row, State.Held, drift);
            row.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.SettlementSyncEpisodeChanged);
            row.NextAttemptAt.ShouldBe(e.Now.AddHours(1));
        }
        await InterruptedAsync(world, ct);
        await CompetingWriterAsync(world, ct);
    }

    private static async Task InterruptedAsync(World world, CancellationToken ct)
    {
        foreach (var cut in new[] { "claimed", "synced", "saved" })
        {
            var e = world.New();
            await e.SeedAsync(ct, edit: x => x.Stamp());
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Should.ThrowAsync<OperationCanceledException>(() => e.SweepAsync(cancel.Token, cut, () =>
            {
                cancel.Cancel();
                return Task.FromCanceled(cancel.Token);
            }));
            var row = await e.ReadDebtAsync(ct);
            row.Revision.ShouldBe(e.Debt.Revision + (cut == "saved" ? 2 : 1));
            row.Attempts.ShouldBe(cut == "claimed" ? 0 : 1);
            e.Events.PublishedEvents.ShouldBeEmpty();
            if (cut == "saved")
            {
                e.AssertReady(row);
                (await e.SweepAsync(ct)).ShouldBe(0);
            }
            else
            {
                Unconfirmed(row, State.Pending, cut);
                await e.AdvanceToRetryAsync(1, ct);
                await e.RecoverAsync(ct);
            }
            e.Git.Advances.ShouldBe(1);
        }

        var missed = world.New();
        await missed.SeedAsync(ct, edit: x => x.Stamp());
        missed.Events.ThrowOnceOnEvent = "AgentTaskChanged";
        await missed.RecoverAsync(ct);
        missed.Events.PublishedEvents.ShouldBeEmpty();

        var busy = world.New();
        await busy.SeedAsync(ct, edit: x => x.Stamp());
        busy.AdmissionBusy = true;
        (await busy.SweepAsync(ct)).ShouldBe(1);
        (await busy.ReadDebtAsync(ct)).Attempts.ShouldBe(0);
        busy.Git.Reads.ShouldBe(0);
        await busy.AdvanceToRetryAsync(1, ct);
        busy.AdmissionBusy = false;
        busy.Lease.Held = true;
        var attempts = 0;
        foreach (var minutes in new[] { 1, 2, 4, 5 })
        {
            (await busy.SweepAsync(ct)).ShouldBe(1);
            var row = await busy.ReadDebtAsync(ct);
            row.Attempts.ShouldBe(++attempts);
            row.NextAttemptAt.ShouldBe(busy.Now.AddMinutes(minutes));
            await busy.AdvanceToRetryAsync(minutes, ct);
        }
        busy.Lease.Held = false;
        await busy.RecoverAsync(ct);
    }

    private static async Task CompetingWriterAsync(World world, CancellationToken ct)
    {
        var e = world.New();
        await e.SeedAsync(ct, edit: x => x.Stamp());
        string? winner = null;
        (await e.SweepAsync(ct, "synced", async () =>
        {
            await using var db = world.Open();
            var rows = db.AgentTaskSyncDebts.Where(d => d.Id == e.Debt.Id && d.Revision == e.Debt.Revision + 1);
            (await rows.ExecuteUpdateAsync(u => u.SetProperty(d => d.Revision, d => d.Revision + 1)
                .SetProperty(d => d.ReasonCode, "winner").SetProperty(d => d.NextAttemptAt, e.Now.AddHours(3)), ct)).ShouldBe(1);
            winner = JsonSerializer.Serialize(await e.ReadDebtAsync(ct));
        })).ShouldBe(1);
        JsonSerializer.Serialize(await e.ReadDebtAsync(ct)).ShouldBe(winner);
        e.Events.PublishedEvents.ShouldBeEmpty();
        var retired = world.New();
        await retired.SeedAsync(ct, edit: x => x.Stamp(), extra: new TaskWorktreeRetirement
        {
            Id = Guid.NewGuid(), TaskId = retired.Owner.Id, TaskAttempt = 1, TerminalStatus = AgentTaskStatus.Succeeded,
            TaskCompletedAt = retired.Now, ReleasedTaskRevision = Guid.NewGuid(), CallerIdentity = "sweep",
            ReleaseReason = "retired", ReleasedAt = retired.Now, RepositoryPath = retired.Owner.RepoPath!,
            CommonDirectory = retired.Owner.RepoPath!, WorktreePath = retired.Owner.WorktreePath!,
            GitDirectory = retired.Owner.RepoPath!, SourceFullRef = retired.Debt.FullRef!, SourceSha = retired.Debt.SourceSha!,
            TargetFullRef = "refs/heads/master", State = WorktreeRetirementState.Released, Active = true, UpdatedAt = retired.Now,
        });
        (await retired.SweepAsync(ct)).ShouldBe(0);
        Unconfirmed(await retired.ReadDebtAsync(ct), State.Superseded, "retired");
        retired.Git.Reads.ShouldBe(0);
        var exhausted = world.New();
        exhausted.Debt.Attempts = 48;
        await exhausted.SeedAsync(ct, edit: x => x.Stamp());
        (await exhausted.SweepAsync(ct)).ShouldBe(0);
        var held = await exhausted.ReadDebtAsync(ct);
        Unconfirmed(held, State.Held, "exhausted");
        held.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.SettlementSyncAttemptsExhausted);
        exhausted.Git.Reads.ShouldBe(0);
    }

    private static void Unconfirmed(AgentTaskSyncDebt debt, State state, string label)
    {
        debt.State.ShouldBe(state, label);
        debt.ConfirmedSha.ShouldBeNull();
        debt.SourceReadyAt.ShouldBeNull();
    }

    // One clone per method. Give each independent case an earlier due time so a sweep
    // never claims a prior case, including cases deliberately left Pending or Held.
    private sealed class World(IsolatedTestSchema schema) : IAsyncDisposable
    {
        private readonly DbContextOptions<AppDbContext> _options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        private readonly DirectoryInfo _checkout = Directory.CreateTempSubdirectory("c2682-");
        private int _cases;
        public Guid StoreId { get; } = Guid.NewGuid();
        public AppDbContext Open() => new(_options);
        public static async Task<World> CreateAsync() => new(await TestDbFixture.CreateIsolatedSchemaAsync());
        public Episode New(bool refOnly = false) => new(this, _checkout.FullName, refOnly,
            new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero).AddDays(-_cases++));

        public async Task RequireVetoesAsync(Dictionary<string, Action<Episode>> cases, CancellationToken ct)
        {
            var owners = new Dictionary<Guid, string>();
            Episode? pass = null;
            foreach (var (label, edit) in cases)
            {
                pass = New(label.StartsWith("ref ", StringComparison.Ordinal));
                await pass.SeedAsync(ct, edit);
                owners.Add(pass.Owner.Id, label);
            }
            await using var db = Open();
            var windows = cases.ContainsKey("windows");
            if (windows)
            {
                var id = owners.Single(kv => kv.Value == "windows").Key;
                var task = await db.AgentTasks.SingleAsync(t => t.Id == id, ct);
                task.ObservedPlatform.ShouldBe(RunnerPlatformWire.Windows);
                task.RequiredPlatform.ShouldBe(RequiredPlatform.Any);
            }
            await pass!.ReleaseAsync(ct);
            if (windows) pass.Sent.Count(s => owners[s.TaskId] == "windows").ShouldBe(0, "Windows sends");
            pass.Sent.Select(s => owners[s.TaskId]).ShouldBeEmpty();
            var ids = owners.Keys.ToArray();
            (await db.AgentTasks.CountAsync(t => ids.Contains(t.Id) && t.RemoteWorkspaceSlotReleasedAt == null, ct))
                .ShouldBe(cases.Count);
        }

        public async ValueTask DisposeAsync()
        {
            _checkout.Delete();
            await schema.DisposeAsync();
        }
    }

    private sealed class Episode
    {
        private readonly World _world;
        public FakeTimeProvider Clock { get; }
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public AgentTask Owner { get; }
        public AgentTaskSyncDebt Debt { get; }
        public AgentSession Seat { get; }
        public TaskRefWorkspaceBinding? RefBinding { get; }
        public Guid Preparation { get; set; } = Guid.NewGuid();
        public List<PhoneHomeWorkspaceSlotReleaseRequest> Sent { get; } = [];
        public string Answer { get; set; } = "released";
        public DelegationSettings Settings { get; set; } = new()
            { WorkspaceSlotsEnabled = true, ReleaseWorkspaceSlotsWhileSyncPending = true };
        public RemoteWorkspacePreparerFixture.HoldableLease Lease { get; } = new();
        public MockEventBus Events { get; } = new();
        public List<string> Stages { get; } = [];
        public bool AdmissionBusy { get; set; }
        public Desktop Git { get; private set; } = null!;

        public Episode(World world, string path, bool refOnly, DateTimeOffset now)
        {
            _world = world;
            Clock = new(now);
            (Owner, Debt) = C2531Seed.Pair(Now, path, refOnly);
            Owner.ObservedPlatform = RunnerPlatformWire.Linux;
            Owner.RemoteWorkspaceSlotId = "ws-02";
            Owner.RemoteWorktreePath = Debt.RemoteWorktreePath = "/work/worktrees/ws-02-d3";
            Seat = new AgentSession
            {
                Id = Guid.NewGuid(), Status = SessionStatus.Stopped, CreatedAt = Owner.CreatedAt,
                StartedAt = Owner.CreatedAt, LastSeenAt = Owner.CreatedAt,
            };
            Owner.AgentSessionId = Seat.Id;
            if (refOnly)
                RefBinding = new TaskRefWorkspaceBinding
                {
                    Id = Owner.TaskRefWorkspaceBindingId!.Value, TaskId = Owner.Id, RepositoryPath = Owner.RepoPath!,
                    CommonDirectory = Path.Combine(Owner.RepoPath!, ".git"), IdentityPath = Owner.WorktreePath!,
                    Branch = Owner.WorktreeBranch!, FullRef = Debt.FullRef!, SelectedBaseSha = Owner.WorktreeBaseSha!,
                    SelectedBaseRef = Owner.WorktreeBaseRef!, SelectedBaseSource = Owner.WorktreeBaseSource,
                    Revision = 1, PreparationState = TaskRefWorkspacePreparationState.Published,
                };
        }

        public void ChangeBaseline(Func<ProgressSourceBaseline, ProgressSourceBaseline> change)
        {
            var baseline = TaskProgressJson.TryReadBaseline(Owner.ProgressBaselineJson)!;
            Owner.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(baseline with { Primary = change(baseline.Primary) });
        }

        public void ChangeSnapshot(Func<SettlementSyncWorkspaceSnapshot, SettlementSyncWorkspaceSnapshot> change) =>
            Debt.WorkspaceSnapshotJson = JsonSerializer.Serialize(change(
                JsonSerializer.Deserialize<SettlementSyncWorkspaceSnapshot>(Debt.WorkspaceSnapshotJson!)!));

        public TaskWorktreeMirrorBinding Binding(Guid preparation, Guid store) => new()
        {
            Id = Guid.NewGuid(), TaskId = Owner.Id, Attempt = Owner.Attempt, RunnerId = Owner.RunnerId!,
            PreparationId = preparation, RunnerStoreId = store.ToString("D"), CreatedAt = Owner.CreatedAt,
            CreationBaselineSha = Owner.WorktreeBaseSha!, SourceFullRef = "refs/heads/" + Owner.WorktreeBranch,
            RepositoryIdentity = "repo",
        };

        public async Task RedirectAndSettleAsync(bool conflictingPath, CancellationToken ct)
        {
            const string target = "replacement";
            var draining = new RunnerState(true, Clock.GetUtcNow(), "upgrade", target, false, null, null, null);
            var client = Stub<IPhoneHomeRunnerClient>((name, args) =>
            {
                name.ShouldBe(nameof(IPhoneHomeRunnerClient.ReleaseWorkspaceSlotAsync));
                args[0].ShouldBe(new PhoneHomeWorkspaceSlotReleaseRequest("ws-02", 5, Owner.Id));
                return Task.FromResult(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-02", 5));
            });
            var directory = Stub<ISessionRunnerDirectory>((name, args) => name switch
            {
                nameof(ISessionRunnerDirectory.DrainState) => (string?)args[0] == "remote" ? draining : null,
                nameof(ISessionRunnerDirectory.Resolve) => client,
                // Stop after the redirect so we can supply the replacement's mirror below.
                nameof(ISessionRunnerDirectory.ResolveForNewWork) => throw new ServiceUnavailableException("offline", "offline"),
                _ => throw new NotSupportedException(name),
            });
            await using var db = _world.Open();
            await using var provider = DispatchBaseGuardFixture.CreateProvider(db.Database.GetConnectionString()!,
                Owner.WorktreePath!, clock: Clock, runners: directory, git: new RemoteWorkspacePreparerFixture.PushOnlyGit(),
                configure: services =>
                {
                    services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings
                        { Enabled = true, AllowedRunnerId = target, AllowDelegatedTasks = true }));
                    services.AddSingleton<PhoneHomeLaunchPolicy>();
                    services.AddScoped<RemoteWorkspaceService>();
                });
            Owner.Status = AgentTaskStatus.Queued;
            Owner.AgentSessionId = null;
            Owner.CompletedAt = null;
            db.Add(Owner);
            await db.SaveChangesAsync(ct);
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchQueuedAsync(ct);

            var path = "/work/worktrees/" + RemoteWorkspaceService.MirrorName(Owner.Id);
            var readiness = new RemoteWorkspaceReadiness(new RemoteWorkspaceReadinessStore(db), new EfUnitOfWork(db));
            (await readiness.RecordPathAsync(Owner.Id, Owner.Attempt, target, path, ct)).ShouldBeTrue();
            await db.Entry(Owner).ReloadAsync(ct);
            Owner.RunnerId.ShouldBe(target);
            Owner.RemoteWorktreePath.ShouldBe(path);
            Owner.RemoteWorkspaceSlotReleasedAt.ShouldBe(Now);
            Owner.RemoteWorkspaceSlotId.ShouldBe("ws-02");
            Owner.Status = AgentTaskStatus.Succeeded;
            Owner.CompletedAt = Now;
            Owner.AgentSessionId = Seat.Id;
            Debt.CreatedAt = Debt.UpdatedAt = Now;
            Debt.RunnerId = target;
            Debt.RemoteWorktreePath = conflictingPath ? path + "-other" : path;
            db.AddRange(Seat, Debt, new AgentTaskEvent
            {
                Id = Debt.SettlementEventId, AgentTaskId = Owner.Id, At = Now, Type = AgentTaskEventType.Completed,
            });
            await db.SaveChangesAsync(ct);
            Git = new(Owner, Debt);
        }

        public async Task SeedAsync(CancellationToken ct, Action<Episode>? edit = null, object? extra = null,
            bool missingLease = false, Guid? store = null, bool rollback = false)
        {
            using var timing = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
            await using var db = _world.Open();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            db.AddRange(Owner, Seat);
            if (RefBinding != null)
            {
                db.Add(RefBinding);
                await db.SaveChangesAsync(ct);
                Debt.WorkspaceSnapshotJson = await SettlementSyncWorkspaceSnapshot.CaptureAsync(Resolver(db), Owner, ct);
                Debt.WorkspaceSnapshotJson.ShouldNotBeNull();
            }
            var settlement = Debt.SettlementEventId;
            var path = Owner.RemoteWorktreePath;
            edit?.Invoke(this);
            db.AddRange(Debt, Binding(Preparation, store ?? _world.StoreId),
                new AgentTaskEvent
                {
                    Id = settlement, AgentTaskId = Owner.Id, At = Debt.CreatedAt,
                    Type = Owner.Status == AgentTaskStatus.Failed ? AgentTaskEventType.Failed : AgentTaskEventType.Completed,
                    Detail = "settled",
                },
                new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = Owner.Id, At = Debt.CreatedAt,
                    Type = AgentTaskEventType.Warning, Detail = "desktop-sync=pending",
                });
            if (!missingLease)
                db.Add(new AgentTaskEvent
                {
                    Id = Guid.NewGuid(), AgentTaskId = Owner.Id, At = Owner.CreatedAt, Type = AgentTaskEventType.WorkspaceSlotLeased,
                    Detail = "slot " + Owner.RemoteWorkspaceSlotId + " generation " + (Owner.RemoteWorkspaceSlotGeneration ?? 0)
                        + " task attempt " + Owner.Attempt + " on runner '" + Owner.RunnerId + "' preparation " + Preparation.ToString("D"),
                });
            if (extra != null) db.Add(extra);
            if (Owner.RemoteWorkspaceSlotReleasedAt != null && Owner.RemoteWorktreePath == null)
            {
                var successor = Guid.NewGuid();
                db.Add(new AgentTask
                {
                    Id = successor, RootTaskId = successor, CreatedAt = Now, Status = AgentTaskStatus.Working,
                    RunnerId = Owner.RunnerId, RemoteWorktreePath = path, RemoteWorkspaceSlotId = Owner.RemoteWorkspaceSlotId,
                    RemoteWorkspaceSlotGeneration = 6, WorktreeBranch = RemoteWorkspaceService.OwnedBranch(successor),
                });
            }
            await db.SaveChangesAsync(ct);
            if (rollback) await tx.RollbackAsync(ct);
            else await tx.CommitAsync(ct);
            Git = new(Owner, Debt);
        }

        public void Stamp() => Stamp(Owner, Now);
        public static void Stamp(AgentTask task, DateTime now)
        {
            task.RemoteWorktreePath = null;
            task.RemoteWorkspaceSlotReleasedAt = now;
        }

        public async Task UpdateAsync(Action<AppDbContext, AgentTask> edit, CancellationToken ct)
        {
            await using var writer = _world.Open();
            var task = await writer.AgentTasks.SingleAsync(t => t.Id == Owner.Id, ct);
            edit(writer, task);
            (await writer.SaveChangesAsync(ct)).ShouldBeGreaterThan(0);
        }

        public async Task<AgentTask> ReadTaskAsync(CancellationToken ct)
        {
            await using var db = _world.Open();
            return await db.AgentTasks.SingleAsync(t => t.Id == Owner.Id, ct);
        }

        public async Task<AgentTaskSyncDebt> ReadDebtAsync(CancellationToken ct)
        {
            await using var db = _world.Open();
            return await db.AgentTaskSyncDebts.SingleAsync(d => d.Id == Debt.Id, ct);
        }

        public async Task<int> WarningsAsync(string prefix, CancellationToken ct)
        {
            await using var db = _world.Open();
            return await new WorkspaceSlotReleaseStore(db).CountWarningsAsync(Owner.Id, prefix, ct);
        }

        public async Task AssertStampAsync(bool released, CancellationToken ct, DateTime? releasedAt = null)
        {
            var current = await ReadTaskAsync(ct);
            current.RemoteWorktreePath.ShouldBe(released ? null : Debt.RemoteWorktreePath);
            current.RemoteWorkspaceSlotReleasedAt.ShouldBe(released ? releasedAt ?? Now : (DateTime?)null);
            current.RemoteWorkspaceSlotGeneration.ShouldBe(Owner.RemoteWorkspaceSlotGeneration);
            current.RemoteWorkspaceSlotId.ShouldBe(Owner.RemoteWorkspaceSlotId);
            current.ConcurrencyToken.ShouldBe(Owner.ConcurrencyToken);
            current.CompletionProgressEvidenceJson.ShouldBe(Owner.CompletionProgressEvidenceJson);
            (await WarningsAsync("desktop-sync=pending", ct)).ShouldBe(1);
            await using var db = _world.Open();
            (await db.AgentTaskEvents.AnyAsync(v => v.Id == Debt.SettlementEventId && v.AgentTaskId == Owner.Id, ct)).ShouldBeTrue();
        }

        public WorkspaceSlotReleaseService Reconciler(AppDbContext db, ISessionRunnerDirectory? directory = null)
        {
            var client = Stub<IPhoneHomeRunnerClient>((name, args) =>
            {
                if (name != nameof(IPhoneHomeRunnerClient.ReleaseWorkspaceSlotAsync)) throw new NotSupportedException(name);
                var request = (PhoneHomeWorkspaceSlotReleaseRequest)args[0]!;
                Sent.Add(request);
                if (Answer == "offline") throw new IOException();
                if (Answer is WorkspaceSlotCodes.GenerationMismatch or WorkspaceSlotCodes.UnknownSlot)
                    throw new ConflictException(Answer);
                return Task.FromResult(new PhoneHomeWorkspaceSlotReleaseResponse(Answer, request.SlotId, request.Generation));
            });
            directory ??= Stub<ISessionRunnerDirectory>((name, _) => name switch
            {
                nameof(ISessionRunnerDirectory.Resolve) => client,
                nameof(ISessionRunnerDirectory.GetLiveStoreId) => _world.StoreId,
                _ => throw new NotSupportedException(name),
            });
            var remote = new RemoteWorkspaceService(directory, new RemoteWorkspacePreparerFixture.PushOnlyGit(),
                NullLogger<RemoteWorkspaceService>.Instance);
            return new(new WorkspaceSlotReleaseStore(db), new EfUnitOfWork(db), remote, Clock,
                NullLogger<WorkspaceSlotReleaseService>.Instance, Options.Create(Settings));
        }

        public async Task<int> ReleaseAsync(CancellationToken ct, ISessionRunnerDirectory? directory = null)
        {
            using var timing = TestTiming.BeginPhase(TestPhaseKind.OurCode, "run");
            await using var db = _world.Open();
            return await Reconciler(db, directory).ReconcileAsync(ct);
        }

        private static TaskWorkspaceContextResolver Resolver(AppDbContext db) =>
            new(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db));

        public async Task<int> SweepAsync(CancellationToken ct, string? at = null, Func<Task>? action = null)
        {
            using var timing = TestTiming.BeginPhase(TestPhaseKind.OurCode, "run");
            await using var db = _world.Open();
            var resolver = Resolver(db);
            var never = new SingleRunnerDirectory(new RefusingSessionRunnerClient());
            var admission = Stub<IWorkspaceReservationJournal>((name, _) =>
            {
                if (name != nameof(IWorkspaceReservationJournal.TryAdmitConsumerAsync)) throw new NotSupportedException(name);
                if (AdmissionBusy) throw new WorkspaceAdmissionBusyException(new TimeoutException());
                return Task.FromResult(new WorkspaceReservationCommitResult(true, null, null));
            });
            var remote = new RemoteWorkspaceService(never, Git, NullLogger<RemoteWorkspaceService>.Instance,
                Git, Lease, admission, workspaceContexts: resolver) { Clock = Clock };
            var sweep = new SettlementSyncRecoveryService(new SettlementSyncRecoveryStore(db), new EfUnitOfWork(db),
                new EfRowLocks(db), resolver, remote, Events, Clock, NullLogger<SettlementSyncRecoveryService>.Instance,
                Options.Create(new DelegationSettings { RunnerSyncDebtMaxAttempts = 48 }));
            Exception? failure = null;
            var hits = 0;
            async Task BoundaryAsync(string stage, CancellationToken token)
            {
                Stages.Add(stage);
                if (stage != at) return;
                hits++;
                try { await action!(); }
                catch (Exception ex) { failure = ex; throw; }
            }
            sweep.BoundaryAsync = remote.SyncBoundaryAsync = BoundaryAsync;
            var count = await sweep.SweepAsync(ct);
            if (failure != null) throw failure;
            if (at != null) hits.ShouldBe(1, at);
            never.Resolved.ShouldBeEmpty("no mirror use");
            Git.Unexpected.ShouldBeEmpty();
            return count;
        }

        public async Task AdvanceToRetryAsync(int minutes, CancellationToken ct)
        {
            Clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromTicks(1));
            (await SweepAsync(ct)).ShouldBe(0, "before due");
            Clock.Advance(TimeSpan.FromTicks(1));
        }

        public async Task RecoverAsync(CancellationToken ct)
        {
            var count = await SweepAsync(ct);
            var row = await ReadDebtAsync(ct);
            AssertReady(row);
            count.ShouldBe(1);
            (await SweepAsync(ct)).ShouldBe(0);
            row.NextAttemptAt.ShouldBeNull();
            row.SourceReadyAt.ShouldBe(Now);
            row.RemoteWorktreePath.ShouldBe(Debt.RemoteWorktreePath);
            row.WorkspaceSnapshotJson.ShouldBe(Debt.WorkspaceSnapshotJson);
            row.SettlementEventId.ShouldBe(Debt.SettlementEventId);
        }

        public void AssertReady(AgentTaskSyncDebt row)
        {
            row.State.ShouldBe(State.Ready, row.ReasonCode);
            row.ConfirmedSha.ShouldBe(Debt.SourceSha);
            Git.Head.ShouldBe(Debt.SourceSha);
            Git.Pin.ShouldBe(Debt.SourceSha);
            Git.PostReads.ShouldBeGreaterThan(0);
        }
    }

    public class CallStub : DispatchProxy
    {
        internal Func<string, object?[], object?> Call { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!.Name, args!);
    }

    private static T Stub<T>(Func<string, object?[], object?> call) where T : class
    {
        var instance = DispatchProxy.Create<T, CallStub>();
        ((CallStub)(object)instance).Call = call;
        return instance;
    }

    private sealed class Desktop(AgentTask task, AgentTaskSyncDebt debt) : ILandingGit, ITaskProgressGit
    {
        public string? Fault { get; set; }
        public string? Head { get; private set; } = debt.BaselineSha;
        public string? Pin { get; private set; }
        public int Advances { get; private set; }
        public int Reads { get; private set; }
        public int PostReads { get; private set; }
        public int Fetches { get; private set; }
        public List<string> Unexpected { get; } = [];
        private string? _observed;
        private bool RefOnly => task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly;

        private void Access(string path)
        {
            Reads++;
            if (path != task.RepoPath && (RefOnly || path != task.WorktreePath)) Unexpected.Add(path);
        }

        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct)
        {
            Access(path);
            return Task.FromResult(path);
        }

        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct)
        {
            Access(repository);
            return Task.FromResult(Path.Combine(task.RepoPath!, ".git"));
        }

        public Task<string?> EndpointFingerprintAsync(string repository, CancellationToken ct)
        {
            Access(repository);
            return Task.FromResult(Fault == "endpoint" ? "changed" : debt.EndpointFingerprint);
        }

        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LandingRegistration>>(RefOnly ? [] :
                [new(task.WorktreePath!, debt.FullRef, Head, false, false)]);

        public Task<ProgressRevParse> RevParseCommitAsync(string repository, string revision, CancellationToken ct)
        {
            Access(repository);
            if (revision == "observation") return Task.FromResult(new ProgressRevParse(true, _observed, null));
            if (Pin != null) PostReads++;
            if (revision != debt.FullRef && (RefOnly || revision != "HEAD")) Unexpected.Add(revision);
            return Task.FromResult(new ProgressRevParse(true, Head, null));
        }

        public Task<ProgressRemoteObservation> ObserveExactRefAsync(string repository, string fullRef,
            string? expectedFingerprint, Guid taskId, CancellationToken ct)
        {
            Access(repository);
            if (taskId != task.Id || fullRef != debt.FullRef || expectedFingerprint != debt.EndpointFingerprint)
                Unexpected.Add("origin coordinates");
            if (Fault == "unfetched" && _observed == null) Fetches++;
            _observed = Fault == "foreign" ? new string('c', 40) : debt.SourceSha;
            return Task.FromResult(new ProgressRemoteObservation(ProgressRemoteState.Present, _observed,
                debt.EndpointFingerprint, ObservationRef: "observation"));
        }

        public Task<bool?> IsAncestorAsync(string repository, string ancestorSha, string descendantSha, CancellationToken ct) =>
            Task.FromResult<bool?>(Fault != "ancestry" && ancestorSha == debt.BaselineSha && descendantSha == _observed);

        public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> args, CancellationToken ct)
        {
            Access(repository);
            if (args[0] == "symbolic-ref")
                return Task.FromResult(RefOnly ? new LandingGitResult(1, "", "") : new LandingGitResult(0, debt.FullRef!, ""));
            if (args[0] == "update-ref" && args[^2] == RemoteWorkspaceService.SettlementPin(task.Id))
                Pin = args[^1];
            else if (RefOnly && args[0] == "update-ref" && args.Contains("--no-deref")
                && args[^3] == debt.FullRef && args[^1] == Head)
                Advance(args[^2]);
            else if (!RefOnly && repository == task.WorktreePath && args.Contains("--ff-only"))
                Advance(args[^1]);
            else if (args[0] != "status")
                Unexpected.Add(args[0]);
            return Task.FromResult(new LandingGitResult(0, "", ""));
        }

        private void Advance(string target)
        {
            Advances++;
            Head = Fault == "postcondition" ? new string('d', 40) : target;
        }

        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) => Task.FromResult(false);
        public Task<ProgressSymbolicHead> SymbolicHeadAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> HasOriginAsync(string repository, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProgressCommitTime> CommitTimeAsync(string repository, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProgressPinResult> PinBaselineAsync(string repository, Guid id, string name, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListProgressPinsAsync(string repository, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) => throw new NotSupportedException();
        public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) => throw new NotSupportedException();
    }
}
