using System.Reflection;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.Invariants;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here, so this
/// assembly owns the hooks its tests relied on in Antiphon.Tests: no inherited pty backend here, the
/// checkpoint temp sweep and selected-roster record its CheckpointTestBase classes need, and the
/// linked LibGit2ConfigIsolationAssemblyHook (libgit2 config isolation, GIT_CONFIG_NOSYSTEM for git
/// children). Nothing here boots the server, touches the database or relaunches this
/// assembly as a worker, so there is no ProductionRunnerGuard, TestDbFixture lifecycle or TestWorkerModes.
/// </summary>
internal static class AssemblyHooks
{
    [Before(HookType.Assembly)]
    public static void Initialize(AssemblyHookContext context)
    {
        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        // The lane rows ProcessSpawnLimitTests held while these classes were in Antiphon.Tests.
        RequireLimiter<ProcessSpawnLimit>(typeof(BuildSlotScriptTests), typeof(LiveLaneFingerprintTests), typeof(LiveLaneFingerprintInvariantTests));
        // Its only children are git (the seeded repositories and the HEAD and restore drift), each in the case's own
        // repository; the row and validate verbs run in process (unit 20). No port, no change to this process's directory,
        // and no file this process wrote is exec'd.
        foreach (var method in typeof(RunCheckpointSourceScriptTests).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            if (method.IsDefined(typeof(TestAttribute)))
                RequireLimiter<ScriptModelSpawnLimit>(method);
        CheckpointTempSweepAssemblyHook.Sweep();
        CheckpointTempSweepAssemblyHook.RecordSelectedRoster(context);
    }

    private static void RequireLimiter<TLimit>(params MemberInfo[] members) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var member in members)
            if (!Attribute.IsDefined(member, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{member.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
