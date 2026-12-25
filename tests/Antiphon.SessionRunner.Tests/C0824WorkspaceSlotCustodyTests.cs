using Antiphon.Tests.TestHelpers;
using System.Net;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-0824 S1 CP-2. Unpushed work and dirt are preserved, crashes recover, slots are exclusive.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
// CARD-1722: 10 Linux runs / case at 388ff482, 2026-11-05 (task-871c4033).
// Empirical nearest-rank p95 range 0.256-3.315s; Leased median 0.599s / p95 3.315s
// (rounded up). max(2x p95, commissioned 60s Git floor) = 60s for every case.
// Floor exception: loaded Windows b19a9880 Leased timed out at 10.13s. Linux n=10
// is provisional for Windows; collect this class in the next CARD-1722 rc run.
// Per-case measured table and deterministic guard: C0824WorkspaceSlotTimeoutBudgetTests.
[Timeout(60_000)]
public sealed class C0824WorkspaceSlotCustodyTests
{
    [Test]
    public void C2140_Transport_credentials_require_native_owner_privacy()
    {
        var path = Path.Combine(Path.GetTempPath(), "slot-secret-" + Guid.NewGuid().ToString("N"));
        var secret = Guid.NewGuid().ToString("N");
        try
        {
            RunnerHttpCredentials.Read(path).ShouldBeNull();
            File.WriteAllText(path, secret);
            if (OperatingSystem.IsWindows())
            {
                var file = new FileInfo(path);
                using var identity = WindowsIdentity.GetCurrent();
                var acl = new FileSecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
                var everyone = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.Read, AccessControlType.Allow);
                acl.AddAccessRule(everyone);
                file.SetAccessControl(acl);
                (RunnerHttpCredentials.Read(path) is null).ShouldBeTrue("a broadly readable ACL is refused");
                acl.RemoveAccessRuleSpecific(everyone);
                file.SetAccessControl(acl);
            }
            else if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                (RunnerHttpCredentials.Read(path) is null).ShouldBeTrue("mode 0644 is refused");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            RunnerHttpCredentials.Matches(secret, RunnerHttpCredentials.Read(path)).ShouldBeTrue();
        }
        finally { File.Delete(path); }
    }

    private static void WriteCredential(string path, string value)
    {
        using var stream = OwnerPrivateCredentialFile.Create(path);
        using var writer = new StreamWriter(stream);
        writer.Write(value);
    }

    [Test]
    public async Task C2140_Phone_home_bootstraps_first_slot_without_header(CancellationToken ct)
    {
        using var scratch = Create();
        Git(scratch.Origin, "branch", "master", "main");
        var repository = Path.Combine(scratch.Work, "repos", "antiphon");
        var store = Guid.NewGuid();
        var storePath = Path.Combine(scratch.Root, "phone-home-id");
        File.WriteAllText(storePath, store.ToString("D"));
        var settings = new PhoneHomeSettings
        {
            Enabled = true, RunnerId = "runner-a", AllowedCwd = scratch.Work,
            RunnerRepository = repository, RunnerCloneSource = scratch.Origin,
            StoreIdPath = storePath, Capacity = 2, WorkspaceSlots = Settings(),
            CapacityStatePath = Path.Combine(scratch.Root, "capacity"),
        };
        // CARD-2140: the custody wire is under test, not the host proc table (CARD-2126 fails closed on it).
        var dispatcher = new PhoneHomeCommandDispatcher(new C0824StoreRuntime(store), settings) { SlotProcessesForTest = scratch.Processes };
        var ledger = Path.Combine(scratch.Work, "workspace-slots", "ledger.json");
        (dispatcher.Capabilities().Features ?? []).ShouldContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
        Path.Exists(repository).ShouldBeFalse("phone-home discovery leaves cloning to the first request");
        Path.Exists(ledger).ShouldBeFalse();

        var request = new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
            Binding: new(TaskA, 1, Guid.NewGuid(), "runner-a", store.ToString("D")), Slot: true);
        var reply = await dispatcher.DispatchAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1,
            Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror, JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json)), ct);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        var lease = reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json).ShouldNotBeNull();
        Git(lease.Path, "rev-parse", "HEAD").Trim().ShouldBe(scratch.ShaA);
        Directory.Exists(Path.Combine(repository, ".git")).ShouldBeTrue();
        var bytes = File.ReadAllText(ledger);
        JsonNode.Parse(bytes)!.AsObject().ContainsKey("owner").ShouldBeFalse();
        var reopened = new PhoneHomeCommandDispatcher(new C0824StoreRuntime(store), settings) { SlotProcessesForTest = scratch.Processes };
        (reopened.Capabilities().Features ?? []).ShouldContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
        reopened.WorkspaceForTest().SlotPool!.Ledger().Slot(lease.SlotId!)!.State.ShouldBe(WorkspaceSlotStates.Leased);
        File.ReadAllText(ledger).ShouldBe(bytes);
    }

    [Test]
    [Arguments("startup")]
    [Arguments("fence")]
    [Arguments("next-admission")]
    public async Task C2140_Direct_reset_replays_only_completed_outcomes(string recovery, CancellationToken ct)
    {
        using var scratch = Create();
        var fence = Path.Combine(scratch.Root, "native-run.lock");
        var settings = Settings(options =>
        {
            options.RcFencePath = fence;
            options.ColdResetSchedule = "Off";
        });
        var service = scratch.Service();
        using var pool = scratch.Pool(settings, service: service);
        var store = Guid.NewGuid();
        pool.OpenDirect(() => store);
        service.BindRecipient("desktop", store);
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "desktop", () => store, scratch.Clock);
        var original = scratch.RequestA() with { BoundAttempt = 1 };
        var lease = await pool.LeaseAsync(original, ct);
        const string native = "src/P/bin/fixture.dll";
        Plant(lease.Path, native, "warm output");
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released");
        var reset = new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), null, false, "fixture", "recover",
            [new(lease.SlotId, lease.Generation, original.PreparationId)]);
        pool.PhaseCut = phase =>
        {
            if (phase != "cold-resetting")
                return;
            if (recovery == "fence")
                File.WriteAllText(fence, "held");
            else
                throw new IOException("Fixture I/O cut after publishing reset intent.");
        };

        if (recovery == "fence")
        {
            (await executor.ColdResetAsync(reset, ct, store)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
            File.Delete(fence);
        }
        else
        {
            await Should.ThrowAsync<IOException>(() => executor.ColdResetAsync(reset, ct, store));
            pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.ColdResetting);
        }
        File.Exists(Path.Combine(lease.Path, native)).ShouldBeTrue();
        pool.PhaseCut = null;

        using var reopened = recovery == "startup" ? scratch.Pool(settings, service: service) : null;
        if (reopened is not null)
        {
            pool.Dispose();
            reopened.OpenDirect(() => store);
            await reopened.StartAsync(ct);
            File.Exists(Path.Combine(lease.Path, native)).ShouldBeFalse("startup completed the outstanding request");
        }
        else if (recovery == "next-admission")
        {
            var successor = new PhoneHomeWorkspaceMirrorRequest(BranchB, scratch.ShaB, "task-bbbbbbbb", Slot: true,
                Binding: new(TaskB, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + BranchB));
            (await executor.LeaseAsync(successor, ct)).SlotId.ShouldBe(lease.SlotId);
            File.Exists(Path.Combine(lease.Path, native)).ShouldBeFalse("admission completed recovery before assigning the slot");
        }

        (await executor.ColdResetAsync(reset, ct, store)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("cold_reset");
        File.Exists(Path.Combine(lease.Path, native)).ShouldBeFalse();
        Plant(lease.Path, native, "new output");
        (await executor.ColdResetAsync(reset, ct, store)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("cold_reset");
        File.ReadAllText(Path.Combine(lease.Path, native)).ShouldBe("new output");
    }

    [Test]
    public async Task C2140_Task_cap_serializes_the_last_admission(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool(capacity: 2);
        var admitted = scratch.RequestA() with { BoundAttempt = 1 };
        var first = await pool.LeaseAsync(admitted, ct);
        var contenders = await Task.WhenAll(
            TryLease(scratch.RequestB() with { BoundAttempt = 1 }),
            TryLease(scratch.RequestC() with { BoundAttempt = 1 }));
        contenders.Count(value => value).ShouldBe(1, "only one new task can take the last task place");
        (await pool.LeaseAsync(admitted, ct)).ShouldBe(first);

        async Task<bool> TryLease(WorkspaceSlotLeaseRequest request)
        {
            try { await pool.LeaseAsync(request, ct); return true; }
            catch (PhoneHomeAdmissionException ex) when (ex.StatusCode == 409) { return false; }
        }
    }

    [Test]
    public async Task C2140_Released_attempt_fences_older_admission_after_reopen(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var second = await pool.LeaseAsync(scratch.RequestA() with { BoundAttempt = 2 }, ct);
        await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(scratch.RequestA() with { BoundAttempt = 3 }, ct));
        (await Release(pool, second, TaskA)).Outcome.ShouldBe("released");
        var reopened = scratch.Pool();
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(
            () => reopened.LeaseAsync(scratch.RequestA() with { BoundAttempt = 1 }, ct));
        refusal.StatusCode.ShouldBe(409);
        (await reopened.LeaseAsync(scratch.RequestA() with { BoundAttempt = 3 }, ct)).Generation.ShouldBeGreaterThan(second.Generation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2140_Cold_reset_refuses_missing_or_stale_lease_coordinates(bool includeStaleTarget, CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        var pool = scratch.Pool(service: service);
        var old = scratch.RequestA() with { BoundAttempt = 1 };
        var first = await pool.LeaseAsync(old, ct);
        (await Release(pool, first, TaskA)).Outcome.ShouldBe("released");
        var successor = await pool.LeaseAsync(scratch.RequestB() with { BoundAttempt = 1 }, ct);
        successor.SlotId.ShouldBe(first.SlotId);
        Plant(successor.Path, "successor.log", "successor bytes");
        var before = Tree(successor.Path);
        var ledger = Path.Combine(pool.LedgerRoot, "ledger.json");
        var ledgerBefore = File.ReadAllText(ledger);
        var store = Guid.NewGuid();
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "desktop", () => store, scratch.Clock);
        var request = JsonSerializer.SerializeToElement(new
        {
            RequestId = Guid.NewGuid(), Slots = new[] { first.SlotId }, All = false, Requester = "fixture", Reason = "old lease",
            Targets = includeStaleTarget ? new[] { new { first.SlotId, first.Generation, old.PreparationId } } : null,
        }, PhoneHomeFraming.Json).Deserialize<PhoneHomeWorkspaceSlotColdResetRequest>(PhoneHomeFraming.Json)!;
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => executor.ColdResetAsync(request, ct, store));
        refusal.StatusCode.ShouldBe(409);
        File.ReadAllText(ledger).ShouldBe(ledgerBefore);
        Tree(successor.Path).ShouldBe(before);
    }

    [Test]
    public async Task C2140_Quarantine_disposition_proves_the_directory_generation(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var store = Guid.NewGuid();
        pool.OpenDirect(() => store);
        var leased = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(leased.Path, "keep.txt", "quarantine bytes");
        (await Release(pool, leased, TaskA)).Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        var admin = Git(entry.Path, "rev-parse", "--absolute-git-dir").Trim();
        var stamp = RunnerWorkspaceBindingStore.OwnerStampPath(admin);
        var changed = JsonNode.Parse(File.ReadAllText(stamp))!.AsObject();
        changed["directoryGeneration"] = entry.DirectoryGeneration + 1;
        File.WriteAllText(stamp, changed.ToJsonString());
        var before = Tree(entry.Path);
        var ledger = Path.Combine(pool.LedgerRoot, "ledger.json");
        var ledgerBefore = File.ReadAllText(ledger);
        pool.PhaseCut = phase =>
        {
            if (phase == "before-quarantine-removal")
                throw new InvalidOperationException("A stale directory reached the removal boundary.");
        };
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(
            () => pool.ReleaseQuarantineAsync(new(entry.DirId, "Removed", "fixture", entry.DirectoryGeneration),
                ct, requireGeneration: true));
        refusal.StatusCode.ShouldBe(409);
        File.ReadAllText(ledger).ShouldBe(ledgerBefore);
        Tree(entry.Path).ShouldBe(before);
    }

    /// <summary>
    /// CARD-2140 S3b-2. The operator's ledger view names each slot with the coordinates a direct cold reset needs (lease generation
    /// and preparation) and only the open quarantined directories, each with the directory generation its release must prove.
    /// </summary>
    [Test]
    public async Task C2140_Ledger_view_names_reset_and_quarantine_coordinates(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var store = Guid.NewGuid();
        pool.OpenDirect(() => store);
        var request = scratch.RequestA();
        var leased = await pool.LeaseAsync(request, ct);
        var held = DirectWorkspaceSlotRoutes.View(store, pool.Ledger());
        held.StoreId.ShouldBe(store);
        var slot = held.Slots.ShouldHaveSingleItem();
        (slot.SlotId, slot.State, slot.Generation, slot.TaskId, slot.Branch, slot.Sha)
            .ShouldBe((leased.SlotId, "Leased", leased.Generation, (Guid?)TaskA, (string?)BranchA, (string?)scratch.ShaA));
        slot.PreparationId.ShouldBe(request.PreparationId, "the preparation a direct cold reset must name");

        Plant(leased.Path, "keep.txt", "quarantine bytes");
        (await Release(pool, leased, TaskA)).Outcome.ShouldBe("quarantined");
        var state = pool.Ledger();
        var open = state.QuarantinedDirectories.ShouldHaveSingleItem();
        state.QuarantinedDirectories.Add(new QuarantinedDirectoryRecord { DirId = "closed000000", SlotId = leased.SlotId, ClosedAt = DateTimeOffset.UtcNow });
        var view = DirectWorkspaceSlotRoutes.View(store, state);
        var entry = view.Quarantines.ShouldHaveSingleItem("a closed quarantine is not listed");
        (entry.DirId, entry.SlotId, entry.DirectoryGeneration, entry.Path, entry.TaskId, entry.Branch)
            .ShouldBe((open.DirId, open.SlotId, open.DirectoryGeneration, open.Path, open.TaskId, open.Branch));
        view.Slots.ShouldNotContain(item => item.TaskId == TaskA && item.State == "Leased", "the quarantined lease is no longer held");
    }

    [Test]
    public async Task C2140_Phone_home_cold_reset_keeps_legacy_duplicate_reply(CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        var pool = scratch.Pool(service: service);
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "src/P/bin/fixture.dll", "warm output");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        var store = Guid.NewGuid();
        var dispatcher = SlotDispatcher(scratch, service, new C0824StoreRuntime(store), store);
        var request = new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [a.SlotId], false, "fixture", "cut after intent");
        var frame = new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceSlotColdReset,
            JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json));
        pool.PhaseCut = phase =>
        {
            if (phase == "cold-resetting")
                throw new OperationCanceledException("Fixture execution cut after the ledger write.");
        };
        await Should.ThrowAsync<OperationCanceledException>(() => dispatcher.DispatchAsync(frame, ct));
        File.Exists(Path.Combine(a.Path, "src/P/bin/fixture.dll")).ShouldBeTrue();
        pool.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.ColdResetting);
        pool.PhaseCut = null;
        var replay = await dispatcher.DispatchAsync(frame with { RequestId = Guid.NewGuid() }, ct);
        replay.Kind.ShouldBe(PhoneHomeFrameKind.Result, replay.ErrorDetail);
        replay.Payload!.Value.Deserialize<PhoneHomeWorkspaceSlotColdResetResponse>(PhoneHomeFraming.Json)!
            .Slots.ShouldHaveSingleItem().Outcome.ShouldBe("duplicate");
        File.Exists(Path.Combine(a.Path, "src/P/bin/fixture.dll")).ShouldBeTrue();
    }

    [Test]
    [Arguments("phone-home")]
    [Arguments("direct")]
    [Arguments("equal")]
    [Arguments("ancestor")]
    [Arguments("descendant")]
    public async Task C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots(string scenario, CancellationToken ct)
    {
        using var scratch = Create();
        var repository = Path.Combine(scratch.Work, "repos", "antiphon");
        Directory.CreateDirectory(Path.GetDirectoryName(repository)!);
        Git(scratch.Origin, "branch", "master", "main");
        Git(scratch.Clone, "clone", "--no-hardlinks", scratch.Origin, repository);
        var store = Guid.NewGuid();
        var storePath = Path.Combine(scratch.Work, "workspace-store-id");
        var phoneStorePath = Path.Combine(scratch.Root, "phone-home-id");
        File.WriteAllText(phoneStorePath, store.ToString("D"));
        var secret = Guid.NewGuid().ToString("N");
        var secretPath = Path.Combine(scratch.Root, "transport-secret");
        WriteCredential(secretPath, secret);
        var phoneSettings = new PhoneHomeSettings
        {
            Enabled = true, RunnerId = "runner-a", AllowedCwd = scratch.Work,
            RunnerRepository = repository, StoreIdPath = phoneStorePath, Capacity = 2, WorkspaceSlots = Settings(),
            CapacityStatePath = Path.Combine(scratch.Root, "capacity"),
        };
        RunnerCapabilitiesDto baseline = new("test", "test", "test", false);

        var ledgerPath = Path.Combine(scratch.Work, "workspace-slots", "ledger.json");
        string? legacyLedger = null;
        if (scenario == "phone-home")
        {
            var phone = new PhoneHomeCommandDispatcher(new C0824StoreRuntime(store), phoneSettings) { SlotProcessesForTest = scratch.Processes };
            (phone.Capabilities().Features ?? []).ShouldContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
            await phone.WorkspaceForTest().SlotPool!.LeaseAsync(scratch.RequestA(), ct);
            var legacy = JsonNode.Parse(File.ReadAllText(ledgerPath))!.AsObject();
            legacy.Remove("owner");
            legacyLedger = legacy.ToJsonString();
            File.WriteAllText(ledgerPath, legacyLedger);
        }

        File.WriteAllText(storePath, store.ToString("D"));
        var phoneRoot = scenario switch
        {
            "equal" => scratch.Work,
            "ancestor" => scratch.Root,
            "descendant" => Directory.CreateDirectory(Path.Combine(scratch.Work, "other")).FullName,
            _ => Path.Combine(scratch.Root, "separate"),
        };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DirectWorkspaceSlots:Enabled"] = "true",
            ["DirectWorkspaceSlots:Root"] = scratch.Work,
            ["PhoneHome:Enabled"] = "false",
            ["PhoneHome:AllowedCwd"] = phoneRoot,
            ["SessionRunner:WorkspaceSlotSecretPath"] = secretPath,
        });
        builder.Services.AddSingleton<IWorkspaceSlotProcessProbe>(scratch.Processes);
        builder.AddDirectWorkspaceSlots();
        await using (var app = builder.Build())
        {
            app.MapDirectWorkspaceSlots();
            app.MapGet("/capabilities", (HttpContext context) => DirectWorkspaceSlotRoutes.WithDirectWorkspaceSlots(context, baseline));
            await app.StartAsync(ct);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            http.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, secret);
            var caps = (await http.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct)).ShouldNotBeNull();
            if (scenario != "direct")
            {
                (caps.Features ?? []).ShouldNotContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
                caps.WorkspaceStoreId.ShouldBeNull();
                if (legacyLedger is not null)
                {
                    File.ReadAllText(ledgerPath).ShouldBe(legacyLedger);
                    File.Exists(Path.Combine(scratch.Work, "workspace-slot-owner.lock")).ShouldBeFalse();
                }
                return;
            }

            (caps.Features ?? []).ShouldContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
            JsonNode.Parse(File.ReadAllText(ledgerPath))!["owner"]!["storeId"]!.GetValue<Guid>().ShouldBe(store);
            var lease = new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
                Binding: new(TaskA, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + BranchA), Slot: true);
            using var reply = await http.PostAsJsonAsync(DirectWorkspaceSlotWire.Route + "/lease", lease, ct);
            reply.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task C2140_Direct_routes_require_credentials_before_custody(CancellationToken ct)
    {
        using var scratch = Create();
        var repository = Path.Combine(scratch.Work, "repos", "antiphon");
        Directory.CreateDirectory(Path.GetDirectoryName(repository)!);
        Git(scratch.Clone, "clone", "--no-hardlinks", scratch.Origin, repository);
        File.WriteAllText(Path.Combine(scratch.Work, "workspace-store-id"), Guid.NewGuid().ToString("D"));
        var transportSecret = Guid.NewGuid().ToString("N");
        var secretPath = Path.Combine(scratch.Root, "transport-secret");
        WriteCredential(secretPath, transportSecret);
        var operatorPath = Path.Combine(scratch.Root, "operator-token");
        var operatorToken = Guid.NewGuid().ToString("N");
        WriteCredential(operatorPath, operatorToken);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DirectWorkspaceSlots:Enabled"] = "true",
            ["DirectWorkspaceSlots:Root"] = scratch.Work,
            ["PhoneHome:Enabled"] = "false",
            ["SessionRunner:WorkspaceSlotSecretPath"] = secretPath,
            ["Operator:TokenPath"] = operatorPath,
        });
        builder.AddDirectWorkspaceSlots();
        await using var app = builder.Build();
        app.MapDirectWorkspaceSlots();
        app.MapGet("/capabilities", (HttpContext context) => DirectWorkspaceSlotRoutes.WithDirectWorkspaceSlots(
            context, new RunnerCapabilitiesDto("test", "test", "test", false)));
        await app.StartAsync(ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        // Every request carries a foreign store, so even a missing gate cannot touch a checkout.
        var foreign = Guid.NewGuid();
        var dispositions = new[] { "Removed", "AcceptLoss" };
        (string Route, object Body)[] requests =
        [
            ("lease", new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
                Binding: new(TaskA, 1, Guid.NewGuid(), "desktop", foreign.ToString("D"), "refs/heads/" + BranchA), Slot: true)),
            ("publish", new DirectWorkspaceSlotPublish(foreign, "ws-01", 1, TaskA,
                new(scratch.Work, BranchA, scratch.ShaA, scratch.ShaA, false))),
            ("release", new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(foreign, new("ws-01", 1, TaskA))),
            ("cold-reset", new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest>(foreign,
                new(Guid.NewGuid(), ["ws-01"], false, "fixture", "credential check"))),
            .. dispositions.Select(disposition => ("quarantine-release", (object)
                new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest>(foreign,
                    new("fixture-only", disposition, "credential check")))),
        ];
        var before = Tree(scratch.Work);
        foreach (var (route, body) in requests)
        {
            (await SendAsync(route, body, null)).ShouldBe(HttpStatusCode.Unauthorized, route);
            (await SendAsync(route, body, Guid.NewGuid().ToString("N"))).ShouldBe(HttpStatusCode.Unauthorized, route);
            if (route is "quarantine-release" or "cold-reset")
            {
                (await SendAsync(route, body, transportSecret)).ShouldBe(HttpStatusCode.Forbidden, route);
                (await SendAsync(route, body, transportSecret, Guid.NewGuid().ToString("N"))).ShouldBe(HttpStatusCode.Forbidden, route);
            }
        }
        Tree(scratch.Work).ShouldBe(before);
        // CARD-2140 S3b-2: the ledger read sits behind the same transport secret (the authorized read is in the lease test).
        (await LedgerAsync(null)).ShouldBe(HttpStatusCode.Unauthorized);
        (await LedgerAsync(Guid.NewGuid().ToString("N"))).ShouldBe(HttpStatusCode.Unauthorized);
        File.Delete(secretPath);
        foreach (var (route, body) in requests)
            (await SendAsync(route, body, transportSecret, operatorToken)).ShouldBe(HttpStatusCode.Unauthorized, route);
        (await LedgerAsync(transportSecret)).ShouldBe(HttpStatusCode.Unauthorized);
        Tree(scratch.Work).ShouldBe(before);
        (await http.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct))!.WorkspaceStoreId.ShouldBeNull();
        Tree(scratch.Work).ShouldBe(before);

        async Task<HttpStatusCode> LedgerAsync(string? secret)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, DirectWorkspaceSlotWire.Route + "/ledger");
            if (secret is not null)
                request.Headers.Add(PhoneHomeProtocol.SecretHeader, secret);
            using var reply = await http.SendAsync(request, ct);
            return reply.StatusCode;
        }

        async Task<HttpStatusCode> SendAsync(string route, object body, string? secret, string? suppliedOperator = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, DirectWorkspaceSlotWire.Route + "/" + route)
                { Content = JsonContent.Create(body) };
            if (secret is not null)
                request.Headers.Add(PhoneHomeProtocol.SecretHeader, secret);
            if (suppliedOperator is not null)
                request.Headers.Add("X-Antiphon-Operator-Token", suppliedOperator);
            using var reply = await http.SendAsync(request, ct);
            return reply.StatusCode;
        }
    }

    [Test]
    public async Task C2140_Direct_routes_gate_and_replay_bound_lease(CancellationToken ct)
    {
        using var scratch = Create();
        var repository = Path.Combine(scratch.Work, "repos", "antiphon");
        Directory.CreateDirectory(Path.GetDirectoryName(repository)!);
        Git(scratch.Origin, "branch", "master", "main");
        Git(scratch.Clone, "clone", "--no-hardlinks", scratch.Origin, repository);
        var store = Guid.NewGuid();
        File.WriteAllText(Path.Combine(scratch.Work, "workspace-store-id"), store.ToString("D"));
        var transportSecret = Guid.NewGuid().ToString("N");
        var secretPath = Path.Combine(scratch.Root, "transport-secret");
        WriteCredential(secretPath, transportSecret);
        var request = new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
            Binding: new(TaskA, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + BranchA),
            Slot: true);
        const string routes = DirectWorkspaceSlotWire.Route;
        var baseline = new RunnerCapabilitiesDto("test", "test", "test", false);

        async Task<WebApplication> StartAsync(bool enabled, bool phoneHome = false, string? root = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DirectWorkspaceSlots:Enabled"] = enabled.ToString(),
                ["DirectWorkspaceSlots:Root"] = root ?? scratch.Work,
                ["PhoneHome:Enabled"] = phoneHome.ToString(),
                ["SessionRunner:WorkspaceSlotSecretPath"] = secretPath,
                ["DirectWorkspaceSlots:Pool:ColdResetSchedule"] = "Off",
            });
            builder.Services.AddSingleton<IWorkspaceSlotProcessProbe>(scratch.Processes);
            builder.AddDirectWorkspaceSlots();
            var app = builder.Build();
            app.MapDirectWorkspaceSlots();
            app.MapGet("/capabilities", (HttpContext context) =>
                DirectWorkspaceSlotRoutes.WithDirectWorkspaceSlots(context, baseline));
            await app.StartAsync(ct);
            return app;
        }

        foreach (var (enabled, phoneHome, root) in new[]
                 { (false, false, scratch.Work), (true, true, scratch.Work), (true, false, scratch.Root) })
        {
            await using var off = await StartAsync(enabled, phoneHome, root);
            using var http = new HttpClient { BaseAddress = new Uri(off.Urls.Single()) };
            http.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, transportSecret);
            var caps = await http.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct);
            (caps!.Features ?? []).ShouldNotContain(RunnerCapabilityFeatures.WorkspaceSlotV1);
            caps.WorkspaceStoreId.ShouldBeNull();
            using var response = await http.PostAsJsonAsync(routes + "/lease", request, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            Directory.Exists(Path.Combine(scratch.Work, "workspace-slots")).ShouldBeFalse();
        }

        PhoneHomeWorkspaceMirrorResponse first;
        await using (var on = await StartAsync(true))
        {
            using var http = new HttpClient { BaseAddress = new Uri(on.Urls.Single()) };
            http.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, transportSecret);
            var caps = await http.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct);
            (caps!.Features ?? []).ShouldContain(RunnerCapabilityFeatures.WorkspaceSlotV1,
                "the enabled loopback runner advertises its validated slot executor");
            caps.WorkspaceStoreId.ShouldBe(store);
            using var forwarded = new HttpRequestMessage(HttpMethod.Post, routes + "/lease") { Content = JsonContent.Create(request) };
            forwarded.Headers.Add("X-Forwarded-For", "192.0.2.4");
            using var proxyReply = await http.SendAsync(forwarded, ct);
            proxyReply.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            using var lease = await http.PostAsJsonAsync(routes + "/lease", request, ct);
            lease.StatusCode.ShouldBe(HttpStatusCode.OK);
            first = (await lease.Content.ReadFromJsonAsync<PhoneHomeWorkspaceMirrorResponse>(ct)).ShouldNotBeNull();
            Git(first.Path, "rev-parse", "HEAD").Trim().ShouldBe(scratch.ShaA);
        }

        await using var reopened = await StartAsync(true);
        using var retry = new HttpClient { BaseAddress = new Uri(reopened.Urls.Single()) };
        retry.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, transportSecret);
        using var replay = await retry.PostAsJsonAsync(routes + "/lease", request, ct);
        replay.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await replay.Content.ReadFromJsonAsync<PhoneHomeWorkspaceMirrorResponse>(ct)).ShouldBe(first);
        // CARD-2140 S3b-2: the operator's ledger read names the advertised store and this lease.
        var ledgerView = (await retry.GetFromJsonAsync<WorkspaceSlotLedgerView>(routes + "/ledger", ct)).ShouldNotBeNull();
        ledgerView.StoreId.ShouldBe(store);
        ledgerView.Slots.ShouldContain(slot => slot.SlotId == first.SlotId && slot.Generation == first.Generation
            && slot.TaskId == TaskA && slot.State == "Leased");

        using var changed = await retry.PostAsJsonAsync(routes + "/lease", request with { Sha = scratch.ShaB }, ct);
        changed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var otherAttempt = await retry.PostAsJsonAsync(routes + "/lease",
            request with { Binding = request.Binding! with { Attempt = 2 } }, ct);
        otherAttempt.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var publish = new DirectWorkspaceSlotPublish(store, first.SlotId!, first.Generation!.Value, TaskA,
            new(first.Path, BranchA, scratch.ShaA, scratch.ShaA, false));
        using var wrongTask = await retry.PostAsJsonAsync(routes + "/publish", publish with { TaskId = TaskB }, ct);
        wrongTask.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var observation = await retry.PostAsJsonAsync(routes + "/publish", publish, ct);
        observation.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await observation.Content.ReadFromJsonAsync<PhoneHomeWorkspacePublishResponse>(ct))!.Tip.ShouldBe(scratch.ShaA);

        Plant(first.Path, "lessee.log", "owned bytes");
        var before = Tree(first.Path);
        var ledger = Path.Combine(scratch.Work, "workspace-slots", "ledger.json");
        var ledgerBefore = File.ReadAllText(ledger);

        var release = new PhoneHomeWorkspaceSlotReleaseRequest(first.SlotId!, first.Generation!.Value, TaskA);
        using var foreign = await retry.PostAsJsonAsync(routes + "/release",
            new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(Guid.NewGuid(), release), ct);
        foreign.StatusCode.ShouldBe(HttpStatusCode.Conflict, "another store must never release this live lease");
        File.ReadAllText(ledger).ShouldBe(ledgerBefore);
        Tree(first.Path).ShouldBe(before);

        using var stale = await retry.PostAsJsonAsync(routes + "/release",
            new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(store, release with { Generation = 0 }), ct);
        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        using var accepted = await retry.PostAsJsonAsync(routes + "/release",
            new DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest>(store, release), ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var duplicate = await retry.PostAsJsonAsync(routes + "/lease", request, ct);
        duplicate.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task C0824_UnpushedTipQuarantines(CancellationToken ct)
    {
        // V-3a. An unpushed commit on the task branch keeps the directory and re-homes the slot.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "unpushed.txt", "only copy");
        ScratchGit.CommitPath(a.Path, "unpushed.txt", "unpushed", "c0824");
        var head = ScratchGit.Head(a.Path);
        var before = Tree(a.Path);

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        Tree(a.Path).ShouldBe(before);
        ScratchGit.Head(a.Path).ShouldBe(head);
        var ledger = pool.Ledger();
        var entry = ledger.QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Class.ShouldBe("custody");
        entry.Reason.ShouldBe("unpushed");
        entry.Path.ShouldBe(a.Path);
        var slot = ledger.Slot("ws-01").ShouldNotBeNull();
        slot.Path.ShouldBe(scratch.Slot("ws-01-d2"));
        slot.State.ShouldBe(WorkspaceSlotStates.Free);
    }

    [Test]
    public async Task C0824_UnpushedReflogOnlyCommitQuarantines(CancellationToken ct)
    {
        // V-3b. A commit reached only through the HEAD reflog (a deleted side branch) is unpushed work.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        ReflogOnlyCommit(a.Path);

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.Reason == "unpushed").ShouldBe(1, "quarantined count 1");
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    private static string ReflogOnlyCommit(string path)
    {
        ScratchGit.CheckoutNewBranch(path, "side");
        Plant(path, "side.txt", "side work");
        var side = ScratchGit.CommitPath(path, "side.txt", "side", "c0824");
        ScratchGit.CheckoutBranch(path, BranchA);
        ScratchGit.DeleteBranch(path, "side");
        ScratchGit.Push(path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        return side;
    }

    [Test]
    [Arguments("HEAD")]
    [Arguments("task branch")]
    [Arguments("origin refresh")]
    [Arguments("published tip")]
    [Arguments("rev-list")]
    [Arguments("could not start")]
    public async Task C2689_FailedHistoryReadKeepsLeaseUntilRetry(string read, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = lease.Path;
        var request = new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, TaskA, TaskSettled: true);
        const string branch = "refs/heads/" + BranchA;
        var log = Path.Combine(GitDir(path), "logs", "HEAD");
        string? unpublished = null;
        if (read == "task branch")
        {
            ScratchGit.DetachAt(path, scratch.ShaA);
            unpublished = ScratchGit.CommitOnTreeOf(path, scratch.ShaA, "branch only", "c2689");
            ScratchGit.SetRef(path, branch, unpublished);
            File.ReadAllText(log).ShouldNotContain(unpublished);
        }
        var history = File.ReadAllBytes(log);
        var before = Tree(path);
        const string error = "fatal: injected read failure";
        var fault = read switch
        {
            "HEAD" => GitFault.In(path, "rev-parse", error, exitCode: 128),
            "task branch" => new GitFault((dir, args) => dir == path && args[^1] == branch
                && (args.Contains("rev-parse") || args.Contains("show-ref")), error, exitCode: 128),
            "origin refresh" => GitFault.In(scratch.Clone.Replace('\\', '/'), "fetch", error, exitCode: 128),
            "published tip" => GitFault.In(scratch.Clone.Replace('\\', '/'), "rev-parse", error, exitCode: 128),
            "rev-list" => new GitFault((dir, args) => dir == path && args.Contains("rev-list"), error, exitCode: 128),
            // A Git child that never starts throws instead of returning an exit code.
            "could not start" => new GitFault((dir, args) => dir == path && args.Contains("rev-list"), error,
                exitCode: GitFault.NoProcess),
            _ => throw new ArgumentOutOfRangeException(nameof(read)),
        };
        scratch.Faults.Add(fault);

        var held = await pool.ReleaseAsync(request, ct);
        fault.Hits.ShouldBe(1);
        held.Outcome.ShouldBe("deferred");
        held.Detail.ShouldNotBeNull().ShouldContain(read);
        var ledger = pool.Ledger();
        ledger.QuarantinedDirectories.ShouldBeEmpty();
        var slot = ledger.Slot(lease.SlotId).ShouldNotBeNull();
        slot.State.ShouldBe(WorkspaceSlotStates.Leased);
        slot.TaskId.ShouldBe(TaskA);
        slot.LeaseGeneration.ShouldBe(lease.Generation);
        slot.Path.ShouldBe(path);
        slot.ReleaseRequested.ShouldBeTrue();
        Tree(path).ShouldBe(before);
        ScratchGit.Head(path).ShouldBe(scratch.ShaA);
        ScratchGit.RefSha(path, branch).ShouldBe(read == "task branch" ? unpublished : scratch.ShaA);
        File.ReadAllBytes(log).ShouldBe(history);

        scratch.Clock.Advance(TimeSpan.FromMinutes(1));
        var retry = await pool.ReleaseAsync(request, ct);
        if (unpublished is null)
        {
            retry.Outcome.ShouldBe("released");
            pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        }
        else
        {
            retry.Outcome.ShouldBe("quarantined");
            var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            entry.Path.ShouldBe(path);
            entry.Error.ShouldContain(unpublished);
            File.ReadAllBytes(log).ShouldBe(history);
            if (read == "task branch") ScratchGit.RefSha(path, branch).ShouldBe(unpublished);
        }
    }

    [Test]
    public async Task C2689_NonRegularPrimaryReflogHoldsRelease(CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        using RunnerWorkspaceSlotPool pool = scratch.Pool(service: service);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var log = Path.Combine(GitDir(lease.Path), "logs", "HEAD");
        var original = Path.Combine(scratch.Root, "original");
        File.Move(log, original);
        if (OperatingSystem.IsLinux())
        {
            File.CreateSymbolicLink(log, original);
            new FileInfo(log).LinkTarget.ShouldBe(original);
        }
        else
        {
            Directory.CreateDirectory(log);
            Directory.Exists(log).ShouldBeTrue();
        }

        var result = await service.SlotPool!.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA, TaskSettled: true), ct);
        result.Outcome.ShouldBe("deferred");
        result.Detail.ShouldNotBeNull().ShouldContain("HEAD reflog");
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Leased);
        File.ReadAllText(original).ShouldContain(scratch.ShaA);
    }

    [Test]
    public async Task C2689_MalformedPrimaryReflogCannotPassAsEmpty(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool(Settings(s => s.LingerRetries = 1));
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var log = Path.Combine(GitDir(lease.Path), "logs", "HEAD");
        File.WriteAllText(log, "unreadable history\n");
        var request = new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, TaskA, TaskSettled: true);
        (await pool.ReleaseAsync(request, ct)).Outcome.ShouldBe("deferred");
        scratch.Clock.Advance(TimeSpan.FromMinutes(1));
        await pool.MaintainAsync(ct);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(lease.Path);
        entry.Error.ShouldContain("HEAD reflog");
        File.ReadAllText(log).ShouldBe("unreadable history\n");
    }

    [Test]
    [Arguments("present")]
    [Arguments("empty")]
    [Arguments("missing")]
    [Arguments("absent branch")]
    public async Task C2689_PublishedHistoryReleases(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var log = Path.Combine(GitDir(lease.Path), "logs", "HEAD");
        File.ReadAllText(log).ShouldContain(scratch.ShaA);
        if (shape != "present") ScratchGit.DetachAt(lease.Path, scratch.ShaA);
        switch (shape)
        {
            case "empty":
                File.WriteAllBytes(log, []);
                new FileInfo(log).Length.ShouldBe(0);
                break;
            case "missing":
                File.Delete(log);
                File.Exists(log).ShouldBeFalse();
                break;
            case "absent branch":
                ScratchGit.DeleteRef(lease.Path, "refs/heads/" + BranchA);
                ScratchGit.HasRef(lease.Path, "refs/heads/" + BranchA).ShouldBeFalse();
                break;
        }
        ScratchGit.Head(lease.Path).ShouldBe(ScratchGit.RefSha(scratch.Origin, "refs/heads/" + BranchA));
        var result = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA, TaskSettled: true), ct);
        result.Outcome.ShouldBe("released", result.Detail);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
        ScratchGit.Head(lease.Path).ShouldBe(scratch.Base);
    }

    // CARD-2689 D-1. Each history source the release deletes. Only that source names the target;
    // HEAD stays on the published task tip.
    private static (string Target, string Holder) PlantOwnedHistory(C0824SlotScratch scratch, string path, string source, bool published)
    {
        var target = published ? scratch.Base : ScratchGit.CommitOnTreeOf(path, scratch.ShaA, "only in " + source, "c2689");
        var admin = GitDir(path);
        switch (source)
        {
            case "worktree ref":
                Git(path, "update-ref", "refs/worktree/x", target);
                return (target, Path.Combine(admin, "refs", "worktree", "x"));
            case "bisect ref":
                Git(path, "update-ref", "refs/bisect/bad", target);
                return (target, Path.Combine(admin, "refs", "bisect", "bad"));
            case "worktree reflog":
                Git(path, "update-ref", "--create-reflog", "refs/worktree/x", target);
                Git(path, "update-ref", "refs/worktree/x", scratch.ShaA);
                return (target, Path.Combine(admin, "logs", "refs", "worktree", "x"));
            case "task branch reflog":
                // Detached, so the branch update never reaches the HEAD log.
                ScratchGit.DetachAt(path, scratch.ShaA);
                Git(path, "update-ref", "refs/heads/" + BranchA, target);
                Git(path, "update-ref", "refs/heads/" + BranchA, scratch.ShaA);
                return (target, Path.Combine(scratch.Clone, ".git", "logs", "refs", "heads", BranchA));
            case "ORIG_HEAD":
                Git(path, "update-ref", "ORIG_HEAD", target);
                return (target, Path.Combine(admin, "ORIG_HEAD"));
            default:
                throw new ArgumentOutOfRangeException(nameof(source));
        }
    }

    [Test]
    [Arguments("worktree ref")]
    [Arguments("bisect ref")]
    [Arguments("worktree reflog")]
    [Arguments("task branch reflog")]
    [Arguments("ORIG_HEAD")]
    public async Task C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete(string source, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (unpublished, holder) = PlantOwnedHistory(scratch, lease.Path, source, published: false);
        File.ReadAllText(Path.Combine(GitDir(lease.Path), "logs", "HEAD")).ShouldNotContain(unpublished);
        File.ReadAllText(holder).ShouldContain(unpublished);

        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(lease.Path);
        entry.Reason.ShouldBe("unpushed");
        entry.Error.ShouldContain(unpublished);
        File.ReadAllText(holder).ShouldContain(unpublished);
    }

    [Test]
    [Arguments("worktree ref")]
    [Arguments("bisect ref")]
    [Arguments("worktree reflog")]
    [Arguments("task branch reflog")]
    [Arguments("ORIG_HEAD")]
    public async Task C2689_PublishedHistorySourceReleases(string source, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (published, holder) = PlantOwnedHistory(scratch, lease.Path, source, published: true);
        File.ReadAllText(holder).ShouldContain(published);

        var result = await Release(pool, lease, TaskA);
        result.Outcome.ShouldBe("released", result.Detail);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    // CARD-2689 D-3. A remote-tracking ref for a branch origin no longer has proves nothing.
    [Test]
    [Arguments("deleted")]
    [Arguments("published")]
    public async Task C2689_ReleaseProvesPublicationFromFreshOrigin(string sibling, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "sibling.txt", "sibling work");
        var commit = ScratchGit.CommitPath(lease.Path, "sibling.txt", "sibling", "c2689");
        ScratchGit.Push(lease.Path, "refs/heads/" + BranchA + ":refs/heads/sibling");
        ScratchGit.RefSha(scratch.Clone, "refs/remotes/origin/sibling").ShouldBe(commit);
        if (sibling == "deleted")
            ScratchGit.DeleteRef(scratch.Origin, "refs/heads/sibling");

        var result = await Release(pool, lease, TaskA);
        if (sibling == "published")
        {
            result.Outcome.ShouldBe("released", result.Detail);
            pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
            return;
        }
        result.Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(lease.Path);
        entry.Error.ShouldContain(commit);
        ScratchGit.Head(lease.Path).ShouldBe(commit);
    }

    // CARD-2690. A rebase or merge stopped with a clean tree keeps the uncommitted work only in its autostash.
    // Windows reset aborts (re-applying it) and then checks out --force; Linux quits it into the shared stash.
    // The release keeps the slot while that autostash is not on origin, and names it.
    [Test]
    [Arguments("rebase")]
    [Arguments("merge")]
    [Arguments("published rebase")]
    [Arguments("apply rebase")]
    public async Task C2690_ReleaseKeepsUnpublishedAutostash(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = lease.Path;
        var work = Path.Combine(path, "a.txt");
        string? onto = null;
        if (shape == "apply rebase")
        {
            // Both sides add b.txt differently and are on origin, so only the autostash is unpublished.
            File.WriteAllText(Path.Combine(path, "b.txt"), "theirs c2690");
            onto = ScratchGit.CommitPath(path, "b.txt", "theirs", "c0824");
            Git(path, "push", "origin", onto + ":refs/heads/c2690-onto");
            Git(path, "reset", "--hard", "HEAD~1");
            File.WriteAllText(Path.Combine(path, "b.txt"), "ours c2690");
            var ours = ScratchGit.CommitPath(path, "b.txt", "ours", "c0824");
            Git(path, "push", "origin", ours + ":refs/heads/c2690-ours");
        }
        File.AppendAllText(work, "\nuncommitted c2690");
        var (exit, _, stderr) = shape switch
        {
            "merge" => GitExit(path, "merge", "--autostash", "-s", "ours", "--no-commit", scratch.ShaB),
            "apply rebase" => GitExit(path, "rebase", "--apply", "--autostash", onto!),
            _ => GitExit(path, "rebase", "--autostash", "--exec", "exit 1", scratch.Base),
        };
        var name = shape switch { "merge" => "MERGE_AUTOSTASH", "apply rebase" => "rebase-apply/autostash", _ => "rebase-merge/autostash" };
        var file = Path.Combine(GitDir(path), name);
        if (shape == "apply rebase")
        {
            exit.ShouldNotBe(0, "the b.txt conflict stops the rebase");
            Git(path, "reset", "--hard");
        }
        File.Exists(file).ShouldBeTrue(exit + ": " + stderr);
        var autostash = File.ReadAllText(file).Trim();
        File.ReadAllText(work).ShouldNotContain("c2690");
        Git(path, "status", "--porcelain").ShouldBeEmpty();
        if (shape == "published rebase")
            Git(path, "push", "origin", autostash + ":refs/heads/c2690-autostash");

        var result = await Release(pool, lease, TaskA);
        if (shape == "published rebase")
        {
            result.Outcome.ShouldBe("released", result.Detail);
            pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
            return;
        }
        result.Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(path);
        entry.Reason.ShouldBe("unpushed");
        entry.Error.ShouldContain(name);
        File.ReadAllText(file).Trim().ShouldBe(autostash);
        Git(path, "stash", "list").ShouldBeEmpty();
        entry.Error.ShouldContain(autostash);

        // AcceptLoss keeps the put-aside work too.
        var accepted = await pool.ReleaseQuarantineAsync(new(entry.DirId, "AcceptLoss", "operator checked"), ct);
        accepted.Outcome.ShouldBe("removed", accepted.Detail);
        File.ReadAllText(pool.RetainedRoot + "/quarantine/" + entry.DirId + "/autostash.patch").ShouldContain("uncommitted c2690");
    }

    // CARD-2690 round 2 D-2. AcceptLoss saves the put-aside work before it removes the slot. An autostash entry
    // it cannot read, or a failing show or log, refuses: nothing is saved, so nothing is removed.
    [Test]
    [Arguments("unreadable")]
    [Arguments("show fails")]
    [Arguments("log fails")]
    public async Task C2690_AcceptLossRefusesUnsavedAutostash(string failure, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var path = lease.Path;
        File.AppendAllText(Path.Combine(path, "a.txt"), "\nuncommitted c2690");
        var (exit, _, stderr) = GitExit(path, "rebase", "--autostash", "--exec", "exit 1", scratch.Base);
        var file = Path.Combine(GitDir(path), "rebase-merge", "autostash");
        File.Exists(file).ShouldBeTrue(exit + ": " + stderr);
        if (failure == "unreadable")
            File.AppendAllText(file, File.ReadAllText(file));

        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        var fault = failure switch
        {
            "show fails" => GitFault.In(path, "show", "fatal: injected missing object", exitCode: 128),
            "log fails" => GitFault.In(path, "log", "fatal: injected log failure", exitCode: 128),
            _ => null,
        };
        if (fault is not null)
            scratch.Faults.Add(fault);

        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.ReleaseQuarantineAsync(new(entry.DirId, "AcceptLoss", "operator checked"), ct));
        refusal.Message.ShouldContain("nothing was removed");
        if (fault is not null)
            fault.Hits.ShouldBe(1);
        Directory.Exists(path).ShouldBeTrue();
        File.Exists(file).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
    }

    // CARD-2690. A stash made in a slot lives in the shared repository's refs/stash, outside the slot:
    // the reset never touches it, so the release proceeds and the stash stays.
    [Test]
    public async Task C2690_SlotStashSurvivesRelease(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        File.AppendAllText(Path.Combine(lease.Path, "a.txt"), "\nstashed c2690");
        Git(lease.Path, "stash", "push", "-m", "c2690");
        var stash = ScratchGit.RefSha(scratch.Clone, "refs/stash");

        var result = await Release(pool, lease, TaskA);
        result.Outcome.ShouldBe("released", result.Detail);
        ScratchGit.RefSha(scratch.Clone, "refs/stash").ShouldBe(stash);
        Git(scratch.Clone, "show", stash + ":a.txt").ShouldContain("stashed c2690");
    }

    // CARD-2689 D-2. Pushed removes the directory, so it needs the same history proof as a release.
    [Test]
    [Arguments("malformed log")]
    [Arguments("reset source")]
    public async Task C2689_PushedDispositionKeepsUnprovenHistory(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "dirt.txt", "dirt");
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Reason.ShouldBe("dirty");
        File.Delete(Path.Combine(lease.Path, "dirt.txt"));
        var log = Path.Combine(GitDir(lease.Path), "logs", "HEAD");
        var unpublished = ScratchGit.CommitOnTreeOf(lease.Path, scratch.ShaA, "reset away", "c2689");
        var text = shape == "malformed log"
            ? "unreadable history\n"
            : unpublished + " " + scratch.ShaA + " c2689 <c2689@localhost> 1700000000 +0000\treset: moving to " + scratch.ShaA + "\n";
        File.WriteAllText(log, text);

        var result = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct);
        result.Outcome.ShouldBe("refused");
        Directory.Exists(lease.Path).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        File.ReadAllText(log).ShouldBe(text);
    }

    // CARD-2689 D-4. Holder and history deferrals each keep their own budget, in either order.
    [Test]
    [Arguments("holders first")]
    [Arguments("history first")]
    public async Task C2689_HolderAndHistoryDeferralsKeepSeparateBudgets(string order, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var request = new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, TaskA, TaskSettled: true);
        var retries = Settings().LingerRetries;
        void Holder(bool present) => scratch.Processes.Holders = path =>
            present && path == lease.Path ? [new WorkspaceSlotHolder(4242, "/usr/bin/dotnet", "cwd")] : [];
        void HistoryFault() => scratch.Faults.Add(new GitFault(
            (dir, args) => dir == lease.Path && args.Contains("rev-list"), "fatal: injected read failure", exitCode: 128));
        async Task Defer(string because)
        {
            var held = await pool.ReleaseAsync(request, ct);
            held.Outcome.ShouldBe("deferred", because + ": " + held.Detail);
            pool.Ledger().QuarantinedDirectories.ShouldBeEmpty(because);
            scratch.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        if (order == "holders first")
        {
            Holder(true);
            for (var i = 0; i < retries; i++) await Defer("holder " + i);
            Holder(false);
            HistoryFault();
            await Defer("history after holders");
        }
        else
        {
            for (var i = 0; i < retries; i++)
            {
                HistoryFault();
                await Defer("history " + i);
            }
            Holder(true);
            await Defer("holder after history");
            Holder(false);
        }

        var result = await pool.ReleaseAsync(request, ct);
        result.Outcome.ShouldBe("released", result.Detail);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    // A dirty quarantine made clean again, so only its history or identity decides the disposition.
    private static async Task<(QuarantinedDirectoryRecord Entry, string Log)> CleanQuarantine(
        C0824SlotScratch scratch, RunnerWorkspaceSlotPool pool, CancellationToken ct)
    {
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "dirt.txt", "dirt");
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Reason.ShouldBe("dirty");
        File.Delete(Path.Combine(lease.Path, "dirt.txt"));
        return (entry, Path.Combine(GitDir(lease.Path), "logs", "HEAD"));
    }

    // CARD-2689 D-2 (review 394cfc2a). Removed deletes an existing directory only when its history is
    // proved published and its identity holds; otherwise only AcceptLoss may.
    [Test]
    [Arguments("unpublished")]
    [Arguments("unreadable")]
    [Arguments("broken identity")]
    [Arguments("published")]
    public async Task C2689_RemovedDispositionKeepsUnprovenHistory(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var (entry, log) = await CleanQuarantine(scratch, pool, ct);
        var stamp = RunnerWorkspaceBindingStore.OwnerStampPath(GitDir(entry.Path));
        string? unpublished = null;
        switch (shape)
        {
            case "unpublished":
                unpublished = ScratchGit.CommitOnTreeOf(entry.Path, scratch.ShaA, "reset away", "c2689");
                File.AppendAllText(log, scratch.ShaA + " " + unpublished + " c2689 <c2689@localhost> 1700000000 +0000\tcommit\n"
                    + unpublished + " " + scratch.ShaA + " c2689 <c2689@localhost> 1700000000 +0000\treset: moving to " + scratch.ShaA + "\n");
                break;
            case "unreadable":
                File.WriteAllText(log, "unreadable history\n");
                break;
            case "broken identity":
                File.Delete(stamp);
                break;
        }
        var history = File.ReadAllBytes(log);
        var before = Tree(entry.Path);

        var result = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Removed", "operator checked"), ct);
        if (shape == "published")
        {
            result.Outcome.ShouldBe("removed", result.Detail);
            Directory.Exists(entry.Path).ShouldBeFalse();
            var closed = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            closed.IsOpen.ShouldBeFalse();
            closed.Disposition.ShouldBe("Removed");
            return;
        }
        result.Outcome.ShouldBe("refused");
        var detail = result.Detail.ShouldNotBeNull();
        switch (shape)
        {
            case "unpublished": detail.ShouldContain(unpublished!); break;
            case "unreadable": detail.ShouldContain("HEAD reflog"); break;
            default: detail.ShouldBe("identity"); break;
        }
        Directory.Exists(entry.Path).ShouldBeTrue();
        Tree(entry.Path).ShouldBe(before);
        File.ReadAllBytes(log).ShouldBe(history);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
    }

    // CARD-2744. A quarantine whose directory is already gone closes on Pushed only when what the store still
    // holds is on origin: the recorded head and the registration's HEAD, refs and reflogs. Any doubt refuses.
    [Test]
    [Arguments("published")]
    [Arguments("unpublished reflog")]
    [Arguments("no registration")]
    public async Task C2744_PushedClosesAGoneDirectoryOnlyOnPublishedHistory(string shape, CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var (entry, log) = await CleanQuarantine(scratch, pool, ct);
        var registration = GitDir(entry.Path);
        string? unpublished = null;
        if (shape == "unpublished reflog")
        {
            unpublished = ScratchGit.CommitOnTreeOf(entry.Path, scratch.ShaA, "only copy", "c2744");
            File.AppendAllText(log, scratch.ShaA + " " + unpublished + " c2744 <c2744@localhost> 1700000000 +0000\tcommit\n");
        }
        ReadOnlyDirectory.Delete(entry.Path);
        if (shape == "no registration")
            ReadOnlyDirectory.Delete(registration);

        var result = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        if (shape == "published")
        {
            result.Outcome.ShouldBe("removed", result.Detail);
            row.IsOpen.ShouldBeFalse();
            row.Disposition.ShouldBe("Pushed");
            Directory.Exists(registration).ShouldBeFalse();
            return;
        }
        result.Outcome.ShouldBe("refused");
        result.Detail.ShouldNotBeNull().ShouldContain(unpublished ?? "registration");
        row.IsOpen.ShouldBeTrue();
        if (unpublished is not null)
            File.ReadAllText(log).ShouldContain(unpublished);
    }

    // CARD-2689 D-2 (review 394cfc2a). Pushed proves the quarantine is still this slot's own directory
    // before the history check, even when that history is published and the tree is clean.
    [Test]
    public async Task C2689_PushedDispositionRefusesBrokenIdentity(CancellationToken ct)
    {
        using var scratch = Create();
        using var pool = scratch.Pool();
        var (entry, log) = await CleanQuarantine(scratch, pool, ct);
        var stamp = RunnerWorkspaceBindingStore.OwnerStampPath(GitDir(entry.Path));
        var changed = JsonNode.Parse(File.ReadAllText(stamp))!.AsObject();
        changed["slotId"] = "ws-09";
        File.WriteAllText(stamp, changed.ToJsonString());
        var before = Tree(entry.Path);
        var history = File.ReadAllBytes(log);

        var result = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct);
        result.Outcome.ShouldBe("refused");
        result.Detail.ShouldBe("identity");
        Directory.Exists(entry.Path).ShouldBeTrue();
        Tree(entry.Path).ShouldBe(before);
        File.ReadAllBytes(log).ShouldBe(history);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
    }

    // CARD-2689 N-4 (review 394cfc2a). Past about 650 SHAs a rev-list command line passes Windows'
    // 32,767-character limit, Git cannot start, and the release could never succeed. The SHAs go on stdin.
    [Test]
    public async Task C2689_LargeHistoryStaysOffTheCommandLine(CancellationToken ct)
    {
        const int Count = 700;
        using var scratch = Create();
        using var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var chain = ScratchGit.CommitChain(scratch.Origin, scratch.ShaA, Count, "c2689");
        ScratchGit.SetRef(scratch.Origin, "refs/heads/c2689-history", chain[^1]);
        var log = Path.Combine(GitDir(lease.Path), "logs", "refs", "worktree", "history");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllLines(log, chain.Select((sha, i) =>
            (i == 0 ? scratch.ShaA : chain[i - 1]) + " " + sha + " c2689 <c2689@localhost> 1700000000 +0000\tchain"));

        var result = await Release(pool, lease, TaskA);
        result.Outcome.ShouldBe("released", result.Detail);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        string[][] revLists;
        lock (scratch.Argv)
            revLists = scratch.Argv.Where(argv => argv[0] == lease.Path && argv.Contains("rev-list")).ToArray();
        revLists.ShouldNotBeEmpty();
        foreach (var argv in revLists)
        {
            string.Join(' ', argv.Skip(1)).Length.ShouldBeLessThan(32_767 - 100, "rev-list arguments must fit a Windows command line");
            argv.ShouldNotContain(chain[0] + "^{commit}");
        }
    }

    // CARD-2689 D-1 (review 394cfc2a). A direct release whose reset git cannot start after release intent
    // throws an admission refusal with the slot in Releasing. The executor must recover that intent on the
    // next mutation, so the reconciler's retry settles the slot and the next task leases it clean. Direct
    // leases carry no recipient, so the receipt witness is C2546 ReleaseHistoryDeferralSurvivesLostReplyAndRestart.
    [Test]
    public async Task C2689_DirectRetryRecoversThrownReset(CancellationToken ct)
    {
        using var scratch = Create();
        var service = scratch.Service();
        var store = Guid.NewGuid();
        service.BindRecipient("desktop", store);
        using var pool = scratch.Pool(Settings(options => options.ColdResetSchedule = "Off"), service: service);
        pool.OpenDirect(() => store);
        var executor = new RunnerWorkspaceSlotExecutor(() => service, "desktop", () => store, scratch.Clock);
        PhoneHomeWorkspaceMirrorRequest Mirror(string branch, string sha, Guid task) => new(branch, sha,
            "task-" + task.ToString("N")[..8], Slot: true,
            Binding: new(task, 1, Guid.NewGuid(), "desktop", store.ToString("D"), "refs/heads/" + branch));
        var lease = await executor.LeaseAsync(Mirror(BranchA, scratch.ShaA, TaskA), ct);
        var path = lease.Path;
        var request = new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId!, lease.Generation!.Value, TaskA, TaskSettled: true);
        var reset = new GitFault((dir, args) => dir == path && args.Contains("checkout"), "", exitCode: GitFault.NoProcess);
        scratch.Faults.Add(reset);

        await Should.ThrowAsync<PhoneHomeAdmissionException>(() => executor.ReleaseAsync(request, ct, store));
        reset.Hits.ShouldBe(1);
        pool.Ledger().Slot(request.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Releasing);

        var retry = await executor.ReleaseAsync(request, ct, store);
        retry.Outcome.ShouldBeOneOf(["released", "already_free"], retry.Detail);
        retry.SlotId.ShouldBe(request.SlotId);
        retry.Generation.ShouldBe(request.Generation);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        pool.Ledger().Slot(request.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);

        var next = await executor.LeaseAsync(Mirror(BranchB, scratch.ShaB, TaskB), ct);
        next.SlotId.ShouldBe(request.SlotId);
        next.Generation.ShouldBe(request.Generation + 1);
        next.Path.ShouldBe(path);
        ScratchGit.Head(path).ShouldBe(scratch.ShaB);
        Git(path, "status", "--porcelain=v1", "--untracked-files=all").ShouldBeEmpty();
    }

    [Test]
    public async Task C0824_DirtQuarantinesPreservesBytesAndRehomes(CancellationToken ct)
    {
        // V-4. Dirt is preserved and locked in place; the next lease gets a clean ws-01-d2 under the same id.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        File.WriteAllText(Path.Combine(a.Path, "a.txt"), "modified");
        Plant(a.Path, "untracked.txt", "new");
        var before = Tree(a.Path);

        (await Release(pool, a, TaskA)).Outcome.ShouldBe("quarantined");
        Tree(a.Path).ShouldBe(before, "old Tree() unchanged");
        var list = Git(scratch.Clone, "worktree", "list", "--porcelain");
        list.ShouldContain("worktree " + a.Path + "\n");
        list.ShouldContain("locked antiphon quarantine ws-01 custody dirty");

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldBe(scratch.Slot("ws-01-d2"));
        b.SlotId.ShouldBe("ws-01");
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        Git(b.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all").ShouldBeEmpty();
    }

    [Test]
    [Arguments("Leasing")]
    [Arguments("Leased")]
    [Arguments("Releasing")]
    public async Task C0824_CrashAtEachPhaseRecoversNeverDirty(string phase, CancellationToken ct)
    {
        // V-6. A crash after each journal intent recovers to Free or a quarantined directory, never a dirty lease.
        using var scratch = Create();
        var pool = scratch.Pool();
        var first = await pool.LeaseAsync(scratch.RequestA(), ct);
        if (phase == "Releasing")
        {
            Plant(first.Path, "dirty.txt", "left by the crashed task");
            pool.PhaseCut = cut => { if (cut == "releasing") throw new InvalidOperationException("crash"); };
            await Should.ThrowAsync<InvalidOperationException>(() => Release(pool, first, TaskA));
        }
        else
        {
            await Release(pool, first, TaskA);
            pool.PhaseCut = cut => { if (cut == phase.ToLowerInvariant()) throw new InvalidOperationException("crash"); };
            await Should.ThrowAsync<InvalidOperationException>(() => pool.LeaseAsync(scratch.RequestB(), ct));
        }

        pool.Ledger().Slot("ws-01")!.State.ShouldBe(phase);
        var restarted = scratch.Pool();
        await restarted.RecoverAsync([], ct);
        var ledger = restarted.Ledger();
        var slot = ledger.Slot("ws-01").ShouldNotBeNull();
        slot.State.ShouldBe(WorkspaceSlotStates.Free);
        if (phase == "Releasing")
        {
            ledger.QuarantinedDirectories.ShouldHaveSingleItem().Path.ShouldBe(first.Path);
            File.Exists(Path.Combine(first.Path, "dirty.txt")).ShouldBeTrue();
        }
        else
        {
            ledger.QuarantinedDirectories.ShouldBeEmpty();
        }

        var next = await restarted.LeaseAsync(scratch.RequestC(), ct);
        File.Exists(Path.Combine(next.Path, "dirty.txt")).ShouldBeFalse();
        Git(next.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all").ShouldBeEmpty();
    }

    [Test]
    public async Task C0824_LeaseReverifiesFreeInvariant(CancellationToken ct)
    {
        // V-6b. A late writer in a Free slot: the lease quarantines that directory and returns another one.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        Plant(a.Path, "x.txt", "late writer");
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldNotBe(a.Path, "returned slot != planted one");
        File.Exists(Path.Combine(a.Path, "x.txt")).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Path.ShouldBe(a.Path);
    }

    [Test]
    public async Task C0824_LeaseQuarantinesFreeSlotWithHolder(CancellationToken ct)
    {
        // CARD-0824 S1 mutation survivor X17. A process entered a Free slot after its release: the lease-time free
        // check sees the holder, quarantines that directory and re-homes, and the lease gets another directory.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        scratch.Processes.Holders = path => path == a.Path ? [new WorkspaceSlotHolder(4242, "/usr/bin/dotnet", "cwd")] : [];
        var before = Tree(a.Path);

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldNotBe(a.Path, "the held directory is never handed to a second task");
        Directory.Exists(a.Path).ShouldBeTrue();
        Tree(a.Path).ShouldBe(before, "the held directory is untouched");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Path.ShouldBe(a.Path);
        entry.Class.ShouldBe("custody");
        entry.Reason.ShouldBe("lingering");
        entry.Error.ShouldContain("pid=4242");
        pool.Ledger().Slot(b.SlotId)!.TaskId.ShouldBe(TaskB);
    }

    [Test]
    public async Task C0824_ReleaseOfLeasingSlotRefused(CancellationToken ct)
    {
        // CARD-0824 S1 mutation survivor X06. Only a Leased slot is settled: a release whose generation and task match
        // a slot still in Leasing (the lease is preparing its tree) is refused and leaves the slot to the lease.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        PhoneHomeAdmissionException? refusal = null;
        string? settled = null, stateAtCut = null, stateAfterRelease = null;
        var cuts = 0;
        pool.PhaseCut = phase =>
        {
            if (phase != "leasing" || Interlocked.Exchange(ref cuts, 1) == 1)
                return;
            var leasing = pool.Ledger().Slot(a.SlotId)!;
            stateAtCut = leasing.State;
            try
            {
                settled = pool.ReleaseAsync(new PhoneHomeWorkspaceSlotReleaseRequest(leasing.Id, leasing.LeaseGeneration, TaskB),
                    CancellationToken.None).GetAwaiter().GetResult().Outcome;
            }
            catch (PhoneHomeAdmissionException ex)
            {
                refusal = ex;
            }

            stateAfterRelease = pool.Ledger().Slot(a.SlotId)!.State;
        };

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        stateAtCut.ShouldBe(WorkspaceSlotStates.Leasing);
        settled.ShouldBeNull("the release must not settle a Leasing slot");
        refusal.ShouldNotBeNull().Message.ShouldBe("Slot " + a.SlotId + " is " + WorkspaceSlotStates.Leasing + ", not leased.");
        stateAfterRelease.ShouldBe(WorkspaceSlotStates.Leasing);
        b.SlotId.ShouldBe(a.SlotId);
        var slot = pool.Ledger().Slot(a.SlotId)!;
        slot.State.ShouldBe(WorkspaceSlotStates.Leased);
        slot.TaskId.ShouldBe(TaskB);
        slot.ReleaseRequested.ShouldBeFalse();
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
    }

    [Test]
    public async Task C0824_ConcurrentLeasesNeverShareSlot(CancellationToken ct)
    {
        // V-7a. The first lease is held right after its pick; a second lease must pick another slot.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        var secondEntered = new ManualResetEventSlim();
        var firstHeld = 0;
        pool.PhaseCut = phase =>
        {
            if (phase == "enter" && Volatile.Read(ref firstHeld) == 1)
                secondEntered.Set();
            if (phase == "picked" && Interlocked.CompareExchange(ref firstHeld, 1, 0) == 0)
            {
                secondEntered.Wait(TimeSpan.FromSeconds(5));
                Thread.Sleep(300);
            }
        };
        var first = Task.Run(() => pool.LeaseAsync(scratch.RequestB(), ct), ct);
        var second = Task.Run(async () =>
        {
            while (Volatile.Read(ref firstHeld) == 0)
                await Task.Yield();
            return await pool.LeaseAsync(scratch.RequestC(), ct);
        }, ct);
        var leases = await Task.WhenAll(first, second);
        leases[0].SlotId.ShouldNotBe(leases[1].SlotId, "distinct slot ids");
        pool.Ledger().Slots.Count(slot => slot.State == WorkspaceSlotStates.Leased).ShouldBe(2);
    }

    [Test]
    public async Task C0824_BranchCheckedOutInAnotherSlotRefused(CancellationToken ct)
    {
        // V-7b. The same branch never sits in two slots.
        using var scratch = Create();
        var pool = scratch.Pool();
        await pool.LeaseAsync(scratch.RequestA(), ct);
        var before = JsonSerializer.Serialize(pool.Ledger());
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.LeaseAsync(Request(TaskC, BranchA, scratch.ShaA), ct));
        refusal.Message.ShouldContain(WorkspaceSlotCodes.BranchCheckedOut);
        JsonSerializer.Serialize(pool.Ledger()).ShouldBe(before);
        Directory.EnumerateDirectories(scratch.Worktrees).Count().ShouldBe(1);
    }

    [Test]
    [Arguments("ws-01")]
    [Arguments("ws-01-d2")]
    public async Task C0824_RemoveAsyncRefusesSlotManaged(string leaf, CancellationToken ct)
    {
        // V-8. The legacy removal path never removes a slot directory, whatever the flag.
        using var scratch = Create();
        var service = scratch.Service();
        var path = scratch.Slot(leaf);
        Directory.CreateDirectory(scratch.Worktrees);
        Git(scratch.Clone, "worktree", "add", "--detach", path, scratch.Base);
        Plant(path, "lessee.txt", "lessee work");
        var before = Tree(path);
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            service.RemoveAsync(new PhoneHomeWorkspaceRemoveRequest(path, Force: true), ct));
        refusal.Message.ShouldBe(WorkspaceSlotCodes.SlotManaged);
        Tree(path).ShouldBe(before);
    }

    [Test]
    public async Task C0824_StaleGenerationReleaseRefused(CancellationToken ct)
    {
        // V-9. A stale generation is refused; a repeated current release is an idempotent success.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.SlotId.ShouldBe(a.SlotId);
        b.Generation.ShouldBe(a.Generation + 1);
        Plant(b.Path, "b-work.log", "lessee");
        var before = Tree(b.Path);
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => Release(pool, a, TaskA));
        refusal.Message.ShouldContain(WorkspaceSlotCodes.GenerationMismatch);
        Tree(b.Path).ShouldBe(before);
        pool.Ledger().Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Leased);

        (await Release(pool, b, TaskB)).Outcome.ShouldBe("released");
        int calls;
        lock (scratch.Argv)
            calls = scratch.Argv.Count;
        var tree = Tree(b.Path);
        (await Release(pool, b, TaskB)).Outcome.ShouldBe("already_free");
        Tree(b.Path).ShouldBe(tree);
        lock (scratch.Argv)
            scratch.Argv.Skip(calls).ShouldNotContain(argv => argv.Length > 3 && argv[1] == "-c" && (argv[3] == "clean" || argv[3] == "checkout"));
    }

    [Test]
    public async Task C0824_LeasedSlotNeverResetByForeignRelease(CancellationToken ct)
    {
        // V-47. The current generation with another task's id is refused.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "a-work.log", "lessee");
        var before = Tree(a.Path);
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => Release(pool, a, TaskB));
        refusal.Message.ShouldContain(WorkspaceSlotCodes.TaskMismatch);
        Tree(a.Path).ShouldBe(before);
        pool.Ledger().Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Leased);
    }

    [Test]
    public async Task C0824_PublishResolvesSlotByLedger(CancellationToken ct)
    {
        // V-48. Publish from a slot is admitted for its lessee only.
        using var scratch = Create();
        var pool = scratch.Pool();
        var service = scratch.Service();
        service.SlotPool = pool;
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            service.PublishAsync(new PhoneHomeWorkspacePublishRequest(b.Path, BranchA, scratch.Base, null, false), ct));
        var accepted = await service.PublishAsync(new PhoneHomeWorkspacePublishRequest(b.Path, BranchB, scratch.Base, null, false), ct);
        accepted.Tip.ShouldBe(scratch.ShaB);
        accepted.Refusal.ShouldBeNull();
    }

    [Test]
    public async Task C0824_LeaseThroughDispatcherFrame(CancellationToken ct)
    {
        // V-49. One WorkspaceMirror frame with the slot fields through the real dispatcher decode.
        using var scratch = Create();
        var service = scratch.Service();
        scratch.Pool(service: service);
        var storeId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var storePath = scratch.Root + "/store-id";
        File.WriteAllText(storePath, storeId.ToString("D"));
        var dispatcher = new PhoneHomeCommandDispatcher(new C0824StoreRuntime(storeId), new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "runner-a",
            AllowedCwd = scratch.Work,
            RunnerRepository = scratch.Clone.Replace('\\', '/'),
            Capacity = 2,
            CapacityStatePath = scratch.Root.Replace('\\', '/') + "/capacity",
            StoreIdPath = storePath,
            WorkspaceSlots = Settings(),
        });
        dispatcher.UseWorkspace(service);
        var request = new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
            Binding: new PhoneHomeWorkspaceMirrorBinding(TaskA, 1, Guid.NewGuid(), "runner-a", storeId.ToString("D")),
            Slot: true, Cold: false);
        var reply = await dispatcher.DispatchAsync(new PhoneHomeFrame(
            PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
            JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json)), ct);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        var body = reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!;
        body.SlotId.ShouldBe("ws-01");
        body.Generation.ShouldBe(1);
        body.Path.ShouldStartWith(scratch.Worktrees + "/ws-");
        PhoneHomeWorkspaceMirrorContract.ValidateResponse(reply.Payload!.Value.GetRawText()).IsValid.ShouldBeTrue();
    }

    [Test]
    public async Task C0824_LeaseWaitsForTheDispatcherMutationLock(CancellationToken ct)
    {
        // CARD-0824 S1 mutation survivor PC-74 (G-74). A slot lease is a workspace mutation: while a non-slot mirror
        // holds the dispatcher's MutateAsync lock, the slot mirror does not enter the pool (no Leasing slot is written)
        // and its reply arrives only after the lock is released. Input no longer owns this lock (CARD-1892).
        using var scratch = Create();
        var service = scratch.Service();
        var pool = scratch.Pool(service: service);
        var storeId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var mutationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mutationGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.WorkspaceAdmissionForTest = async () =>
        {
            mutationStarted.TrySetResult();
            await mutationGate.Task.WaitAsync(ct);
        };
        var dispatcher = SlotDispatcher(scratch, service, new C0824StoreRuntime(storeId), storeId);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.PhaseCut = phase => { if (phase == "enter") entered.TrySetResult(); };
        var mutation = dispatcher.DispatchAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
            JsonSerializer.SerializeToElement(new PhoneHomeWorkspaceMirrorRequest(BranchB, scratch.ShaB, "task-bbbbbbbb"), PhoneHomeFraming.Json)), ct);
        Task<PhoneHomeFrame>? mirror = null;
        try
        {
            await mutationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var request = new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa",
                Binding: new PhoneHomeWorkspaceMirrorBinding(TaskA, 1, Guid.NewGuid(), "runner-a", storeId.ToString("D")),
                Slot: true, Cold: false);
            mirror = dispatcher.DispatchAsync(new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.WorkspaceMirror,
                JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json)), ct);
            // Unlocked, the pool is entered within milliseconds (empty ledger); 2 s is the observation window.
            await Task.WhenAny(entered.Task, mirror, Task.Delay(TimeSpan.FromSeconds(2), ct));
            entered.Task.IsCompleted.ShouldBeFalse("the lease entered the pool while the mutation lock was held");
            mirror.IsCompleted.ShouldBeFalse("the lease replied while the mutation lock was held");
            pool.Ledger().Slots.ShouldBeEmpty("no slot is Leasing before the lock is released");
            mutation.IsCompleted.ShouldBeFalse();

            mutationGate.SetResult();
            (await mutation.WaitAsync(TimeSpan.FromSeconds(5), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            var reply = await mirror.WaitAsync(TimeSpan.FromSeconds(8), ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            reply.Payload!.Value.Deserialize<PhoneHomeWorkspaceMirrorResponse>(PhoneHomeFraming.Json)!.SlotId.ShouldBe("ws-01");
            pool.Ledger().Slot("ws-01")!.State.ShouldBe(WorkspaceSlotStates.Leased);
        }
        finally
        {
            mutationGate.TrySetResult();
            await mutation.WaitAsync(TimeSpan.FromSeconds(5));
            if (mirror is not null)
                await mirror.WaitAsync(TimeSpan.FromSeconds(8));
        }
    }

    private static PhoneHomeCommandDispatcher SlotDispatcher(C0824SlotScratch scratch, RunnerWorkspaceService service,
        IPhoneHomeRuntimeSurface runtime, Guid storeId)
    {
        var storePath = scratch.Root + "/store-id";
        File.WriteAllText(storePath, storeId.ToString("D"));
        var dispatcher = new PhoneHomeCommandDispatcher(runtime, new PhoneHomeSettings
        {
            Enabled = true,
            RunnerId = "runner-a",
            AllowedCwd = scratch.Work,
            RunnerRepository = scratch.Clone.Replace('\\', '/'),
            Capacity = 2,
            CapacityStatePath = scratch.Root.Replace('\\', '/') + "/capacity",
            StoreIdPath = storePath,
            WorkspaceSlots = Settings(),
        });
        dispatcher.UseWorkspace(service);
        return dispatcher;
    }

    [Test]
    public async Task C0824_RestartKeepsLeasedSlotForTheServersRelease(CancellationToken ct)
    {
        // D-3 (review 3a354688) recovery action. A plain restart (RecoverAsync(null)) cannot tell a terminal task
        // from a queued one, so it KEEPS the lease, untouched; the server's later release (reconciler or drain
        // re-arm) settles it on this same runner after the restart.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "src/P/bin/Debug/a.dll", "native");
        var before = Tree(a.Path);

        var restarted = scratch.Pool();
        await restarted.StartAsync(ct);
        var kept = restarted.Ledger().Slot(a.SlotId).ShouldNotBeNull();
        kept.State.ShouldBe(WorkspaceSlotStates.Leased);
        kept.TaskId.ShouldBe(TaskA);
        kept.LeaseGeneration.ShouldBe(a.Generation);
        Tree(a.Path).ShouldBe(before);

        (await Release(restarted, a, TaskA)).Outcome.ShouldBe("released");
        restarted.Ledger().Slot(a.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
    }
}

internal sealed class C0824StoreRuntime(Guid storeId) : IPhoneHomeRuntimeSurface
{
    public Guid RunnerStoreId { get; } = storeId;
    public int OwnedSessionCount => 0;
    public RunnerCapabilitiesDto Capabilities() => new("InboxConhost", "inbox", "test", false);
    public string Health() => "Healthy";
    public IReadOnlyList<RunnerSessionDto> List() => [];
    public Task<RunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct) => throw new NotSupportedException();
    public RunnerBufferDto GetBuffer(Guid sessionId) => throw new NotSupportedException();
    public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public RunnerTranscriptDto GetTranscript(Guid sessionId) => throw new NotSupportedException();
    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) => throw new NotSupportedException();
    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
    public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) => throw new NotSupportedException();
}
