# CARD-2688: cold reset cleans its own hard-linked names, and a dead stored holder is retried

Code task 38d24b26, base `978e6c9e085fcc73bc2bf6dbf7e5e3742422a938`. No Plan stage: the Code brief is the design. Evidence: `docs/investigations/2026-12-25-server2-work-folder.md` at `e53bf103a3980d38b542bc5dc65a61d08cd9269e` (ws-06-d15 and ws-25-d7 refuse on `esbuild/bin/esbuild`; ws-16-d14 is never retried because its error names dead pid 2554).

## Design

- **D-1 Hard links.** `RunnerWorkspaceNoFollowDelete` compares a metadata-only entry's `WriteStamp` (mtime and ctime). Unlinking one name of an inode changes the ctime and link count of the others. One `LinkRemovals` per slot clean records, after each unlink of a regular file with more than one link, the inventoried stamp and the metadata validated just before that unlink. A later name of the same inode passes only if its inventoried stamp equals the recorded one and its current metadata equals the recorded metadata except ctime, with exactly one link fewer. Size, mtime, full mode, uid, gid, inode and device must be unchanged. Only `CleanSlotAsync` (warm and cold slot reset) and `DisposeScheduledWorktreeAsync` (quarantine removal and idle retirement of a whole slot) pass it. Temp sweep, evidence retention and the completed-card S5 removal keep today's checks. A single-file candidate (`DeleteLinuxLeaf`) neither records nor tolerates, so an inode shared with one still refuses as today.
- **D-2 Dead holder.** `HolderDetail` writes `pid=N start=T` where T is field 22 of `/proc/N/stat` when readable. `IsAutoRecheckable` treats a row whose named processes are all gone as naming none, and also admits a `lingering:` reset in that case. Gone means the pid is absent or exited, or the recorded start differs (a reused pid). A live pid without a recorded start (legacy rows) is not gone. Off Linux nothing is gone. The creation-time `SettledLeaseGeneration` rule is unchanged, and the retry runs every check of `CheckAndRemoveSettledQuarantineAsync`.

## Verification

