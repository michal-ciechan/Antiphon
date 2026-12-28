using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Git = Antiphon.SessionRunner.Tests.ScratchGit;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;
using Scratch = Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>] // Serializes the shared host's active schema and runner connection.
[Timeout(35_000)] // Provisional 2x CARD-1660 Linux loaded p95 of 17.2 s.
public sealed class C2549TerminalLeaseReleaseTests
{
    private const PhoneHomeOperation Release = PhoneHomeOperation.WorkspaceSlotReleaseTerminal;
    private const string Completed = "workspace_slot_terminal_completed";
    private const string Requested = "workspace_slot_terminal_requested";
    private const string Feature = "workspaceSlotReleaseTerminalV1";
    private static readonly FakeTimeProvider Clock = new(Scratch.T0);
    private static PhoneHomeTestHost _host = null!;
    private static string _connection = null!;
    private static string Runner => _host.AllowedRunnerId;
    private static string Route => "/api/session-runners/" + Runner + "/workspace-slots/ws-01/release-terminal";
    private static string Token => OperatorTokenFile.ReadOrCreate(_host.OperatorTokenPath);

    [Before(Class)]
    public static async Task Start()
    {
        await TestDbFixture.Lifecycle.EnsureReadyAsync();
        using var phase = TestTiming.BeginFixturePhase("c2549", TestPhaseKind.HostStartup, "start");
        _host = await PhoneHomeTestHost.StartAsync(Clock, configureServices: services =>
        {
            services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(_connection)));
            services.AddScoped<IWorkspaceSlotReleaseStore, WorkspaceSlotReleaseStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<ISessionRunnerDirectory>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
            services.AddSingleton<ILandingGit, RemoteWorkspacePreparerFixture.PushOnlyGit>();
            services.AddScoped<RemoteWorkspaceService>();
            services.AddScoped<WorkspaceSlotReleaseService>();
        });
    }

    [After(Class)]
    public static async Task Stop()
    {
        using var phase = TestTiming.BeginFixturePhase("c2549", TestPhaseKind.HostShutdown, "stop");
        if (_host is not null) await _host.DisposeAsync();
    }

    [Test]
    public async Task AutomaticReleaseShowsCoordinates(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        await w.Debt(AgentTaskSyncDebtState.Pending);
        var before = await Detail(Scratch.TaskA);
        (await w.Reconcile()).ShouldBe(0);
        w.NoSend();
        await w.Debt(AgentTaskSyncDebtState.Held);
        (await w.Reconcile()).ShouldBe(1);
        w.Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(1);
        w.Peer.RequestCount(Release).ShouldBe(0);
        w.Slot.State.ShouldBe(WorkspaceSlotStates.Free);
        await w.Stamped();
        var pending = before["workspaceSlot"].ShouldNotBeNull();
        pending["revision"]!.GetValue<Guid>().ShouldBe(w.Lease.Revision);
        pending.AsObject().ContainsKey("releasedAt").ShouldBeTrue();
        pending["releasedAt"].ShouldBeNull();
        var after = (await Detail(Scratch.TaskA))["workspaceSlot"].ShouldNotBeNull();
        foreach (var item in new[] { pending, after })
        {
            item["slotId"]!.GetValue<string>().ShouldBe(w.Lease.SlotId);
            item["generation"]!.GetValue<int>().ShouldBe(w.Lease.Generation);
        }
        after["releasedAt"]!.GetValue<DateTime>().ShouldBe(w.Db.Now);
        (await Detail(await w.Db.SeedAsync())).ContainsKey("workspaceSlot").ShouldBeFalse();

        async Task<JsonObject> Detail(Guid id)
        {
            await using var scope = w.Db.Provider.CreateAsyncScope();
            var dto = await scope.ServiceProvider.GetRequiredService<AgentTaskService>().GetAsync(id, ct);
            return JsonSerializer.SerializeToNode(dto, JsonSerializerOptions.Web)!.AsObject();
        }
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task ReleasesStuckLeaseOnce(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        await using (var db = w.Db.NewDb())
        {
            // The successful lease event selects the real preparation even with a later candidate.
            db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(), AgentTaskId = Scratch.TaskA, Type = AgentTaskEventType.WorkspaceSlotLeased,
                Detail = "slot ws-01 generation 1 task attempt 1 on runner '" + Runner + "' preparation " + w.Lease.PreparationId,
                At = w.Db.Now,
            });
            var other = w.Binding(Guid.NewGuid());
            other.CreatedAt = w.Db.Now.AddSeconds(1);
            db.TaskWorktreeMirrorBindings.Add(other);
            await db.SaveChangesAsync(ct);
            var store = new WorkspaceSlotReleaseStore(db);
            var task = (await store.FindTaskAsync(Scratch.TaskA, ct))!;
            for (var i = 0; i < 3; i++)
            {
                var history = (await store.ReadHistoryAsync(task, ct)).ShouldNotBeNull();
                history.Refusals.ShouldBe(i);
                WorkspaceSlotReleaseService.RecordUnknown(store, task, history, w.Db.Now, WorkspaceSlotCodes.UnknownSlot);
                await db.SaveChangesAsync(ct);
            }
            (await store.ReadHistoryAsync(task, ct))!.Stuck.ShouldBeTrue();
        }
        (await w.Reconcile()).ShouldBe(0);
        w.NoSend();
        Scratch.Plant(w.Path, ".antiphon/reports/result.md", "retained");
        await w.Released();
        await w.Released();
        w.Peer.RequestCount(Release).ShouldBe(1);
        w.Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        w.CheckReceipt();
        w.Slot.State.ShouldBe(WorkspaceSlotStates.Free);
        Git.HeadRef(w.Path).ShouldBe(w.Tree.Base);
        Scratch.Git(w.Path, "status", "--porcelain").ShouldBeEmpty();
        var report = Directory.GetFiles(w.Pool.RetainedRoot, "result.md", SearchOption.AllDirectories).ShouldHaveSingleItem();
        File.ReadAllText(report).ShouldBe("retained");
        await w.Stamped();
        (await w.Warnings(WorkspaceSlotCodes.ReleaseStuck)).Length.ShouldBe(1);
        (await w.Warnings(WorkspaceSlotCodes.ReleaseUnknown)).Length.ShouldBe(3);
        (await w.Warnings(Requested)).ShouldHaveSingleItem().ShouldContain(w.Lease.PreparationId.ToString());
        var done = (await w.Warnings(Completed)).ShouldHaveSingleItem();
        done.ShouldContain("repair");
        done.ShouldContain("reviewer");
        done.ShouldContain(w.Lease.Revision.ToString());
    }

    [Test]
    public async Task RefusesLiveOwner(CancellationToken ct)
    {
        await using var w = await World.Start(ct, real: false);
        foreach (var status in new[] { AgentTaskStatus.Working, AgentTaskStatus.Dispatched, AgentTaskStatus.Queued, AgentTaskStatus.Blocked })
        {
            await w.Edit(t => t.Status = status);
            await Held();
        }
        await w.Db.SeedOccupantAsync(SessionStatus.Running);
        await using var db = w.Db.NewDb();
        var session = await db.AgentSessions.SingleAsync(ct);
        await w.Edit(t => { t.Status = AgentTaskStatus.Failed; t.AgentSessionId = session.Id; });
        await Held();
        session.Status = SessionStatus.Failed;
        var kill = new AgentIncident
        {
            Id = Guid.NewGuid(), SessionId = session.Id, Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            FailureReason = RunnerSlotIntentMarkers.KillGeneration + Runner, CreatedAt = w.Db.Now,
        };
        db.AgentIncidents.Add(kill);
        await db.SaveChangesAsync(ct);
        await Held();
        kill.FailureReason = RunnerSlotIntentMarkers.Reconciled;
        await db.SaveChangesAsync(ct);
        await w.Debt(AgentTaskSyncDebtState.Pending);
        await Held();
        await w.Debt(AgentTaskSyncDebtState.Held);
        await w.Db.SeedAsync(t => t.FollowUpOfTaskId = Scratch.TaskA);
        await Held();

        async Task Held()
        {
            var response = await w.Post();
            w.NoSend();
            response.Expect(409, WorkspaceSlotReleaseService.TaskLiveCode);
            await w.Unchanged();
        }
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RechecksOwnerUnderLock(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        var hold = w.Dispatch(PhoneHomeOperation.KillGeneration,
            new { sessionId = Guid.NewGuid(), expectedAcceptedStartedAt = DateTime.UtcNow });
        await w.Runtime.Entered.Task.WaitAsync(ct);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != Release) return null;
            var command = w.Dispatcher.DispatchAsync(frame, ct);
            sent.TrySetResult();
            return await command;
        };
        var post = w.Post();
        try
        {
            if (await Task.WhenAny(sent.Task, post).WaitAsync(ct) == post)
                (await post).Expect(409, WorkspaceSlotReleaseService.TaskLiveCode);
            w.Probe.Calls.ShouldBe(0);
            await w.Edit(task => task.Status = AgentTaskStatus.Working);
        }
        finally
        {
            w.Runtime.Resume.TrySetResult();
            (await hold).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        }
        (await post).Expect(409, WorkspaceSlotReleaseService.TaskLiveCode);
        w.Probe.Calls.ShouldBe(1);
        await w.Unchanged();
        await w.Edit(task => task.Status = AgentTaskStatus.Failed);
        w.Probe.Unavailable = true;
        (await w.Post()).Expect(503, "release_authority_unavailable");
        w.Probe.Calls.ShouldBe(2);
        await w.Unchanged();
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RefusesUnpublishedWork(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        var tree = w.Tree;
        Git.CreateBranch(tree.Origin, "other", tree.ShaA);
        Git.DeleteBranch(tree.Origin, Scratch.BranchA);
        var remote = "refs/remotes/origin/" + Scratch.BranchA;
        Git.RefSha(tree.Clone, remote).ShouldBe(tree.ShaA);
        await w.Refused("task_ref_missing");
        Git.HasRef(tree.Clone, remote).ShouldBeFalse();
        Git.RefSha(tree.Clone, "refs/remotes/origin/other").ShouldBe(tree.ShaA);
        Git.CreateBranch(tree.Origin, Scratch.BranchA, tree.ShaA);
        var fault = Antiphon.SessionRunner.Tests.GitFault.In(tree.Clone, "fetch", "private diagnostic");
        tree.Faults.Add(fault);
        await w.Refused("origin_unavailable");
        fault.Hits.ShouldBe(1);

        // An attached HEAD has a published branch log Git could fall back to.
        var log = Path.Combine(Scratch.GitDir(w.Path), "logs", "HEAD");
        var saved = log + ".saved";
        File.Move(log, saved);
        try
        {
            await w.Refused("unpushed_or_history_unknown");
            File.CreateSymbolicLink(log, saved);
            await w.Refused("unpushed_or_history_unknown");
            File.Delete(log);
            File.WriteAllText(log, "invalid entry\n");
            await w.Refused("unpushed_or_history_unknown");
        }
        finally { File.Move(saved, log, overwrite: true); }

        Git.Detach(w.Path);
        Scratch.Plant(w.Path, "local", "keep");
        var local = Git.CommitPath(w.Path, "local", "unpublished", "fixture");
        await w.Refused("unpushed_or_history_unknown");
        Git.ResetHard(w.Path, tree.ShaA);
        Git.Head(w.Path).ShouldBe(tree.ShaA);
        Git.HeadRef(w.Path).ShouldBe(tree.ShaA);
        Git.RefSha(tree.Clone, "refs/heads/" + Scratch.BranchA).ShouldBe(tree.ShaA);
        Git.RefSha(tree.Origin, "refs/heads/" + Scratch.BranchA).ShouldBe(tree.ShaA);
        Scratch.Git(w.Path, "reflog", "show", "--format=%H", "HEAD").ShouldContain(local);
        await w.Refused("unpushed_or_history_unknown");
        var history = File.ReadAllBytes(log);
        var mode = File.GetUnixFileMode(log);
        foreach (var denied in new[] { UnixFileMode.UserWrite, UnixFileMode.None })
        {
            try
            {
                File.SetUnixFileMode(log, denied);
                Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes(log));
                if (denied == UnixFileMode.UserWrite)
                {
                    using var append = File.Open(log, FileMode.Append, FileAccess.Write);
                    append.CanWrite.ShouldBeTrue();
                }
                await w.Refused("unpushed_or_history_unknown");
                File.GetUnixFileMode(log).ShouldBe(denied);
                w.Probe.Calls.ShouldBe(0);
            }
            finally
            {
                if (File.Exists(log)) File.SetUnixFileMode(log, mode);
            }
            File.ReadAllBytes(log).ShouldBe(history);
        }

        // Operation 42 journals settlement before it checks publication. Interrupt it
        // there with the detached commit still hidden in an appendable HEAD log.
        var before = Scratch.Tree(w.Path);
        try
        {
            File.SetUnixFileMode(log, UnixFileMode.UserWrite);
            Should.Throw<UnauthorizedAccessException>(() => File.ReadAllBytes(log));
            var automatic = new PhoneHomeWorkspaceSlotReleaseRequest(w.Lease.SlotId, w.Lease.Generation,
                w.Lease.TaskId, TaskSettled: true);
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            w.Pool.PhaseCut = phase =>
            {
                if (phase != "releasing") return;
                cut.Cancel();
                cut.Token.ThrowIfCancellationRequested();
            };
            await Should.ThrowAsync<OperationCanceledException>(() => w.Dispatcher.DispatchAsync(
                w.Frame(PhoneHomeOperation.WorkspaceSlotRelease, automatic), cut.Token));
            ct.ThrowIfCancellationRequested();
            cut.IsCancellationRequested.ShouldBeTrue();
            var intent = w.Slot;
            intent.State.ShouldBe(WorkspaceSlotStates.Releasing);
            intent.ReleaseRequested.ShouldBeTrue();
            intent.SettledRelease.ShouldBeTrue();
            intent.TerminalReleaseVerified.ShouldBeFalse();
            intent.Recipient.ShouldBe(new WorkspaceSlotRecipient(Runner, _host.StoreId));
            var resets = 0;
            w.Pool.PhaseCut = phase => { if (phase == "before-clean") resets++; };
            (await w.Post()).Expect(409, "release_pending");
            w.Peer.RequestCount(Release).ShouldBe(1);
            resets.ShouldBe(0);
            var pending = w.Pool.Ledger();
            JsonSerializer.Serialize(pending.Slots.Single()).ShouldBe(JsonSerializer.Serialize(intent));
            pending.QuarantinedDirectories.ShouldBeEmpty();
            (pending.Settlements?.Count ?? 0).ShouldBe(0);
            await w.Owed();
            Scratch.Tree(w.Path).ToArray().ShouldBe(before.ToArray());
            File.GetUnixFileMode(log).ShouldBe(UnixFileMode.UserWrite);
        }
        finally
        {
            if (File.Exists(log)) File.SetUnixFileMode(log, mode);
        }
        File.ReadAllBytes(log).ShouldBe(history);
        Git.HeadRef(w.Path).ShouldBe(tree.ShaA);
        Scratch.Git(w.Path, "show", local + ":local").ShouldBe("keep");
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RefusesUnsafeTree(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        Scratch.Plant(w.Path, "a.txt", "unsaved");
        await w.Refused("dirty_or_status_unknown");
        Git.UpdateIndex(w.Path, "--assume-unchanged", "a.txt");
        Scratch.Git(w.Path, "status", "--porcelain").ShouldBeEmpty();
        await w.Refused("dirty_or_status_unknown");
        Git.UpdateIndex(w.Path, "--no-assume-unchanged", "a.txt");
        Git.RestorePath(w.Path, "a.txt");
        var marker = Path.Combine(Scratch.GitDir(w.Path), "MERGE_HEAD");
        File.WriteAllText(marker, w.Tree.Base);
        await w.Refused("dirty_or_status_unknown");
        File.ReadAllText(marker).ShouldBe(w.Tree.Base);
        File.Delete(marker);
        var nested = Directory.CreateDirectory(w.Path + "/nested").FullName;
        Git.InitOnMain(nested, "local");
        Scratch.Plant(nested, "keep", "private");
        Git.CommitPath(nested, "keep", "unpublished", "local");
        await w.Refused("nested_unpushed");
        File.ReadAllText(nested + "/keep").ShouldBe("private");
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RefusesHolders(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        var launch = new RunnerLaunchRequest(Guid.NewGuid(), "/bin/sh", [], new Dictionary<string, string>(), w.Path, 80, 24);
        (await w.Dispatch(PhoneHomeOperation.Launch, launch)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await w.Refused(WorkspaceRetentionCodes.WorkspaceInUse);
        w.Runtime.Session = null;
        w.Scan.Result = new(true, [new(123, "child", "cwd")]);
        await w.Refused("holders");
        w.Scan.Result = new(false, []);
        await w.Refused("holder_scan_incomplete");
        w.Slot.LingerAttempts.ShouldBe(0);
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task PinsLegacyPreparation(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        using var ledger = RunnerWorkspaceSlotLedger.ForWorkspace(w.Tree.Work);
        var legacy = ledger.Read();
        legacy.Slots.Single().Recipient = null;
        ledger.Write(legacy);
        var stamp = RunnerWorkspaceBindingStore.OwnerStampPath(Scratch.GitDir(w.Path));
        var original = File.ReadAllText(stamp);
        var altered = JsonNode.Parse(original)!;
        altered["preparationId"]!.GetValue<Guid>().ShouldBe(w.Lease.PreparationId);
        altered["preparationId"] = Guid.NewGuid();
        File.WriteAllText(stamp, altered.ToJsonString());
        await w.Refused("identity");
        File.WriteAllText(stamp, original);
        await w.Refused("identity", w.Lease with { PreparationId = Guid.NewGuid() });
        File.WriteAllText(w.Settings.StoreIdPath, Guid.NewGuid().ToString());
        await w.Refused("runner_store_mismatch");
        File.WriteAllText(w.Settings.StoreIdPath, _host.StoreId.ToString());
        await using var db = w.Db.NewDb();
        var extra = w.Binding(Guid.NewGuid());
        db.TaskWorktreeMirrorBindings.Add(extra);
        await db.SaveChangesAsync(ct);
        (await w.Post()).Expect(409);
        w.NoSend();
        await w.Unchanged();
        db.TaskWorktreeMirrorBindings.Remove(extra);
        await db.SaveChangesAsync(ct);
        await w.Released();
        w.CheckReceipt();
        var replay = await w.Dispatch(Release, w.Lease);
        replay.Kind.ShouldBe(PhoneHomeFrameKind.Result);
        replay.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseResponse>(PhoneHomeFraming.Json)!
            .Settlement.ShouldBe(w.Receipt());
    }

    [Test]
    public async Task BindsTransportAndCredentials(CancellationToken ct)
    {
        await using var w = await World.Start(ct, real: false);
        (await w.Post(auth: false)).Expect(403);
        var check = new SlotReleaseAuthorityCheck(w.Lease, w.Peer.Epoch, Guid.NewGuid());
        using var callback = await _host.Http.PostAsJsonAsync(
            "/api/session-runners/" + Runner + "/workspace-slots/release-authority", check, ct);
        callback.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var stale = new HttpRequestMessage(HttpMethod.Post, callback.RequestMessage!.RequestUri)
        {
            Content = JsonContent.Create(check with { Epoch = check.Epoch - 1 }),
        };
        stale.Headers.Add(PhoneHomeProtocol.SecretHeader, _host.Secret);
        using var staleResponse = await _host.Http.SendAsync(stale, ct);
        staleResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await staleResponse.Content.ReadFromJsonAsync<SlotReleaseAuthority>(ct))!.Permitted.ShouldBeFalse();
        foreach (var invalid in new[] { "new\nline", " ", new string('x', 201), "test " + Token.ToUpperInvariant() })
            (await w.Post(reason: invalid)).Expect(400);
        (await w.Post(requester: Token)).Expect(400);
        (await w.Post(route: Route.Replace("ws-01", "ws-01-d2"))).Expect(400);
        (await w.Post(revision: Guid.NewGuid())).Expect(409);
        (await w.Post(generation: 2)).Expect(409);
        var directRoute = Route.Replace(Runner, PhoneHomeRunnerDirectory.LocalRunnerId);
        (await w.Post(route: directRoute)).Expect(409, WorkspaceSlotReleaseService.ChangedCode);
        w.NoSend();
        await w.Unchanged();
        await w.Edit(t => t.RemoteWorkspaceSlotReleasedAt = w.Db.Now);
        (await w.Post()).Expect(409);
        (await w.Db.ReadTaskAsync(Scratch.TaskA)).RemoteWorkspaceSlotReleasedAt.ShouldBe(w.Db.Now);
        await w.Edit(t => t.RemoteWorkspaceSlotReleasedAt = null);
        w.NoSend();
        await using var db = w.Db.NewDb();
        await db.Database.ExecuteSqlRawAsync(
            @"ALTER TABLE ""AgentTaskEvents"" ADD CONSTRAINT reject_request CHECK (""Detail"" NOT LIKE 'workspace_slot_terminal_requested%')", ct);
        (await w.Post()).Expect(500);
        w.NoSend();
        await w.Unchanged();
        (await w.Warnings(Requested)).ShouldBeEmpty();
        await db.Database.ExecuteSqlRawAsync(@"ALTER TABLE ""AgentTaskEvents"" DROP CONSTRAINT reject_request", ct);

        var direct = w.Binding(Guid.NewGuid());
        direct.RunnerId = PhoneHomeRunnerDirectory.LocalRunnerId;
        db.TaskWorktreeMirrorBindings.Add(direct);
        await db.SaveChangesAsync(ct);
        await w.Edit(t => t.RunnerId = direct.RunnerId);
        var refused = await w.Post(route: directRoute);
        refused.Expect(409);
        JsonNode.Parse(refused.Text)!["code"]!.GetValue<string>().ShouldBe("workspace_slot_runner_not_phone_home");
        w.NoSend();
        await w.Unchanged();
        var held = await w.Db.ReadTaskAsync(w.Lease.TaskId);
        held.RunnerId.ShouldBe(direct.RunnerId);
        held.Status.ShouldBe(AgentTaskStatus.Failed);
        held.ConcurrencyToken.ShouldBe(w.Lease.Revision);
        (await w.Warnings(Requested)).ShouldHaveSingleItem().ShouldContain(direct.PreparationId.ToString());
        await w.Edit(t => t.RunnerId = Runner);

        await w.Reconnect(compatible: false);
        var oldPeer = await w.Post();
        w.NoSend();
        oldPeer.Expect(409, "workspace_slot_release_unsupported");
        await w.Unchanged();
        var credential = Token;
        _host.Logs.Entries.Any(e => e.Message.Contains(credential, StringComparison.OrdinalIgnoreCase)
            || e.Message.Contains(_host.Secret, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RecoversLostReceiptAfterReuse(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        var received = new TaskCompletionSource<PhoneHomeFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Peer.SilentWhen(f => f.Operation == Release && received.TrySetResult(f));
        var post = w.Post();
        if (await Task.WhenAny(received.Task, post).WaitAsync(ct) == post)
            (await post).Expect(503);
        var frame = await received.Task.WaitAsync(ct);
        var result = await w.Dispatcher.DispatchAsync(frame, ct);
        result.Kind.ShouldBe(PhoneHomeFrameKind.Result, result.ErrorDetail);
        // Only ending the transport fails an in-flight waiter. Removing the
        // directory entry alone leaves the socket (and its unanswered RPC) open.
        w.Peer.Socket.Abort();
        (await post).Expect(503);
        await w.Owed();
        w.CheckReceipt();
        await w.Reconnect(compatible: true);
        w.OpenPool();
        var successor = await w.Mirror(w.Tree.RequestB());
        successor.SlotId.ShouldBe(w.Lease.SlotId);
        successor.Generation.ShouldBe(w.Lease.Generation + 1);
        Scratch.Plant(successor.Path, "owned", "B");
        await w.Released();
        w.Peer.RequestCount(Release).ShouldBe(1);
        await w.Stamped();
        w.Slot.TaskId.ShouldBe(Scratch.TaskB);
        w.Slot.State.ShouldBe(WorkspaceSlotStates.Leased);
        w.Slot.LeaseGeneration.ShouldBe(successor.Generation!.Value);
        File.ReadAllText(successor.Path + "/owned").ShouldBe("B");
        w.CheckReceipt();
    }

    [Test]
    [NativeLinuxOnly("Terminal slot release needs Linux protected workspace inventory.")]
    public async Task RetriesInterruptedIntent(CancellationToken ct)
    {
        await using var w = await World.Start(ct);
        using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var resets = 0;
        w.Pool.PhaseCut = phase =>
        {
            if (phase == "before-clean") resets++;
            if (phase != "releasing") return;
            cut.Cancel();
            cut.Token.ThrowIfCancellationRequested();
        };
        try
        {
            var result = await w.Dispatcher.DispatchAsync(w.Frame(Release, w.Lease), cut.Token);
            result.Kind.ShouldBe(PhoneHomeFrameKind.Result, result.ErrorDetail);
            cut.IsCancellationRequested.ShouldBeTrue();
        }
        catch (OperationCanceledException) when (cut.IsCancellationRequested && !ct.IsCancellationRequested) { }
        using var reopened = RunnerWorkspaceSlotLedger.ForWorkspace(w.Tree.Work);
        var intent = reopened.Read().Slots.Single();
        intent.State.ShouldBe(WorkspaceSlotStates.Releasing);
        intent.ReleaseRequested.ShouldBeTrue();
        intent.SettledRelease.ShouldBeTrue();
        intent.TerminalReleaseVerified.ShouldBeTrue();
        intent.TaskId.ShouldBe(Scratch.TaskA);
        intent.PreparationId.ShouldBe(w.Lease.PreparationId);
        intent.LeaseGeneration.ShouldBe(w.Lease.Generation);
        intent.ReleaseRequestedAtUtc.ShouldNotBeNull();
        w.Pool.PhaseCut = phase => { if (phase == "before-clean") resets++; };
        await w.Released();
        await w.Stamped();
        w.CheckReceipt();
        w.Slot.TerminalReleaseVerified.ShouldBeFalse();
        (await w.Dispatch(Release, w.Lease)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        resets.ShouldBe(1);
        w.Probe.Calls.ShouldBe(2);
    }

    [Test]
    public async Task RejectsLateStampAndRollsBackAudit(CancellationToken ct)
    {
        await using var w = await World.Start(ct, real: false);
        var valid = w.Receipt();
        foreach (var receipt in new WorkspaceSlotSettlement?[]
        {
            valid with { RunnerStoreId = Guid.NewGuid() }, valid with { PreparationId = Guid.NewGuid() }, null,
            valid with { Outcome = "quarantined" },
        })
        {
            w.Peer.Reply = f => w.Reply(f, receipt, receipt == null ? "already_free" : "released");
            (await w.Post()).Expect(409);
            await w.Owed();
        }
        w.Peer.Reply = null;
        w.Peer.ReplyAsync = async frame =>
        {
            if (frame.Operation != Release) return null;
            await w.Edit(t => t.ConcurrencyToken = Guid.NewGuid());
            return w.Reply(frame, valid);
        };
        (await w.Post()).Expect(409, WorkspaceSlotReleaseService.ChangedCode);
        await w.Owed();
        w.Peer.ReplyAsync = null;
        w.Peer.Reply = frame => w.Reply(frame, valid);
        await using var db = w.Db.NewDb();
        await db.Database.ExecuteSqlRawAsync(
            @"ALTER TABLE ""AgentTaskEvents"" ADD CONSTRAINT reject_completion CHECK (""Detail"" NOT LIKE 'workspace_slot_terminal_completed%')", ct);
        (await w.Post()).Expect(500);
        await w.Owed();
        await db.Database.ExecuteSqlRawAsync(@"ALTER TABLE ""AgentTaskEvents"" DROP CONSTRAINT reject_completion", ct);
        await w.Released();
        await w.Stamped();
        (await w.Warnings(Completed)).Length.ShouldBe(1);
    }

    [Test]
    public async Task CliTargetsOneLease(CancellationToken ct)
    {
        await using var w = await World.Start(ct, real: OperatingSystem.IsLinux());
        var revision = w.Lease.Revision;
        var quarantine = w.Receipt() with { Outcome = "quarantined" };
        if (OperatingSystem.IsLinux())
        {
            // A child appeared after durable intent. The original directory must stay in custody.
            w.Pool.PhaseCut = phase =>
            {
                if (phase == "before-clean") w.Scan.Result = new(true, [new(123, "child", "cwd")]);
                if (phase == "quarantine-recorded") w.Scan.Result = new(true, []);
            };
        }
        else
            w.Peer.Reply = frame => w.Reply(frame, quarantine, quarantine.Outcome);
        var firstPost = await w.Post();
        firstPost.Expect(200);
        JsonNode.Parse(firstPost.Text)!["outcome"]!.GetValue<string>().ShouldBe("quarantined");
        await w.Stamped();
        var stamped = await w.Db.ReadTaskAsync(w.Lease.TaskId);
        var replay = await w.Post(revision: revision);
        replay.ShouldBe(firstPost);
        await w.Stamped();
        w.Peer.RequestCount(Release).ShouldBe(1);
        w.Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        (await w.Warnings(Requested)).ShouldHaveSingleItem();
        var completion = (await w.Warnings(Completed)).ShouldHaveSingleItem();
        completion.ShouldContain(revision.ToString());
        completion.ShouldContain("outcome quarantined ");
        var after = await w.Db.ReadTaskAsync(w.Lease.TaskId);
        after.RemoteWorkspaceSlotReleasedAt.ShouldBe(stamped.RemoteWorkspaceSlotReleasedAt);
        after.ConcurrencyToken.ShouldBe(stamped.ConcurrencyToken);
        if (OperatingSystem.IsLinux())
        {
            w.CheckReceipt(quarantine);
            w.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Path.ShouldBe(w.Path);
            w.Probe.Calls.ShouldBe(1);
        }

        var caller = Guid.NewGuid().ToString();
        var outcome = "released";
        var token = Token;
        var http = new RecordingOperatorHttp(_ => outcome == "quarantined"
            ? new(replay.Status, replay.Text)
            : new(outcome == "held" ? 409 : 200, JsonSerializer.Serialize(new { runnerId = Runner, taskId = Scratch.TaskA,
                generation = 1, slotId = "ws-01", revision, outcome, detail = token })));
        string[] valid = ["release-terminal", "--runner", Runner, "--slot", "ws-01", "--task-id", Scratch.TaskA.ToString(),
            "--generation", "1", "--revision", revision.ToString(), "--reason", "repair"];
        Run(valid).ShouldBe(0);
        var first = http.Calls.ShouldHaveSingleItem();
        first.Method.ShouldBe("POST");
        first.Path.ShouldBe(Route);
        (first.Headers[OperatorTokenFile.Header] == token).ShouldBeTrue();
        var body = JsonNode.Parse(first.Body!)!;
        body["taskId"]!.GetValue<Guid>().ShouldBe(Scratch.TaskA);
        body["generation"]!.GetValue<int>().ShouldBe(1);
        body["revision"]!.GetValue<Guid>().ShouldBe(revision);
        body["requester"]!.GetValue<string>().ShouldBe("task " + caller);
        body["reason"]!.GetValue<string>().ShouldBe("repair");
        Run(valid).ShouldBe(0);
        foreach (var disposition in new[] { "held", "quarantined", "unknown" })
        {
            outcome = disposition;
            Run(valid).ShouldBe(1);
        }
        http.Calls.Count.ShouldBe(5);
        Run([.. valid, "--disposition", "AcceptLoss"]).ShouldBe(2);
        Run([.. valid, "--force"]).ShouldBe(2);
        Run([.. valid, "--all-runners"]).ShouldBe(2);
        Run([.. valid, "--dir-id", "0123456789ab"]).ShouldBe(2);
        foreach (var invalid in new[] { "*", "ws-01,ws-02", "ws-01-d3" })
            Run(valid.Select(s => s == "ws-01" ? invalid : s).ToArray()).ShouldBe(2);
        Run(valid.Select(s => s == "1" ? "0" : s).ToArray()).ShouldBe(2);
        Run(valid.Select(s => s == Scratch.TaskA.ToString() ? Guid.Empty.ToString() : s).ToArray()).ShouldBe(2);
        Run(valid, missing: true).ShouldBe(2);
        http.Calls.Count.ShouldBe(5);

        int Run(string[] args, bool missing = false)
        {
            ct.ThrowIfCancellationRequested();
            var output = new StringWriter();
            try
            {
                var options = WorkspaceSlotsOptions.Parse(args, _host.Http.BaseAddress!.ToString(), "",
                    _host.OperatorTokenPath + (missing ? ".absent" : ""), caller);
                var exit = WorkspaceSlots.Run(options, NightlyHost.Production(output, output),
                    new System.IO.Abstractions.FileSystem(), http.Transport);
                if (outcome == "quarantined") output.ToString().ShouldContain("quarantined");
                return exit;
            }
            catch (NightlyUsageException e) { output.Write(e.Message); return 2; }
            finally { output.ToString().Contains(token, StringComparison.OrdinalIgnoreCase).ShouldBeFalse(); }
        }
    }

    private sealed record Response(int Status, string Text)
    {
        public void Expect(int code, string? reason = null)
        {
            Status.ShouldBe(code, Text);
            if (reason is not null) Text.ShouldContain(reason);
        }
    }

    private sealed class World(CancellationToken ct) : IAsyncDisposable
    {
        public Rig Db = null!;
        public PhoneHomeScriptedPeer Peer = null!;
        public Scratch Tree = null!;
        public RunnerWorkspaceSlotPool Pool = null!;
        public PhoneHomeSettings Settings = null!;
        public PhoneHomeCommandDispatcher Dispatcher = null!;
        public TerminalSlotRelease Lease = null!;
        public readonly Surface Runtime = new();
        public readonly Processes Scan = new();
        public readonly ProbeHandler Probe = new();
        private HttpClient? _http;
        private SortedDictionary<string, string>? _initial;
        public string Path => Lease.Path;
        public WorkspaceSlotRecord Slot => Pool.Ledger().Slots.Single();

        public static async Task<World> Start(CancellationToken token, bool real = true)
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
            var w = new World(token);
            try
            {
                await w.Reconnect(compatible: true);
                w.Db = await Rig.StartAsync(s => s.WorkspaceSlotsEnabled = true,
                    transport: new(Clock, _host, w.Peer, _host.Directory.SnapshotLive(Runner)!),
                    configure: services => services.AddScoped<WorkspaceSlotReleaseService>());
                _connection = w.Db.Schema.ConnectionString;
                var prep = Guid.NewGuid();
                var path = "/work/worktrees/ws-01";
                if (real)
                {
                    w.Tree = Scratch.Create();
                    w.Settings = new()
                    {
                        Enabled = true, AllowedCwd = w.Tree.Work, RunnerRepository = w.Tree.Clone, RunnerId = Runner,
                        WorkspaceSlots = Scratch.Settings(), ServerOrigin = _host.Http.BaseAddress!.ToString(),
                        SecretPath = w.Tree.Root + "/secret", StoreIdPath = w.Tree.Root + "/store-id",
                        CapacityStatePath = w.Tree.Root + "/capacity",
                    };
                    File.WriteAllText(w.Settings.StoreIdPath, _host.StoreId.ToString());
                    File.WriteAllText(w.Settings.SecretPath, _host.Secret);
                    w._http = new HttpClient(w.Probe);
                    w.OpenPool();
                    var mirror = await w.Mirror(w.Tree.RequestA() with { PreparationId = prep });
                    mirror.SlotId.ShouldBe("ws-01");
                    mirror.Generation.ShouldBe(1);
                    path = mirror.Path;
                    w._initial = Scratch.Tree(path);
                }
                await w.Db.SeedAsync(task =>
                {
                    task.Id = task.RootTaskId = Scratch.TaskA;
                    task.WorktreeBranch = Scratch.BranchA;
                    task.RemoteWorktreePath = path;
                    task.RemoteWorkspaceSlotId = "ws-01";
                    task.RemoteWorkspaceSlotGeneration = 1;
                    task.Status = AgentTaskStatus.Failed;
                    task.Role = AgentTaskRole.Review;
                    task.CompletedAt = w.Db.Now;
                });
                var row = await w.Db.ReadTaskAsync(Scratch.TaskA);
                w.Lease = new(Runner, _host.StoreId, "ws-01", 1, row.Id, row.Attempt, row.ConcurrencyToken, prep, Scratch.BranchA, path);
                await using var db = w.Db.NewDb();
                db.TaskWorktreeMirrorBindings.Add(w.Binding(prep));
                await db.SaveChangesAsync(token);
                return w;
            }
            catch { await w.DisposeAsync(); throw; }
        }

        public TaskWorktreeMirrorBinding Binding(Guid prep) => new()
        {
            Id = Guid.NewGuid(), TaskId = Lease.TaskId, Attempt = Lease.Attempt, RunnerId = Runner,
            RunnerStoreId = _host.StoreId.ToString(), PreparationId = prep, BindingId = Guid.NewGuid(),
            WorktreePath = Path, SourceFullRef = "refs/heads/" + Lease.Branch, CreatedAt = Db.Now,
        };

        public async Task Reconnect(bool compatible)
        {
            if (Peer != null) await Peer.DisposeAsync();
            Peer = await _host.ConnectPeerAsync(capabilities: new RunnerCapabilitiesDto("InboxConhost", "inbox", "test", false,
                Features: compatible ? [RunnerCapabilityFeatures.WorkspaceSlotV1, Feature] : [RunnerCapabilityFeatures.WorkspaceSlotV1]));
            _host.Directory.MarkRecovered(_host.Directory.SnapshotLive(Runner)!);
            Peer.ReplyAsync = async frame => (frame.Operation is Release or PhoneHomeOperation.WorkspaceSlotRelease) && Dispatcher != null
                ? await Dispatcher.DispatchAsync(frame, ct) : null;
        }

        public void OpenPool()
        {
            Pool?.Dispose();
            var service = Tree.Service();
            Pool = Tree.Pool(service: service, processes: Scan);
            Dispatcher = new(Runtime, Settings, time: Clock) { ReleaseAuthority = new(_http!, Settings) };
            Dispatcher.UseWorkspace(service);
        }

        public PhoneHomeFrame Frame(PhoneHomeOperation op, object body) => new(PhoneHomeFrameKind.Request,
            Peer.Epoch, Guid.NewGuid(), op, JsonSerializer.SerializeToElement(body, PhoneHomeFraming.Json));
        public Task<PhoneHomeFrame> Dispatch(PhoneHomeOperation op, object body) => Dispatcher.DispatchAsync(Frame(op, body), ct);

        public async Task<PhoneHomeWorkspaceMirrorResponse> Mirror(WorkspaceSlotLeaseRequest lease)
        {
            var result = await Dispatch(PhoneHomeOperation.WorkspaceMirror, new PhoneHomeWorkspaceMirrorRequest(
                lease.Branch, lease.Sha, "task-" + lease.TaskId.ToString("N")[..8], Binding:
                new(lease.TaskId, 1, lease.PreparationId, Runner, _host.StoreId.ToString()), Slot: true));
            result.Kind.ShouldBe(PhoneHomeFrameKind.Result, result.ErrorDetail);
            return result.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!;
        }

        public async Task<Response> Post(bool auth = true, string? route = null, string reason = "repair",
            string requester = "reviewer", Guid? revision = null, int generation = 1)
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
            using var request = new HttpRequestMessage(HttpMethod.Post, route ?? Route)
            {
                Content = JsonContent.Create(new { taskId = Lease.TaskId, generation, revision = revision ?? Lease.Revision, reason, requester }),
            };
            if (auth) request.Headers.Add(OperatorTokenFile.Header, Token);
            using var response = await _host.Http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            text.Contains(Token, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
            text.Contains(_host.Secret, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
            return new((int)response.StatusCode, text);
        }

        public async Task Released()
        {
            var response = await Post();
            response.Expect(200);
            var body = JsonNode.Parse(response.Text)!;
            body["outcome"]!.GetValue<string>().ShouldBe("released");
            body["slotId"]!.GetValue<string>().ShouldBe(Lease.SlotId);
            body["generation"]!.GetValue<int>().ShouldBe(Lease.Generation);
            body["taskId"]!.GetValue<Guid>().ShouldBe(Lease.TaskId);
            if (Dispatcher != null)
            {
                Dispatcher.Capabilities().Features!.ShouldContain(Feature);
                new PhoneHomeCommandDispatcher(Runtime, Settings, time: Clock).Capabilities().Features!.ShouldNotContain(Feature);
            }
        }

        public WorkspaceSlotSettlement Receipt() =>
            new(Runner, _host.StoreId, Lease.SlotId, Lease.Generation, Lease.TaskId, "released") { PreparationId = Lease.PreparationId };

        public PhoneHomeFrame? Reply(PhoneHomeFrame frame, WorkspaceSlotSettlement? receipt, string outcome = "released") =>
            frame.Operation != Release ? null : frame with
            {
                Kind = PhoneHomeFrameKind.Result,
                Payload = JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotReleaseResponse(
                    outcome, Lease.SlotId, Lease.Generation) { Settlement = receipt }, PhoneHomeFraming.Json),
            };

        public void CheckReceipt(WorkspaceSlotSettlement? expected = null)
        {
            using var ledger = RunnerWorkspaceSlotLedger.ForWorkspace(Tree.Work);
            ledger.Read().Settlements.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(expected ?? Receipt());
        }

        public async Task Refused(string code, TerminalSlotRelease? command = null)
        {
            var before = Scratch.Tree(Path);
            var owner = JsonSerializer.Serialize(Slot);
            var reply = await Dispatch(Release, command ?? Lease);
            reply.ErrorDetail.ShouldBe(code);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Error);
            JsonSerializer.Serialize(Slot).ShouldBe(owner);
            await Unchanged(before);
        }

        public async Task Unchanged(SortedDictionary<string, string>? expected = null)
        {
            await Owed();
            if (Pool == null) return;
            var ledger = Pool.Ledger();
            var owner = ledger.Slots.Single();
            owner.State.ShouldBe(WorkspaceSlotStates.Leased);
            owner.TaskId.ShouldBe(Lease.TaskId);
            owner.LeaseGeneration.ShouldBe(Lease.Generation);
            owner.PreparationId.ShouldBe(Lease.PreparationId);
            owner.ReleaseRequested.ShouldBeFalse();
            owner.SettledRelease.ShouldBeFalse();
            ledger.QuarantinedDirectories.ShouldBeEmpty();
            (ledger.Settlements?.Count ?? 0).ShouldBe(0);
            Scratch.Tree(Path).ToArray().ShouldBe((expected ?? _initial)!.ToArray());
            Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        }

        public void NoSend()
        {
            Peer.RequestCount(Release).ShouldBe(0);
            Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(0);
        }

        public async Task Owed()
        {
            var task = await Db.ReadTaskAsync(Lease.TaskId);
            task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            task.RemoteWorktreePath.ShouldBe(Path);
            task.RemoteWorkspaceSlotGeneration.ShouldBe(Lease.Generation);
            task.RemoteWorkspaceSlotId.ShouldBe(Lease.SlotId);
            (await Warnings(Completed)).ShouldBeEmpty();
        }

        public async Task Stamped()
        {
            var task = await Db.ReadTaskAsync(Lease.TaskId);
            task.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
            task.RemoteWorktreePath.ShouldBeNull();
            task.RemoteWorkspaceSlotId.ShouldBe(Lease.SlotId);
            task.RemoteWorkspaceSlotGeneration.ShouldBe(Lease.Generation);
        }

        public async Task<string[]> Warnings(string prefix) =>
            (await Db.EventsAsync(Lease.TaskId, AgentTaskEventType.Warning))
            .Where(e => e.Detail.StartsWith(prefix, StringComparison.Ordinal)).Select(e => e.Detail).ToArray();

        public async Task Edit(Action<AgentTask> change)
        {
            await using var db = Db.NewDb();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == Scratch.TaskA, ct);
            change(task);
            await db.SaveChangesAsync(ct);
            Lease = Lease with { Revision = task.ConcurrencyToken };
        }

        public async Task Debt(AgentTaskSyncDebtState state)
        {
            await using var db = Db.NewDb();
            var debt = await db.AgentTaskSyncDebts.SingleOrDefaultAsync(ct);
            if (debt == null)
            {
                debt = new() { Id = Guid.NewGuid(), TaskId = Lease.TaskId, Attempt = Lease.Attempt,
                    SettlementEventId = Guid.NewGuid(), CreatedAt = Db.Now, UpdatedAt = Db.Now };
                db.AgentTaskSyncDebts.Add(debt);
            }
            debt.State = state;
            debt.ReasonCode = state == AgentTaskSyncDebtState.Pending ? "runner_sync_lease_busy" : "runner_sync_dirty";
            await db.SaveChangesAsync(ct);
        }

        public async Task<int> Reconcile()
        {
            await using var scope = Db.Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "cleanup");
            if (Peer != null) await Peer.DisposeAsync();
            if (Db != null) await Db.DisposeAsync();
            _http?.Dispose();
            Pool?.Dispose();
            Tree?.Dispose();
        }
    }

    private sealed class ProbeHandler() : DelegatingHandler(new HttpClientHandler())
    {
        public int Calls;
        public bool Unavailable;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Unavailable) throw new HttpRequestException();
            return base.SendAsync(request, ct);
        }
    }

    private sealed class Processes : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        public HolderScan Result = new(true, []);
        public HolderScan Scan(string path) => Result;
        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Result.Holders;
    }

    private sealed class Surface : IPhoneHomeRuntimeSurface
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RunnerSessionDto? Session;
        public RunnerCapabilitiesDto Capabilities() => new("InboxConhost", "inbox", "test", false, Features: []);
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => Session == null ? [] : [Session];
        public int OwnedSessionCount => List().Count;
        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) =>
            Task.FromResult(Session = new RunnerSessionDto(request.SessionId, 123, Clock.GetUtcNow().UtcDateTime, "Running", null, "", 0));
        public async Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            return new(sessionId, false, KillGenerationOutcomes.Missing);
        }
        public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public RunnerBufferDto GetBuffer(Guid sessionId) => throw new NotSupportedException();
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    }
}
