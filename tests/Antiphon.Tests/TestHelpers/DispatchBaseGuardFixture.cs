using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

internal static class DispatchBaseGuardFixture
{
    /// <summary>
    /// Runs <paramref name="onAcquired"/> once, the first time the repository mutation lease is
    /// taken. That is exactly the window between the dispatcher's pre-lease base observation and
    /// the locked claim, so a test can move the base under the claim deterministically.
    /// </summary>
    internal sealed class LeaseHook(IRepositoryMutationLease inner, Func<Task> onAcquired)
        : IRepositoryMutationLease
    {
        private int _fired;

        public async Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
                await onAcquired();
            return await inner.TryAcquireAsync(repository, owner, ct);
        }

        public bool Owns(RepositoryLease lease, string commonDirectory) =>
            inner.Owns(lease, commonDirectory);
    }

    internal static ServiceProvider CreateProvider(
        string connectionString,
        string worktreeBase,
        string defaultBranch = "master",
        Func<Task>? onLeaseAcquired = null,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null,
        LandDeliveryBoundary? boundary = null,
        ILandingGit? git = null,
        TimeProvider? clock = null,
        int? maxCandidates = null,
        int? maxGitCommands = null,
        ISessionRunnerDirectory? runners = null, bool? cardBranchNames = null, IVerificationWorkspaceDirectory? verificationWorkspaces = null, Func<IServiceProvider, IWorktreeManager>? worktreeFactory = null,
        Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        if (worktreeFactory is not null) services.AddScoped<IWorktreeManager>(worktreeFactory);
        if (verificationWorkspaces is not null) services.AddSingleton(verificationWorkspaces);
        services.AddLogging();
        if (git is not null) services.AddSingleton(git);
        if (onLeaseAcquired is not null)
        {
            // Registered BEFORE the graph so its TryAdd keeps this decorator. The hook fires once,
            // after the pre-lease base observation and before the locked claim reads the route.
            services.AddSingleton<IRepositoryMutationLease>(sp =>
                new LeaseHook(new RepositoryMutationLease(sp.GetRequiredService<ILandingGit>()), onLeaseAcquired));
            services.TryAddSingleton<ILandingGit, LandingGit>();
        }

        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseNpgsql(connectionString);
            if (interceptor is not null) o.AddInterceptors(interceptor);
        });
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        var delegation = new DelegationSettings { MaxConcurrentTasks = 512 };
        if (cardBranchNames is bool enabled) typeof(DelegationSettings).GetProperty("CardBranchNames")?.SetValue(delegation, enabled);
        services.AddSingleton(Options.Create(delegation));
        if (runners is not null)
        {
            services.AddSingleton(runners);
            services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<SourceLandingAdmission>();
        }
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
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = worktreeBase,
            WorktreeAddTimeoutSeconds = 180,
            DefaultBranch = defaultBranch,
            WorktreeBaseMaxCandidates = maxCandidates ?? 16,
            WorktreeBaseMaxGitCommands = maxGitCommands ?? 128,
        });
        services.AddSingleton<CompletionNoteFlushQueue>();
        services.AddSingleton<LandDeliveryBoundary>(boundary ?? new LandDeliveryBoundary());
        services.AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>();
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}