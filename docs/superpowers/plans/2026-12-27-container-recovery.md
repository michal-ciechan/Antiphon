# CARD-2784 and CARD-2799. Recover a dead git entry by its lock

Base: master **after CARD-0648 has landed** (approved code `c9a54239ad`). Line numbers below refer to that commit.

## Outcome

One rule replaces the process evidence on Linux: **every journal entry gets a lock file, and git inherits the lock.**

- Held: the server or something it started still runs. Keep the entry.
- Free: all of it is gone, whichever container looks. Release the entry.

The lock needs no PID, start time, boot ID, namespace number, process group or `/proc` scan. It covers entries without a PID and pushes that run outside `landing.lock`.

| Card | Result |
|---|---|
| CARD-2799 | S1 solves it. It also fixes a gap on **today's Windows server**: the command cannot clear an entry without a PID there either. |
| CARD-2784, item 1 (living git taken for dead) | S1 solves it. |
| CARD-2784, item 2 (`verification-window.json`) | S2 solves it. |

Neither card should be closed unbuilt. **Build S1 now and S2 before the CARD-1744 window.** S1 helps Windows today and deletes the CARD-0648 process scan while nothing else depends on it. S2 changes the land path and gains nothing on Windows, where the marker's PID check already works.

## Experiment

Run on this runner: Docker 27.5.1, kernel 4.15, ext4 named volume, .NET 9 in Debian bookworm containers. One container owns the lock and a second one probes it through the same volume.

`raw` is `open()` without `O_CLOEXEC` plus `flock(LOCK_EX)`, closed by `close()`. `FileStream` is .NET with `FileShare.None`.

| Case (the helper keeps appending to a file) | Owner alive | Owner SIGKILLed, helper writing | Container dead |
|---|---|---|---|
| raw, `git` alias -> `sh` -> `setsid` daemon | held | held | free |
| raw, helper with a cleared environment and its own session | held | held | free |
| raw, main thread ended, worker thread writes (CARD-0648 D-6) | held | held | free |
| raw, unreadable `/proc` environment (D-1) | held | held | free |
| raw, successor forked every 20 ms (D-2) | held | held | free |
| raw, owner closes its copy, helper lives | held | held | free |
| **FileStream**, owner disposes it, helper lives | **free: wrong** | free: wrong | free |
| **FileStream**, not disposed | held | **free: wrong** | free |
| raw, helper started by Python `subprocess` (closes inherited descriptors) | held | **free: wrong** | free |

