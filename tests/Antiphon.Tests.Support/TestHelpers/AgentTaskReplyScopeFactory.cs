using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The reply service is a singleton that opens a DI scope per operation. This supplies what it resolves over the database
/// the caller names: a real DbContext, a real queue and the settle path's collaborators.
/// </summary>
internal class AgentTaskReplyScopeFactory : IServiceScopeFactory, IServiceScope, IServiceProvider
{
    private readonly ServiceProvider _provider;
    private readonly bool _freshScopes;

    /// <summary>Records what the settle path asked to stop — the ephemeral-cleanup assertion.</summary>
    /// <remarks>Its kills close the session row like the real stopper does (CARD-0691 D-3).</remarks>
    public RecordingSessionStopper Stopper { get; }

    /// <param name="worktreeRoot">Where worktrees go; a folder shared by all callers when null.</param>
    public AgentTaskReplyScopeFactory(
        string connectionString,
        string? worktreeRoot = null,
        SupervisionSettings? supervision = null,
        DelegationSettings? delegation = null,
        bool routingPins = false,
        RecordingGitWorkspaceService? gitSpy = null,
        Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor? saveInterceptor = null,
        LandDeliveryBoundary? boundary = null,
        Action<IServiceCollection>? configureServices = null,
        bool freshScopes = false,
        bool registerReplies = false)
    {
        _freshScopes = freshScopes;
        Stopper = new RecordingSessionStopper { StopsSessionsIn = connectionString };
        var services = new ServiceCollection();
        services.AddLogging();
        if (boundary is not null) services.AddSingleton<LandDeliveryBoundary>(boundary);
        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseNpgsql(connectionString);
            if (saveInterceptor is not null)
                o.AddInterceptors(saveInterceptor);
        });
        services.AddSingleton<Antiphon.Server.Application.Interfaces.IEventBus, MockEventBus>();
        services.AddSingleton(Options.Create(supervision ?? new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(delegation ?? new DelegationSettings()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddApiErrorRecoveryPersistence();
        services.AddSingleton<ApiErrorRecoveryService>();
        // Production (Program.cs) registers CapacityRecoveryService unconditionally.
        services.AddSingleton<CapacityRecoveryService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
        // The settle path's collaborators: merge-back, the Merge-task spawner, ephemeral cleanup.
        services.AddSingleton<Antiphon.Server.Application.Interfaces.IDelegateSessionStopper>(Stopper);
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        if (registerReplies) services.AddSingleton<AgentTaskReplyService>();
        if (routingPins)
        {
            services.AddScoped<IRoutingPinStore, RoutingPinStore>();
            services.AddScoped<RoutingPinService>();
        }
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<AgentFilesService>();
        services.TryAddScoped<IAgentFilesStore, AgentFilesStore>();
        services.AddScoped<IWorkspaceProgressProbe>(sp => sp.GetRequiredService<AgentFilesService>());
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = worktreeRoot ?? Path.Combine(Path.GetTempPath(), "antiphon-reply-wt"),
            WorktreeStaleAfterDays = 7,
            WorktreeJanitorIntervalHours = 24,
        }, workspaceGit: gitSpy);
        services.AddSingleton(Options.Create(new DeliverablesSettings
        {
        }));
        services.AddSingleton<DeliverableBundleService>();
        configureServices?.Invoke(services);
        _provider = services.BuildServiceProvider();
    }

    /// <summary>
    /// One shared scope by default, so every pass sees one change tracker. <c>freshScopes</c> gives each pass its
    /// own scope and context, as the singleton service has in production (CARD-2712 later-pass checks).
    /// </summary>
    public IServiceScope CreateScope() => _freshScopes ? _provider.CreateScope() : this;
    public IServiceProvider ServiceProvider => _provider;
    public object? GetService(Type serviceType) => _provider.GetService(serviceType);
    public void Dispose() { }
}
