using Antiphon.Server.Application.Dtos;

namespace Antiphon.Tests.TestHelpers;

internal static class WorktreeCleanupFixture
{
    internal static WorktreeCleanupCapture Capture(int code) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        DateTime.UtcNow, new("worktree remove", 128, "git_exit_128", null, DateTime.UtcNow, true),
        new(WorktreeLockStatus.Unavailable, "InsufficientPrivileges", DateTime.UtcNow, []),
        new(WorktreeLockStatus.Partial, "Observed", Enumerable.Range(0, 65).Select(i =>
            new WorktreeNativeObservation("DeleteAccessOpen", new string('\u00e9', 180) + "/" + i, DateTime.UtcNow,
                i != 64, i == 64 ? code : null, true)).ToArray()));
}
