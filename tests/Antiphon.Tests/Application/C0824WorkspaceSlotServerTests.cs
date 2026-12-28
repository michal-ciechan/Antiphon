using Antiphon.Server.Infrastructure.Data;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0824 S1 CP-4. The server half of the runner workspace slot pool, against a scripted phone-home
/// peer: the flag-off mirror request is unchanged, a slot lease carries Cold, a pool bound holds the task
/// without a fallback mirror, legacy removal treats slot_managed as removed, ownership compares
/// (slot, generation), and the release reconciler needs every D-10 condition.
/// </summary>
[Category("Integration")]
// CARD-1660 (R5): each test builds its own rig, and the class runs its 24 cases in parallel. Measured on
// server2 on 2026-11-02 at 30cb5279b: per-test p95 12.6-15.8 s alone (load 17-28), 17.2 s with 16 busy
// threads beside it (load 37). The budget is 2x that loaded p95; it was 20 s and went red under load.
[Timeout(35_000)]
public sealed class C0824WorkspaceSlotServerTests
{
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C2140_Production_client_authenticates_and_replays_a_lost_slot_receipt(CancellationToken ct)
    {
        var task = Guid.NewGuid();
        var branch = "feat/card-task-" + task.ToString("N")[..8];
        await using var fixture = new LandingGitFixture(taskId: task, sourceBranch: branch);
        await fixture.InitializeAsync();
        var root = Path.Combine(fixture.Root, "desktop-slots");
        var repository = Path.Combine(root, "repos", "antiphon");
        Directory.CreateDirectory(Path.GetDirectoryName(repository)!);
        await fixture.RequiredAsync(fixture.Root, "clone", "--no-hardlinks", "--branch", "master", "--", fixture.Remote, repository);
        var store = Guid.NewGuid();
        File.WriteAllText(Path.Combine(root, "workspace-store-id"), store.ToString("D"));
        var secretPath = Path.Combine(fixture.Root, "transport-secret");
        var operatorPath = Path.Combine(fixture.Root, "operator-token");
        WriteCredential(secretPath, Guid.NewGuid().ToString("N"));
        var operatorToken = Guid.NewGuid().ToString("N");
        WriteCredential(operatorPath, operatorToken);
        var leaseRequest = new PhoneHomeWorkspaceMirrorRequest(branch, fixture.SeedSha, "task-" + task.ToString("N")[..8],
            Binding: new(task, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + branch), Slot: true);

        using var drop = new LoseSlotReply { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false } };
        await using (var app = await StartAsync())
        {
            using var baseClient = new HttpClient();
            var missing = Client(app, baseClient, secretFile: null);
            var unauthorized = await Should.ThrowAsync<RunnerProblemException>(() => missing.LeaseWorkspaceSlotAsync(leaseRequest, ct));
            unauthorized.StatusCode.ShouldBe(401);
            unauthorized.Code.ShouldBe("workspace_slot_unauthorized");
            // Review ac67d67a D-1: the operator ledger read goes through the same real client and secret check.
            var unread = await Should.ThrowAsync<RunnerProblemException>(() => missing.GetWorkspaceSlotLedgerAsync(ct));
            (unread.StatusCode, unread.Code).ShouldBe((401, "workspace_slot_unauthorized"));
            File.Exists(Path.Combine(root, "workspace-slots", "ledger.json")).ShouldBeFalse();
            var producer = Client(app, baseClient, secretPath, drop);
            await Should.ThrowAsync<HttpRequestException>(() => producer.LeaseWorkspaceSlotAsync(leaseRequest, ct));
            drop.Receipt.ShouldNotBeNull();
        }

        await using var reopened = await StartAsync();
        using var retryTransport = new HttpClient();
        var retry = Client(reopened, retryTransport, secretPath);
        var replay = await retry.LeaseWorkspaceSlotAsync(leaseRequest, ct);
        replay.ShouldBe(drop.Receipt);
        File.ReadAllText(Path.Combine(replay.Path, "fixture-owner.txt")).Trim().ShouldBe(task.ToString("N"));
        // Review ac67d67a D-1: after the replay the real client reads the lease the operator commands act on.
        var ledger = await retry.GetWorkspaceSlotLedgerAsync(ct);
        ledger.StoreId.ShouldBe(store);
        var held = ledger.Slots.Where(slot => slot.SlotId == replay.SlotId).ShouldHaveSingleItem();
        (held.Generation, held.TaskId, held.State).ShouldBe((replay.Generation!.Value, (Guid?)task, "Leased"));
        held.PreparationId.ShouldBe(leaseRequest.Binding!.PreparationId);
        var release = new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(
            Guid.NewGuid(), new(replay.SlotId!, replay.Generation!.Value, task));
        var conflict = await Should.ThrowAsync<ConflictException>(() => retry.ReleaseWorkspaceSlotAsync(release, ct));
        conflict.Code.ShouldBe("runner_store_mismatch");
        var quarantine = new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest>(
            Guid.NewGuid(), new("fixture-only", "Removed", "fixture"));
        var forbidden = await Should.ThrowAsync<RunnerProblemException>(
            () => retry.ReleaseWorkspaceSlotQuarantineAsync(quarantine, operatorToken: null, ct));
        forbidden.StatusCode.ShouldBe(403);
        forbidden.Code.ShouldBe("workspace_slot_operator_required");
        // Review ac67d67a A-3: a token the server accepted but the runner does not hold names the runner's token file.
        var mismatch = await Should.ThrowAsync<RunnerProblemException>(
            () => retry.ReleaseWorkspaceSlotQuarantineAsync(quarantine, operatorToken: "not-the-runner-token", ct));
        (mismatch.StatusCode, mismatch.Code).ShouldBe((502, "workspace_slot_runner_operator_mismatch"));
        mismatch.Message.ShouldContain("runner's operator token");
        mismatch.Message.ShouldNotContain("not-the-runner-token");
        var reset = new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest>(
            Guid.NewGuid(), new(Guid.NewGuid(), ["ws-01"], false, "fixture", "operator check"));
        (await Should.ThrowAsync<RunnerProblemException>(
            () => retry.ColdResetWorkspaceSlotsAsync(reset, operatorToken: null, ct))).StatusCode.ShouldBe(403);
        (await Should.ThrowAsync<ConflictException>(() =>
            retry.ReleaseWorkspaceSlotQuarantineAsync(quarantine, operatorToken, ct))).Code.ShouldBe("runner_store_mismatch");
        (await retry.LeaseWorkspaceSlotAsync(leaseRequest, ct)).ShouldBe(replay);

