using System.Reflection;
using Antiphon.Tests.Invariants;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1729 decision 4. A <c>[Before(Assembly)]</c> in another assembly does not run here. The linked
/// LibGit2ConfigIsolationAssemblyHook isolates the libgit2 configuration and sets GIT_CONFIG_NOSYSTEM for git children, and
/// this hook checks the lanes that decide the run time. No class here starts a pty, uses the checkpoint temp folders, boots
/// the server or relaunches this assembly, so the other hooks of Antiphon.Tests have nothing to do.
/// </summary>
internal static class AssemblyHooks
{
    [Before(HookType.Assembly)]
    public static void Initialize()
    {
        RequireLimiter<RepositoryReaderSpawnLimit>(typeof(IncrementalSelectionSoundnessInvariantTests));
        // Their only children are git, in repositories the case owns; the evidence policy, the publisher, the promoter and the
        // release cut run in process. On the strict lane they were most of this suite's serial time, and the master nightly
        // runs the suite as one launch of at most 60 minutes.
        RequireLimiter<GitProcessSpawnLimit>(typeof(EvidenceApprovedFixtureGuardTests), typeof(EvidenceDeletionGuardTests),
            typeof(EvidenceDiffGuardTests), typeof(EvidenceGitFixtureTests), typeof(EvidenceSupplementalDeletionGuardTests),
            typeof(C1733AllocatorFixtureTests), typeof(ChangeAwareReleaseTests), typeof(ReleaseGateAuthorityContractTests),
            typeof(ReleaseGatePublicationAuthorityTests), typeof(ReleaseGateStatusTests), typeof(ReleasePromoteTests), typeof(ReleasePublishTests),
            typeof(ReleaseTagAllocatorTests));
    }

    private static void RequireLimiter<TLimit>(params MemberInfo[] members) where TLimit : TUnit.Core.Interfaces.IParallelLimit, new()
    {
        foreach (var member in members)
            if (!Attribute.IsDefined(member, typeof(ParallelLimiterAttribute<TLimit>)))
                throw new InvalidOperationException($"{member.Name} must carry [ParallelLimiter<{typeof(TLimit).Name}>].");
    }
}
