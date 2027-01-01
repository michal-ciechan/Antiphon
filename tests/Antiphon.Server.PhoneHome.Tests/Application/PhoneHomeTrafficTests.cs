using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class PhoneHomeTrafficTests
{
    [Test]
    public async Task Connected_runner_logs_negotiation_and_resets_size_counters_each_hour()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var root = Directory.CreateTempSubdirectory("phone-traffic-");
        try
        {
            var settings = new PhoneHomeSettings
            {
                Enabled = true, RunnerId = host.AllowedRunnerId, ServerOrigin = host.Http.BaseAddress!.ToString(),
                SecretPath = Path.Combine(root.FullName, "secret"), StoreIdPath = Path.Combine(root.FullName, "store"),
                CapacityStatePath = Path.Combine(root.FullName, "capacity"),
            };
            await File.WriteAllTextAsync(settings.SecretPath, host.Secret);
            var logs = new CapturingLoggerProvider();
            using var factory = LoggerFactory.Create(b => b.AddProvider(logs));
            var clock = new FakeTimeProvider();
            var options = new SessionRunnerSettings { SessionLogPath = root.FullName };
            await using var runtime = new SessionRunnerRuntime(Options.Create(options), NullLogger<SessionRunnerRuntime>.Instance);
            var id = Guid.NewGuid();
            var session = new SessionRunnerRuntime.RunnerSession(id, options, runtime.EventHubForTest, NullLogger.Instance);
            session.ArmPtyReadForTest(clock.GetUtcNow().UtcDateTime, null);
            runtime.AdoptSessionForTests(session);
            session.OutputForTest(1, new string('x', 64_000));
            var adapter = new PhoneHomeRuntimeAdapter(runtime, new("test", null, DateTime.UtcNow, DateTime.UtcNow));
            using var service = new PhoneHomeConnectionService(Options.Create(settings), new PhoneHomeAdoptionGate(),
                new PhoneHomeCommandDispatcher(adapter, settings), runtime, new HttpFactory(), clock,
                factory.CreateLogger<PhoneHomeConnectionService>());
            using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
            var connection = service.RunConnectionAsync(stop.Token);
            try
            {
                var live = await host.WaitLiveAsync(adoptedEpoch: () => service.Epoch);
                await live.RequestAsync(PhoneHomeOperation.Health, null, stop.Token);
                var connected = logs.Entries.Single(l => l.Message.Contains(" connected"));
                connected["Protocol"].ShouldBe(PhoneHomeEventPayload.TranscriptProtocol);
                connected["Deflate"].ShouldBe(true);
                session.OutputForTest(2, "private-paint");
                (await live.Events.ReadAsync(stop.Token)).Release();
                var reply = await live.RequestAsync(PhoneHomeOperation.Snapshot, new { sessionId = id }, stop.Token);
                reply.Kind.ShouldBe(PhoneHomeFrameKind.Result);
                var size = JsonSerializer.SerializeToUtf8Bytes(reply, PhoneHomeFraming.Json).Length;
                size.ShouldBeGreaterThan(64_000);
                CapturedLog[] Hours() => logs.Entries.Where(l => l["WireBytes"] is not null).ToArray();
                Hours().ShouldBeEmpty();
                for (var hour = 1; hour <= 2; hour++)
                {
                    clock.Advance(TimeSpan.FromHours(1));
                    await live.RequestAsync(PhoneHomeOperation.Health, null, stop.Token);
                    await PhoneHomeHostedRunner.UntilAsync(() => Hours().Length == hour, "hourly totals");
                }
                var first = Hours()[0];
                first["Events"].ShouldBe(1L);
                first["LargestJsonBytes"].ShouldBe(size);
                ((long)first["JsonBytes"]!).ShouldBeGreaterThan(size);
                var wire = (long)first["WireBytes"]!;
                wire.ShouldBeLessThan(size / 2);
                ((long)first["LargestFrameBytes"]!).ShouldBeInRange(1, wire - 1);
                first.Message.ShouldContain("Snapshot=0/1/");
                first.Message.ShouldContain("SessionOutput=1/1/");
                first.Message.ShouldNotContain("private-paint");
                Hours()[1]["Events"].ShouldBe(0L);
                Hours()[1].Message.ShouldNotContain("Snapshot");
            }
            finally
            {
                stop.Cancel();
                await connection;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class HttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Test]
    public async Task Moving_screens_and_live_events_fit_the_wire_budget_without_changing_delivery()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        var legacy = await MeasureAsync(host, protocol: false, deflate: false);
        var plain = await MeasureAsync(host, protocol: true, deflate: false);
        var negotiated = await MeasureAsync(host, protocol: true, deflate: true);
        plain.ShouldBeGreaterThan(2_000_000);
        legacy.ShouldBe(plain);
        negotiated.ShouldBeLessThan(plain / 2);
    }

    private static async Task<long> MeasureAsync(PhoneHomeTestHost host, bool protocol, bool deflate)
    {
        var ticket = await host.RegisterAsync();
        PhoneHomeWireStream? wire = null;
        using var http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            PlaintextStreamFilter = (context, _) =>
                ValueTask.FromResult<Stream>(wire = new PhoneHomeWireStream(context.PlaintextStream)),
        });
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader(PhoneHomeProtocol.TicketHeader, ticket.Ticket);
        if (protocol) socket.Options.AddSubProtocol(PhoneHomeEventPayload.TranscriptProtocol);
        if (deflate) socket.Options.DangerousDeflateOptions = new() { ClientContextTakeover = false, ServerContextTakeover = false };
        using var stop = new CancellationTokenSource(LoadTimeoutBounds.PhoneHomeSignalWait);
        var ct = stop.Token;
        await socket.ConnectAsync(host.ConnectUri, http, ct);
        socket.SubProtocol.ShouldBe(protocol ? PhoneHomeEventPayload.TranscriptProtocol : null);
        var live = await host.WaitLiveAsync(epoch: ticket.Epoch);
        const int limit = PhoneHomeProtocol.DefaultMaxMessageUtf8Bytes;
        var writer = new PhoneHomeConnectionWriter(socket, limit);
        var start = wire!.Written;
        var session = Guid.NewGuid();
        var now = DateTimeOffset.UnixEpoch;
        var source = new HostLoadSource("runner", Guid.NewGuid(), Guid.NewGuid(), 1);
        var processes = Enumerable.Range(1, 10).Select(i => new HostLoadProcess("worker", session, i, 500_000_000)).ToArray();
        var load = new HostLoadSample { Source = source, SampledAt = now, Processes = processes, CpuPercent = 35 };
        var stats = new RunnerHostStatsDto(now, 5, 60, 24,
            new(35, 11, 9, 8, 4_000_000, 5_000_000, 9_000_000, 0, 0, [], 10,
                processes.Select(p => new RunnerHostProcessDto(p.Name, session.ToString(), p.CpuPercent, 500_000_000)).ToArray()),
            new Dictionary<string, RunnerHostWindowRollups>(), new(3, 6, 1, 45000));
        var beat = new PhoneHomeCapacityHeartbeat(10, HostStats: stats);
        await HeartbeatAsync(beat);
        await HeartbeatAsync(beat with
        {
            WorkspaceSlotPool = new(3, 10) { QuarantinedBytes = 40_000_000_000 },
            WorkspaceSlotTransitions = [new("ws-01", 1, "Preparing", now, 4)],
        });
        await ReplyAsync(PhoneHomeOperation.HostLoadHistory, new HostLoadHistoryPage(1, source, [load], [], null, false, true));

        // The PTY mirrors 256–512 Ki characters. Each changed poll includes the overlapping raw tail.
        var screen = new StringBuilder();
        var random = new Random(2909);
        string Paint(int i) => $"\u001b[2K\u001b[{i % 40};1H\u001b[38;5;{i % 256}m⠋ Working {i}  {random.NextInt64():x16}  \u001b[0m\r\n";
        for (var i = 0; screen.Length < 320_000; i++) screen.Append(Paint(i));
        for (var i = 1; i <= 4; i++)
        {
            screen.Append(Paint(i));
            await ReplyAsync(PhoneHomeOperation.Snapshot, new RunnerSnapshotDto(session, screen.ToString(),
                $"Working {i}", i, now.UtcDateTime));
        }
        await ReplyAsync(PhoneHomeOperation.Buffer, new RunnerBufferDto(session, screen.ToString()[^240_000..], 4));

        var hub = new SessionRunnerEventHub();
        var reader = hub.Subscribe(ct);
        var sentAt = Stopwatch.GetTimestamp();
        var before = wire.Written;
        for (var i = 1; i <= 1250; i++)
            hub.Publish(SessionRunnerEventNames.SessionOutput, new RunnerOutputEvent(session, i, Paint(i)));
        var rows = new List<RunnerServerSentEvent>();
        while (reader.TryRead(out var item)) rows.Add(item);
        foreach (var row in rows) await writer.SendEventsAsync(ticket.Epoch, [row], ct);
        Console.WriteLine($"Output count={rows.Count} payload={rows.Sum(r => Encoding.UTF8.GetByteCount(r.Json))} wire={wire.Written - before} ms={Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds:F1}");
        var prompts = Enumerable.Range(1, 12).Select(i => new RunnerTranscriptEvent(session, i, TranscriptKinds.UserPrompt,
            $"uuid-{i}", null, now, "user", $"Show the next test result {i} 😃", null, null, null, null, null)).ToArray();
        foreach (var prompt in prompts) hub.Publish(SessionRunnerEventNames.SessionTranscript, prompt);
        before = wire.Written;
        for (var i = 0; i < prompts.Length; i++)
            await writer.SendEventsAsync(ticket.Epoch, [await reader.ReadAsync(ct)], ct);
        Console.WriteLine($"Transcript count={prompts.Length} payload={prompts.Sum(p => JsonSerializer.SerializeToUtf8Bytes(p).Length)} wire={wire.Written - before}");
        foreach (var row in rows)
        {
            var received = await live.Events.ReadAsync(ct);
            received.Frame.Payload!.Value.GetRawText().ShouldBe(row.Json);
            received.Release();
        }
        foreach (var prompt in prompts)
        {
            var received = await live.Events.ReadAsync(ct);
            received.Frame.Payload!.Value.Deserialize<RunnerTranscriptEvent>().ShouldBe(prompt);
            received.Release();
        }
        live.AccountingSnapshot().ReleasedEvents.ShouldBe(rows.Count + prompts.Length);
        var total = wire.Written - start;
        Console.WriteLine($"protocol={protocol} deflate={deflate} wire={total}");
        return total;

        async Task HeartbeatAsync(PhoneHomeCapacityHeartbeat sample) =>
            await SendAsync(new(PhoneHomeFrameKind.Heartbeat, ticket.Epoch, Guid.NewGuid(),
                Payload: JsonSerializer.SerializeToElement(sample, PhoneHomeFraming.Json)));

        async Task ReplyAsync<T>(PhoneHomeOperation operation, T dto)
        {
            var reply = live.RequestAsync(operation, new { sessionId = session }, ct);
            var request = await PhoneHomeFraming.ReadFrameAsync(socket, limit, ct);
            var payload = JsonSerializer.SerializeToElement(dto, PhoneHomeFraming.Json);
            await SendAsync(new(PhoneHomeFrameKind.Result, ticket.Epoch, request!.RequestId, operation, payload));
            JsonElement.DeepEquals((await reply).Payload!.Value, payload).ShouldBeTrue();
        }

        async Task SendAsync(PhoneHomeFrame frame)
        {
            var offset = wire.Written;
            await writer.SendAsync(frame, ct);
            Console.WriteLine($"{frame.Operation?.ToString() ?? frame.Kind.ToString()} payload={PhoneHomeEventPayload.Measure(frame.Payload)} json={JsonSerializer.SerializeToUtf8Bytes(frame, PhoneHomeFraming.Json).Length} wire={wire.Written - offset}");
        }
    }
}
