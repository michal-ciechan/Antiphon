using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration"), Timeout(30_000)]
public sealed class C2440WorkspacePoolVisibilityTests
{
    private const string Kind = "WorkspaceSlotPoolDegraded";
    private const string Field = "workspaceSlotPool";
    private static JsonElement Wire(object value) => JsonSerializer.SerializeToElement(value, PhoneHomeFraming.Json);
    private sealed record LegacyHeartbeat(int Capacity);

    private static void Check(JsonElement row, (int Open, int Max, bool Degraded)? expected)
    {
        var present = row.TryGetProperty(Field, out var sample);
        if (expected is not { } pool)
        {
            present.ShouldBeFalse("unknown pool must be omitted");
            return;
        }

        present.ShouldBeTrue($"expected workspaceSlotPool for {pool.Open}/{pool.Max}");
        sample.EnumerateObject().Select(p => p.Name).Order()
            .ShouldBe(new[] { "degraded", "maxQuarantinedDirectories", "openQuarantines" });
        sample.GetProperty("openQuarantines").GetInt32().ShouldBe(pool.Open);
        sample.GetProperty("maxQuarantinedDirectories").GetInt32().ShouldBe(pool.Max);
        sample.GetProperty("degraded").GetBoolean().ShouldBe(pool.Degraded);
    }

