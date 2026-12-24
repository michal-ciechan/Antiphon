using Antiphon.Tests.Application;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// The linked ProductionRunnerGuardAssemblyHook runs at order 0, before database initialization.
internal static partial class AssemblyHooks
{
    // The classes share one PostgreSQL server, and most of them share its default database. Four is the widest limiter they carry.
    [Before(TestDiscovery)]
    public static void LimitConcurrentTests(BeforeTestDiscoveryContext context) =>
        context.Settings.Parallelism.MaximumParallelTests ??= 4;

    // These readiness cases run git init, or ask git about an existing directory. The other cases of the class start no process.
    private static readonly string[] GitReadinessCases =
    [
        nameof(ProjectReadinessTests.directory_ok_when_path_exists),
        nameof(ProjectReadinessTests.git_repository_warning_when_plain_directory),
        nameof(ProjectReadinessTests.git_repository_ok_when_toplevel),
        nameof(ProjectReadinessTests.git_repository_warning_when_subdirectory),
        nameof(ProjectReadinessTests.agent_counts_a_path_matched_agent_on_another_board),
        nameof(ProjectReadinessTests.delegation_root_empty_list_is_warning),
        nameof(ProjectReadinessTests.delegation_root_matching_root_is_ok),
        nameof(ProjectReadinessTests.delegation_root_non_matching_root_is_warning),
        nameof(ProjectReadinessTests.orchestrator_workspace_warns_when_declared_orchestrator_runs_in_the_checkout),
        nameof(ProjectReadinessTests.orchestrator_workspace_ok_when_acknowledged),
        nameof(ProjectReadinessTests.orchestrator_workspace_warns_dedicated_unapproved_when_cli_flag_is_absent),
        nameof(ProjectReadinessTests.can_dispatch_ignores_delegation_root_and_optional_rows),
    ];

    [Before(Assembly, Order = 1)]
    public static Task InitializeAsync(AssemblyHookContext context)
    {
        // Check each limiter in the assembly that owns it. Git is the only child process here.
        foreach (var type in new[] { typeof(ProjectReadinessBatchTests), typeof(ProjectSetupServiceTests), typeof(ProjectSetupValidationTests) })
            if (!Attribute.IsDefined(type, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)))
                throw new InvalidOperationException($"{type.Name} must carry [ParallelLimiter<GitProcessSpawnLimit>].");
        foreach (var name in GitReadinessCases)
            if (!Attribute.IsDefined(typeof(ProjectReadinessTests).GetMethod(name)!, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>)))
                throw new InvalidOperationException($"{nameof(ProjectReadinessTests)}.{name} must carry [ParallelLimiter<GitProcessSpawnLimit>].");
        // ProjectCascadeForeignKeyTests uses the bridge queue.
        return WebTestAssemblyBootstrap.InitializeAsync(context, warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel);
    }

    [After(Assembly)]
    public static Task DisposeAsync() => WebTestAssemblyBootstrap.DisposeAsync();
}
