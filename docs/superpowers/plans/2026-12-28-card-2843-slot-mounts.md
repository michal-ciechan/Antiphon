# CARD-2843 mounted workspace slots

## Verification design

Use the CARD-2838 mount table lookup from the existing Git leaf shared by the server and runner.
Keep the pool's reservation, custody and release journal. Reject the entire affected directory
before destructive work. Preserve the Linux descriptor checks during inventory and deletion.

- V-1 covers root, directory and file hits, retention of earlier names, dispatcher queue order,
  quarantine in place, failed reads on restart and a fresh generation. A sibling prefix and a parent mount allow normal cleanup.
- V-2 covers cold lease and named cold reset, plus explicit loss acceptance on a locked quarantine.
  Manual release admits the evidence copy first. Before unlocking for removal it takes a fresh
  snapshot and refuses a new mount or a failed read, keeping the copy and the locked original.
- V-3 covers a late change of mount ID before the first unlink, idle retirement and automatic quarantine disposal.
- V-4 covers release, deferred/restart recovery, trim, custody, and the server's original guard. Terminal recovery must read once after reservation under the gate.
  Use the existing real mount fixtures only where mount creation is permitted.
- R-1 covers classification, layering, platform and mechanical checks and the Git leaf's two
  explicit impact groups. Inspect deletion sites and measure the production lookup separately.

There is no commissioned mutation table. The original red slice ran CP-1 alone (seven cases
at red, eight at green). For review 58f96d1b run CP-1 and CP-8 at red, then the table at green.
CP-8 queues a mirror and a release while another mirror holds the real dispatcher lock.
The final analyzer build uses the same checkout and the build-slot wrapper.

On non-elevated Windows run `/*/*/C2843WorkspaceSlotMountTests/Native_slot_release`
in Antiphon.SessionRunner.Tests. Plain and junction releases use the production reader.
The mounted case uses the seam unless the host permits attaching a disposable test volume
and supplies its volume GUID path including the final backslash in `ANTIPHON_TEST_SLOT_VOLUME`.
Only the latter run proves the native mounted folder. Never use a live slot or data volume.

The original CP-3 at 6250372dd8c852b4f016fed59d7d496a9f56cff6 attempted all 17 server Unix
cases. Seven required mounts that this host could not create. Their skips prevented receipt
qualification. Retain that result. CP-7 requires all ten available cases separately. On a host
with mount privileges also run every argument of `A_mount_in_the_tree_keeps_the_whole_tree`
and `A_folder_mounted_during_the_delete_is_not_entered` in WorktreeNoFollowDeleteUnixTests.
CP-8 isolates terminal recovery and queue order for red and their exact rerun. CP-2 also exercises them in class.
Include the spawn and lane guards selected by the server witness edit. CP-10 runs alone.

## Performance budget

One copied C0824 template per independent fixture, fake disk, clock and holders. The fixture
uses libgit2. Only the pool's own Git behavior needs real children, under ProcessSpawnLimit (1).
Estimate 5–25 Git calls per lease/release case, roughly 3–15 seconds on slow Windows excluding
additional launcher processes. Use the existing 60 s Git floor (CARD-1722). The estimates are
provisional under CARD-1404. Retain the first ordinary receipts, TRX and build, queue and row
times in the checkpoint directory. No app host or external database in the new cases.
The requested execution allowance is 3600 s per row. Admission uses the tool’s 45 minute bound. Reuse the runner build within a slice.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.SessionRunner.Tests | mounts | `/*/*/C2843WorkspaceSlotMountTests/*` | V-1 V-2 | all listed, 0 failed | 13 | 3 |
| CP-2 | all | CP-1 | cleanup | `/*/*/(C2682WarmRetentionTests*)\|(C2546WorkspaceSlotRecoveryTests*)\|(C0824WorkspaceSlotCustodyTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestClassificationGuardTests*)\|(ProcessSpawnLimitTests*)/*` | V-3 V-4 R-1 | all listed, 0 failed | 6 | 4 |
| CP-3 | all | tests/Antiphon.Tests | server | `/*/*/(C2549TerminalLeaseReleaseTests*)\|(LandingGitBatchingTests*)\|(ServerGitProcessTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(ProcessSpawnLimitTests*)/*` | V-4 R-1 | all listed, 0 failed | 129 | 8 |
| CP-4 | all | tests/Antiphon.GitInProcess.Tests | git-leaf | `/*/*/(GitInProcessAssemblyTests*)\|(InProcessGitCommandsTests*)\|(LibGit2VsGitDifferentialTests*)\|(LibGit2VsGitJunctionTests*)\|(LibGit2VsGitWorkingTreeVerdictTests*)\|(LibGit2VsGitWorktreeListTests*)/*` | R-1 | all listed, 0 failed | 6 | 4 |
| CP-5 | all | tests/Antiphon.Tests.Checkpoints.Contracts | git-contracts | `/*/*/(CheckpointAdmissionGitContractTests*)\|(CheckpointGitExecutableTests*)\|(CheckpointGitFidelityTests*)\|(CheckpointHeadSourceInProcessTests*)\|(CheckpointSourceStateTests*)\|(EvidenceFolderGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | R-1 | all listed, 0 failed | 7 | 4 |
| CP-6 | all | tests/Antiphon.Tests.Invariants | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | all listed, 0 failed | 1 | 2 |
| CP-7 | all | CP-3 | unix-guard | `/*/*/WorktreeNoFollowDeleteUnixTests/(The_identity_is_the_inode_and_changes_with_the_directory*)\|(A_path_through_the_systems_own_links_is_accepted*)\|(A_link_is_deleted_and_never_read_or_followed*)\|(A_file_replaced_before_its_hash_is_kept*)\|(Names_outside_ascii_are_deleted_as_they_are_stored*)\|(A_locked_entry_keeps_the_whole_tree*)\|(The_systems_own_mounts_are_found*)` | V-4 | 10 executed, 0 failed | 10 | 1 |
| CP-8 | all | CP-1 | terminal | `/*/*/(C2682WarmRetentionTests*)\|(C2546WorkspaceSlotRecoveryTests*)/(C2843_Terminal_recovery_reads_once_after_reservation*)\|(C2843_A_waiting_release_does_not_overtake_a_slot_mirror*)` | V-1 V-4 | 2 executed, 0 failed | 2 | 1 |
| CP-9 | all | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-1 | all listed, 0 failed | 1 | 2 |
| CP-10 | all | tests/Antiphon.Agents.Pty.Tests | pty-roster | `/*/*/ProcessSpawnLimitTests/*` | R-1 | all listed, 0 failed | 1 | 2 |