    [Test]
    public async Task Heartbeat_reports_committed_directories(CancellationToken ct)
    {
        await using var fleet = new Fleet();
        var root = Directory.CreateTempSubdirectory("c2440-");
        try
        {
            var settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = "east", Capacity = 2, ServerOrigin = "http://127.0.0.1:1",
                AllowedCwd = root.FullName, RunnerRepository = Path.Combine(root.FullName, "repo"),
                StoreIdPath = Path.Combine(root.FullName, "store"), SecretPath = Path.Combine(root.FullName, "test"),
                CapacityStatePath = Path.Combine(root.FullName, "capacity"),
                WorkspaceSlots = new() { Enabled = true, MaxQuarantinedDirectories = 1, ScheduledExecute = false },
            };
            File.WriteAllText(settings.SecretPath, Guid.NewGuid().ToString("N"));
            await using var runtime = new SessionRunnerRuntime(
                Options.Create(new Antiphon.SessionRunner.SessionRunnerSettings { SessionLogPath = root.FullName }),
                NullLogger<SessionRunnerRuntime>.Instance, timeProvider: fleet.Clock);
            var now = fleet.Clock.GetUtcNow();
            var adapter = new PhoneHomeRuntimeAdapter(runtime, new("test", "c2440", now.UtcDateTime, now.UtcDateTime));
            using var http = new Registration();
            PhoneHomeConnectionService Start(PhoneHomeCommandDispatcher dispatcher) =>
                new(Options.Create(settings), new PhoneHomeAdoptionGate(), dispatcher, runtime, http, fleet.Clock,
                    NullLogger<PhoneHomeConnectionService>.Instance);

            async Task ProbeAsync((int, int, bool)? expected)
            {
                using var probe = Start(new(adapter, settings, time: fleet.Clock));
                await Should.ThrowAsync<HttpRequestException>(() => probe.RunConnectionAsync(ct));
                using var socket = new PhoneHomeTestWebSocket();
                await probe.SendHeartbeatAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), 1, ct);
                var payload = socket.Sent.Single().Payload!.Value;
                payload.Deserialize<LegacyHeartbeat>(PhoneHomeFraming.Json)!.Capacity.ShouldBe(2);
                Check(payload, expected);
            }

            using var store = new RunnerWorkspaceSlotLedger(Path.Combine(root.FullName, "workspace-slots"));
            var state = new WorkspaceSlotLedgerState
            {
                QuarantinedDirectories =
                [
                    new() { SlotId = "ws-01", DirId = "first", DirectoryGeneration = 1, Class = "filesystem", Reason = "cold-reset", Path = "private-path" },
                    new() { SlotId = "ws-01", DirId = "second", DirectoryGeneration = 2, Class = "custody", Reason = "lingering" },
                    new() { SlotId = "ws-02", DirId = "closed", DirectoryGeneration = 1, ClosedAt = now },
                ],
            };
            store.Write(state);
            settings.WorkspaceSlots.Enabled = false;
            await ProbeAsync(null);
            settings.WorkspaceSlots.Enabled = true;
            using (File.Open(store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                await ProbeAsync(null);

            var dispatcher = new PhoneHomeCommandDispatcher(adapter, settings, time: fleet.Clock);
            var workspace = new RunnerWorkspaceService(settings.RepositoryPolicy(), root.FullName,
                _ => throw new InvalidOperationException("Observation must never start Git"));
            dispatcher.UseWorkspace(workspace);
            using var service = Start(dispatcher);
            await Should.ThrowAsync<HttpRequestException>(() => service.RunConnectionAsync(ct));
            await using var link = await fleet.ConnectAsync(http.Request, ct);
            using var sender = new PhoneHomeTestWebSocket
            {
                AfterSend = (_, frame, _) => { link.Socket.Enqueue(frame); return Task.CompletedTask; },
            };
            var writer = new PhoneHomeConnectionWriter(sender, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
            Task SendAsync() => service.SendHeartbeatAsync(writer, link.Live.Epoch, ct);
            async Task ReceiptAsync((int, int, bool) expected)
            {
                await link.BarrierAsync(ct);
                var rows = await SessionRunnerCatalogue.ListAsync(fleet.Directory, null, new(), null, ct);
                Check(Wire(rows.Single(r => r.RunnerId == "east")), expected);
                fleet.Directory.GetLiveStoreId("east").ShouldBe(http.Request.RunnerStoreId);
            }

            // The idle runner seeded before its first connection. No disk access during a heartbeat.
            using (File.Open(store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                await SendAsync();
            var first = sender.Sent.Single().Payload!.Value;
            first.Deserialize<LegacyHeartbeat>(PhoneHomeFraming.Json)!.Capacity.ShouldBe(2);
            Check(first, (2, 1, true));
            first.GetRawText().ShouldNotContain("private-path");
            await ReceiptAsync((2, 1, true));
            workspace.SlotPool.ShouldBeNull();

            using var pool = dispatcher.WorkspaceForTest().SlotPool.ShouldNotBeNull();
            var request = new WorkspaceSlotLeaseRequest(Guid.NewGuid(), Guid.NewGuid(), "held", new string('a', 40));
            Directory.CreateDirectory(workspace.WorktreeRoot);
            var git = Directory.CreateDirectory(Path.Combine(settings.RunnerRepository, ".git"));
            File.WriteAllText(Path.Combine(git.FullName, "HEAD"), "ref: refs/heads/held\n");
            (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
                .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);

            // Stage a different durable image through the ledger API. A Retiring intent makes
            // recovery perform one real pool write without touching a worktree or invoking Git.
            state.QuarantinedDirectories[0].ClosedAt = now;
            state.Slots.Add(new() { Id = "ws-03", State = WorkspaceSlotStates.Retiring });
            store.Write(state);
            // With one quarantine, admission also checks free space. Read the same ledger with a
            // controlled volume for the two refusals. The dispatcher still owns recovery and heartbeats.
            var disk = new Antiphon.SessionRunner.Tests.FakeDisk { Free = 0 };
            using var admission = new RunnerWorkspaceSlotPool(workspace, settings.WorkspaceSlots, settings.Capacity,
                fleet.Clock, disk: disk);
            (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => admission.LeaseAsync(request, ct)))
                .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
            disk.Free = disk.Total;
            (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => admission.LeaseAsync(request, ct)))
                .Message.ShouldStartWith(WorkspaceSlotCodes.BranchCheckedOut);
            var obstruction = Directory.CreateDirectory(store.LedgerPath + ".tmp");
            await Should.ThrowAsync<UnauthorizedAccessException>(() => pool.RecoverAsync(null, ct));
            obstruction.Delete();
            store.Read().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Retiring);
            await SendAsync();
            await ReceiptAsync((2, 1, true));

            await pool.RecoverAsync(null, ct);
            store.Read().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Free);
            sender.FailNextSend(new IOException("dropped heartbeat"));
            await Should.ThrowAsync<IOException>(SendAsync);
            await ReceiptAsync((2, 1, true));
            var hold = sender.HoldNextSend();
            // Keep the old sample in flight so only the queued heartbeat can deliver recovery.
            var busy = writer.SendAsync(sender.Sent[0] with { RequestId = Guid.NewGuid() }, ct);
            Task? queued = null;
            try
            {
                await hold.Entered.Task.WaitAsync(ct);
                queued = SendAsync();
                queued.IsCompleted.ShouldBeFalse();
                await ReceiptAsync((2, 1, true));
            }
            finally
            {
                hold.Release.TrySetResult();
                await Task.WhenAll(busy, queued ?? Task.CompletedTask);
            }
            await ReceiptAsync((1, 1, false));
            sender.Overlaps.ShouldBe(0);
            await ProbeAsync((1, 1, false));
            state.QuarantinedDirectories[0].ClosedAt = null;
            state.Slots.Clear();
            state.Slots.Add(new()
            {
                Id = "ws-03", State = WorkspaceSlotStates.Leased, Path = root.CreateSubdirectory("replay").FullName,
                TaskId = request.TaskId, PreparationId = request.PreparationId, LeaseGeneration = 7,
            });
            store.Write(state);
            (await pool.LeaseAsync(request, ct)).Generation.ShouldBe(7);
            var fresh = request with { TaskId = Guid.NewGuid(), PreparationId = Guid.NewGuid() };
            (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(fresh, ct)))
                .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
            settings.AllowedCwd = root.CreateSubdirectory("empty").FullName;
            await ProbeAsync((0, 1, false));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task Catalogue_and_pipeline_follow_the_live_epoch(CancellationToken ct)
    {
        await using var fleet = new Fleet();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var settings = Options.Create(new DelegationSettings());
        var store = new AgentTaskPipelineStatusStore(db);
        var pipeline = new AgentTaskPipelineStatusService(store, settings,
            new AreaMapLoader(settings, NullLogger<AreaMapLoader>.Instance), fleet.Clock, directory: fleet.Directory);
        async Task AssertRowsAsync((int, int, bool)? expected, bool eligible = true)
        {
            var catalogue = await SessionRunnerCatalogue.ListAsync(fleet.Directory, store.Catalogue, settings.Value, null, ct);
            var projected = (await pipeline.GetAsync(ct)).Runners;
            foreach (var rows in new[] { catalogue, projected })
            {
                var row = rows.Single(r => r.RunnerId == "east");
                row.DispatchEligible.ShouldBe(eligible);
                row.Available.ShouldBe(eligible);
                row.AcceptingNewWork.ShouldBe(eligible);
                row.Draining.ShouldBeFalse();
                row.Stale.ShouldBe(!eligible);
                row.Capacity.ShouldBe(eligible ? 2 : null);
                row.Occupied.ShouldBe(eligible ? 0 : null);
                Check(Wire(row), expected);
                Check(Wire(rows.Single(r => r.RunnerId == "desktop")), null);
                Check(Wire(rows.Single(r => r.RunnerId == "west")), null);
            }
        }

        var registration = Request("east");
        await using var east = await fleet.ConnectAsync(registration, ct);
        await east.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync((5, 4, true));
        await east.ReportAsync(Pool(0, 0), ct, east.Live.Epoch + 1);
        await AssertRowsAsync((5, 4, true));
        await east.ReportAsync(Pool(4, 4), ct);
        await AssertRowsAsync((4, 4, false));
        await east.ReportAsync(Pool(0, 0), ct);
        await AssertRowsAsync((0, 0, false));
        await east.ReportAsync(new { capacity = 2 }, ct);
        await AssertRowsAsync(null);
        await east.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync((5, 4, true));
        await using var next = await fleet.ConnectAsync(registration, ct);
        await AssertRowsAsync(null);
        await next.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync((5, 4, true));
        next.Live.DispatchEligible = false;
        await AssertRowsAsync(null, eligible: false);
        fleet.Directory.MarkRecovered(next.Live);
        await next.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync((5, 4, true));
        fleet.Clock.Advance(TimeSpan.FromSeconds(61));
        await AssertRowsAsync(null, eligible: false);
        await using var connected = await fleet.ConnectAsync(registration, ct);
        await connected.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync((5, 4, true));
        await connected.Socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "closed", ct);
        await AssertRowsAsync(null, eligible: false);
    }

    [Test]
    public async Task Registration_hides_the_previous_pool_before_reconnect(CancellationToken ct)
    {
        await using var fleet = new Fleet();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var settings = Options.Create(new DelegationSettings());
        var store = new AgentTaskPipelineStatusStore(db);
        var pipeline = new AgentTaskPipelineStatusService(store, settings,
            new AreaMapLoader(settings, NullLogger<AreaMapLoader>.Instance), fleet.Clock, directory: fleet.Directory);
        var feed = new AttentionService(new AttentionStore(db), fleet.Directory.Local, Options.Create(new SupervisionSettings()),
            settings, fleet.Clock, NullLogger<AttentionService>.Instance, runnerDirectory: new AlarmDirectory(fleet.Directory),
            attention: Options.Create(new AttentionSettings { SeatWatchEnabled = false }));

        async Task<(bool Catalogue, bool Pipeline, int Warnings)> ReadAsync()
        {
            var rows = await SessionRunnerCatalogue.ListAsync(fleet.Directory, store.Catalogue, settings.Value, null, ct);
            var catalogue = rows.Single(r => r.RunnerId == "east");
            var projected = (await pipeline.GetAsync(ct)).Runners.Single(r => r.RunnerId == "east");
            catalogue.AcceptingNewWork.ShouldBeTrue();
            projected.AcceptingNewWork.ShouldBeTrue();
            var alerts = await feed.GetAsync(ct, minSeverity: AlertSeverity.Warning);
            return (Wire(catalogue).TryGetProperty(Field, out _), Wire(projected).TryGetProperty(Field, out _),
                alerts.Items.Count(i => i.Kind.ToString() == Kind));
        }

        var registration = Request("east");
        await using var east = await fleet.ConnectAsync(registration, ct);
        await east.ReportAsync(Pool(5, 4), ct);
        (await ReadAsync()).ShouldBe((true, true, 1));

        // Leave the replacement ticket unconnected while the old socket is still live.
        fleet.Directory.Register(registration).Epoch.ShouldBe(east.Live.Epoch + 1);
        var atRegistration = await ReadAsync();
        await east.ReportAsync(Pool(6, 4), ct);
        (await ReadAsync()).ShouldBe((false, false, 0));
        atRegistration.ShouldBe((false, false, 0));
    }

    [Test]
    public async Task Attention_tracks_each_current_breach(CancellationToken ct)
    {
        await using var fleet = new Fleet();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var directory = new AlarmDirectory(fleet.Directory);
        var feed = new AttentionService(new AttentionStore(db), directory.Local, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), fleet.Clock, NullLogger<AttentionService>.Instance,
            runnerDirectory: directory, attention: Options.Create(new AttentionSettings { SeatWatchEnabled = false }));
        await using var east = await fleet.ConnectAsync(Request("east"), ct);
        await using var west = await fleet.ConnectAsync(Request("west"), ct);
        await east.ReportAsync(Pool(5, 4), ct);
        await west.ReportAsync(Pool(3, 1), ct);

        async Task AssertFeedAsync(int count, AlertSeverity floor = AlertSeverity.Warning)
        {
            var result = await feed.GetAsync(ct, minSeverity: floor);
            var rows = result.Items.Where(i => i.Kind.ToString() == Kind).ToList();
            rows.Count.ShouldBe(floor == AlertSeverity.Error ? 0 : count, "one warning per degraded runner");
            result.KindCounts!.Where(k => k.Kind.ToString() == Kind).Select(k => k.Count)
                .ShouldBe(count == 0 ? Array.Empty<int>() : new[] { count });
            foreach (var (runner, open, max) in new[] { ("west", "3", "1"), ("east", "5", "4") }.Take(rows.Count))
            {
                var row = rows.Single(i => i.ConditionKey == $"workspace-slot-pool-degraded:{runner}");
                ((int)row.Kind).ShouldBe(68);
                row.Severity.ShouldBe(AlertSeverity.Warning);
                row.SinceUtc.ShouldBeNull();
                row.Actions.ShouldBeEmpty();
                var detail = $"{row.Title} {row.Headline} {row.Evidence}";
                foreach (var token in new[] { runner, open, max, "workspace_slot_pool_degraded" })
                    detail.ShouldContain(token);
            }
            directory.DesktopReads.ShouldBe(0);
            east.Socket.Sent.Concat(west.Socket.Sent).All(f => f.Operation == PhoneHomeOperation.Health).ShouldBeTrue();
        }

        await AssertFeedAsync(2);
        await AssertFeedAsync(2);
        await AssertFeedAsync(2, AlertSeverity.Error);
        await east.ReportAsync(Pool(4, 4), ct);
        await AssertFeedAsync(1);
        await west.ReportAsync(new { capacity = 2 }, ct);
        await AssertFeedAsync(0);
        await west.ReportAsync(Pool(3, 1), ct);
        await AssertFeedAsync(1);
        fleet.Clock.Advance(TimeSpan.FromSeconds(61));
        await AssertFeedAsync(0);
    }

    private static object Pool(int open, int max) => new
    {
        capacity = 2,
        workspaceSlotPool = new { openQuarantines = open, maxQuarantinedDirectories = max, degraded = open > max },
    };

    private static PhoneHomeRegistrationRequest Request(string id) =>
        new(PhoneHomeProtocol.Version, id, Guid.NewGuid(), Guid.NewGuid(), "linux", 2, null);

    private sealed class Registration : HttpMessageHandler, IHttpClientFactory
    {
        public PhoneHomeRegistrationRequest Request { get; private set; } = null!;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = JsonSerializer.Deserialize<PhoneHomeRegistrationRequest>(
                await request.Content!.ReadAsByteArrayAsync(ct), PhoneHomeFraming.Json)!;
            return new(HttpStatusCode.ServiceUnavailable);
        }
    }

    private sealed class Fleet : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        public PhoneHomeRunnerDirectory Directory { get; }

        public Fleet()
        {
            static PhoneHomeRunnerEntry Entry() => new()
            {
                Enabled = true, AllowDelegatedTasks = true, HostWorkspaceRoot = @"C:\work", RunnerWorkspace = "/work",
                RunnerRepository = "/work/repo", CallbackOrigin = "https://example.test", MaxCapacity = 3,
                SharedSecret = Guid.NewGuid().ToString("N"),
            };
            Directory = new(new PhoneHomeTestHost.RecordingLocalClient(), Options.Create(new PhoneHomeRunnerSettings
            {
                Enabled = true, HeartbeatDeadlineSeconds = 0, LeaseSeconds = 60,
                Runners = new() { ["east"] = Entry(), ["west"] = Entry() },
            }), _services.GetRequiredService<IServiceScopeFactory>(), Clock);
        }

        public async Task<Link> ConnectAsync(PhoneHomeRegistrationRequest request, CancellationToken ct)
        {
            var socket = new PhoneHomeTestWebSocket
            {
                AfterSend = (peer, frame, _) =>
                {
                    if (frame.Operation == PhoneHomeOperation.Health)
                        peer.Enqueue(frame with { Kind = PhoneHomeFrameKind.Result, Payload = Wire("Healthy") });
                    return Task.CompletedTask;
                },
            };
            var ticket = Directory.Register(request);
            var live = await Directory.AcceptConnectAsync(request.RunnerId, ticket.Ticket, socket);
            Directory.MarkRecovered(live);
            return new(Directory, live, socket, live.ReceiveLoopAsync(ct));
        }

        public async ValueTask DisposeAsync()
        {
            await ((IHostedService)Directory).StopAsync(CancellationToken.None);
            await _services.DisposeAsync();
        }
    }

    private sealed record Link(PhoneHomeRunnerDirectory Directory, PhoneHomeLiveConnection Live,
        PhoneHomeTestWebSocket Socket, Task Loop) : IAsyncDisposable
    {
        // The health response shares the receive FIFO with each preceding heartbeat.
        public async Task BarrierAsync(CancellationToken ct) =>
            (await new PhoneHomeRunnerClient(Live).GetHealthAsync(ct)).ShouldBe("\"Healthy\"");

        public Task ReportAsync(object payload, CancellationToken ct, long? epoch = null)
        {
            Socket.Enqueue(new(PhoneHomeFrameKind.Heartbeat, epoch ?? Live.Epoch, Guid.NewGuid(), Payload: Wire(payload)));
            return BarrierAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            Socket.CompleteIncoming();
            await Loop;
            Directory.Disconnect(Live, "closed");
            await Live.DisposeAsync();
            Socket.Dispose();
        }
    }

    // Keep real live descriptors, with a failing neighbour and both desktop aliases.
    private sealed class AlarmDirectory(ISessionRunnerDirectory inner) : ISessionRunnerDirectory
    {
        public int DesktopReads { get; private set; }
        public IReadOnlyList<string> KnownRunnerIds => ["desktop", "local", "broken", "east", "west"];
        public Task<RunnerDescriptor?> DescribeAsync(string? id, CancellationToken ct)
        {
            if (id is "desktop" or "local" or null) DesktopReads++;
            if (id == "broken") throw new IOException("descriptor unavailable");
            return inner.DescribeAsync(id, ct);
        }

        public ISessionRunnerClient Local => inner.Local;
        public ISessionRunnerClient Resolve(string? id) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? id) => inner.GetLiveStoreId(id);
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? id, CancellationToken ct) => throw new NotSupportedException();
    }
}
