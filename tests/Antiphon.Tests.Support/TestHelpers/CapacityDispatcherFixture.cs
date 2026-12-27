using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A dispatcher over a real database with capacity recovery switched on. The capacity tests use it, and so do tests of other
/// areas that need a dispatcher with admission waits.
/// </summary>
internal static class CapacityDispatcherFixture
{
    internal static AgentTaskDispatcher CreateDispatcher(
        string connectionString, IInterceptor? interceptor = null) =>
        CreateDispatcherProvider(connectionString, interceptor).CreateScope().ServiceProvider
            .GetRequiredService<AgentTaskDispatcher>();

    internal static ServiceProvider CreateDispatcherProvider(
        string connectionString, IInterceptor? interceptor = null, TimeProvider? timeProvider = null,
        DeliveryVerificationSettings? deliveryVerification = null,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseNpgsql(connectionString);
            if (interceptor is not null)
                o.AddInterceptors(interceptor);
        });
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(timeProvider ?? TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings
        {
            DeliveryVerification = deliveryVerification ?? new(),
            CapacityRecovery = new CapacityRecoverySettings
            {
                Enabled = true,
                AdmissionIntervalSeconds = 1,
                JitterSeconds = 0,
                MaxEpisodeAttempts = 3,
            },
        }));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            PoolReservedForCallerMinutes = 2,
            PoolIdleRetireMinutes = 5,
            PoolMaxIdlePerDirectory = 3,
            MaxConcurrentTasks = 6,
        }));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<CompletionNoteFlushQueue>();
        services.AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-c412-task-wt"),
        });
        services.AddSingleton<CapacityRecoveryService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
        services.AddScoped<IRoutingPinStore, RoutingPinStore>();
        services.AddScoped<RoutingPinService>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IComplexityChainStore, ComplexityChainStore>();
        services.AddScoped<ComplexityRoutingService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