        async Task<WebApplication> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DirectWorkspaceSlots:Enabled"] = "true",
                ["DirectWorkspaceSlots:Root"] = root,
                ["PhoneHome:Enabled"] = "false",
                ["SessionRunner:WorkspaceSlotSecretPath"] = secretPath,
                ["Operator:TokenPath"] = operatorPath,
            });
            builder.Services.AddSingleton(NoHolders());
            builder.AddDirectWorkspaceSlots();
            var app = builder.Build();
            app.MapDirectWorkspaceSlots();
            await app.StartAsync(ct);
            return app;
        }

        static void WriteCredential(string path, string value)
        {
            using var stream = OwnerPrivateCredentialFile.Create(path);
            using var writer = new StreamWriter(stream);
            writer.Write(value);
        }

        static SessionRunnerHttpClient Client(WebApplication app, HttpClient transport, string? secretFile, HttpMessageHandler? handler = null) =>
            new(transport, new WorkspaceSlotHttpFactory(handler),
                Options.Create(new Antiphon.Server.Application.Settings.SessionRunnerSettings
                {
                    BaseUrl = app.Urls.Single(), WorkspaceSlotSecretPath = secretFile,
                }));
    }

    private const string NativeWindowsReason =
        "CARD-2140 S4 CP-7: the direct Windows slot lifecycle (NTFS junction, long paths, Windows holder scans) runs natively on the desktop.";

    /// <summary>
    /// CARD-2140 V-4/R-4 (CP-7, native Windows). A private direct runner (its own clone under the slot root) and the server's
    /// real client against a disposable origin, with the canonical repository as the second, independent clone. Task A leases
    /// <c>ws-01</c> (the launch cwd: its own checkout at the pinned SHA), commits and publishes; the exact tip is on origin. Its
    /// settled release frees the leaf without following a junction out of the slot root, and keeps warm long-path output.
    /// Task B then leases the same leaf at a greater generation. A's stale release (its stored generation) is refused and B
    /// keeps custody. A late land of A's original SHA from the canonical clone succeeds while B owns the leaf, and B's files
    /// and ref survive. PC-4: route the release by path or the slot's current generation; B loses custody.
    /// </summary>
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    [Timeout(120_000)]
    public async Task C2140_Direct_windows_launch_settle_release_and_reuse(CancellationToken ct)
    {
        NativeWindowsGate.Require(NativeWindowsReason);
        var taskA = Guid.NewGuid();
        var branchA = "feat/card-task-" + taskA.ToString("N")[..8];
        await using var fixture = new LandingGitFixture(taskId: taskA, sourceBranch: branchA);
        await fixture.InitializeAsync();
        var root = Path.Combine(fixture.Root, "desktop-slots");
        var runnerClone = Path.Combine(root, "repos", "antiphon");
        Directory.CreateDirectory(Path.GetDirectoryName(runnerClone)!);
        await fixture.RequiredAsync(fixture.Root, "clone", "--no-hardlinks", "--branch", "master", "--", fixture.Remote, runnerClone);
        await fixture.RequiredAsync(runnerClone, "config", "--local", "core.longpaths", "true");
        var store = Guid.NewGuid();
        File.WriteAllText(Path.Combine(root, "workspace-store-id"), store.ToString("D"));
        var secretPath = Path.Combine(fixture.Root, "transport-secret");
        var operatorPath = Path.Combine(fixture.Root, "operator-token");
        WriteOwnerPrivate(secretPath, Guid.NewGuid().ToString("N"));
        WriteOwnerPrivate(operatorPath, Guid.NewGuid().ToString("N"));
        var taskB = Guid.NewGuid();
        var branchB = "feat/card-task-" + taskB.ToString("N")[..8];
        await fixture.RequiredAsync(fixture.Repository, "push", "origin", fixture.SeedSha + ":refs/heads/" + branchB);
        // A junction target outside the slot root: a release or reuse must never delete through it.
        var outside = Path.Combine(fixture.Root, "outside-sentinel");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside");

        await using var app = await StartDirectRunnerAsync(root, secretPath, operatorPath, ct);
        using var transport = new HttpClient();
        var client = new SessionRunnerHttpClient(transport, new WorkspaceSlotHttpFactory(null),
            Options.Create(new Antiphon.Server.Application.Settings.SessionRunnerSettings { BaseUrl = app.Urls.Single(), WorkspaceSlotSecretPath = secretPath }));
        PhoneHomeWorkspaceMirrorRequest Lease(Guid task, string branch) => new(branch, fixture.SeedSha, "task-" + task.ToString("N")[..8],
            Binding: new(task, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + branch), Slot: true);

        // Launch cwd and ownership: A's lease is its own checkout of A's branch at the pinned SHA, inside the slot root.
        var leaseA = await client.LeaseWorkspaceSlotAsync(Lease(taskA, branchA), ct);
        var leaf = leaseA.Path;
        (leaseA.SlotId, Path.GetDirectoryName(leaf)).ShouldBe(("ws-01", Path.Combine(root, "worktrees")));
        Path.GetFullPath((await fixture.RequiredAsync(leaf, "rev-parse", "--show-toplevel")).Trim()).ShouldBe(Path.GetFullPath(leaf));
        (await fixture.RequiredAsync(leaf, "rev-parse", "HEAD")).Trim().ShouldBe(fixture.SeedSha);
        (await fixture.RequiredAsync(leaf, "symbolic-ref", "--short", "HEAD")).Trim().ShouldBe(branchA);

        // A's work: warm output past MAX_PATH and a junction under ignored obj/, then a commit published to origin.
        var longOutput = Path.Combine(leaf, "obj", "Debug", "net9.0", new string('l', 120), new string('m', 120), "warm.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(longOutput)!);
        File.WriteAllText(longOutput, "warm");
        longOutput.Length.ShouldBeGreaterThan(260);
        await JunctionAsync(Path.Combine(leaf, "obj", "outside-link"), outside, ct);
        File.WriteAllText(Path.Combine(leaf, "work-a.txt"), "task A\n");
        await fixture.RequiredAsync(leaf, "add", "work-a.txt");
        await fixture.RequiredAsync(leaf, "commit", "-m", "task A");
        var shaA = (await fixture.RequiredAsync(leaf, "rev-parse", "HEAD")).Trim();
        await fixture.RequiredAsync(leaf, "push", "origin", "HEAD:refs/heads/" + branchA);
        (await fixture.RequiredAsync(fixture.Repository, "ls-remote", "origin", "refs/heads/" + branchA)).Split('\t')[0].ShouldBe(shaA,
            "exact publication: origin holds A's tip");

        // Settlement and occupancy release: the pushed slot is released (a Windows holder scan may defer it briefly).
        var releaseA = new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(store, new("ws-01", leaseA.Generation!.Value, taskA, TaskSettled: true));
        var released = await client.ReleaseWorkspaceSlotAsync(releaseA, ct);
        for (var attempt = 1; released.Outcome == "deferred" && attempt <= 3; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            released = await client.ReleaseWorkspaceSlotAsync(releaseA, ct);
        }
        released.Outcome.ShouldBe("released", released.Detail);
        File.Exists(Path.Combine(outside, "keep.txt")).ShouldBeTrue("the release never follows a junction out of the slot root");
        var free = (await client.GetWorkspaceSlotLedgerAsync(ct)).Slots.Single(slot => slot.SlotId == "ws-01");
        (free.State, free.TaskId).ShouldBe(("Free", (Guid?)null));

        // Reuse: B leases the same leaf at a greater generation; warm output is kept (D-6).
        var leaseB = await client.LeaseWorkspaceSlotAsync(Lease(taskB, branchB), ct);
        (leaseB.SlotId, leaseB.Path).ShouldBe(("ws-01", leaf));
        leaseB.Generation!.Value.ShouldBeGreaterThan(leaseA.Generation.Value);
        (await fixture.RequiredAsync(leaf, "symbolic-ref", "--short", "HEAD")).Trim().ShouldBe(branchB);
        File.Exists(Path.Combine(leaf, "work-a.txt")).ShouldBeFalse("B starts from its own pinned SHA");
        File.Exists(longOutput).ShouldBeTrue("warm long-path output survives the reuse");
        File.Exists(Path.Combine(outside, "keep.txt")).ShouldBeTrue();
        File.WriteAllText(Path.Combine(leaf, "work-b.txt"), "task B\n");

        // A stale release names A's stored generation: refused, and B keeps custody.
        var stale = await Should.ThrowAsync<ConflictException>(() => client.ReleaseWorkspaceSlotAsync(releaseA, ct));
        stale.Code.ShouldBe(WorkspaceSlotCodes.GenerationMismatch);
        var held = (await client.GetWorkspaceSlotLedgerAsync(ct)).Slots.Single(slot => slot.SlotId == "ws-01");
        (held.State, held.TaskId, held.Generation).ShouldBe(("Leased", (Guid?)taskB, leaseB.Generation.Value));

        // Late land of A's original SHA from the canonical clone while B owns the leaf; B's files and ref survive.
        await fixture.RequiredAsync(fixture.Repository, "fetch", "origin", "refs/heads/" + branchA);
        (await fixture.RequiredAsync(fixture.Repository, "rev-parse", "FETCH_HEAD")).Trim().ShouldBe(shaA);
        await fixture.RequiredAsync(fixture.Repository, "merge", "--ff-only", "FETCH_HEAD");
        await fixture.RequiredAsync(fixture.Repository, "push", "origin", "HEAD:refs/heads/master");
        (await fixture.RequiredAsync(fixture.Repository, "ls-remote", "origin", "refs/heads/master")).Split('\t')[0].ShouldBe(shaA);
        (await fixture.RequiredAsync(leaf, "symbolic-ref", "--short", "HEAD")).Trim().ShouldBe(branchB);
        (await fixture.RequiredAsync(leaf, "rev-parse", "HEAD")).Trim().ShouldBe(fixture.SeedSha);
        File.ReadAllText(Path.Combine(leaf, "work-b.txt")).ShouldBe("task B\n");
    }

    private static async Task<WebApplication> StartDirectRunnerAsync(string root, string secretPath, string operatorPath, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DirectWorkspaceSlots:Enabled"] = "true",
            ["DirectWorkspaceSlots:Root"] = root,
            // One task seat: the second task must reuse the first task's leaf.
            ["DirectWorkspaceSlots:TaskCapacity"] = "1",
            ["PhoneHome:Enabled"] = "false",
            ["SessionRunner:WorkspaceSlotSecretPath"] = secretPath,
            ["Operator:TokenPath"] = operatorPath,
        });
        builder.AddDirectWorkspaceSlots();
        var app = builder.Build();
        app.MapDirectWorkspaceSlots();
        await app.StartAsync(ct);
        return app;
    }

    private static void WriteOwnerPrivate(string path, string value)
    {
        using var stream = OwnerPrivateCredentialFile.Create(path);
        using var writer = new StreamWriter(stream);
        writer.Write(value);
    }

    private static async Task JunctionAsync(string link, string target, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        process.ExitCode.ShouldBe(0, await output + await error);
        File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint).ShouldBeTrue();
    }

    private sealed class WorkspaceSlotHttpFactory(HttpMessageHandler? handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.ShouldBe(SessionRunnerHttpClient.WorkspaceSlotClientName);
            return handler is null ? new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) : new(handler, disposeHandler: false);
        }
    }

    private sealed class LoseSlotReply : DelegatingHandler
    {
        internal PhoneHomeWorkspaceMirrorResponse? Receipt { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var response = await base.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            Receipt = await response.Content.ReadFromJsonAsync<PhoneHomeWorkspaceMirrorResponse>(ct);
            throw new HttpRequestException("Fixture discarded the first reply after the runner answered.");
        }
    }

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    // The scratch slots have no holders. The host-wide scan is incomplete on macOS (no /proc) and on a Linux host with
    // another user's process, and an incomplete scan rightly quarantines a slot. That is not what these tests are about.
    private static IWorkspaceSlotProcessProbe NoHolders() =>
        new WindowsWorkspaceSlotProcessProbe(static _ => new HolderScan(true, []));

    private static RunnerCapabilitiesDto SlotRunner() =>
        new("InboxConhost", "inbox", "test", false, Features: [RunnerCapabilityFeatures.WorkspaceSlotV1], VerificationCustodyBackend: null);

    private static Task<Rig> SlotRigAsync(Action<IServiceCollection>? configure = null) =>
        Rig.StartAsync(settings => settings.WorkspaceSlotsEnabled = true, configure: configure, capabilities: SlotRunner());

    private static HashSet<string> PropertyNames(PhoneHomeFrame request) =>
        request.Payload!.Value.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The handoff digest of a default request from before CARD-0824 S1: <c>new CreateAgentTaskRequest("goal")</c>
    /// through <c>AgentTaskService.HandoffRequestDigest</c> of a master build without <c>WorkspaceColdReset</c>
    /// (143449423; the record's 41 parameters end at <c>FreshWorktree</c> and are unchanged since ead93feb0).
    /// </summary>
    private const string PreSlotDefaultHandoffDigest = "5DCDE154371E04DE1AD48AB39D1A7214CAF4E1D9677A6672B56CB45A85460023";

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public void C0824_DefaultHandoffDigestIsThePreSlotDigest()
    {
        // V-12 (review f4c293bc D-2). A handoff action stored before the land keeps its digest: a default request omits
        // WorkspaceColdReset and hashes byte-identically to the pre-field record; a cold request still differs.
        var plain = new CreateAgentTaskRequest("goal");
        JsonSerializer.SerializeToElement(plain).TryGetProperty(nameof(CreateAgentTaskRequest.WorkspaceColdReset), out _)
            .ShouldBeFalse("the default is omitted");
        AgentTaskService.HandoffRequestDigest(plain).ShouldBe(PreSlotDefaultHandoffDigest);
        var cold = plain with { WorkspaceColdReset = true };
        JsonSerializer.SerializeToElement(cold).GetProperty(nameof(CreateAgentTaskRequest.WorkspaceColdReset)).GetBoolean().ShouldBeTrue();
        AgentTaskService.HandoffRequestDigest(cold).ShouldNotBe(PreSlotDefaultHandoffDigest);
    }

    [Test]
    [Arguments("flag-off")]
    [Arguments("runner-lacks-WorkspaceSlotV1")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_FlagOffMirrorRequestUnchanged(string mode)
    {
        // V-12. Either half missing keeps the legacy task-<id> request byte-identical and stores the runner's path.
        new DelegationSettings().WorkspaceSlotsEnabled.ShouldBeFalse();
        await using var rig = mode == "flag-off"
            ? await Rig.StartAsync(capabilities: SlotRunner())
            : await Rig.StartAsync(settings => settings.WorkspaceSlotsEnabled = true);
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var taskId = await rig.SeedAsync();
        await rig.TickAsync().WaitAsync(Bound);
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, 1);
        PropertyNames(request).SetEquals(["branch", "sha", "name", "repository", "binding"]).ShouldBeTrue(string.Join(",", PropertyNames(request)));
        var mirror = request.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!;
        mirror.Name.ShouldBe(RemoteWorkspaceService.MirrorName(taskId));
        var path = "/work/worktrees/" + RemoteWorkspaceService.MirrorName(taskId);
        await rig.Peer.EmitAsync(RemoteWorkspacePreparerFixture.MirrorResult(request, path));
        await rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var task = await rig.ReadTaskAsync(taskId);
        task.RemoteWorktreePath.ShouldBe(path);
        task.RemoteWorkspaceSlotId.ShouldBeNull();
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_ColdWorkspacePersistsAndLeaseCarriesCold()
    {
        // V-37a. A slot lease carries slot=true and the task's WorkspaceColdReset as cold; the reply's slot is stored.
        await using var rig = await SlotRigAsync();
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var cold = await rig.SeedAsync(task => task.WorkspaceColdReset = true);
        await rig.TickAsync().WaitAsync(Bound);
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, 1);
        var sent = request.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!;
        sent.Slot.ShouldBe(true);
        sent.Cold.ShouldBe(true, "cold: true");
        await rig.Peer.EmitAsync(SlotResult(request, "/work/worktrees/ws-03", "ws-03", 7));
        await rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var stored = await rig.ReadTaskAsync(cold);
        stored.RemoteWorktreePath.ShouldBe("/work/worktrees/ws-03");
        stored.RemoteWorkspaceSlotId.ShouldBe("ws-03");
        stored.RemoteWorkspaceSlotGeneration.ShouldBe(7);

        await using var warmRig = await SlotRigAsync();
        warmRig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        await warmRig.SeedAsync();
        await warmRig.TickAsync().WaitAsync(Bound);
        var warm = (await warmRig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, 1))
            .Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!;
        warm.Slot.ShouldBe(true);
        warm.Cold.ShouldBe(false, "cold: false");
    }

    [Test]
    [Arguments("overflow_cap")]
    [Arguments("disk_budget")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_SlotUnavailableHoldsWithoutFallback(string bound)
    {
        // V-13. The runner's pool bound holds the task Queued with that reason and never falls back to task-<id>.
        await using var rig = await SlotRigAsync();
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var taskId = await rig.SeedAsync();
        for (var round = 1; round <= 3; round++)
        {
            await rig.TickAsync().WaitAsync(Bound);
            var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, round);
            request.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!.Slot.ShouldBe(true, "no fallback mirror");
            await rig.Peer.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.UnavailableDetail(bound), StatusCode: 409));
            await rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
            await rig.AdvanceAsync(TimeSpan.FromHours(1));
        }

        var task = await rig.ReadTaskAsync(taskId);
        task.Status.ShouldBe(AgentTaskStatus.Queued);
        task.RemoteWorktreePath.ShouldBeNull();
        var held = (await rig.EventsAsync(taskId, AgentTaskEventType.Held))
            .Where(item => item.Detail?.Contains(WorkspaceSlotCodes.Unavailable, StringComparison.Ordinal) == true).ToList();
        held.Count.ShouldBe(3);
        held[0].Detail.ShouldContain(bound);
        (await rig.EventsAsync(taskId, AgentTaskEventType.Warning)).ShouldBeEmpty();
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_ReleasedTaskCoordinatesNotAmbiguous()
    {
        // V-10a. Ownership of a reused slot path compares (slot, generation), never the path string.
        await using var rig = await Rig.StartAsync();
        const string path = "/work/worktrees/ws-01";
        var a = await rig.SeedAsync(task => Slot(task, AgentTaskStatus.Succeeded, null, "ws-01", 1));
        var b = await rig.SeedAsync(task => Slot(task, AgentTaskStatus.Working, path, "ws-01", 2));
        await using (var db = rig.NewDb())
            (await new TerminalRunnerSeatReleaseStore(db).AmbiguousOwnershipAsync(await db.AgentTasks.SingleAsync(t => t.Id == b), default)).ShouldBeFalse("released predecessor");
        await using (var db = rig.NewDb())
        {
            await db.AgentTasks.Where(t => t.Id == a).ExecuteUpdateAsync(set => set
                .SetProperty(t => t.Status, AgentTaskStatus.Blocked).SetProperty(t => t.RemoteWorktreePath, path));
            (await new TerminalRunnerSeatReleaseStore(db).AmbiguousOwnershipAsync(await db.AgentTasks.SingleAsync(t => t.Id == b), default)).ShouldBeFalse("uncleared path, generation 1 != 2");
        }

        await rig.SeedAsync(task => Slot(task, AgentTaskStatus.Working, path, "ws-01", 2));
        await using (var db = rig.NewDb())
            (await new TerminalRunnerSeatReleaseStore(db).AmbiguousOwnershipAsync(await db.AgentTasks.SingleAsync(t => t.Id == b), default)).ShouldBeTrue("same slot and generation");
    }

    [Test]
    [Arguments("slot-managed-refusal")]
    [Arguments("slot-bound-no-request")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_LegacyRemovalTreatsSlotManagedAsRemoved(string mode)
    {
        // V-10b. The shared removal primitive (retirement and drain re-arm both call it) returns no residue for a slot.
        await using var rig = await Rig.StartAsync();
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceRemove);
        var taskId = await rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.RemoteWorktreePath = "/work/worktrees/ws-01";
            if (mode == "slot-bound-no-request")
            {
                task.RemoteWorkspaceSlotId = "ws-01";
                task.RemoteWorkspaceSlotGeneration = 4;
            }
        });
        using var scope = rig.Provider.CreateScope();
        var remote = scope.ServiceProvider.GetRequiredService<RemoteWorkspaceService>();
        var task = await rig.ReadTaskAsync(taskId);
        var removal = remote.RemoveMirrorAsync(task, CancellationToken.None);
        if (mode == "slot-managed-refusal")
        {
            var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceRemove, 1);
            await rig.Peer.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Error, request.Epoch, request.RequestId, request.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.SlotManaged, StatusCode: 409));
        }

        (await removal.WaitAsync(Bound)).ShouldBeNull("no residue: the slot is the pool's");
        rig.Peer.RequestCount(PhoneHomeOperation.WorkspaceRemove).ShouldBe(mode == "slot-managed-refusal" ? 1 : 0);
    }

    [Test]
    [Arguments("all-hold")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_ReleaseReconcilerRequiresAllConditions(string mode)
    {
        mode.ShouldBe("all-hold");
        // V-55 (D-10). The eligible slot is retained until the runner acknowledges the release.
        await using var rig = await SlotRigAsync(services => services.AddScoped<WorkspaceSlotReleaseService>());
        rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceSlotRelease);
        var sessionId = Guid.NewGuid();
        var taskId = await rig.SeedAsync(task =>
        {
            Slot(task, AgentTaskStatus.Succeeded, "/work/worktrees/ws-02", "ws-02", 3);
            task.AgentSessionId = sessionId;
        });
        await using (var db = rig.NewDb())
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "grok", AgentKind = AgentKind.Grok,
                Status = SessionStatus.Stopped,
                Cwd = rig.WorkspacePath, Cols = 80, Rows = 24, CreatedAt = rig.Now, StartedAt = rig.Now, LastSeenAt = rig.Now,
                EndedAt = rig.Now, RunnerId = rig.RunnerId, RunnerStoreId = rig.Host.StoreId,
                RunnerCwd = "/work/worktrees/ws-02",
            });
            await db.SaveChangesAsync();
        }

        using var scope = rig.Provider.CreateScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>();
        var pass = reconciler.ReconcileAsync(CancellationToken.None);
        var request = await rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceSlotRelease, 1);
        var sent = request.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseRequest>(PhoneHomeFraming.Json)!;
        sent.ShouldBe(new PhoneHomeWorkspaceSlotReleaseRequest("ws-02", 3, taskId, TaskSettled: true));
        (await rig.ReadTaskAsync(taskId)).RemoteWorktreePath.ShouldNotBeNull("the path is cleared only after the reply");
        await rig.Peer.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotReleaseResponse("released", "ws-02", 3), PhoneHomeFraming.Json)));
        (await pass.WaitAsync(Bound)).ShouldBe(1);
        var released = await rig.ReadTaskAsync(taskId);
        released.RemoteWorktreePath.ShouldBeNull();
        released.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
        released.RemoteWorkspaceSlotId.ShouldBe("ws-02", "slot history kept");
        released.RemoteWorkspaceSlotGeneration.ShouldBe(3);
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_ReconcilerBoundsSlotUnknownRetries()
    {
        // D-3 (review 3a354688). A runner that answers slot_unknown (the slot is on another runner) is asked at most
        // three times for that slot and generation; then the reconciler stops, records workspace_slot_release_stuck
        // for an operator and never stamps a release it did not get.
        await using var rig = await SlotRigAsync(services => services.AddScoped<WorkspaceSlotReleaseService>());
        rig.Peer.Reply = frame => frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease
            ? null
            : new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: PhoneHomeProblemTypes.UnsupportedTarget, ErrorDetail: WorkspaceSlotCodes.UnknownSlot, StatusCode: 409);
        var taskId = await rig.SeedAsync(task => Slot(task, AgentTaskStatus.Succeeded, "/work/worktrees/ws-02", "ws-02", 3));

        for (var pass = 0; pass < 5; pass++)
        {
            using var scope = rig.Provider.CreateScope();
            (await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(CancellationToken.None).WaitAsync(Bound))
                .ShouldBe(0);
        }

        rig.Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease).ShouldBe(WorkspaceSlotReleaseService.UnknownSlotAttempts, "bounded, not forever");
        var task = await rig.ReadTaskAsync(taskId);
        task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull("never a guessed release");
        task.RemoteWorktreePath.ShouldBe("/work/worktrees/ws-02");
        var warnings = (await rig.EventsAsync(taskId, AgentTaskEventType.Warning)).Select(e => e.Detail ?? "").ToList();
        warnings.Count(text => text.StartsWith(WorkspaceSlotCodes.ReleaseUnknown + ": slot ws-02 generation 3 ", StringComparison.Ordinal)).ShouldBe(3);
        warnings.Count(text => text.StartsWith(WorkspaceSlotCodes.ReleaseStuck + ": slot ws-02 generation 3 ", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public void C0824_ContinueResumeRefusedForSlotCwd()
    {
        // V-39 (Q-1 default). --continue resumes the newest conversation in the cwd: in a shared slot that is another task's.
        var id = Guid.NewGuid();
        var refused = Should.Throw<ConflictException>(() =>
            AgentSessionService.BuildSessionIdentityArgs(["--model", "x"], id, AgentSessionResumeMode.Continue, sharedWorkspace: true));
        refused.Code.ShouldBe(WorkspaceSlotCodes.ContinueInSharedWorkspace);
        AgentSessionService.BuildSessionIdentityArgs(["--model", "x"], id, AgentSessionResumeMode.Resume, sharedWorkspace: true)
            .ShouldBe(["--model", "x", "--resume", id.ToString("D")]);
        AgentSessionService.BuildSessionIdentityArgs(["--model", "x"], id, AgentSessionResumeMode.Continue, sharedWorkspace: false)
            .ShouldContain("--continue");
        WorkspaceSlotCodes.IsSlotPath("/work/worktrees/ws-03-d2").ShouldBeTrue();
        WorkspaceSlotCodes.IsSlotPath("/work/worktrees/task-deadbeef").ShouldBeFalse();
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.WorkspaceRigConcurrencyLimit>]
    public async Task C0824_OperatorColdResetRouteRecordsAndForwards()
    {
        // V-37b. The operator route needs the token and forwards the one named slot, with the requester and reason,
        // to the runner's cold-reset operation. A request for every slot, as an older command sends it, for no slot or
        // for a list is refused and reaches no runner.
        await using var host = await PhoneHomeTestHost.StartAsync(configureServices: services =>
            services.AddSingleton<ISessionRunnerDirectory>(provider => provider.GetRequiredService<PhoneHomeRunnerDirectory>()));
        await using var peer = await host.ConnectPeerAsync(capabilities: SlotRunner());
        host.Directory.MarkRecovered(await host.WaitLiveAsync());
        peer.SilentFor(PhoneHomeOperation.WorkspaceSlotColdReset);
        var route = "/api/session-runners/" + host.AllowedRunnerId + "/workspace-slots/cold-reset";
        using (var refused = await host.PostOperatorAsync(route, new WorkspaceSlotColdResetRouteRequest(["ws-01"], false, "no token"), token: null))
            ((int)refused.StatusCode).ShouldBeInRange(400, 403);
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotColdReset).ShouldBe(0);
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);
        foreach (var body in new WorkspaceSlotColdResetRouteRequest[]
                 {
                     new(null, true, "rc qualification"), new(["ws-01"], true, "rc qualification"),
                     new(null, false, "rc qualification"), new([], false, "rc qualification"), new([" "], false, "rc qualification"),
                     new(["ws-01", "ws-02"], false, "rc qualification"), new(["ws-01", "ws-01"], false, "rc qualification"),
                 })
        {
            using var refused = await host.PostOperatorAsync(route, body, token);
            refused.StatusCode.ShouldBe(System.Net.HttpStatusCode.BadRequest);
            var detail = await refused.Content.ReadAsStringAsync();
            detail.ShouldContain(WorkspaceSlotCodes.ColdResetNeedsOneSlot);
            detail.ShouldContain("delegate create --cold-workspace");
        }
        peer.RequestCount(PhoneHomeOperation.WorkspaceSlotColdReset).ShouldBe(0);
        var cases = new (WorkspaceSlotColdResetRouteRequest Body, string Slot)[]
        {
            (new(["ws-03"], false, "stale dlls", "operator-x"), "ws-03"),
            (new(["ws-02"], false, "stale output", "orchestrator"), "ws-02"),
        };
        for (var i = 0; i < cases.Length; i++)
        {
            var post = host.PostOperatorAsync(route, cases[i].Body, token);
            var frame = await WaitForAsync(peer, PhoneHomeOperation.WorkspaceSlotColdReset, i + 1);
            var sent = frame.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotColdResetRequest>(PhoneHomeFraming.Json)!;
            sent.Slots.ShouldBe([cases[i].Slot]);
            sent.All.ShouldBeFalse();
            sent.Requester.ShouldBe(cases[i].Body.Requester);
            sent.Reason.ShouldBe(cases[i].Body.Reason);
            sent.RequestId.ShouldNotBe(Guid.Empty);
            await peer.EmitAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceSlotColdResetResponse(sent.RequestId,
                    [new PhoneHomeWorkspaceSlotColdResetOutcome(cases[i].Slot, "pending")]), PhoneHomeFraming.Json)));
            using var response = await post.WaitAsync(Bound);
            response.EnsureSuccessStatusCode();
            var body = (await response.Content.ReadFromJsonAsync<PhoneHomeWorkspaceSlotColdResetResponse>(PhoneHomeFraming.Json))!;
            body.RequestId.ShouldBe(sent.RequestId);
            body.Slots.ShouldBe([new(cases[i].Slot, "pending")]);
        }
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task Cold_reset_route_resets_only_the_named_slot_of_a_real_pool()
    {
        // Operator route -> socket -> real dispatcher -> real pool. The Free slot is reset at once, the leased one inside
        // its release, and neither request touches the other slot.
        await using var world = await C0824SlotTransportWorld.StartAsync(
            configureHost: services => services.AddSingleton<ISessionRunnerDirectory>(
                provider => provider.GetRequiredService<PhoneHomeRunnerDirectory>()));
        var leasedTask = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var (_, leased) = await LeasedAsync(world, leasedTask);
        // The rig dispatches one task at a time, so the second slot comes from the pool itself.
        var freeTask = await world.SeedAsync();
        await world.Pool.LeaseAsync(new(freeTask, Guid.NewGuid(), RemoteWorkspaceService.OwnedBranch(freeTask), world.Base, false),
            CancellationToken.None);
        var free = world.Pool.Ledger().Slots.Single(slot => slot.TaskId == freeTask);
        (await world.Pool.ReleaseAsync(new(free.Id, free.LeaseGeneration, freeTask), CancellationToken.None)).Outcome.ShouldBe("released");
        static string Output(Antiphon.SessionRunner.WorkspaceSlotRecord slot) => Path.Combine(slot.Path, "bin", "Debug", "a.dll");
        void Plant(Antiphon.SessionRunner.WorkspaceSlotRecord slot)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Output(slot))!);
            File.WriteAllText(Output(slot), "output");
        }
        Plant(free);
        Plant(leased);
        var token = OperatorTokenFile.ReadOrCreate(world.Rig.Host.OperatorTokenPath);
        async Task<string> ResetAsync(string slotId)
        {
            using var response = await world.Rig.Host.PostOperatorAsync(
                "/api/session-runners/" + world.Rig.RunnerId + "/workspace-slots/cold-reset",
                new WorkspaceSlotColdResetRouteRequest([slotId], false, "stale output", "orchestrator"), token).WaitAsync(Bound);
            response.EnsureSuccessStatusCode();
            var outcome = (await response.Content.ReadFromJsonAsync<PhoneHomeWorkspaceSlotColdResetResponse>(PhoneHomeFraming.Json))!
                .Slots.ShouldHaveSingleItem();
            outcome.SlotId.ShouldBe(slotId);
            return outcome.Outcome;
        }

        (await ResetAsync(free.Id)).ShouldBe("cold_reset");
        File.Exists(Output(free)).ShouldBeFalse();
        File.Exists(Output(leased)).ShouldBeTrue("the neighbour keeps its output");
        var neighbour = world.Pool.Ledger().Slot(leased.Id)!;
        (neighbour.State, neighbour.ColdResetPending, neighbour.LastColdReset).ShouldBe((WorkspaceSlotStates.Leased, null, null));

        Plant(free);
        (await ResetAsync(leased.Id)).ShouldBe("pending");
        File.Exists(Output(leased)).ShouldBeTrue("a leased slot is never cleaned");
        world.Pool.Ledger().Slot(free.Id)!.ColdResetPending.ShouldBeNull();
        (await world.Pool.ReleaseAsync(new(leased.Id, leased.LeaseGeneration, leasedTask), CancellationToken.None)).Outcome.ShouldBe("released");
        File.Exists(Output(leased)).ShouldBeFalse();
        File.Exists(Output(free)).ShouldBeTrue("the neighbour keeps its output");
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task C0824_LeaseRoundTripRealRunner()
    {
        // V-40 (D-A). Server tick -> preparer -> socket -> real runner pool: the runner ledger and the tree agree with the row.
        await using var world = await C0824SlotTransportWorld.StartAsync();
        var taskId = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var (task, slot) = await LeasedAsync(world, taskId);
        C0824SlotTransportWorld.RevParseHead(slot.Path).ShouldBe(world.Base);
        C0824SlotTransportWorld.SymbolicRefHead(slot.Path).ShouldBe("refs/heads/" + RemoteWorkspaceService.OwnedBranch(taskId));
        task.RemoteWorktreePath.ShouldBe(slot.Path);
        task.RemoteWorkspaceSlotId.ShouldBe(slot.Id);
        task.RemoteWorkspaceSlotGeneration.ShouldBe(slot.LeaseGeneration);
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task C0824_LeasedTreeReadSpawnsNoScratchGit()
    {
        // The 1 s scratch-git deadline is per process start. A leased tree read has to
        // use the file form, not start rev-parse and symbolic-ref once per case.
        C0824SlotTransportWorld.EnsureSharedScratchRepository();
        await using var world = await C0824SlotTransportWorld.StartAsync();
        var taskId = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var (_, slot) = await LeasedAsync(world, taskId);
        using var counted = C0824SlotTransportWorld.BeginScratchGitCount();
        C0824SlotTransportWorld.RevParseHead(slot.Path).ShouldBe(world.Base);
        C0824SlotTransportWorld.SymbolicRefHead(slot.Path).ShouldBe("refs/heads/" + RemoteWorkspaceService.OwnedBranch(taskId));
        counted.Starts.ShouldBe(0, "leased tree reads start no scratch git");
    }

    [Test]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task C0824_BusyRunnerLeaseSerialisedNotDuplicated()
    {
        // V-41 (D-A). A slow recipient: ticks while the lease is outstanding send no second request and grow nothing.
        await using var world = await C0824SlotTransportWorld.StartAsync();
        world.Rig.Peer.SilentFor(PhoneHomeOperation.WorkspaceMirror);
        var taskId = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound);
        var request = await world.Rig.WaitForRequestsAsync(PhoneHomeOperation.WorkspaceMirror, 1);
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.TickAsync().WaitAsync(Bound);
        world.Rig.Peer.RequestCount(PhoneHomeOperation.WorkspaceMirror).ShouldBe(1);
        await world.Rig.Peer.EmitAsync(await Task.Run(() => world.Deliver(request)));
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        await LeasedAsync(world, taskId);
        world.Pool.Ledger().Slots.Count.ShouldBe(1, "no overflow slot");
    }

    [Test]
    [Arguments("reply-lost")]
    [Arguments("runner-crash-after-leasing")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task C0824_LeaseRecoveryAtEachHandoff(string handoff)
    {
        // V-42 (D-A). A lost reply or a runner crash mid-lease: the retry resends the same preparation and ends with one lease.
        await using var world = await C0824SlotTransportWorld.StartAsync();
        var taskId = await world.SeedAsync();
        var first = true;
        world.Intercept = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.WorkspaceMirror || !first)
                return null;
            first = false;
            if (handoff == "reply-lost")
            {
                world.Deliver(frame);
                return new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                    JsonSerializer.SerializeToElement(new { }, PhoneHomeFraming.Json));
            }

            world.Pool.PhaseCut = phase => { if (phase == "leasing") throw new InvalidOperationException("runner crashed"); };
            return world.Deliver(frame);
        };
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        (await world.Rig.ReadTaskAsync(taskId)).RemoteWorktreePath.ShouldBeNull("the first handoff failed");
        if (handoff == "runner-crash-after-leasing")
            world.StartRunner();
        await world.Rig.AdvanceAsync(TimeSpan.FromHours(1));
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var requests = world.Rig.Peer.Incoming.ToArray()
            .Where(frame => frame.Kind == PhoneHomeFrameKind.Request && frame.Operation == PhoneHomeOperation.WorkspaceMirror)
            .Select(frame => frame.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorRequest>(PhoneHomeFraming.Json)!.Binding!.PreparationId)
            .ToList();
        requests.Count.ShouldBe(2);
        requests.Distinct().Count().ShouldBe(1, "the retry resends the same preparation");
        var (task, slot) = await LeasedAsync(world, taskId);
        slot.Id.ShouldBe("ws-01", "no second slot touched");
        world.Pool.Ledger().Slots.Count.ShouldBe(1);
        task.RemoteWorkspaceSlotGeneration.ShouldBe(slot.LeaseGeneration);
    }

    [Test]
    [Arguments("direct")]
    [Arguments("reply-lost")]
    [Arguments("holder-scan-incomplete")]
    [ParallelLimiter<Antiphon.Tests.TestHelpers.ProcessSpawnLimit>]
    public async Task C0824_ReleaseRoundTripRealRunner(string mode)
    {
        // V-43 (D-B). Reconciler -> socket -> real runner: the slot is Free and detached; the row keeps the slot
        // history and clears the path only after a success reply. A lost reply is resent as an idempotent success.
        var incompleteScan = mode == "holder-scan-incomplete";
        var scanComplete = true;
        var slotClock = incompleteScan ? new FakeTimeProvider(DateTimeOffset.UtcNow) : null;
        var releaseLog = new RecordingLogger<WorkspaceSlotReleaseService>();
        // The scratch slot has no holders. Keep the transport and Git checks independent of the host-wide census.
        // The incomplete-scan row controls that input explicitly, and the Linux quarantine row supplies its own holder.
        await using var world = await C0824SlotTransportWorld.StartAsync(
            configure: services => services.AddSingleton<ILogger<WorkspaceSlotReleaseService>>(releaseLog),
            slotProcesses: new WindowsWorkspaceSlotProcessProbe(_ => new HolderScan(Volatile.Read(ref scanComplete), [])),
            slotClock: slotClock);
        var taskId = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound);
        var (_, leased) = await LeasedAsync(world, taskId);
        await using (var db = world.Rig.NewDb())
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
                .SetProperty(t => t.Status, AgentTaskStatus.Succeeded).SetProperty(t => t.CompletedAt, DateTime.UtcNow));

        var phases = new ConcurrentQueue<(DateTimeOffset At, string Phase)>();
        var replies = new ConcurrentQueue<(DateTimeOffset At, PhoneHomeFrame Frame)>();
        world.Pool.PhaseCut = phase => phases.Enqueue((DateTimeOffset.UtcNow, phase));
        var loseReply = mode == "reply-lost";
        world.Intercept = frame =>
        {
            if (frame.Operation != PhoneHomeOperation.WorkspaceSlotRelease)
                return null;
            var reply = world.Deliver(frame);
            replies.Enqueue((DateTimeOffset.UtcNow, reply));
            if (!loseReply)
                return reply;
            loseReply = false;
            return new PhoneHomeFrame(PhoneHomeFrameKind.Result, frame.Epoch, frame.RequestId, frame.Operation,
                JsonSerializer.SerializeToElement(new { }, PhoneHomeFraming.Json));
        };
        if (mode == "reply-lost")
        {
            await AssertReconciledAsync(0);
            (await world.Rig.ReadTaskAsync(taskId)).RemoteWorktreePath.ShouldBe(leased.Path, "the path is kept until a reply succeeds");
            world.Pool.Ledger().Slot(leased.Id)!.State.ShouldBe(WorkspaceSlotStates.Free, "the runner did release");
        }
        if (incompleteScan)
        {
            Volatile.Write(ref scanComplete, false);
            await AssertReconciledAsync(0);
            ReleaseReply(replies.Single().Frame).ShouldNotBeNull().Outcome.ShouldBe("deferred");
            var pending = await world.Rig.ReadTaskAsync(taskId);
            pending.RemoteWorktreePath.ShouldBe(leased.Path);
            pending.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
            var deferred = world.Pool.Ledger().Slot(leased.Id)!;
            deferred.State.ShouldBe(WorkspaceSlotStates.Leased);
            deferred.ReleaseRequested.ShouldBeTrue();
            deferred.LingerAttempts.ShouldBe(1);
            deferred.Detail.ShouldBe("scan incomplete");
            var retryDelay = TimeSpan.FromMinutes(1);
            deferred.NextLingerAt.ShouldBe(slotClock!.GetUtcNow() + retryDelay);
            Volatile.Write(ref scanComplete, true);
            slotClock.Advance(retryDelay);
        }

        var idle = world.Pool.Ledger().Slot(leased.Id)!.IdleSince;
        await AssertReconciledAsync(1);
        var free = world.Pool.Ledger().Slot(leased.Id)!;
        free.State.ShouldBe(WorkspaceSlotStates.Free);
        free.LastTaskId.ShouldBe(taskId);
        free.Path.ShouldBe(leased.Path, "the clean slot was reset in place");
        if (mode == "reply-lost")
        {
            free.IdleSince.ShouldBe(idle, "the resend did not reset the slot a second time");
            replies.Select(item => ReleaseReply(item.Frame)?.Outcome).ShouldBe(["released", "already_free"]);
        }
        C0824SlotTransportWorld.RevParseHead(free.Path).ShouldBe(world.Base);
        Should.Throw<InvalidOperationException>(() => C0824SlotTransportWorld.SymbolicRefHead(free.Path), "HEAD is detached");
        var task = await world.Rig.ReadTaskAsync(taskId);
        task.RemoteWorktreePath.ShouldBeNull();
        task.RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
        task.RemoteWorkspaceSlotId.ShouldBe(leased.Id);
        task.RemoteWorkspaceSlotGeneration.ShouldBe(leased.LeaseGeneration);

        async Task AssertReconciledAsync(int expected)
        {
            var count = await ReconcileAsync(world);
            string? diagnostic = null;
            if (count != expected)
            {
                try
                {
                    var attempted = world.Rig.Peer.RequestCount(PhoneHomeOperation.WorkspaceSlotRelease);
                    var runnerReplies = replies.TakeLast(2).Select(item =>
                    {
                        var response = ReleaseReply(item.Frame);
                        return $"{item.At:O} {item.Frame.Kind} {response?.Outcome ?? item.Frame.ErrorCode} "
                            + BriefReleaseDetail(response?.Detail ?? item.Frame.ErrorDetail);
                    });
                    string? warning;
                    lock (releaseLog.Entries)
                        warning = releaseLog.Entries.LastOrDefault(entry => entry.Level == LogLevel.Warning)?.Message;
                    var slot = world.Pool.Ledger().Slot(leased.Id);
                    var recentPhases = phases.TakeLast(8).Select(item => $"{item.At:O} {item.Phase}");
                    diagnostic = $"Release requests={attempted}, runner replies=[{string.Join(", ", runnerReplies)}], "
                        + $"phases=[{string.Join(", ", recentPhases)}], "
                        + $"ledger state={slot?.State} generation={slot?.LeaseGeneration} leasedAt={slot?.LeasedAt:O} "
                        + $"releaseRequested={slot?.ReleaseRequested} lingerAttempts={slot?.LingerAttempts} "
                        + $"nextLinger={slot?.NextLingerAt:O} idleSince={slot?.IdleSince:O} detail={BriefReleaseDetail(slot?.Detail)}, "
                        + $"server warning={BriefReleaseDetail(warning)}.";
                }
                catch (Exception ex)
                {
                    diagnostic = $"Release diagnostic unavailable ({ex.GetType().Name}).";
                }
            }
            count.ShouldBe(expected, diagnostic);
        }
    }

    private static PhoneHomeWorkspaceSlotReleaseResponse? ReleaseReply(PhoneHomeFrame frame) =>
        frame.Kind == PhoneHomeFrameKind.Result
            ? frame.Payload?.Deserialize<PhoneHomeWorkspaceSlotReleaseResponse>(PhoneHomeFraming.Json) : null;

    private static string BriefReleaseDetail(string? detail) => detail is null
        ? "none" : new string(detail.Take(240).Select(character => char.IsControl(character) ? ' ' : character).ToArray());

    [Test]
    [NativeLinuxOnly("CARD-2061: observes a real /proc working-directory holder")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task C2061_SettledQuarantineRoundTripWithLinuxHolder(CancellationToken ct)
    {
        (string Path, WorkspaceSlotHolder Holder)? activeHolder = null;
        var processes = new WindowsWorkspaceSlotProcessProbe(path =>
            new HolderScan(true, activeHolder is { } held && path == held.Path ? [held.Holder] : []));
        await using var world = await C0824SlotTransportWorld.StartAsync(slotProcesses: processes);
        var taskId = await world.SeedAsync();
        await world.Rig.TickAsync().WaitAsync(Bound, ct);
        await world.Rig.Preparer.WhenIdleAsync().WaitAsync(Bound, ct);
        var (_, leased) = await LeasedAsync(world, taskId);
        await using (var db = world.Rig.NewDb())
            await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
                .SetProperty(t => t.Status, AgentTaskStatus.Succeeded).SetProperty(t => t.CompletedAt, DateTime.UtcNow), ct);

        var journal = new RunnerWorkspaceRemovalJournal(Path.Combine(world.Root, "removal-journal"),
            world.Rig.Host.StoreId.ToString("D"));
        void EnableQuarantineRecovery()
        {
            world.RunnerSettings.WorkspaceSlots.ScheduledExecute = true;
            var gate = new RunnerWorkspaceUseGate(journal);
            gate.CompleteCensus();
            world.Workspace.WorkspaceUseGate = gate;
        }

        EnableQuarantineRecovery();
        world.RunnerSettings.WorkspaceSlots.LingerRetries = 0;
        PhoneHomeFrame? release = null;
        world.Intercept = frame =>
        {
            if (frame.Operation == PhoneHomeOperation.WorkspaceSlotRelease)
                release = frame;
            return null;
        };

        async Task RestartAndReplayAsync()
        {
            world.StartRunner();
            EnableQuarantineRecovery();
            var reply = await world.Runner.DispatchAsync(release.ShouldNotBeNull() with { RequestId = Guid.NewGuid() }, ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result);
            reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotReleaseResponse>(PhoneHomeFraming.Json)!
                .Outcome.ShouldBe("already_free");
        }

        using var holder = Process.Start(new ProcessStartInfo("sleep", "120")
            { WorkingDirectory = leased.Path, UseShellExecute = false }).ShouldNotBeNull();
        string dirId;
        try
        {
            new FileInfo($"/proc/{holder.Id}/cwd").LinkTarget.ShouldBe(leased.Path);
            activeHolder = (leased.Path, new WorkspaceSlotHolder(holder.Id, "sleep", "cwd"));
            (await ReconcileAsync(world)).ShouldBe(1);
            (await world.Rig.ReadTaskAsync(taskId)).RemoteWorkspaceSlotReleasedAt.ShouldNotBeNull();
            var quarantine = world.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            dirId = quarantine.DirId;
            quarantine.TaskId.ShouldBe(taskId);
            quarantine.SettledLeaseGeneration.ShouldBe(leased.LeaseGeneration);
            // CARD-2688 records field 22 of /proc/<pid>/stat so PID reuse cannot hold a quarantine.
            var startTicks = File.ReadAllText($"/proc/{holder.Id}/stat").Split(' ')[21];
            quarantine.Error.ShouldContain($"pid={holder.Id} start={startTicks} argv0=sleep kind=cwd");
            world.Pool.Ledger().Slot(leased.Id)!.Path.ShouldNotBe(leased.Path);

            await RestartAndReplayAsync();
            quarantine = world.Pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            quarantine.IsOpen.ShouldBeTrue();
            quarantine.Outcome.ShouldBe("automatic: holders");
            Directory.Exists(leased.Path).ShouldBeTrue();
        }
        finally
        {
            if (!holder.HasExited)
                holder.Kill();
            await holder.WaitForExitAsync().WaitAsync(Bound);
            activeHolder = null;
        }

        await RestartAndReplayAsync();
        await RestartAndReplayAsync();
        var ledger = world.Pool.Ledger();
        var closed = ledger.QuarantinedDirectories.ShouldHaveSingleItem();
        closed.DirId.ShouldBe(dirId);
        closed.ClosedAt.ShouldNotBeNull();
        closed.Disposition.ShouldBe("Pushed");
        ledger.Attention.Where(row => row.Key == WorkspaceSlotCodes.QuarantineAutoReleased)
            .ShouldHaveSingleItem().Detail.ShouldBe(dirId);
        Directory.Exists(leased.Path).ShouldBeFalse();
        C0824SlotTransportWorld.RunGit(world.Clone, ["worktree", "list", "--porcelain"], ct, Bound)
            .ShouldNotContain("worktree " + leased.Path + "\n");
    }

    private static async Task<int> ReconcileAsync(C0824SlotTransportWorld world)
    {
        using var scope = world.Rig.Provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WorkspaceSlotReleaseService>().ReconcileAsync(CancellationToken.None).WaitAsync(Bound);
    }

    private static async Task<(AgentTask Task, Antiphon.SessionRunner.WorkspaceSlotRecord Slot)> LeasedAsync(
        C0824SlotTransportWorld world, Guid taskId)
    {
        var slot = world.Pool.Ledger().Slots.Where(item => item.TaskId == taskId).ShouldHaveSingleItem("one ledger lease");
        slot.State.ShouldBe(WorkspaceSlotStates.Leased);
        await using var db = world.Rig.NewDb();
        var preparation = (await db.TaskWorktreeMirrorBindings.AsNoTracking().Where(row => row.TaskId == taskId)
            .Select(row => row.PreparationId).ToListAsync()).ShouldHaveSingleItem();
        slot.PreparationId.ShouldBe(preparation);
        return (await world.Rig.ReadTaskAsync(taskId), slot);
    }

    private static async Task<PhoneHomeFrame> WaitForAsync(PhoneHomeScriptedPeer peer, PhoneHomeOperation operation, int count)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (peer.RequestCount(operation) >= count)
                return peer.Incoming.ToArray().Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == operation).ElementAt(count - 1);
            await Task.Delay(20);
        }

        throw new TimeoutException($"Expected {count} {operation} request(s); saw {peer.RequestCount(operation)}.");
    }

    private static void Slot(AgentTask task, AgentTaskStatus status, string? path, string slot, int generation)
    {
        task.Status = status;
        task.RemoteWorktreePath = path;
        task.RemoteWorkspaceSlotId = slot;
        task.RemoteWorkspaceSlotGeneration = generation;
        task.WorktreePath = Path.Combine(Path.GetTempPath(), "c0824-desktop-" + task.Id.ToString("N"));
        if (status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled)
            task.CompletedAt = DateTime.UtcNow;
    }

    private static PhoneHomeFrame SlotResult(PhoneHomeFrame request, string path, string slot, int generation) =>
        new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorResponse(path, null, slot, generation), PhoneHomeFraming.Json));
}
