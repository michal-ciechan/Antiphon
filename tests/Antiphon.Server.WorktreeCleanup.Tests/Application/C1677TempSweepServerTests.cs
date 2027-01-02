using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Rig = Antiphon.Tests.Application.RemoteWorkspacePreparerFixture.Rig;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-1677 S2 CP-9. The server half of the /tmp sweep against the scripted phone-home peer (shared Postgres,
/// isolated schema): <c>TempSweep:Enabled=false</c> sends nothing, an enabled sweep defaults to DryRun and its
/// reply becomes Lane RunnerTemp rows, and <c>claude-scratch</c> is sent off by default (V-51, V-51b, V-51c).
/// The settings start from the shipped type defaults; only the retention runner list is set. Review 12ba9a25 D-2(c):
/// a runner without tempSweepV1 gets no sweep, Execute is sent only outside the preview route, and
/// <c>RunnerWorktreeRetention:Enabled=false</c> sends nothing.
/// </summary>
[Category("Integration")]
[Timeout(45_000)]
public sealed class C1677TempSweepServerTests
{
    private sealed class World : IAsyncDisposable
    {
        public Rig Rig { get; private init; } = null!;
        public RunnerWorktreeRetentionSettings Settings { get; private init; } = null!;
        public PhoneHomeTempSweepResponse Reply { get; set; } = new(TempSweepModes.DryRun, [], []);

        public static async Task<World> StartAsync(bool tempSweepV1 = true, bool evidenceRetentionV1 = false,
            RunnerWorktreeRetentionSettings? bound = null)
        {
            var settings = bound ?? new RunnerWorktreeRetentionSettings();
            settings.PauseBetweenSeconds = 0;
            var features = new List<string> { RunnerCapabilityFeatures.WorkspaceRetentionV1 };
            if (tempSweepV1)
            {
                features.Add(RunnerCapabilityFeatures.TempSweepV1);
                features.Add(RunnerCapabilityFeatures.TempSweepAuthorityV1);
            }
            if (evidenceRetentionV1)
                features.Add(RunnerCapabilityFeatures.EvidenceRetentionV1);
            var rig = await Rig.StartAsync(
                capabilities: new("InboxConhost", "inbox", "test", false,
                    Features: features,
                    VerificationCustodyBackend: null),
                configure: services =>
                {
                    services.AddSingleton<IOptionsMonitor<RunnerWorktreeRetentionSettings>>(new Monitor(settings));
                    services.AddSingleton<RunnerWorktreeRetentionTicks>();
                    services.AddScoped<Antiphon.Server.Application.Interfaces.IRunnerWorktreeRetentionStore, Antiphon.Server.Infrastructure.Data.RunnerWorktreeRetentionStore>();
                    services.AddScoped<RunnerWorktreeRetentionService>();
                });
            settings.Runners = [rig.RunnerId];
            var world = new World { Rig = rig, Settings = settings };
            rig.Peer.Reply = world.Answer;
            return world;
        }

        private PhoneHomeFrame? Answer(PhoneHomeFrame frame)
        {
            if (frame.Kind != PhoneHomeFrameKind.Request)
                return null;
            return frame.Operation switch
            {
                PhoneHomeOperation.WorkspaceRetentionInventory => Result(frame, new PhoneHomeWorkspaceRetentionInventoryResponse([], true)),
                PhoneHomeOperation.TempSweep => Result(frame, Reply),
                _ => null,
            };
        }

        public static PhoneHomeFrame Result(PhoneHomeFrame request, object payload) =>
            new(PhoneHomeFrameKind.Result, request.Epoch, request.RequestId, request.Operation,
                JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

        public async Task TickAsync(string? previewRunner = null, CancellationToken ct = default)
        {
            (await RawTickAsync(previewRunner, ct)).ShouldHaveSingleItem().RunnerId.ShouldBe(Rig.RunnerId);
        }

        public async Task<IReadOnlyList<RunnerWorktreeRetentionService.TickResult>> RawTickAsync(
            string? previewRunner = null, CancellationToken ct = default)
        {
            using var scope = Rig.Provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>().RunTickAsync(ct, previewRunner);
        }

        public int Requests() => Rig.Peer.Incoming.ToArray().Count(f => f.Kind == PhoneHomeFrameKind.Request);

        public List<PhoneHomeTempSweepRequest> Sweeps() =>
            Rig.Peer.Incoming.ToArray()
                .Where(f => f.Kind == PhoneHomeFrameKind.Request && f.Operation == PhoneHomeOperation.TempSweep)
                .Select(f => f.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!)
                .ToList();

        public int Inventories() =>
            Rig.Peer.Incoming.ToArray().Count(f => f.Kind == PhoneHomeFrameKind.Request
                && f.Operation == PhoneHomeOperation.WorkspaceRetentionInventory);

        public async Task<List<WorktreeResidueRunCandidate>> TempRowsAsync()
        {
            await using var db = Rig.NewDb();
            return await db.WorktreeResidueRunCandidates.AsNoTracking()
                .Where(r => r.Lane == RunnerWorktreeRetentionService.LaneTemp)
                .OrderBy(r => r.Path).ToListAsync();
        }

        public ValueTask DisposeAsync() => Rig.DisposeAsync();
    }

    private sealed class Monitor(RunnerWorktreeRetentionSettings value) : IOptionsMonitor<RunnerWorktreeRetentionSettings>
    {
        public RunnerWorktreeRetentionSettings CurrentValue => value;
        public RunnerWorktreeRetentionSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<RunnerWorktreeRetentionSettings, string?> listener) => null;
    }

    [Test]
    public async Task C2126_only_terminal_owners_enter_the_census_and_reopened_owners_lose_authority()
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        var expired = world.Rig.Now.AddDays(-2);
        var owner = await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = expired;
        });
        await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Blocked;
            task.CompletedAt = expired;
        });

        await world.TickAsync();
        world.Sweeps().ShouldHaveSingleItem().Evidence.ShouldNotBeNull().Owners.ShouldBe([owner]);

        using var scope = world.Rig.Provider.CreateScope();
        var retention = scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
        (await retention.GetEvidenceOwnerAsync(world.Rig.RunnerId, owner, default)).Terminal.ShouldBeTrue();
        await using var db = world.Rig.NewDb();
        await db.AgentTasks.Where(task => task.Id == owner)
            .ExecuteUpdateAsync(update => update.SetProperty(task => task.Status, AgentTaskStatus.Working));
        (await retention.GetEvidenceOwnerAsync(world.Rig.RunnerId, owner, default)).Terminal.ShouldBeFalse();
    }

    [Test]
    public async Task Disabled_sweep_sends_nothing()
    {
        // V-51 (G-111). The retention tick itself runs (the inventory is read), but no TempSweep frame is sent.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled.ShouldBeFalse("the type default is off");
        await w.TickAsync();
        w.Inventories().ShouldBe(1, "control: the tick reached the runner");
        w.Sweeps().ShouldBeEmpty();
        (await w.TempRowsAsync()).ShouldBeEmpty();
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 tests scheduled dry-run and explicit execute using private Linux runner paths")]
    public async Task Shipped_temp_sweep_previews_then_explicit_execute_removes_only_eligible_files(CancellationToken ct)
    {
        var path = Path.Combine(C1514Support.RepoRoot(), "server", "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();
        using var configurationLifetime = (IDisposable)configuration;
        using var options = new ServiceCollection().AddOptions<RunnerWorktreeRetentionSettings>()
            .Bind(configuration.GetSection(RunnerWorktreeRetentionSettings.SectionName))
            .Services.BuildServiceProvider();
        var bound = options.GetRequiredService<IOptions<RunnerWorktreeRetentionSettings>>().Value;
        await using var world = await World.StartAsync(evidenceRetentionV1: true, bound: bound);
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var aged = Path.Combine(root, "c487-reg-" + new string('a', 32) + ".txt");
            var fresh = Path.Combine(root, "c487-reg-" + new string('b', 32) + ".txt");
            var unknown = Path.Combine(root, "unregistered.txt");
            foreach (var file in new[] { aged, fresh, unknown })
                await File.WriteAllTextAsync(file, "fixture", ct);
            File.SetLastWriteTimeUtc(aged, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unknown, DateTime.UtcNow.AddDays(-2));
            var runner = new RunnerTempSweep(root, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"));

            await world.TickAsync();
            var preview = await runner.SweepAsync(world.Sweeps().ShouldHaveSingleItem(), ct);
            preview.Mode.ShouldBe(TempSweepModes.DryRun);
            preview.Candidates.Single(candidate => candidate.Name == Path.GetFileName(aged)).Verdict
                .ShouldBe(TempSweepCodes.WouldRemove);
            preview.Candidates.ShouldNotContain(candidate => candidate.Verdict == TempSweepCodes.Removed);
            File.Exists(aged).ShouldBeTrue();

            bound.TempSweep.Execute = true;
            await world.TickAsync();
            var executed = await runner.SweepAsync(world.Sweeps()[1], ct);
            executed.Candidates.Where(candidate => candidate.Verdict == TempSweepCodes.Removed)
                .Select(candidate => candidate.Name).ShouldBe([Path.GetFileName(aged)]);
            File.Exists(aged).ShouldBeFalse();
            File.Exists(fresh).ShouldBeTrue();
            File.Exists(unknown).ShouldBeTrue();
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private sealed class EmptyHolderScan(Action? onScan = null) : IWorkspaceHolderScan
    {
        public HolderScan Scan(string path)
        {
            onScan?.Invoke();
            return new(true, []);
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-2126 drives Linux fixture retention against a real HTTP owner probe")]
    public async Task Owner_http_outage_stops_the_whole_batch_after_the_first_disposition(CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        world.Settings.TempSweep.Execute = true;
        async Task<Guid> OwnerAsync() => await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = world.Rig.Now.AddDays(-10);
            task.RunnerId = world.Rig.RunnerId;
        });
        var owners = new[] { await OwnerAsync(), await OwnerAsync() }.Order().ToArray();
        var calls = 0;
        await using var server = await PhoneHomeTestHost.StartAsync(mapEndpoints: app =>
        {
            app.MapGet("/api/agent-tasks/retention-owner/{id}", async (string id, string runnerId, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                    return Results.StatusCode(503);
                var owner = owners.Single(task => task.ToString("N")[..8] == id);
                using var scope = world.Rig.Provider.CreateScope();
                var retention = scope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
                return Results.Ok(await retention.GetEvidenceOwnerAsync(runnerId, owner, token));
            });
        });
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            foreach (var owner in owners)
            {
                var path = Directory.CreateDirectory(Path.Combine(root, "review-evidence", "task-" + owner.ToString("N")[..8])).FullName;
                var receipt = Path.Combine(path, "receipt.log");
                await File.WriteAllTextAsync(receipt, "receipt", ct);
                File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow.AddDays(-10));
            }
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var ordinary = Path.Combine(temp, "c487-reg-" + new string('c', 32) + ".txt");
            await File.WriteAllTextAsync(ordinary, "keep after outage", ct);
            File.SetLastWriteTimeUtc(ordinary, DateTime.UtcNow.AddDays(-10));
            var probe = new RunnerEvidenceOwnerProbe(server.Http, new PhoneHomeSettings
            {
                RunnerId = world.Rig.RunnerId,
                ServerOrigin = server.Http.BaseAddress!.AbsoluteUri,
            });
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"))
            {
                OwnerIsTerminal = probe.IsTerminalAsync,
            };

            await world.TickAsync();
            var result = await runner.SweepAsync(world.Sweeps().ShouldHaveSingleItem(), ct);

            calls.ShouldBe(2);
            result.Candidates.Count(row => row.Verdict == TempSweepCodes.Removed).ShouldBe(1);
            Directory.EnumerateDirectories(Path.Combine(root, "review-evidence")).ShouldHaveSingleItem();
            File.ReadAllText(ordinary).ShouldBe("keep after outage");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    [Arguments("outage")]
    [Arguments("reopen")]
    [Arguments("lost-response")]
    [Arguments("lock-lost")]
    [Arguments("new-hold")]
    [NativeLinuxOnly("CARD-2126 exercises the configured HTTP authority and disposition routes with Linux fixtures")]
    public async Task Real_retention_transport_preserves_authority_and_reconciles_dispositions(string scenario, CancellationToken ct)
    {
        await using var world = await World.StartAsync(evidenceRetentionV1: true);
        world.Settings.TempSweep.Enabled = true;
        world.Settings.TempSweep.EvidenceEnabled = true;
        world.Settings.TempSweep.Execute = true;
        async Task<Guid> SeedOwnerAsync() => await world.Rig.SeedAsync(task =>
        {
            task.Status = AgentTaskStatus.Succeeded;
            task.CompletedAt = world.Rig.Now.AddDays(-10);
        });
        var owner = await SeedOwnerAsync();
        var owners = scenario == "outage" ? new[] { owner, await SeedOwnerAsync() } : [owner];
        var ticks = world.Rig.Provider.GetRequiredService<RunnerWorktreeRetentionTicks>();
        var checks = 0;
        await using var tickScope = world.Rig.Provider.CreateAsyncScope();
        var tickService = tickScope.ServiceProvider.GetRequiredService<RunnerWorktreeRetentionService>();
        string? heldPath = null;
        await using var server = await PhoneHomeTestHost.StartAsync(connectionString: world.Rig.Schema.ConnectionString,
            configureServices: services =>
            {
                services.AddSingleton<ISessionRunnerDirectory>(world.Rig.Host.Directory);
                services.AddSingleton(ticks);
                services.AddSingleton<IOptionsMonitor<RunnerWorktreeRetentionSettings>>(new Monitor(world.Settings));
                services.AddScoped<Antiphon.Server.Application.Interfaces.IRunnerWorktreeRetentionStore, Antiphon.Server.Infrastructure.Data.RunnerWorktreeRetentionStore>();
                services.AddScoped<RunnerWorktreeRetentionService>();
            },
            mapEndpoints: app => app.Use(async (context, next) =>
            {
                if (context.Request.Path.Value?.EndsWith("/temp-sweep-authority", StringComparison.Ordinal) == true)
                {
                    var check = Interlocked.Increment(ref checks);
                    if (check == 4 && scenario == "outage")
                    {
                        context.Response.StatusCode = 503;
                        return;
                    }
                    if (check == 2 && scenario == "lock-lost")
                    {
                        var db = tickScope.ServiceProvider.GetRequiredService<AppDbContext>();
                        await using var command = db.Database.GetDbConnection().CreateCommand();
                        command.CommandText = "SELECT pg_advisory_unlock_all()";
                        await command.ExecuteNonQueryAsync(ct);
                    }
                    if (check == 2 && scenario == "new-hold")
                        world.Settings.TempSweep.ExemptPaths.Add(heldPath!);
                }
                await next(context);
            }));
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var evidence = Path.Combine(root, "review-evidence");
            var ownerPath = Path.Combine(evidence, "task-" + owner.ToString("N")[..8]);
            heldPath = ownerPath;
            foreach (var id in owners)
            {
                var directory = Directory.CreateDirectory(Path.Combine(evidence, "task-" + id.ToString("N")[..8])).FullName;
                var receipt = Path.Combine(directory, "receipt.log");
                await File.WriteAllTextAsync(receipt, "fixture", ct);
                File.SetLastWriteTimeUtc(receipt, DateTime.UtcNow.AddDays(-10));
            }
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var ordinary = Path.Combine(temp, "c487-reg-" + new string('d', 32) + ".txt");
            if (scenario == "outage")
            {
                await File.WriteAllTextAsync(ordinary, "ordinary", ct);
                File.SetLastWriteTimeUtc(ordinary, DateTime.UtcNow.AddDays(-10));
            }
            var secret = Path.Combine(root, "fixture-secret");
            await File.WriteAllTextAsync(secret, server.Secret, ct);
            var probe = new RunnerEvidenceOwnerProbe(server.Http, new PhoneHomeSettings
            {
                RunnerId = world.Rig.RunnerId,
                ServerOrigin = server.Http.BaseAddress!.AbsoluteUri,
                SecretPath = secret,
            });
            var journalPath = Path.Combine(root, "dispositions");
            PhoneHomeTempSweepRequest? request = null;
            PhoneHomeTempSweepResponse? response = null;
            var scans = 0;
            void ReopenAfterRead()
            {
                if (scenario != "reopen" || ++scans != 2)
                    return;
                var authority = request!.Execution!;
                probe.CheckExecutionAsync(new(authority.RunId, request.RequestId, owner, authority.OwnerGenerations[owner]), ct)
                    .GetAwaiter().GetResult().OwnerCurrent.ShouldBeTrue();
                using var db = world.Rig.NewDb();
                db.AgentTasks.Where(task => task.Id == owner).ExecuteUpdate(update => update
                    .SetProperty(task => task.Status, AgentTaskStatus.Working)
                    .SetProperty(task => task.ConcurrencyToken, Guid.NewGuid()));
            }
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(ReopenAfterRead),
                TempSweepNative.LstatUid, TempSweepNative.EffectiveUid(), TimeProvider.System,
                new TempSweepLimits(), _ => false, Path.Combine(root, "retiring"))
            {
                CheckExecutionAsync = probe.CheckExecutionAsync,
                Dispositions = new RunnerTempSweepDispositionJournal(journalPath, probe.ReconcileAsync),
            };
            world.Rig.Peer.ReplyAsync = async frame =>
            {
                if (frame.Operation != PhoneHomeOperation.TempSweep)
                    return null;
                request = frame.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!;
                response = await runner.SweepAsync(request, ct);
                return scenario == "lost-response" && request.Mode == TempSweepModes.Execute
                    ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                        ErrorCode: "fixture_reply_lost", StatusCode: 503)
                    : World.Result(frame, response);
            };

            (await tickService.RunTickAsync(ct)).ShouldHaveSingleItem().RunnerId.ShouldBe(world.Rig.RunnerId);
            response.ShouldNotBeNull();
            if (scenario == "outage")
            {
                response.Reason.ShouldBe("retention_authority_unavailable");
                response.Removed.ShouldBe(1);
                Directory.EnumerateDirectories(evidence).ShouldHaveSingleItem();
                File.ReadAllText(ordinary).ShouldBe("ordinary");
                return;
            }

            if (scenario is "lock-lost" or "new-hold")
            {
                checks.ShouldBeGreaterThanOrEqualTo(2);
                File.Exists(Path.Combine(ownerPath, "receipt.log")).ShouldBeTrue("final authority must refuse unlink");
                File.ReadAllText(Path.Combine(ownerPath, "receipt.log")).ShouldBe("fixture");
                response.Removed.ShouldBe(0);
                return;
            }
            if (scenario == "reopen")
            {
                scans.ShouldBe(2);
                response.Candidates.Single().Reason.ShouldBe("owner_not_terminal");
                File.ReadAllText(Path.Combine(ownerPath, "receipt.log")).ShouldBe("fixture");
                return;
            }

            Directory.Exists(ownerPath).ShouldBeFalse();
            Directory.EnumerateFiles(journalPath, "*.json").ShouldHaveSingleItem();
            (await world.TempRowsAsync()).ShouldContain(row => row.ReasonCode == "unknown");
            world.Settings.TempSweep.Execute = false;
            await world.TickAsync(ct: ct);
            var reconciled = (await world.TempRowsAsync()).Single(row => row.Path == ownerPath);
            reconciled.Outcome.ShouldBe("Removed");
            reconciled.TargetId.ShouldNotBeNull();
            reconciled.EndpointIdentity.ShouldNotBeNull();
            Directory.EnumerateFiles(journalPath, "*.json").ShouldBeEmpty();
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public async Task C2269_scratch_rows_keep_the_sweep_identity(CancellationToken ct)
    {
        await using var world = await World.StartAsync();
        world.Settings.TempSweep.Enabled = true;
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            const string master = "antiphon-1f38be41-master", stage = "antiphon-36404b5a-s1-MMedzmA0";
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            foreach (var name in new[] { master, stage, "antiphon-ffffffff-master" })
            {
                var tree = Directory.CreateDirectory(Path.Combine(temp, name));
                await File.WriteAllBytesAsync(Path.Combine(tree.FullName, "payload"), new byte[7], ct);
            }
            var runner = new RunnerTempSweep(temp, RunnerTempSweep.RegisteredFamilies, new EmptyHolderScan(),
                _ => 1654, 1654, TimeProvider.System,
                new TempSweepLimits { MaxReportedKept = 2, UnregisteredWalkEntries = 3 }, _ => false);
            world.Rig.Peer.ReplyAsync = async frame =>
            {
                if (frame.Operation != PhoneHomeOperation.TempSweep) return null;
                var request = frame.Payload!.Value.Deserialize<PhoneHomeTempSweepRequest>(PhoneHomeFraming.Json)!;
                request.Mode.ShouldBe(TempSweepModes.DryRun);
                return World.Result(frame, await runner.SweepAsync(request, ct));
            };
            await world.TickAsync(ct: ct);
            var sweep = world.Sweeps().ShouldHaveSingleItem();
            var rows = await world.TempRowsAsync();
            var path = temp.Replace('\\', '/');
            rows.Select(r => (r.Path, r.Outcome, r.ReasonCode, r.Branch)).ShouldBe(
            [
                (path, "Deferred", "temp_report_truncated", null),
                (path + "/" + master, "Held", "unregistered_task_scratch", "temp:task-scratch;bytes=7"),
                (path + "/" + stage, "Held", "scratch_measurement_incomplete", "temp:task-scratch;bytes=0"),
            ]);
            rows.ShouldAllBe(r => r.RunnerId == world.Rig.RunnerId && r.DirectoryRemoved == null);
            rows.Select(r => r.RunId).Distinct().ShouldHaveSingleItem();
            rows.ShouldAllBe(r => r.OperationId == sweep.RequestId);
        }
        finally { OwnedTempRoot.Release(root); }
    }

    [Test]
    public async Task Enabled_sweep_defaults_to_dry_run_and_records_rows()
    {
        // V-51b (G-112). Execute stays at its default (false), so the frame is DryRun; the reply becomes rows.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        w.Reply = new PhoneHomeTempSweepResponse(TempSweepModes.DryRun,
            [
                new TempSweepCandidate("c487-probe-" + new string('a', 32), "c487-probe", TempSweepCodes.WouldRemove, Bytes: 4096),
                new TempSweepCandidate("c1514-" + new string('b', 32), "c1514", TempSweepCodes.Kept, TempSweepCodes.TooYoung, Bytes: 10),
            ],
            [new TempSweepUnregistered("g104-<hex>", 3, 300, true)],
            Root: "/tmp");
        await w.TickAsync();
        var sweep = w.Sweeps().ShouldHaveSingleItem();
        sweep.Mode.ShouldBe(TempSweepModes.DryRun);
        sweep.MinAgeHours.ShouldBe(24);
        sweep.MaxEntries.ShouldBe(200);
        sweep.MaxBytes.ShouldBe(21_474_836_480);
        var rows = await w.TempRowsAsync();
        rows.Select(r => (r.Path, r.Outcome, r.ReasonCode, r.Branch)).ShouldBe(
        [
            ("/tmp/c1514-" + new string('b', 32), "Held", TempSweepCodes.TooYoung, "temp:c1514;bytes=10"),
            ("/tmp/c487-probe-" + new string('a', 32), "Preview", TempSweepCodes.WouldRemove, "temp:c487-probe;bytes=4096"),
            ("/tmp/g104-<hex>", "Held", "unregistered", "temp:unregistered;count=3;bytes=300"),
        ]);
        rows.ShouldAllBe(r => r.RunnerId == w.Rig.RunnerId && r.OperationId == sweep.RequestId && r.DirectoryRemoved == null);
    }

    [Test]
    public async Task C2941_a_kept_entry_is_written_again_only_when_its_reason_changed()
    {
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        var entry = "c1514-" + new string('b', 32);
        PhoneHomeTempSweepResponse Kept(string reason) => new(TempSweepModes.DryRun,
            [new TempSweepCandidate(entry, "c1514", TempSweepCodes.Kept, reason, Bytes: 10)],
            [new TempSweepUnregistered("g104-<hex>", 3, 300, true)], Root: "/tmp");
        async Task<string[]> CodesAsync() =>
            (await w.TempRowsAsync()).Select(r => r.ReasonCode).Order(StringComparer.Ordinal).ToArray();

        w.Reply = Kept(TempSweepCodes.TooYoung);
        await w.TickAsync();
        await w.TickAsync();
        (await CodesAsync()).ShouldBe([TempSweepCodes.TooYoung, "unregistered"], "the second tick kept the same two entries");

        w.Reply = Kept("live_owner");
        await w.TickAsync();
        (await CodesAsync()).ShouldBe(["live_owner", TempSweepCodes.TooYoung, "unregistered"]);

        await w.TickAsync(w.Rig.RunnerId);
        (await w.TempRowsAsync()).Count.ShouldBe(5, "the preview shows every row");
        await using var db = w.Rig.NewDb();
        (await db.WorktreeResidueRuns.AsNoTracking().OrderBy(r => r.StartedAt).Select(r => r.Held).ToListAsync())
            .Distinct().ShouldHaveSingleItem("the counters count every kept entry");
    }

    [Test]
    public async Task Dry_run_names_each_family_with_count_and_bytes()
    {
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        w.Reply = JsonSerializer.Deserialize<PhoneHomeTempSweepResponse>("""
            {"mode":"DryRun","root":"/tmp","complete":false,"truncated":true,
             "candidates":[{"name":"clr-debug-pipe-9-1-in","family":"dotnet-ipc","verdict":"would_remove"}],
             "unregistered":[],"families":[
              {"family":"dotnet-ipc","foundCount":200,"foundBytes":0,"wouldRemoveNowCount":1,"wouldRemoveNowBytes":0},
              {"family":"session-ansi","foundCount":2,"foundBytes":8,"wouldRemoveNowCount":0,"wouldRemoveNowBytes":0}]}
            """, PhoneHomeFraming.Json)!;
        await w.TickAsync();
        var rows = await w.TempRowsAsync();
        // The summaries and both report markers share /tmp.
        rows.Select(r => (r.Path, r.Outcome, r.ReasonCode, r.Branch))
            .OrderBy(r => r.Path, StringComparer.Ordinal)
            .ThenBy(r => r.Branch, StringComparer.Ordinal)
            .ThenBy(r => r.ReasonCode, StringComparer.Ordinal)
            .ShouldBe(
            [
                ("/tmp", "Deferred", "temp_report_truncated", null),
                ("/tmp", "Deferred", "temp_scan_incomplete", null),
                ("/tmp", "Held", "family_summary", "temp:dotnet-ipc;foundCount=200;foundBytes=0;wouldRemoveNowCount=1;wouldRemoveNowBytes=0"),
                ("/tmp", "Held", "family_summary", "temp:session-ansi;foundCount=2;foundBytes=8;wouldRemoveNowCount=0;wouldRemoveNowBytes=0"),
                ("/tmp/clr-debug-pipe-9-1-in", "Preview", TempSweepCodes.WouldRemove, "temp:dotnet-ipc;bytes=0"),
            ]);
    }

    [Test]
    public async Task Configured_ansi_root_is_preserved_in_the_residue_row()
    {
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        // Use the wire payload so the witness also fails against the pre-CARD-1896
        // contract, which ignored the candidate's root and attributed it to /tmp.
        w.Reply = JsonSerializer.Deserialize<PhoneHomeTempSweepResponse>("""
            {"mode":"DryRun","root":"/tmp","candidates":[
              {"name":"0123456789abcdef0123456789abcdef.ansi.log","family":"session-ansi",
               "verdict":"would_remove","bytes":4,"root":"/fixture/session-logs"}],"unregistered":[]}
            """, PhoneHomeFraming.Json)!;
        await w.TickAsync();
        var row = (await w.TempRowsAsync()).ShouldHaveSingleItem();
        row.Path.ShouldBe("/fixture/session-logs/0123456789abcdef0123456789abcdef.ansi.log");
        row.Branch.ShouldBe("temp:session-ansi;bytes=4");
        row.Outcome.ShouldBe("Preview");
    }

    [Test]
    public async Task Claude_scratch_is_sent_off_by_default()
    {
        // V-51c (G-113).
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        await w.TickAsync();
        var families = w.Sweeps().ShouldHaveSingleItem().Families.ShouldNotBeNull();
        families[RunnerTempSweepSettings.ClaudeScratch].ShouldBeFalse();
    }

    [Test]
    public async Task Runner_without_the_capability_gets_no_sweep()
    {
        // Review 12ba9a25 D-2(c). A runner that does not advertise tempSweepV1 is sent no TempSweep, even with the sweep
        // enabled and executing; the tick records it runner_not_eligible.
        await using var w = await World.StartAsync(tempSweepV1: false);
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        await w.TickAsync();
        w.Inventories().ShouldBe(1, "control: the tick reached the runner");
        w.Sweeps().ShouldBeEmpty();
        var row = (await w.TempRowsAsync()).ShouldHaveSingleItem();
        (row.Outcome, row.ReasonCode).ShouldBe(("Held", "runner_not_eligible"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Execute_is_sent_only_outside_the_preview_route(bool preview)
    {
        // Review 12ba9a25 D-2(c). With TempSweep:Execute=true a scheduled tick sends Execute; the preview route for the
        // same runner sends DryRun.
        await using var w = await World.StartAsync();
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        await w.TickAsync(preview ? w.Rig.RunnerId : null);
        w.Sweeps().ShouldHaveSingleItem().Mode.ShouldBe(preview ? TempSweepModes.DryRun : TempSweepModes.Execute);
    }

    [Test]
    public async Task Retention_disabled_sends_no_sweep()
    {
        // Review 12ba9a25 D-2(c). RunnerWorktreeRetention:Enabled=false stops the whole tick, the temp sweep included,
        // even with TempSweep enabled and executing: no runner is contacted and no row is written.
        await using var w = await World.StartAsync();
        w.Settings.Enabled = false;
        w.Settings.TempSweep.Enabled = true;
        w.Settings.TempSweep.Execute = true;
        var before = w.Requests();
        (await w.RawTickAsync()).ShouldBeEmpty();
        w.Requests().ShouldBe(before, "no request of any kind reached the runner");
        w.Sweeps().ShouldBeEmpty();
        (await w.TempRowsAsync()).ShouldBeEmpty();
    }
}
