# Why Windows could not delete the failed journal's repository

Run `0f06bca6`, group `server-worktree-cleanup-all-group-7`, failed at
`886848cee520617220d77cbe670f5cad3fd7d460`. On 30c the single C1076
replacement-failure case reproduced `0x80070020` in `ScratchGitRepo.Dispose`.
The test removed the JSON file under `children` while its journal still held
the exclusive stream under `child-locks`. A using declaration now closes that
stream before repository cleanup, even if an assertion throws.

## Introducing commit/card

The test predates the lock. CARD-2799 and CARD-2784 S1 added it in
`a7278bda0bcafb882a8ede32cbaa2d4f5b94b9e2`. The failed update preserves
the start intent and leaves ownership with the caller. Commit
`410f5a7831f136ac830dc3e3736b214e5da96f28` made scratch cleanup report
the sharing violation that the fixture previously swallowed.

## Approving reviews

The [CARD-2799 review history](2026-12-28-why-missed-verifier-root-exit.md#approving-reviews)
records Interim review `d2199bf5` with findings and no recorded Full approval.
[CP-2](../superpowers/plans/2026-12-27-container-recovery.md#checkpoints)
included `RepositoryMutationLeaseTests` on Linux.

For the cleanup change, Full review `d55b89d8` reported the repair clean
after correcting a Windows witness. It ran the invariants assembly,
`CheckpointTempScopeTests`, `CheckpointRecoveryWindowsTests`,
`StartRefGitDirectoryCleanupTests`, `IsolatedSessionRunnerTeardownTests`
and `WindowsUnitPlatformAdmissionInvariantTests` on Linux. It also reported
four Windows fixture checks on the branch.

## Outside the selection

Linux permits unlinking an open file. The cleanup review's filters omitted
the Integration class now in
`tests/Antiphon.Server.WorktreeCleanup.Tests/Infrastructure/RepositoryMutationLeaseTests.cs`.
Only Windows exercised both the exclusive stream and the stricter deletion
outcome together in this case.

## Cheapest pre-land check

On Windows, `tests/Antiphon.Tests.Support.Core/TestHelpers/ScratchGitRepo.cs`
or `src/Antiphon.SessionRunner.Contracts/RepositoryChildLock.cs` →
`/*/*/RepositoryMutationLeaseTests/*`. The single method
`C1076_JournalReplaceFailureKeepsPriorRecordAndFailsLoudly` reproduces the
failure without launching a journalled child.

## Exemption

None.
