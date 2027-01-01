using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Supervision;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

// Only inherited, parent-owned test configuration enters this graph. It starts the real
// recovery host; neither turn-end events nor an in-memory capture notification are supplied.
internal static class UnifiedRecoveryProbe
{
    public static async Task<int> RunAsync(ProbeConfig config)
    {
        // The parent sizes its reach wait from this deadline, so a child stall ends here and
        // reaches the parent as an exit with this stderr, never as a parent-side poll timeout.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(config.DeadlineSeconds));
        var ct = deadline.Token;
        ProbeLog.Phase($"run-start deadline={config.DeadlineSeconds}s barrier={config.Barrier ?? "none"}");
        using var expired = ct.Register(() => ProbeLog.Phase("deadline-expired"));
        var observedId = config.DeliveryId;
        var crossed = new HashSet<string>();
        async Task BarrierAsync(string point, Guid id, CancellationToken token)
        {
            if (id != config.DeliveryId) observedId = id;
            lock (crossed)
                if (crossed.Add(point)) ProbeLog.Phase("point " + point);
            if (point == config.StallPoint)
            {
                // A stall without a marker: the shape of run d88de419's unexplained reach timeout.
                Console.Error.WriteLine("probe stall " + point);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (point != config.Barrier) return;
            await WriteMarkerAsync(config, point, observedId, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(new ProbeLog()));
        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseNpgsql(config.ConnectionString).WithProbeModel();
            if (config.FailPublishCommit) o.AddInterceptors(new OutcomeRefusal(config));
        });
        var clock = new ProbeClock(config.ClockOffsetSeconds);
        var settings = Options.Create(new ChannelOutboundSettings
            { UnifiedRecoveryEnabled = true, ScanIntervalSeconds = 1,
                LeaseSeconds = config.ConverterAgentId == Guid.Empty ? 300 : 60 });
        if (config.ConverterAgentId != Guid.Empty)
            settings.Value.Profiles["crash-pdf"] = new ChannelOutboundProfile
            {
                ProjectId = config.ProjectId, AgentId = config.ConverterAgentId, PromptFile = "convert.md",
                Trigger = ChannelOutboundTrigger.EveryAgentReply, TimeoutSeconds = 300,
            };
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(settings);
        services.AddSingleton(Options.Create(new ChannelBridgeSettings
            { Enabled = true, MachineTurnTextOrigins = [QueuedMessageOrigin.Check] }));
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new AntiphonMessagingOptions()));
        services.AddSingleton<IEventBus, ProbeEventBus>();
        using var kafka = new KafkaAntiphonMessagingProducer(Options.Create(new AntiphonMessagingOptions
            { BootstrapServers = config.BootstrapServers!, OutboundTopic = config.Topic! }));
        services.AddSingleton<IAntiphonMessagingProducer>(new EntryProducer(kafka, BarrierAsync, config.DeliveryId));
        var files = new ChannelOutboundFileStore(config.StoreRoot) { ProbeBarrierAsync = BarrierAsync };
        services.AddSingleton<IChannelOutboundFileStore>(files);
        services.AddSingleton<IChannelReplyAttachmentReader, ChannelReplyAttachmentReader>();
        services.AddScoped<ChannelReplyPreparation>();
        services.AddScoped<OutboundConversionTaskRunner>(sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var tasks = new AgentTaskService(new AgentTaskStore(db),
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [config.WorkspaceRoot] }),
                new ProbeEventBus(), new RefusingSessionStopper(), clock, NullLogger<AgentTaskService>.Instance);
            return new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks) { ProbeBarrierAsync = BarrierAsync };
        });
        services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<ChannelOutboundService>(sp =>
        {
            var service = ActivatorUtilities.CreateInstance<ChannelOutboundService>(sp);
            service.ProbeBarrierAsync = BarrierAsync;
            return service;
        });
        services.AddScoped<IChannelReplyStore, ChannelReplyStore>();
        services.AddScoped<IChannelOutboundDiscoveryStore, ChannelOutboundDiscoveryStore>();
        services.AddSingleton<ChannelReplyDispatcher>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IChatChannelStore, Antiphon.Server.Infrastructure.Data.ChatChannelStore>(); services.AddScoped<ChatChannelService>();
        services.AddSingleton<ChannelOutboundDiscoveryService>();
        services.AddSingleton<ChannelOutboundWorkCursor>();
        services.AddScoped<ChannelOutboundDeliveryPump>(sp => ChannelOutboundPumpTestFactory.Create(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<OutboundConversionTaskRunner>(), files,
            sp.GetRequiredService<IAntiphonMessagingProducer>(),
            sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>(), clock,
            sp.GetRequiredService<ILogger<ChannelOutboundDeliveryPump>>(), settings,
            sp.GetRequiredService<ChannelReplyPreparation>(),
            cursor: sp.GetRequiredService<ChannelOutboundWorkCursor>(), barrier: BarrierAsync));
        await using var provider = services.BuildServiceProvider();
        // The real host's three cycles a tenth of the 1 s scan interval apart. Nothing between them waits on wall
        // time (a retry is RetryDelaySeconds, 30 s, away; leases and deadlines read the clock, which is unchanged),
        // so 100 ms apart they do what they do 1 s apart, about 1.8 s sooner per probe.
        using var host = new ChannelOutboundHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<ChannelOutboundHostedService>>(),
            clock.WithTimerScale(0.1), settings);
        var cycles = 0;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.CycleCompletedAsync = async token =>
        {
            if (config.FailPublishCommit && File.Exists(config.MarkerPath))
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            ProbeLog.Phase("cycle " + ++cycles);
            if (cycles == 3) completed.TrySetResult();
        };
        await host.StartAsync(ct);
        ProbeLog.Phase("host-started");
        try { await completed.Task.WaitAsync(ct); }
        finally
        {
            // Its own bounded stop, never the deadline token (already cancelled after a stall), so the cycle in flight
            // ends before the provider and producer are disposed: in the test process as in a child. After a deadline
            // the bound is short, so a stalled child still exits well inside the parent's startup-and-exit margin.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(ct.IsCancellationRequested ? 2 : 10));
            await host.StopAsync(stop.Token);
            // StopAsync gives up quietly at its bound; a cycle still running would outlive the graph.
            if (host.ExecuteTask is { IsCompleted: false })
            {
                ProbeLog.Phase("stop-timeout");
                throw new InvalidOperationException("The recovery host's cycle did not stop within its bound.");
            }
        }
        return 0;
    }

    internal static async Task WriteMarkerAsync(ProbeConfig config, string point, Guid id, CancellationToken ct)
    {
        var process = Process.GetCurrentProcess();
        var assembly = typeof(UnifiedRecoveryProbe).Assembly;
        var marker = JsonSerializer.SerializeToUtf8Bytes(new
        {
            point, deliveryId = id, pid = process.Id, startedAt = process.StartTime.ToUniversalTime(),
            nativeStart = NativeStart(process),
            mvid = assembly.ManifestModule.ModuleVersionId,
            build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            expectedSourceSha = config.ExpectedSourceSha,
        });
        await using (var file = new FileStream(config.MarkerPath + ".tmp", FileMode.Create,
            FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        {
            await file.WriteAsync(marker, ct);
            file.Flush(true);
        }
        File.Move(config.MarkerPath + ".tmp", config.MarkerPath);
    }

    private static string NativeStart(Process process)
    {
        // Linux: the kernel start tick. Process.StartTime rebuilds UTC from a sampled uptime, so the parent and
        // this child can disagree. macOS has no /proc; both sides read StartTime there, and on Windows.
        if (!OperatingSystem.IsLinux())
            return process.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var stat = File.ReadAllText($"/proc/{process.Id}/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[19];
    }

    private sealed class EntryProducer(IAntiphonMessagingProducer inner,
        Func<string, Guid, CancellationToken, Task> barrier, Guid id) : IAntiphonMessagingProducer
    {
        public async Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            await barrier("producer-entered", id, cancellationToken);
            await inner.SendAsync(reply, cancellationToken);
        }
    }

    private sealed class OutcomeRefusal(ProbeConfig config) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            // Only the accepted-outcome transaction. Capture and lease commits remain real.
            if (eventData.Context!.ChangeTracker.Entries<Antiphon.Server.Domain.Entities.ChannelOutboundDelivery>()
                .Any(e => e.Entity.State == ChannelOutboundDeliveryState.Published))
            {
                var id = eventData.Context.ChangeTracker.Entries<Antiphon.Server.Domain.Entities.ChannelOutboundDelivery>()
                    .Single(e => e.Entity.State == ChannelOutboundDeliveryState.Published).Entity.Id;
                await WriteMarkerAsync(config, "outcome-refused", id, cancellationToken);
                throw new IOException("Injected accepted-outcome commit refusal.");
            }
            return result;
        }
    }
}
