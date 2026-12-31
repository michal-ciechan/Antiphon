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

    // Previous server contract. Its getter ignores the transmitted flag, including disk-only refusals.
    private sealed record CountHeartbeat(int Capacity, CountPool? WorkspaceSlotPool);
    private sealed record CountPool(int OpenQuarantines, int MaxQuarantinedDirectories)
    {
        public bool Degraded => OpenQuarantines > MaxQuarantinedDirectories;
    }

    private static void CheckOldReader(JsonElement payload, int open, int maximum, bool degraded)
    {
        payload.Deserialize<LegacyHeartbeat>(PhoneHomeFraming.Json)!.Capacity.ShouldBe(2);
        var prior = payload.Deserialize<CountHeartbeat>(PhoneHomeFraming.Json)!;
        prior.Capacity.ShouldBe(2);
        var sample = prior.WorkspaceSlotPool.ShouldNotBeNull();
        sample.OpenQuarantines.ShouldBe(open);
        sample.MaxQuarantinedDirectories.ShouldBe(maximum);
        sample.Degraded.ShouldBe(degraded);
    }

    private sealed record Sample(int Open, int Max, bool Degraded, long? Bytes = null,
        long? Free = null, long? Floor = null, string? Reason = null, long? Shortfall = null);

    private static readonly Sample Incident = new(8, 100, true, 226_172_184_504,
        89_638_514_688, 96_801_251_737, "disk_floor", 7_162_737_049);
    private static readonly Sample Recovered = new(8, 100, false, 226_172_184_504,
        96_801_251_737, 96_801_251_737);

    private static void Check(JsonElement row, Sample? expected)
    {
        var present = row.TryGetProperty(Field, out var sample);
        if (expected is not { } pool)
        {
            present.ShouldBeFalse("unknown pool must be omitted");
            return;
        }

        present.ShouldBeTrue("expected workspaceSlotPool for " + pool.Open + "/" + pool.Max);
        sample.GetProperty("openQuarantines").GetInt32().ShouldBe(pool.Open);
        sample.GetProperty("maxQuarantinedDirectories").GetInt32().ShouldBe(pool.Max);
        var keys = new List<string> { "degraded", "maxQuarantinedDirectories", "openQuarantines" };
        void CheckBytes(string key, long? value)
        {
            if (value is null) return;
            keys.Add(key);
            sample.GetProperty(key).GetInt64().ShouldBe(value.Value);
        }

        // At recovery, distinguish a stale reading from a wrong verdict at equality.
        if (pool.Degraded) sample.GetProperty("degraded").GetBoolean().ShouldBeTrue();
        CheckBytes("freeBytes", pool.Free);
        if (!pool.Degraded) sample.GetProperty("degraded").GetBoolean().ShouldBeFalse();
        CheckBytes("floorBytes", pool.Floor);
        CheckBytes("quarantinedBytes", pool.Bytes);
        CheckBytes("shortfallBytes", pool.Shortfall);
        if (pool.Reason is not null)
        {
            keys.Add("reason");
            sample.GetProperty("reason").GetString().ShouldBe(pool.Reason);
        }
        sample.EnumerateObject().Select(p => p.Name).Order().ShouldBe(keys.Order());
    }

    private sealed class Disk : IWorkspaceSlotDiskProbe
    {
        public long Total { get; set; } = 100L << 30;
        public long Free { get; set; }
        public Exception? Failure { get; set; }
        public Action? OnVolume { get; set; }
        public List<string> Paths { get; } = [];
        public int Measures { get; private set; }

        public (long FreeBytes, long TotalBytes) Volume(string path)
        {
            Paths.Add(path);
            OnVolume?.Invoke();
            if (Failure is not null) throw Failure;
            return (Free, Total);
        }

        public WorkspaceSlotMeasurement Measure(string path, WorkspaceSlotWalk budget, bool collectOutput = false)
        {
            Measures++;
            throw new InvalidOperationException("Observation must never walk directories");
        }
    }

    private sealed class Host(DateTimeOffset now) : IHostStatsSource
    {
        public RunnerHostStatsDto Snapshot() =>
            new(now, 5, 15, 24, new(null, null, null, null, null, null, null, null, null,
                [new RunnerHostDiskDto("/other", 90L << 30, 100L << 30)], null, []),
                new Dictionary<string, RunnerHostWindowRollups>(), null);
        public RunnerHostSeriesDto Series(string metric, string window) => throw new NotSupportedException();
    }

    private sealed class Runner : IAsyncDisposable
    {
        private readonly Registration _http = new();
        private readonly SessionRunnerRuntime _runtime;
        private readonly PhoneHomeRuntimeAdapter _adapter;
        public Fleet Fleet { get; } = new();
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("c2440-");
        public Disk Disk { get; } = new();
        public PhoneHomeSettings Settings { get; }
        public RunnerWorkspaceSlotLedger Store { get; }
        public RunnerWorkspaceService Workspace { get; }

        public Runner(int maximum)
        {
            Settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = "east", Capacity = 2, ServerOrigin = "http://127.0.0.1:1",
                AllowedCwd = Root.FullName, RunnerRepository = Path.Combine(Root.FullName, "repo"),
                StoreIdPath = Path.Combine(Root.FullName, "store"), SecretPath = Path.Combine(Root.FullName, "test"),
                CapacityStatePath = Path.Combine(Root.FullName, "capacity"),
                WorkspaceSlots = new() { Enabled = true, MaxQuarantinedDirectories = maximum, ScheduledExecute = false },
            };
            File.WriteAllText(Settings.SecretPath, Guid.NewGuid().ToString("N"));
            _runtime = new SessionRunnerRuntime(
                Options.Create(new Antiphon.SessionRunner.SessionRunnerSettings { SessionLogPath = Root.FullName }),
                NullLogger<SessionRunnerRuntime>.Instance, timeProvider: Fleet.Clock);
            var now = Fleet.Clock.GetUtcNow().UtcDateTime;
            _adapter = new PhoneHomeRuntimeAdapter(_runtime, new("test", "c2440", now, now));
            Store = new RunnerWorkspaceSlotLedger(Path.Combine(Root.FullName, "workspace-slots"));
            Workspace = new RunnerWorkspaceService(Settings.RepositoryPolicy(), Root.FullName,
                _ => throw new InvalidOperationException("Observation must never start Git"));
        }

        public PhoneHomeCommandDispatcher Dispatcher(IHostStatsSource? host = null)
        {
            var dispatcher = new PhoneHomeCommandDispatcher(_adapter, Settings, hostStats: host, time: Fleet.Clock)
                { SlotDisk = Disk };
            dispatcher.UseWorkspace(Workspace);
            return dispatcher;
        }

        public PhoneHomeConnectionService Start(PhoneHomeCommandDispatcher dispatcher) =>
            new(Options.Create(Settings), new PhoneHomeAdoptionGate(), dispatcher, _runtime, _http, Fleet.Clock,
                NullLogger<PhoneHomeConnectionService>.Instance);

        public async Task<Link> ConnectAsync(PhoneHomeConnectionService service, CancellationToken ct)
        {
            await Should.ThrowAsync<HttpRequestException>(() => service.RunConnectionAsync(ct));
            _http.Request.RunnerId.ShouldBe("east");
            _http.Request.RunnerStoreId.ShouldNotBe(Guid.Empty);
            return await Fleet.ConnectAsync(_http.Request, ct);
        }

        public WorkspaceSlotLeaseRequest HeldBranch()
        {
            Directory.CreateDirectory(Workspace.WorktreeRoot);
            var git = Directory.CreateDirectory(Path.Combine(Settings.RunnerRepository, ".git"));
            File.WriteAllText(Path.Combine(git.FullName, "HEAD"), "ref: refs/heads/held\n");
            return new(Guid.NewGuid(), Guid.NewGuid(), "held", new string('a', 40));
        }

        public async ValueTask DisposeAsync()
        {
            Store.Dispose();
            _http.Dispose();
            await _runtime.DisposeAsync();
            await Fleet.DisposeAsync();
            Root.Delete(true);
        }
    }

    [Test]
    public async Task Disk_floor_heartbeat_recovers_without_a_ledger_write(CancellationToken ct)
    {
        await using var runner = new Runner(100);
        var state = new WorkspaceSlotLedgerState();
        for (var i = 0; i < 8; i++)
            state.QuarantinedDirectories.Add(new()
            {
                SlotId = "ws-" + Math.Max(1, i).ToString("D2"), DirId = "open-" + i, DirectoryGeneration = i == 1 ? 2 : 1,
                Bytes = i == 7 ? 30_172_184_504 : 28_000_000_000,
            });
        state.QuarantinedDirectories.Add(new() { DirId = "closed", Bytes = 101, ClosedAt = runner.Fleet.Clock.GetUtcNow() });
        runner.Store.Write(state);
        var disk = runner.Disk;
        disk.Total = 968_012_517_376;
        disk.Free = 89_638_514_688;
        var dispatcher = runner.Dispatcher();
        using var service = runner.Start(dispatcher);
        await using var link = await runner.ConnectAsync(service, ct);
        using var pool = dispatcher.WorkspaceForTest().SlotPool.ShouldNotBeNull();
        var request = runner.HeldBranch();
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);

        using var sender = link.CreateSender();
        var writer = new PhoneHomeConnectionWriter(sender, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        async Task SendAsync(Sample expected)
        {
            var before = disk.Paths.Count;
            await service.SendHeartbeatAsync(writer, link.Live.Epoch, ct);
            var payload = sender.Sent.Last().Payload!.Value;
            payload.TryGetProperty("hostStats", out _).ShouldBeFalse();
            CheckOldReader(payload, 8, 100, false);
            Check(payload, expected);
            await link.ReceiptAsync(expected, ct);
            disk.Paths.Count.ShouldBe(before + 1);
        }

        using (File.Open(runner.Store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await SendAsync(Incident);
            disk.Free = 96_801_251_737;
            await SendAsync(Recovered);
        }
        sender.Sent.Count.ShouldBe(2);
        disk.Measures.ShouldBe(0);
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldStartWith(WorkspaceSlotCodes.BranchCheckedOut);
    }

    [Test]
    public async Task Disk_probe_loss_preserves_the_heartbeat(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one", Bytes = 17 }] });
        var host = new Host(runner.Fleet.Clock.GetUtcNow());
        using var service = runner.Start(runner.Dispatcher(host));
        await using var link = await runner.ConnectAsync(service, ct);
        await link.ReportAsync(Pool(2, 1), ct);
        await link.CheckCatalogueAsync(new(2, 1, true, Reason: "quarantine_count"), ct);
        using var sender = link.CreateSender();
        var writer = new PhoneHomeConnectionWriter(sender, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        var disk = runner.Disk;
        runner.Workspace.SlotPool.ShouldBeNull();
        async Task SendAsync(Sample? expected)
        {
            var before = disk.Paths.Count;
            await service.SendHeartbeatAsync(writer, link.Live.Epoch, ct);
            var payload = sender.Sent.Last().Payload!.Value;
            payload.GetProperty("capacity").GetInt32().ShouldBe(2);
            JsonElement.DeepEquals(payload.GetProperty("hostStats"), Wire(host.Snapshot())).ShouldBeTrue();
            Check(payload, expected);
            await link.ReceiptAsync(expected, ct);
            disk.Paths.Count.ShouldBe(before + 1);
            disk.Paths.Last().ShouldBe(runner.Root.FullName.Replace('\\', '/') + "/worktrees");
            runner.Workspace.SlotPool.ShouldBeNull();
            disk.Measures.ShouldBe(0);
        }

        disk.Free = 21_474_836_479;
        disk.Failure = new IOException("volume unreadable");
        await SendAsync(null);
        disk.Failure = null;
        await SendAsync(new(1, 1, true, 17, 21_474_836_479, 21_474_836_480, "disk_floor", 1));
        disk.Free = 21_474_836_480;
        await SendAsync(new(1, 1, false, 17, 21_474_836_480, 21_474_836_480));
        disk.Failure = new OperationCanceledException();
        await Should.ThrowAsync<OperationCanceledException>(() => service.SendHeartbeatAsync(writer, link.Live.Epoch, ct));
        sender.Sent.Count.ShouldBe(3);
    }

    [Test]
    public async Task Held_probe_allows_heartbeat_shutdown_and_reconnect(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "held" }] });
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread? starting = null;
        runner.Disk.OnVolume = () =>
        {
            // Diagnose an inline read without deadlocking the very call that must return.
            var inline = Thread.CurrentThread == starting;
            entered.TrySetResult(inline);
            if (!inline) release.Task.Wait(ct);
            exited.TrySetResult();
        };
        using var service = runner.Start(runner.Dispatcher());
        await using var link = await runner.ConnectAsync(service, ct);
        await link.ReportAsync(Pool(2, 1), ct);
        await link.CheckCatalogueAsync(new(2, 1, true, Reason: "quarantine_count"), ct);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = new PhoneHomeTestWebSocket
        {
            AfterSend = (_, frame, _) =>
            {
                link.Socket.Enqueue(frame);
                sent.TrySetResult();
                return Task.CompletedTask;
            },
        };
        starting = Thread.CurrentThread;
        var connection = service.RunConnectedAsync(socket, link.Live.Epoch, ct);
        starting = null;
        try
        {
            (await entered.Task.WaitAsync(ct)).ShouldBeFalse("connection startup ran the blocking volume probe inline");
            runner.Fleet.Clock.Advance(TimeSpan.FromSeconds(1));
            await sent.Task.WaitAsync(ct);
            var frame = socket.Sent.Single();
            frame.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
            frame.Payload!.Value.GetProperty("capacity").GetInt32().ShouldBe(2);
            Check(frame.Payload.Value, null);
            await link.ReceiptAsync(null, ct);
            socket.CompleteIncoming();
            await connection.WaitAsync(ct);
            socket.State.ShouldBe(System.Net.WebSockets.WebSocketState.Closed);

            using var next = new PhoneHomeTestWebSocket();
            var reconnect = service.RunConnectedAsync(next, link.Live.Epoch + 1, ct);
            next.CompleteIncoming();
            await reconnect.WaitAsync(ct);
            Check(next.Sent.Single().Payload!.Value, null);
            runner.Disk.Paths.Count.ShouldBe(1);
            exited.Task.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            socket.CompleteIncoming();
            release.TrySetResult();
            await connection;
            await exited.Task.WaitAsync(ct);
        }
    }

    [Test]
    public async Task Held_second_probe_leaves_time_for_heartbeat_delivery(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Settings.HeartbeatSeconds = runner.Fleet.Settings.HeartbeatSeconds = 1;
        runner.Fleet.Settings.HeartbeatDeadlineSeconds = 2;
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one", Bytes = 17 }] });
        var clock = runner.Fleet.Clock;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Disk.OnVolume = () =>
        {
            if (runner.Disk.Paths.Count != 2) return;
            entered.SetResult();
            try { release.Task.Wait(ct); }
            finally { exited.SetResult(); }
        };
        using var service = runner.Start(runner.Dispatcher());
        await using var link = await runner.ConnectAsync(service, ct);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sender = link.CreateSender(() =>
        {
            if (!first.TrySetResult(clock.Events.Count)) second.SetResult();
        });
        var start = clock.GetUtcNow();
        var run = service.RunConnectedAsync(sender, link.Ticket, ct);
        try
        {
            var afterSend = await first.Task.WaitAsync(ct);
            await clock.WaitForTimerAsync(e => e.Action == "create" && e.DueTime == TimeSpan.FromSeconds(1), afterSend, ct);
            await link.ReceiptAsync(new(1, 1, true, 17, 0, 21_474_836_480, "disk_floor", 21_474_836_480), ct);
            link.Live.HeartbeatDeadlineWaits.ShouldBe(1);
            service.DeadlineWaitsStarted.ShouldBe(1);
            sender.Enqueue(link.Socket.Sent.Single(f => f.Kind == PhoneHomeFrameKind.HeartbeatAck));

            var beforeProbe = clock.Events.Count;
            clock.Advance(TimeSpan.FromSeconds(1));
            await entered.Task.WaitAsync(ct);
            var probe = await clock.WaitForTimerAsync(e => e.Action == "create", beforeProbe, ct);
            probe.Deadline.ShouldBeLessThan(start.AddSeconds(2), "the probe must leave time for delivery");
            clock.AdvanceTo(probe.Deadline);
            await second.Task.WaitAsync(ct);
            await link.ReceiptAsync(null, ct);
            sender.Enqueue(link.Socket.Sent.Last(f => f.Kind == PhoneHomeFrameKind.HeartbeatAck));
            link.Live.LastHeartbeatUtc.ShouldBe(clock.GetUtcNow());
            link.Socket.Sent.Count(f => f.Kind == PhoneHomeFrameKind.HeartbeatAck).ShouldBe(2);
            link.Live.SocketOpen.ShouldBeTrue();
            sender.State.ShouldBe(System.Net.WebSockets.WebSocketState.Open);
            run.IsCompleted.ShouldBeFalse();
            exited.Task.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            sender.CompleteIncoming();
            release.TrySetResult();
            await run;
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(ct);
        }
    }

    [Test]
    public async Task No_deadline_slack_skips_the_optional_volume_read(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Fleet.Settings.HeartbeatSeconds = 1;
        runner.Settings.HeartbeatSeconds = runner.Fleet.Settings.HeartbeatDeadlineSeconds = 2;
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one" }] });
        using var service = runner.Start(runner.Dispatcher());
        await using var link = await runner.ConnectAsync(service, ct);
        await SendFirstAsync(service, link, link.Ticket, ct);
        runner.Disk.Paths.ShouldBeEmpty();
        await link.ReceiptAsync(null, ct);
    }

    [Test]
    public async Task Heartbeat_uses_the_mounted_volume_and_rejects_a_missing_directory(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one" }] });
        var dispatcher = new PhoneHomeCommandDispatcher(new C1514Runtime(), runner.Settings, time: runner.Fleet.Clock);
        dispatcher.SlotDisk.ShouldBeOfType<PhysicalWorkspaceSlotDiskProbe>();
        var disk = dispatcher.HeartbeatDisk.ShouldBeOfType<HeartbeatVolumeProbe>();
        var local = new DriveInfo(runner.Root.FullName);
        disk.Volume(runner.Root.FullName).TotalBytes.ShouldBe(local.TotalSize);
        var path = runner.Workspace.WorktreeRoot;
        using var service = runner.Start(dispatcher);
        await using var link = await runner.ConnectAsync(service, ct);
        using var socket = link.CreateSender();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        async Task ObserveAsync(long? total)
        {
            await service.SendHeartbeatAsync(writer, link.Live.Epoch, ct);
            await link.BarrierAsync(ct);
            var payload = socket.Sent.Last().Payload!.Value;
            if (total is null)
            {
                Check(payload, null);
                link.Live.WorkspaceSlotPool.ShouldBeNull();
                return;
            }
            var floor = Math.Max(21_474_836_480, total.Value / 10);
            payload.GetProperty(Field).GetProperty("floorBytes").GetInt64().ShouldBe(floor);
            link.Live.WorkspaceSlotPool.ShouldNotBeNull().FloorBytes.ShouldBe(floor);
        }

        var target = runner.Root.CreateSubdirectory("target").FullName;
        using (DirectoryLink.TryCreate(path, target).ShouldNotBeNull())
        {
            DirectoryLink.IsLink(path).ShouldBeTrue();
            await ObserveAsync(local.TotalSize);
            Directory.Delete(target);
            DirectoryLink.IsLink(path).ShouldBeTrue();
            await ObserveAsync(null);
            Directory.CreateDirectory(target);
            await ObserveAsync(local.TotalSize);
        }
        Directory.Exists(path).ShouldBeFalse();
        await ObserveAsync(null);

        var other = OperatingSystem.IsWindows()
            ? DriveInfo.GetDrives().FirstOrDefault(d =>
                d.DriveType == DriveType.Fixed && d.IsReady && d.TotalSize != local.TotalSize)
            : new DriveInfo("/dev/shm");
        if (other is null)
        {
            TestContext.Current!.Output.WriteLine("CARD-2679 Windows cross-volume evidence pending. No second fixed volume with distinct capacity.");
            return;
        }
        other.TotalSize.ShouldNotBe(local.TotalSize);
        using (DirectoryLink.TryCreate(path, other.RootDirectory.FullName).ShouldNotBeNull())
        {
            DirectoryLink.IsLink(path).ShouldBeTrue();
            disk.Volume(path).TotalBytes.ShouldBe(other.TotalSize);
            await ObserveAsync(other.TotalSize);
        }
        Directory.Exists(path).ShouldBeFalse();
        await ObserveAsync(null);
    }

    [Test]
    public async Task Invalid_volume_readings_leave_the_pool_unknown(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one" }] });
        using var service = runner.Start(runner.Dispatcher());
        using var socket = new PhoneHomeTestWebSocket();
        var writer = new PhoneHomeConnectionWriter(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        foreach (var (free, total) in new[] { (2L, 1L), (0L, -1L), (long.MinValue, long.MaxValue), (0L, 0L) })
        {
            (runner.Disk.Free, runner.Disk.Total) = (free, total);
            await service.SendHeartbeatAsync(writer, 1, ct);
            Check(socket.Sent.Last().Payload!.Value, null);
        }
        socket.Sent.Count.ShouldBe(4);
    }

    [Test]
    public async Task Invalid_wire_bytes_cannot_invent_a_deficit(CancellationToken ct)
    {
        await using var fleet = new Fleet();
        await using var link = await fleet.ConnectAsync(Request("east"), ct);
        async Task ReportAsync(int open, long? free, long? floor, Sample expected)
        {
            await link.ReportAsync(new
            {
                capacity = 2,
                workspaceSlotPool = new
                {
                    openQuarantines = open, maxQuarantinedDirectories = 1, quarantinedBytes = -5L,
                    freeBytes = free, floorBytes = floor, degraded = true, reason = "disk_floor", shortfallBytes = -1L,
                },
            }, ct);
            await link.CheckCatalogueAsync(expected, ct);
        }

        await ReportAsync(1, long.MinValue, 21_474_836_480, new(1, 1, false));
        await ReportAsync(1, 0, -1, new(1, 1, false));
        await ReportAsync(1, null, 1, new(1, 1, false));
        await ReportAsync(1, 0, null, new(1, 1, false));
        await ReportAsync(2, -1, 1, new(2, 1, true, Reason: "quarantine_count"));
        await ReportAsync(1, 0, long.MaxValue, new(1, 1, true, null, 0, long.MaxValue, "disk_floor", long.MaxValue));
    }

    [Test]
    public void Negative_estimate_cannot_cancel_open_bytes()
    {
        var state = new WorkspaceSlotLedgerState
        {
            QuarantinedDirectories = [new() { Bytes = -1 }, new() { Bytes = 17 }],
        };
        Check(Wire(new { workspaceSlotPool = state.PoolSummary(1) }), new(2, 1, true, Reason: "quarantine_count"));
    }

    [Test]
    public async Task Enrichment_yields_to_the_legacy_frame_budget(CancellationToken ct)
    {
        foreach (var maximum in new[] { 1, 0 })
        {
            await using var runner = new Runner(maximum);
            runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one", Bytes = 17 }] });
            var host = new Host(runner.Fleet.Clock.GetUtcNow());
            using var service = runner.Start(runner.Dispatcher(host));
            using var socket = new PhoneHomeTestWebSocket();
            await service.SendHeartbeatAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), 1, ct);
            var enriched = socket.Sent.Single();
            var (legacy, limit, _) = FrameSizes(enriched, maximum);
            var writer = new PhoneHomeConnectionWriter(socket, limit);
            await Should.NotThrowAsync(() => service.SendHeartbeatAsync(writer, 1, ct));
            JsonElement.DeepEquals(socket.Sent.Last().Payload!.Value, legacy.Payload!.Value).ShouldBeTrue();
            var error = await Should.ThrowAsync<PhoneHomeTransportException>(
                () => service.SendHeartbeatAsync(new(socket, limit - 1), 1, ct));
            error.Code.ShouldBe(PhoneHomeProblemTypes.MessageTooLarge);
            socket.FailNextSend(new IOException("transport failure"));
            await Should.ThrowAsync<IOException>(() => service.SendHeartbeatAsync(writer, 1, ct));
            socket.Sent.Count.ShouldBe(2);
        }
    }

    private static (PhoneHomeFrame Legacy, int Limit, int Full) FrameSizes(PhoneHomeFrame enriched, int maximum)
    {
        var payload = enriched.Payload!.Value.Deserialize<Dictionary<string, JsonElement>>()!;
        payload[Field] = Wire(new CountPool(1, maximum));
        var legacy = enriched with { Payload = Wire(payload) };
        var limit = JsonSerializer.SerializeToUtf8Bytes(legacy, PhoneHomeFraming.Json).Length;
        var full = JsonSerializer.SerializeToUtf8Bytes(enriched, PhoneHomeFraming.Json).Length;
        full.ShouldBeGreaterThan(limit);
        return (legacy, limit, full);
    }

    [Test]
    public async Task Registration_limits_heartbeat_to_the_smaller_peer_budget(CancellationToken ct)
    {
        foreach (var maximum in new[] { 1, 0 })
        {
            await using var runner = new Runner(maximum);
            runner.Store.Write(new() { QuarantinedDirectories = [new() { DirId = "one", Bytes = 17 }] });
            using var service = runner.Start(runner.Dispatcher(new Host(runner.Fleet.Clock.GetUtcNow())));
            using var socket = new PhoneHomeTestWebSocket();
            await service.SendHeartbeatAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), 1, ct);
            var enriched = socket.Sent.Single();
            var (legacy, limit, full) = FrameSizes(enriched, maximum);

            async Task DeliverAsync(int localLimit, int peerLimit, PhoneHomeFrame expected)
            {
                runner.Settings.Limits = new(MaxMessageUtf8Bytes: localLimit);
                runner.Fleet.Settings.Limits = new(MaxMessageUtf8Bytes: peerLimit);
                await using var link = await runner.ConnectAsync(service, ct);
                var sent = await SendFirstAsync(service, link, link.Ticket, ct);
                JsonElement.DeepEquals(sent.Payload!.Value, expected.Payload!.Value).ShouldBeTrue();
                await link.BarrierAsync(ct);
                var received = link.Live.WorkspaceSlotPool.ShouldNotBeNull();
                received.OpenQuarantines.ShouldBe(1);
                received.MaxQuarantinedDirectories.ShouldBe(maximum);
                received.QuarantinedBytes.ShouldBe(expected == enriched ? 17L : (long?)null);
                received.Degraded.ShouldBe(expected == enriched || maximum == 0);
                link.Live.SocketOpen.ShouldBeTrue();
            }

            await DeliverAsync(PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes, limit, legacy);
            await DeliverAsync(limit, full, legacy);
            await DeliverAsync(PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes, full, enriched);
            runner.Fleet.Settings.Limits = new(MaxMessageUtf8Bytes: limit - 1);
            await using var tooSmall = await runner.ConnectAsync(service, ct);
            var error = await Should.ThrowAsync<PhoneHomeTransportException>(
                () => SendFirstAsync(service, tooSmall, tooSmall.Ticket, ct));
            error.Code.ShouldBe(PhoneHomeProblemTypes.MessageTooLarge);

            // An old sender cannot preflight the peer limit. The receive loop still rejects
            // this same legacy frame when even the original payload is one byte too large.
            using var peer = new PhoneHomeTestWebSocket();
            await using var receiver = new PhoneHomeLiveConnection("east", Guid.NewGuid(), Guid.NewGuid(),
                legacy.Epoch, peer, runner.Fleet.Settings.Limits, runner.Fleet.Clock);
            peer.Enqueue(legacy);
            peer.CompleteIncoming();
            var rejected = await Should.ThrowAsync<PhoneHomeTransportException>(() => receiver.ReceiveLoopAsync(ct));
            rejected.Code.ShouldBe(PhoneHomeProblemTypes.MessageTooLarge);
            receiver.WorkspaceSlotPool.ShouldBeNull();
        }
    }

    [Test]
    public async Task Unadvertised_receive_limit_keeps_the_count_only_wire(CancellationToken ct)
    {
        foreach (var maximum in new[] { 1, 0, 2 })
        {
            await using var runner = new Runner(maximum);
            var open = maximum == 2 ? 0 : 1;
            runner.Store.Write(new() { QuarantinedDirectories = open == 0 ? [] : [new() { DirId = "one", Bytes = 17 }] });
            using var service = runner.Start(runner.Dispatcher());
            await using var link = await runner.ConnectAsync(service, ct);
            var original = link.Ticket;
            var old = Wire(new
            {
                original.Ticket, original.ExpiresAtUtc, original.RunnerStoreId, original.ProcessBootId,
                original.Epoch, original.EventWindow, original.HeartbeatDeadlineSeconds,
            }).Deserialize<PhoneHomeRegistrationResponse>(PhoneHomeFraming.Json)!;
            var sent = await SendFirstAsync(service, link, old, ct);
            var payload = sent.Payload!.Value;
            CheckOldReader(payload, open, maximum, open > maximum);
            Check(payload, new(open, maximum, open > maximum));
            await link.ReceiptAsync(new(open, maximum, open > maximum, Reason: open > maximum ? "quarantine_count" : null), ct);
            runner.Disk.Paths.ShouldBeEmpty();
        }
    }

    private static async Task<PhoneHomeFrame> SendFirstAsync(PhoneHomeConnectionService service,
        Link link, PhoneHomeRegistrationResponse ticket, CancellationToken ct)
    {
        using var socket = new PhoneHomeTestWebSocket
        {
            AfterSend = (sender, frame, _) =>
            {
                link.Socket.Enqueue(frame);
                sender.CompleteIncoming();
                return Task.CompletedTask;
            },
        };
        try { await service.RunConnectedAsync(socket, ticket, ct); }
        catch (PhoneHomeTransportException)
        {
            socket.Sent.ShouldBeEmpty();
            throw;
        }
        var sent = socket.Sent.Single();
        sent.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
        sent.Epoch.ShouldBe(link.Live.Epoch);
        return sent;
    }

    [Test]
    public async Task Heartbeat_reports_committed_directories(CancellationToken ct)
    {
        await using var runner = new Runner(1);
        var settings = runner.Settings;
        var now = runner.Fleet.Clock.GetUtcNow();
        var store = runner.Store;
        var disk = runner.Disk;
        var overLimit = new Sample(2, 1, true, 28, Reason: "quarantine_count");
        var healthy = new Sample(1, 1, false, 17, 107_374_182_400, 21_474_836_480);

        async Task ProbeAsync(Sample? expected)
        {
            var before = disk.Paths.Count;
            using var probe = runner.Start(runner.Dispatcher());
            await Should.ThrowAsync<HttpRequestException>(() => probe.RunConnectionAsync(ct));
            using var socket = new PhoneHomeTestWebSocket();
            await probe.SendHeartbeatAsync(new(socket, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes), 1, ct);
            disk.Paths.Count.ShouldBe(before + (expected?.Free is null ? 0 : 1));
            var payload = socket.Sent.Single().Payload!.Value;
            payload.Deserialize<LegacyHeartbeat>(PhoneHomeFraming.Json)!.Capacity.ShouldBe(2);
            Check(payload, expected);
        }

        var state = new WorkspaceSlotLedgerState
        {
            QuarantinedDirectories =
            [
                new() { SlotId = "ws-01", DirId = "first", Bytes = 11, DirectoryGeneration = 1, Class = "filesystem", Reason = "cold-reset", Path = "private-path" },
                new() { SlotId = "ws-01", DirId = "second", Bytes = 17, DirectoryGeneration = 2, Class = "custody", Reason = "lingering" },
                new() { SlotId = "ws-02", DirId = "closed", Bytes = 101, DirectoryGeneration = 1, ClosedAt = now },
            ],
        };
        store.Write(state);
        settings.WorkspaceSlots.Enabled = false;
        await ProbeAsync(null);
        settings.WorkspaceSlots.Enabled = true;
        using (File.Open(store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await ProbeAsync(null);

        var dispatcher = runner.Dispatcher();
        using var service = runner.Start(dispatcher);
        await using var link = await runner.ConnectAsync(service, ct);
        using var sender = link.CreateSender();
        var writer = new PhoneHomeConnectionWriter(sender, PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes);
        Task SendAsync() => service.SendHeartbeatAsync(writer, link.Live.Epoch, ct);

        // A count breach is already decisive, even if the volume is unreadable.
        disk.Failure = new IOException("volume unreadable");
        using (File.Open(store.LedgerPath, FileMode.Open, FileAccess.Read, FileShare.None))
            await SendAsync();
        disk.Paths.Count.ShouldBe(0);
        var first = sender.Sent.Single().Payload!.Value;
        CheckOldReader(first, 2, 1, true);
        Check(first, overLimit);
        first.GetRawText().ShouldNotContain("private-path");
        await link.ReceiptAsync(overLimit, ct);
        runner.Workspace.SlotPool.ShouldBeNull();

        using var pool = dispatcher.WorkspaceForTest().SlotPool.ShouldNotBeNull();
        var request = runner.HeldBranch();
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);

        // Stage a different durable image through the ledger API. A Retiring intent makes
        // recovery perform one real pool write without touching a worktree or invoking Git.
        state.QuarantinedDirectories[0].ClosedAt = now;
        state.Slots.Add(new() { Id = "ws-03", State = WorkspaceSlotStates.Retiring });
        store.Write(state);
        // Admission must use the staged ledger even though the heartbeat still reports two.
        disk.Failure = null;
        disk.Free = 0;
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
        disk.Free = disk.Total;
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(request, ct)))
            .Message.ShouldStartWith(WorkspaceSlotCodes.BranchCheckedOut);
        disk.Failure = new IOException("admission probe failed");
        (await Should.ThrowAsync<IOException>(() => pool.LeaseAsync(request, ct))).Message.ShouldBe("admission probe failed");
        disk.Failure = null;
        var obstruction = Directory.CreateDirectory(store.LedgerPath + ".tmp");
        await Should.ThrowAsync<UnauthorizedAccessException>(() => pool.RecoverAsync(null, ct));
        obstruction.Delete();
        store.Read().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Retiring);
        await SendAsync();
        await link.ReceiptAsync(overLimit, ct);

        await pool.RecoverAsync(null, ct);
        store.Read().Slots.Single().State.ShouldBe(WorkspaceSlotStates.Free);
        sender.FailNextSend(new IOException("dropped heartbeat"));
        await Should.ThrowAsync<IOException>(SendAsync);
        await link.ReceiptAsync(overLimit, ct);
        var hold = sender.HoldNextSend();
        // Keep the old sample in flight so only the queued heartbeat can deliver recovery.
        var busy = writer.SendAsync(sender.Sent[0] with { RequestId = Guid.NewGuid() }, ct);
        Task? queued = null;
        try
        {
            await hold.Entered.Task.WaitAsync(ct);
            queued = SendAsync();
            queued.IsCompleted.ShouldBeFalse();
            await link.ReceiptAsync(overLimit, ct);
        }
        finally
        {
            hold.Release.TrySetResult();
            await Task.WhenAll(busy, queued ?? Task.CompletedTask);
        }
        await link.ReceiptAsync(healthy, ct);
        sender.Overlaps.ShouldBe(0);
        await ProbeAsync(healthy);
        state.QuarantinedDirectories[0].ClosedAt = null;
        state.Slots.Clear();
        state.Slots.Add(new()
        {
            Id = "ws-03", State = WorkspaceSlotStates.Leased, Path = runner.Root.CreateSubdirectory("replay").FullName,
            TaskId = request.TaskId, PreparationId = request.PreparationId, LeaseGeneration = 7,
        });
        store.Write(state);
        (await pool.LeaseAsync(request, ct)).Generation.ShouldBe(7);
        var fresh = request with { TaskId = Guid.NewGuid(), PreparationId = Guid.NewGuid() };
        (await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.LeaseAsync(fresh, ct)))
            .Message.ShouldBe(WorkspaceSlotCodes.PoolDegraded);
        settings.AllowedCwd = runner.Root.CreateSubdirectory("empty").FullName;
        await ProbeAsync(new(0, 1, false, 0));
        disk.Measures.ShouldBe(0);

        using var overflow = new RunnerWorkspaceSlotLedger(runner.Root.CreateSubdirectory("overflow").FullName);
        overflow.ObservePool(1, NullLogger.Instance);
        overflow.Write(new()
        {
            QuarantinedDirectories =
            [
                new() { DirId = "large", Bytes = long.MaxValue },
                new() { DirId = "extra", Bytes = 1 },
            ],
        });
        overflow.Read().QuarantinedDirectories.Select(d => d.Bytes).ShouldBe(new[] { long.MaxValue, 1L });
        Check(Wire(new { workspaceSlotPool = overflow.LastCommittedSummary }), new(2, 1, true, Reason: "quarantine_count"));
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
        async Task AssertRowsAsync(Sample? expected, bool eligible = true)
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
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
        await east.ReportAsync(Pool(0, 0), ct, east.Live.Epoch + 1);
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
        await east.ReportAsync(Pool(4, 4), ct);
        await AssertRowsAsync(new(4, 4, false));
        await east.ReportAsync(Pool(0, 0), ct);
        await AssertRowsAsync(new(0, 0, false));
        await east.ReportAsync(DiskFrame(recovered: false), ct);
        await AssertRowsAsync(Incident);
        await east.ReportAsync(DiskFrame(recovered: true), ct);
        await AssertRowsAsync(Recovered);
        await east.ReportAsync(new { capacity = 2 }, ct);
        await AssertRowsAsync(null);
        await east.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
        await using var next = await fleet.ConnectAsync(registration, ct);
        await AssertRowsAsync(null);
        await next.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
        next.Live.DispatchEligible = false;
        await AssertRowsAsync(null, eligible: false);
        fleet.Directory.MarkRecovered(next.Live);
        await next.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
        fleet.Clock.Advance(TimeSpan.FromSeconds(61));
        await AssertRowsAsync(null, eligible: false);
        await using var connected = await fleet.ConnectAsync(registration, ct);
        await connected.ReportAsync(Pool(5, 4), ct);
        await AssertRowsAsync(new(5, 4, true, Reason: "quarantine_count"));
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
                var row = rows.Single(i => i.ConditionKey == "workspace-slot-pool-degraded:" + runner);
                ((int)row.Kind).ShouldBe(68);
                row.Severity.ShouldBe(AlertSeverity.Warning);
                row.SinceUtc.ShouldBeNull();
                row.Actions.ShouldBeEmpty();
                var detail = string.Join(" ", row.Title, row.Headline, row.Evidence);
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

        await east.ReportAsync(new
        {
            capacity = 2,
            workspaceSlotPool = new
            {
                openQuarantines = 0, maxQuarantinedDirectories = 100,
                originFailure = "origin refresh failed (lock) refs/remotes/origin/feat/task.lock",
            },
        }, ct);
        var origin = await feed.GetAsync(ct, minSeverity: AlertSeverity.Warning);
        var headline = origin.Items.Single(i => i.Kind.ToString() == Kind).Headline;
        headline.ShouldContain("feat/task.lock");
        headline.ShouldContain("leases require a successful task branch fetch");
        headline.ShouldNotContain("New slot leases blocked");

        await east.ReportAsync(DiskFrame(recovered: false), ct);
        var alerts = await feed.GetAsync(ct, minSeverity: AlertSeverity.Warning);
        var warnings = alerts.Items.Where(i => i.Kind.ToString() == Kind).ToList();
        warnings.Count.ShouldBe(1, "one disk warning even below the count limit");
        var disk = warnings.Single();
        disk.ConditionKey.ShouldBe("workspace-slot-pool-degraded:east");
        ((int)disk.Kind).ShouldBe(68);
        disk.Severity.ShouldBe(AlertSeverity.Warning);
        disk.Title.ShouldContain("east");
        disk.Headline.ShouldContain("New slot leases blocked");
        disk.Headline.ShouldContain("8 open quarantines, limit 100");
        disk.Headline.ShouldContain("below disk floor");
        disk.Headline.ShouldContain("7,162,737,049 B");
        disk.Evidence.ShouldBe("workspace_slot_pool_degraded");
        disk.SinceUtc.ShouldBeNull();
        disk.Actions.ShouldBeEmpty();
        alerts.KindCounts!.Single(k => k.Kind.ToString() == Kind).Count.ShouldBe(1);
        await east.ReportAsync(DiskFrame(recovered: true), ct);
        await AssertFeedAsync(0);

        await west.ReportAsync(Pool(3, 1), ct);
        await AssertFeedAsync(1);
        fleet.Clock.Advance(TimeSpan.FromSeconds(61));
        await AssertFeedAsync(0);
    }

    // Independent old or contradictory verdicts must not override the observed inputs.
    private static object DiskFrame(bool recovered) => new
    {
        capacity = 2,
        workspaceSlotPool = new
        {
            openQuarantines = 8, maxQuarantinedDirectories = 100, quarantinedBytes = 226_172_184_504L,
            freeBytes = recovered ? 96_801_251_737L : 89_638_514_688L, floorBytes = 96_801_251_737L,
            degraded = recovered, reason = recovered ? "disk_floor" : "quarantine_count",
            shortfallBytes = recovered ? 7_162_737_049L : 1L,
        },
    };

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
        public ControlledTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        public PhoneHomeRunnerSettings Settings { get; }
        public PhoneHomeRunnerDirectory Directory { get; }

        public Fleet()
        {
            static PhoneHomeRunnerEntry Entry() => new()
            {
                Enabled = true, AllowDelegatedTasks = true, HostWorkspaceRoot = @"C:\work", RunnerWorkspace = "/work",
                RunnerRepository = "/work/repo", CallbackOrigin = "https://example.test", MaxCapacity = 3,
                SharedSecret = Guid.NewGuid().ToString("N"),
            };
            Settings = new()
            {
                Enabled = true, HeartbeatDeadlineSeconds = 0, LeaseSeconds = 60,
                Runners = new() { ["east"] = Entry(), ["west"] = Entry() },
            };
            Directory = new(new PhoneHomeTestHost.RecordingLocalClient(), Options.Create(Settings),
                _services.GetRequiredService<IServiceScopeFactory>(), Clock);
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
            live.RunnerId.ShouldBe(request.RunnerId);
            live.RunnerStoreId.ShouldBe(request.RunnerStoreId);
            live.Epoch.ShouldBe(ticket.Epoch);
            Directory.MarkRecovered(live);
            return new(Directory, live, socket, live.ReceiveLoopAsync(ct),
                Wire(ticket).Deserialize<PhoneHomeRegistrationResponse>(PhoneHomeFraming.Json)!);
        }

        public async ValueTask DisposeAsync()
        {
            await ((IHostedService)Directory).StopAsync(CancellationToken.None);
            await _services.DisposeAsync();
        }
    }

    private sealed record Link(PhoneHomeRunnerDirectory Directory, PhoneHomeLiveConnection Live,
        PhoneHomeTestWebSocket Socket, Task Loop, PhoneHomeRegistrationResponse Ticket) : IAsyncDisposable
    {
        public PhoneHomeTestWebSocket CreateSender(Action? sent = null)
        {
            var ids = new HashSet<Guid>();
            return new()
            {
                AfterSend = (_, frame, _) =>
                {
                    frame.Kind.ShouldBe(PhoneHomeFrameKind.Heartbeat);
                    frame.Epoch.ShouldBe(Live.Epoch);
                    ids.Add(frame.RequestId).ShouldBeTrue();
                    Socket.Enqueue(frame);
                    sent?.Invoke();
                    return Task.CompletedTask;
                },
            };
        }

        public async Task ReceiptAsync(Sample? expected, CancellationToken ct)
        {
            await BarrierAsync(ct);
            await CheckCatalogueAsync(expected, ct);
        }

        public async Task CheckCatalogueAsync(Sample? expected, CancellationToken ct)
        {
            var rows = await SessionRunnerCatalogue.ListAsync(Directory, null, new(), null, ct);
            Check(Wire(rows.Single(r => r.RunnerId == "east")), expected);
            Directory.GetLiveStoreId("east").ShouldBe(Live.RunnerStoreId);
        }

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