| ID | Class / method | Proves |
|---|---|---|
| V-1 | `C2682WarmRetentionTests.SettledClean` | The linked esbuild pair cold resets instead of quarantining |
| V-2 | `C2682WarmRetentionTests.HardLinkedColdReset(clean)` | Three names in two candidates and a name linked outside the slot are removed. The outside file keeps its bytes and one link |
| R-1 | `C2682WarmRetentionTests.HardLinkedColdReset(write/mtime/mode/link/before/outside)` | A change by someone else after the inventory refuses, before or after the first unlink and through a name outside the slot. The refused names and contents stay |
| V-3 | `C2541QuarantineAutoReleaseTests.Unsettled_reset_row_naming_a_pid_is_rechecked_only_once_it_is_gone(False,*)` | A reset row naming an exited pid is removed by the normal automatic release, for an incomplete and a complete scan, including a hard-linked esbuild pair in the removed slot (red at `7c4b05b3` with `automatic: changed_since_inventory`) |
| R-2 | `C2541QuarantineAutoReleaseTests.Unsettled_reset_row_naming_a_pid_is_rechecked_only_once_it_is_gone(True,False)`, `C2688_Named_holder_identity_is_pid_and_start_time` | A live holder is never rechecked; a reused pid is gone; a legacy row naming a live pid is not |

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | `tests/Antiphon.SessionRunner.Tests -> bin-c2688-red/` | c2688-red | `/*/Antiphon.SessionRunner.Tests/(C2682WarmRetentionTests*)\|(C2541QuarantineAutoReleaseTests*)/(SettledClean*)\|(HardLinkedColdReset*)\|(Unsettled_reset_row_naming*)` | V-1, V-2, V-3, R-1, R-2 | 11 executed; SettledClean, HardLinkedColdReset clean/write/mtime/mode/link/outside and both dead-holder cases red; before and the live holder green | 11 | 10 |
| CP-2 | green | `tests/Antiphon.SessionRunner.Tests -> bin-c2688-green/` | c2688-green | `/*/Antiphon.SessionRunner.Tests/(C2682WarmRetentionTests*)\|(C2541QuarantineAutoReleaseTests*)/*` | V-1, V-2, V-3, R-1, R-2 | Both touched classes passed, 0 failed or skipped | 30 | 15 |
| CP-3 | green | CP-2 | c2688-adjacent | `/*/Antiphon.SessionRunner.Tests/(C2627AbandonedSlotScanTests*)\|(C0824WorkspaceSlotProcessScanTests*)\|(C2616SettledSlotHolderTests*)\|(C1677TempSweepNativeTests*)\|(CompletedCardWorkspaceRemovalTests*)/*` | R-1, R-2 | Adjacent holder-detail and shared-cleaner callers passed, 0 failed or skipped | 50 | 20 |
| CP-4 | green | CP-2 | c2688-derived | `/*/Antiphon.SessionRunner.Tests/(C0824WindowsSlotHolderTests*)\|(C0824WorkspaceSlotCustodyTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C0824WorkspaceSlotResetTests*)\|(C1677RetentionEngineTests*)\|(C1677RetentionNativeProcessTests*)\|(C1677TempSweepTests*)\|(C1817RunnerRepositoryMaintenanceTests*)\|(C1896TempSweepPolicyTests*)\|(C2126CloneFamilySweepTests*)\|(C2126EvidenceRetentionTests*)\|(C2546WorkspaceSlotRecoveryTests*)\|(CodexSubscriptionUsageProbeTests*)\|(LinuxProcFileTests*)/*` | R-1, R-2 | Remaining SessionRunner classes of `impacted-classes --range` passed, 0 failed | 100 | 25 |
| CP-5 | green | `tests/Antiphon.Tests.Invariants -> bin-c2688-inv/` | c2688-invariants | `/*/*.Invariants/*/*` | guards | Server-free repository invariants including the `test-fixture-cleanup` impacted row (`TestFixtureCleanupGuardTests`) passed | 1 | 10 |
| CP-6 | green | CP-2 | c2688-runner-invariants | `/*/*.Invariants/*/*` | guards | SessionRunner repository invariants passed | 1 | 10 |
| CP-7 | green | `tests/Antiphon.Tests -> bin-c2688-tests-inv/` | c2688-tests-invariants | `/*/*.Invariants/*/*` | guards | Antiphon.Tests repository invariants (policy sweep, mechanical contract, TaskPlatformGuidanceTests) passed | 1 | 30 |

Closed list. CP-1 runs on the pushed red commit, CP-2 through CP-7 on the pushed green tip, one row per invocation, each in the assigned worktree through the checkpoint build-slot gate. Placement: Linux default, no host pin (`C2682WarmRetentionTests` is native Linux only). CP-4 is the SessionRunner part of `scripts/antiphon impacted-classes --range <base>..HEAD` not already in CP-2/CP-3. Its Antiphon.Tests derived classes (`C0824WorkspaceSlotRoleGateTests`, `C0824WorkspaceSlotServerTests`, `C1677TempSweepServerTests`, `C2368CheckpointSlotLayoutTests`, `C2440WorkspacePoolVisibilityTests`, `C2546WorkspaceSlotObservationTests`, `C2549TerminalLeaseReleaseTests`, `C2682PendingSlotReleaseTests`) exercise unchanged server code and stay with the Merge subset and rc.

## Cost (R11)

Runner tests only, no server, database or container. One SessionRunner build per row (about 75 s warm). Each new case is one C0824 scratch with real Git: about 20–45 git starts per lease/release/cold reset on Linux (the class's existing budget), plus one `true` start per dead-holder case. No sleeps: holder timing is the probe callback that the pool calls after the inventory, and the dead holder is an exited child. Windows would pay 0.6 s per start, but `C2682WarmRetentionTests` is Linux only and the C2541 cases keep their existing Windows branch. Mutation controls stay pending for SourceLanding Mutation.