- **PID lookup from the other container:** in 6 of the 10 cases the living owner's PID did not exist there, so today's command would call it dead. In the other 4 the number belonged to an unrelated process.
- **Restart:** 10 of 10 `docker kill` + `docker start` and 10 of 10 remove + recreate runs found the old lock free at the new server's first look. The namespace number changed in 5 of 10 and 8 of 10.
- **Descriptor-closing helper in the production layout** (`init: true`, server is the init's child): in 9 of 9 server kills, no line was written after the lock was first seen free. The init exits with the server and the kernel kills the rest.
- **Cost:** create, lock, close and unlink take 0.067 ms at the median and 0.093 ms at p95.
- **Shared probe:** `FileAccess.Read` with `FileShare.Read` sees both lock kinds, and two probes do not disturb each other.

Two implementation traps follow. .NET opens files close-on-exec, so git would not inherit a `FileStream` lock. Its dispose also calls `flock(LOCK_UN)`, which unlocks every inherited copy.

Not measured: Windows, network file systems, Docker Desktop.

## Ground truth

| The cards assume | What the code does |
|---|---|
| The recovery command should take `land-execution.lock`. | Not needed once each entry has a lock. A verifier's entry is held while the verifier runs. |
| `remote-prep-push` needs its own answer. | Its entry comes from the same `BeginGitAsync` (`LandingGit.cs:364`), so its lock works without `landing.lock`. |
| CARD-2799 matters only in containers. | `RepositoryChildRecovery.State` answers `unknown` for every entry without a PID on every platform, and Windows never releases automatically. |
| Dead entries come from git only. | `LandingVerifier.cs:67` writes `land-verifier` entries with no recovery evidence. A server killed during a verification would stay blocked, even after CARD-0648. |
| The window marker is a file lock. | The window holds `land-execution.lock` for its whole life, but `InspectAsync` asks for the writer's PID instead. |
| A new land can just check that lock. | It cannot: the new land already holds the lock itself (`AgentTaskLandService.cs:568`) when it meets the old marker. See D-7. |

## Decisions

These are defaults. Please confirm D-1, D-3 and D-8.

- **D-1. One lock file per entry, inherited by git.** `<common>/antiphon/child-locks/<id>.lock`, named after the entry, so the record schema does not change. It is locked before the entry becomes visible and removed after the entry is deleted.
  - Rejected: one lock per server lifetime. An entry whose deletion failed would look alive until the next server restart.
  - Rejected: locking the entry itself. The PID save replaces that file after git has started, so git would hold the old one.
  - Rejected: SQLite or byte-range (`fcntl`) locks. Children do not inherit them.
  - Rejected: OFD locks. They would work, but the existing .NET locks are `flock` and do not see them.
- **D-2. Raw `open` + `flock` on Linux, wrapped in a `SafeFileHandle`.** Elsewhere a `FileStream` with `FileShare.None`, which proves only that the server's operation ended.
- **D-3. On Linux the lock is the only evidence, and the CARD-0648 process evidence is deleted.** The wrong releases its reviews found (their defects D-1, D-2 and D-6) and its documented cleared-environment limit all stayed held in the experiment.
  - Accepted limit: a helper that closes its inherited descriptors **and** outlives every parent that kept them. In the production container it dies with the server (9 of 9). It can only write on after a release on a Linux server run **outside** a container, which is not a production layout.
  - Rejected: keep the scan as well when the namespace is unchanged. It closes that limit outside containers, but keeps about 150 lines and needs a second rule to recognise a reused namespace number.
- **D-4. Automatic release on Linux covers every entry with a free lock,** including `land-verifier`. A Linux entry **without** a lock file is `unknown` for admission and command, because its PID proves nothing across containers.
- **D-5. Windows gets no automatic release.** Git for Windows does not pass extra handles to its own children, so a free lock does not prove that a hook is gone.
  - The command answers `alive` for a held lock. For a free lock it uses the PID check, or `dead` when no PID was saved.
  - Removal still needs `--execute --confirm-descendants-exited`.
- **D-6. Delete `WindowsRepositoryChildren`.** It only logs "would release", and according to review 44f572f8 it probably never fires on the desktop, whose documented Windows build is too old (not confirmed on the machine). Automatic release on Windows would need its own card and native proof.
- **D-7. The window marker is judged by `land-execution.lock`** (S2). `LandExecutionLease` deletes a leftover marker right after it takes the lock: holding it proves that no window is open. Without this, a new land would refuse itself for ever.
  - Rejected: drop the marker. It still keeps a second server out between two verifier steps.
- **D-8. Order:** land CARD-0648 as approved, then S1, then S2 before the CARD-1744 window. Do not hold CARD-0648 for this.

## Slices

### S1. The entry lock (closes CARD-2799 and item 1 of CARD-2784)

| File | Change |
|---|---|
| `src/Antiphon.SessionRunner.Contracts/RepositoryChildLock.cs` (new, about 60 lines) | `Create(entryPath)`, `Read(entryPath)` -> `Held`, `Free`, `Missing`, `Unknown`, and `Delete`. The server and the command already share this project. |
| `server/Infrastructure/Git/RepositoryChildJournal.cs` | Every `BeginAsync` creates the lock first. `Remove` closes it in a `finally`, also when the deletion fails. An abandoned journal closes its copy by finalizer. A lock-first `alive` answer in one function, used by `FirstFencingAsync` and the inspector. Release when the lock is free and the platform is Linux. The `Custody` field goes. |
| `server/Infrastructure/Git/RepositoryMutationLease.cs` | Remove the 30-second throttle and the Windows candidate log: a probe takes microseconds. Keep the startup pass, so an idle repository raises no false alarm. The refusal prints the full command with `--repository <path>`. |
| `server/Infrastructure/Git/RepositoryChildJournalInspector.cs` | Use the shared answer. |
| `scripts/lib/Antiphon.Nightly/RepositoryChildRecovery.cs` | Lock first, then the D-4 and D-5 rules. Each line shows state, PID or `none`, purpose, task and the write time (UTC). The hint shows the exact command to repeat. `Identify` loses its Linux branch. |
| `RepositoryChildCustody.cs`, `WindowsRepositoryChildren.cs` | Delete. |
| `src/Antiphon.Server.GitOperations/LinuxOwnedGitMembers.cs` | Revert to its state before CARD-0648. The normal git drain keeps its own scan. |
| `docs/orchestration-loop.md` (from line 3245) | Replace the namespace, group and scan text with the lock rule, D-3's limit and the storage rule below. |

About 130 lines of product code added and 260 removed.

CARD-0668's identity code stays. The database columns, `ExitedAsync` and entries on other platforms still use it.

### S2. The verification marker (item 2 of CARD-2784)

| File | Change |
|---|---|
| `server/Infrastructure/Git/RepositoryVerificationWindows.cs` | A window of this server: unchanged. Any other marker: allowed when `land-execution.lock` is free, refused when held. The PID check and the field checks go. The PID stays in the file for people. |
| `server/Infrastructure/Git/LandExecutionLease.cs` | Delete a leftover marker after taking the lock. If the deletion fails, answer busy. |

About 20 lines added and 35 removed. A verifier that survives its server is still fenced by its own entry.

## Verification design

Commit the red tests first (CP-1, CP-8), then the change.

| ID | Test | Red at the base because |
|---|---|---|
| V-1 | `RepositoryChildRecoveryTests.C2799_Command_clears_an_intent_without_a_pid_when_its_owner_is_gone`: kept while the owner lives, listed with the exact command, removed only with both switches | the state is `unknown` |
| V-2 | `RepositoryChildRecoveryTests.C2784_Command_keeps_a_living_child_whose_pid_it_cannot_see`: a live child, PID 999999 in the record, as another container sees it | the entry is removed as `dead` |
| V-3 | `RepositoryChildAdmissionTests.C2784_A_helper_that_outlives_the_server_keeps_the_entry` (Linux; cases `cleared-environment`, `handover`, `main-thread-ended`, `unreadable`): kept while it writes, freed after it exits | `cleared-environment` is freed; the other three are regression cases |
| V-4 | `RepositoryChildAdmissionTests.C2784_A_restart_in_another_namespace_frees_every_entry` (Linux): an intent, a started, a completed and a `land-verifier` entry with a foreign scope | all are kept |
| V-5 | `RepositoryChildLockTests.C2784_Closing_the_server_copy_does_not_unlock_a_running_child` (Linux, new class) | the class is new; proven by the mutant below |
| V-6 | `RepositoryChildLockTests.C2784_The_lock_is_held_before_the_entry_is_visible_and_closed_after_a_failed_delete` | as V-5 |
| V-7 | `LandVerificationWindowTests.C2784_A_marker_counts_only_while_the_execution_lock_is_held`: a leftover marker naming a living PID | refused |
| V-8 | `LandVerificationWindowTests.C2784_The_next_land_replaces_a_leftover_marker` | the window cannot open |

Mutants that must turn a test red: `FileStream` instead of raw (V-3, V-5), `O_CLOEXEC` added (V-3), entry written before the lock (V-6), PID consulted on Linux (V-2, V-4), marker deletion removed (V-8).

The helpers of V-3 must be started by the crash worker in `RepositoryJournalCrashWorker`, not by the test, or they would not inherit the lock.

Before the CARD-1744 window, repeat the experiment once by hand with the real server image: kill the server during a verification, restart it, and run the command from the runner container.

### Checkpoints

Linux lane, server2. Minutes are estimates taken from CARD-0648's table and include the build. A Windows task repeats CP-2, CP-6 and CP-10 before S1 lands, because V-1 is the part that production uses today and CP-10 is the held-lock land refusal.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | tests/Antiphon.Tests | lock-red | `/*/*/(RepositoryChildAdmissionTests*)\|(RepositoryChildRecoveryTests*)/(C2784_*)\|(C2799_*)` | V-1, V-2, V-3, V-4 | expected red | 7 | 7 |
| CP-2 | S1 | tests/Antiphon.Tests | lock | `/*/*/(LandVerificationWindowTests*)\|(RepositoryChildAdmissionTests*)\|(RepositoryChildJournalInspectorTests*)\|(RepositoryChildLockTests*)\|(RepositoryChildRecoveryTests*)\|(RepositoryFenceObserverTests*)\|(RepositoryMutationLeaseDescribeTests*)\|(RepositoryMutationLeaseOwnerTests*)\|(RepositoryMutationLeaseTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6 | pass | 60 | 9 |
| CP-3 | S1 | CP-2 | git-drain | `/*/*/(LinuxOwnedGitProcessTests*)/*` | R-1 | pass | 30 | 4 |
| CP-4 | S1 | CP-2 | guards | `/*/*/(DerivedImpactIndexTests*)\|(ProcessSpawnLimitTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestClassificationPolicyTests*)/*` | R-2 | pass | 5 | 3 |
| CP-5 | S1 | tests/Antiphon.Tests.Invariants | invariants | `/*/*/(RepositoryChildRecoveryCommandInvariantTests*)\|(RepositoryMutationLeaseInvariantTests*)/*` | R-2 | pass | 2 | 3 |
| CP-6 | S1 | tests/Antiphon.Tests.Scripts | command | `/*/*/(RepositoryChildRecoveryCommandTests*)/*` | V-1, V-2 | pass | 15 | 5 |
| CP-7 | S1 | tests/Antiphon.Server.Git.Tests | worktrees | `/*/*/(WorktreeManagerGitIntegrationTests*)\|(WorktreeManagerTests*)/*` | R-1 | pass | 20 | 4 |
| CP-8 | S2-red | tests/Antiphon.Tests | marker-red | `/*/*/(LandVerificationWindowTests*)/(C2784_*)` | V-7, V-8 | expected red | 2 | 7 |
| CP-9 | S2 | tests/Antiphon.Tests | marker | `/*/*/(LandVerificationWindowTests*)\|(RepositoryMutationLeaseTests*)/*` | V-7, V-8 | pass | 20 | 8 |
| CP-10 | S1 | tests/Antiphon.Server.LandCleanup.Tests | half-reset | `/*/*/AgentTaskLandHalfResetTests/*` | D-1 | pass | 61 | 15 |

S1: about 50 minutes of rows. S2: about 15 minutes. `LandVerificationWindowNativeTests` runs only on Windows, so a Windows task runs it together with CP-9 before S2 lands.

R-1: the normal git drain and worktree creation behave as before. R-2: policy, impact index and invariants.

## Existing tests affected

No migration, public DTO, route, operation label, remote script function or statement budget changes. Impacted-classes table (CARD-1782): none.

| Class | Change |
|---|---|
| `RepositoryChildAdmissionTests` | V-3 and V-4 replace the custody, changed-init, 30-second and Windows table cases. |
| `LinuxOwnedGitProcessTests` | The `C648_*` recovery-scan cases go with the code. V-3 keeps their scenarios. |
| `RepositoryChildRecoveryTests`, `RepositoryChildRecoveryCommandTests` | Linux rows need a lock file; rows without one now expect `unknown`. Output lines gain PID and time. |
| `RepositoryMutationLeaseTests` | `C1076_LiveTaggedPrepPush...` and `C448_C24_StandingJournal...` simulate a crash inside the test process, so they must close the journal's lock copy. A dead push is then released on Linux and still fences on Windows. `C448_JournalRemovalFailure...` heals at the next Linux admission. |
| `RepositoryChildJournalInspectorTests`, `RunnerAlarm*Tests` | Entries without a lock file keep today's answers. |

## Performance budget

- **Product:** about 0.1 ms per mutating git call, next to 27 to 71 ms for the journal's own saves (review 699a153c). The recovery scan, 7 to 995 ms per entry and up to 6 s, disappears.
- **Tests:** V-1 to V-4 share the existing scratch template and one crash worker per case. Helpers end when their stdin closes. No test sleeps or needs Docker.
- **Timeouts:** 15 s per process test, as in the class today. Replace it with 2x the measured p95 after CP-2 and record both.
- No row or group exceeds 30 minutes.

## Risks and known issues

- **Storage:** the repository must be on a local disk or Docker volume of one host. `landing.lock` already depends on this. .NET silently ignores a file system without `flock`.
- **A long-lived process can hold a lock after a crash,** for example a compiler server started by a verifier. The entry then stays until that process ends. This errs on the safe side, and a container restart ends it.
- **Two servers on one repository** are unsupported. If one dies while the other runs, a descriptor-closing helper could outlive the lock until the dying container's init exits.
- **Entries from older servers** have no lock file. On Linux they need a deletion by hand. Check that `antiphon/children` is empty before the CARD-1744 window. On Windows an old entry without a PID needs one last deletion by hand.
- **Rollback:** an older server ignores the lock files and keeps the entries, so it blocks rather than frees. The command can then be used as today.
- **Leftover empty lock files** after a crash between the two deletions are harmless and are not swept.
