# CARD-2370 Unlink a readable non-writable slot HEAD reflog

Planning base `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b`. `origin/master` at the check was `1088d7c73dad6af042ad409560f5d27faae3c29f` (`fix: CARD-2121 demote only a result-less inspection gate row`). `git log origin/master --oneline --grep=CARD-2370` is empty. At that tip, `RunnerWorkspaceSlotPool.cs` still deletes `logs/HEAD` only after a successful reset (`:633`). Nothing there unlinks a non-writable reflog before checkout. The line numbers below match that tip and this worktree.

Investigate `cf477751` already named the cause. This plan does not reopen it. The code change is one predicate in the existing Linux reset.

## Ground truth

| Premise | What the code does | Implication |
|---|---|---|
| A root-owned `logs/HEAD` makes `git checkout` fail and the slot is quarantined. | Lease records that failure at `:165` as `filesystem` / `reset`. Release records the same class at `:559`. `ResetSlotCheckoutAsync` (`:637`) returns the git stderr. On git 2.47.3 the stderr contains `unable to append to` and `logs/HEAD`. | The witness asserts those two substrings, the class, and the reason. It does not require the `checkout:` prefix. |
| The reflog is read before the reset. | Lease preflight `PreflightFreeAsync` (`:816-821`) calls `UnpushedAsync` before `ResetForLeaseAsync` (`:159`, checkout at `:327`). Release calls `UnpushedAsync` at `:520` before `ResetForFreeAsync` (`:620`). | The unlink stays inside `ResetSlotCheckoutAsync`, after those reads. |
| A failed `reflog show` is ignored, so an unread reflog must not be deleted. | `UnpushedAsync` keeps SHAs only when `reflog show` exits 0 (`:1020-1022`). On git 2.47.3 a mode `0000` `logs/HEAD` makes `reflog show --format=%H` exit 0 with empty stdout and empty stderr. | Exit code is not proof the file was read. The predicate is this process's own read open. |
| Release only fails at checkout. | When HEAD is a branch, `update-ref --no-deref HEAD <sha> <sha>` (`DetachReleaseHeadAsync`, `:676`) appends to `logs/HEAD`. On a mode `0444` file that command exits 128 with the same append text, and HEAD stays on the branch. The same command on an already detached HEAD is a no-op and exits 0. | Unlink before that update-ref, not only before the checkout at `:663`. The release witness must start from a leased branch. |
| The directory owner can remove a file it cannot write. | Mode `0444` is readable and not writable here, and `rm` of that file succeeds. Mode `0000` is neither readable nor writable, and `rm` of that file also succeeds. | Unlink is allowed only for the readable non-writable case. Mode `0444` is the stand-in this process can plant. A uid-0 mode `0644` file is the production shape and is not planted here. |
| Successful release already removes the reflog. | `DeleteFile` at `:633` runs only after reset returns null. A failed append never reaches it, so the foreign file stays and the next attempt rehomes. | This slice does not change that delete. |
| Cold reset is the same checkout. | `CleanColdSlotAsync` (`:1905`) preflights, then calls `CleanSlotAsync` only. It does not call `ResetSlotCheckoutAsync`. | A non-writable reflog is outside the cold-reset clean. The next lease hits this slice. |

## Decisions

- **D-1. Unlink one regular file, in one place, after the dirt refusal.** On the Linux branch of `ResetSlotCheckoutAsync`, immediately after `DirtAsync` returns null (`:648-649`) and before the `--detach` update-ref (`:650`), if `owned.AdminDir + "/logs/HEAD"` is a regular file, not a symlink, a read open succeeds, and a write open throws `UnauthorizedAccessException`, `File.Delete` it. No `await` between the failed write open and the delete. Both callers (`:327` `-B`, `:620` `--detach`) go through this method. Windows (`:641-645`) is unchanged. If the delete throws `IOException` or `UnauthorizedAccessException`, swallow it and let checkout quarantine as it does today.
- **D-2. The predicate is `open`, not the mode bits and not git's exit code.** `FileMode.Open` with `FileAccess.Read`, then `FileMode.Open` with `FileAccess.Write`. No `FileMode.Create`, `Append`, or `Truncate`, and write no byte. A missing path, a directory, a symlink (`IsLink`), a failed read open, or a write open that succeeds is left alone. A write-open `IOException` is also left alone unless the first green run shows this runtime uses `IOException` for `EACCES`; then accept that specific type and name it on the helper. A root-owned mode `0644` file and a self-owned mode `0444` file are the same answer for uid 1654: readable, not writable.
- **D-3. An unreadable reflog keeps today's quarantine.** Mode `0000` is the pin. `reflog show` can exit 0 without returning the bytes, so deleting that file can drop commits `UnpushedAsync` never saw. Do not unlink it.
- **D-4. This slice does not join the parked slot redesign.** `1d996717` is not an object in this clone after fetching `origin/master`, and it is not a CARD-2370 commit on that tip. Do not implement it, and do not port its refinements. Do not call `ScanForUnlink`, do not change `RunnerWorkspaceNoFollowDelete`, custody classification, `protected_repository`, checkpoint output names, or the CARD-2368 producer. Do not chmod, chown, or change `gc.auto`. Runner git children already set `gc.auto=0` and `maintenance.auto=false` (`RunnerGitProcess.cs:13-22`). That does not stop a root gc outside those children.
- **D-5. The closed checkpoint is the green row.** The two mode `0444` tests are committed red, then fixed. That red run is a build-slot `dotnet run` on the worktree's native output, not a checkpoint row: the checkpoint `Expect` column cannot record an expected failure. The reason for the unlisted run is that failing test. CP-1 is the green receipt.
- **D-6. Placement stays unpinned.** `GET /api/runner-defaults` returned revision 2 with a global runner set and no platform. `GET /api/session-runners` returned three runners, Linux venues among them, one of those accepting work. Omit `--runner`. The card is Linux. The checkpoint lane is Native Linux because the class carries `[NativeLinuxOnly]` and skips elsewhere. Do not pass `--platform Any`.

Rejected with D-1: unlinking only at `:663` (the release update-ref fails first), unlinking before `DirtAsync` (a dirty tree would lose the reflog and then quarantine for dirt), and unlinking every `logs/HEAD`.

## What this slice does not touch

CARD-2368's classifier and producer, the three Review rounds on that reset work, `ScanForUnlink`, external output roots, cold reset, the post-success `DeleteFile`, `UnpushedAsync`'s show handling, Windows checkout, runner maintenance scheduling, the container entrypoint, and the identity of the root `git gc --auto`. The operator note at the end is not a work item.

## Slices

| Slice | Files and outcome | Direct evidence |
|---|---|---|
| S0, failing witnesses | Add three methods to `tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs`. No production edit. | The stated red run below. Commit this slice before S1. |
| S1, unlink | `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`: the private helper and the one call from D-1. | CP-1, three executed, zero failed. |

Existing tests affected under [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782): none. Neither path is a glob in `tests/impacted-classes.json`. No migration, public DTO, route, operation label, remote script, or statement budget. Code re-runs `scripts/antiphon impacted-classes --path src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs,tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs --json` and adds a checkpoint row only if that command returns one. The 21 existing `[Test]` methods on the class stay as they are and are not in CP-1.

This is not a new shared seam. The rule stays on the reset owner (`RunnerWorkspaceSlotPool`). Preserved behavior: a writable reflog is still left for git to append, and an unreadable reflog still fails into the existing `filesystem` / `reset` quarantine.

## Witnesses

All three methods are `[Test]` on `C0824WorkspaceSlotResetTests`, which is already `[NativeLinuxOnly]`, `[Timeout(60_000)]`, and `[ParallelLimiter<ProcessSpawnLimit>]`. Do not raise that timeout. Use `C0824SlotScratch.Create()`, `GitDir`, and `File.SetUnixFileMode`. Restore a writable mode in `finally` so the scratch dispose can delete the tree.

The reuse lease must be the second lease of an already released slot, so it takes `PreflightFreeAsync` (`:149`), not the create branch (`:140`).

**V-1 `C2370_Lease_reuses_a_free_slot_whose_head_reflog_is_not_writable`.** Lease A, release it (`released`), and remember path `P`. Release has deleted `logs/HEAD`. Write one reflog line whose new SHA is `P`'s current HEAD, the same 40 hex in both SHA fields, then a space, a name, an email, a unix time, ` +0000`, a tab, and a short message. Do not write the all-zero SHA: `rev-list` then fails and the preflight quarantines as `custody` / `unpushed` instead of `filesystem` / `reset`. Before the second lease, `git reflog show --format=%H HEAD` must exit 0 and print only that HEAD. Set mode `UserRead | GroupRead | OtherRead` (`0444`). Lease B.

Green: `B.Path` is `P`, `QuarantinedDirectories` has no open row, and a write open of the new `logs/HEAD` succeeds. The write-open check stops a skipped checkout from passing.

Red, before S1: `LeaseAsync` returns a different directory and the ledger has one open row, `Class` `filesystem`, `Reason` `reset`, `Path` `P`, `Error` containing `unable to append to` and `logs/HEAD`. That is the same shape as `C0824_VerifyQuarantinesSilentCheckout`. An exception from `LeaseAsync` is not this red.

**V-2 `C2370_Unreadable_head_reflog_still_quarantines`.** Same free-slot setup, but write a marker byte, then `UnixFileMode.None` (`0000`). Lease B.

Green on both sides of S1: one open `filesystem` / `reset` row on `P`, `Error` containing both substrings, the marker file still at `GitDir(P)/logs/HEAD`, and `B.Path` is not `P`. This passes before the fix. It fails if S1 unlinks a file the process could not read. It is the guard pin, not the red-before witness.

**V-3 `C2370_Release_succeeds_when_head_reflog_is_not_writable`.** Lease A so HEAD is the task branch. Do not detach first. `chmod` the existing `logs/HEAD` to `0444` without rewriting it, then release.

Green: outcome `released`, open quarantine count 0.

Red, before S1: outcome `quarantined`, one open `filesystem` / `reset` row, `Error` containing both substrings. On git 2.47.3 that text comes from the detach `update-ref` while HEAD is a branch. Do not require the prefix `detach:` or `checkout:`.

## Race window

The accepted window is from `UnpushedAsync`'s show until `File.Delete`, including the one `DirtAsync` status, and the few instructions between the failed write open and the delete. A reflog line created in that window is not in the unpushed set and is removed. The slot is not leased to another task. The realistic writer is another root `git gc --auto` replacing the inode. Do not add a second show after the file is known non-writable. Do not move the unlink above `DirtAsync`.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R5](../../test-performance-standards.md#rules). No duration in this plan is a measured p95. The class comment records n=5 Linux per-case p95 at or under 5.200s and a 60s timeout (`C0824WorkspaceSlotResetTests.cs:12-16`). The CARD-2368 plan's Linux Reset runs of 64.2s, 84.6s, and 97.3s were whole-class build-plus-run anchors, not a percentile for these three methods.

Each new method is one scratch lease or release on the existing per-process git template (`C0824SlotScratch.Build`). No database, AppHost, browser, or extra compiler. Provisional execution for the three methods is under a minute. CP-1 `EstimatedMinutes` is 4, about twice a two-minute whole-class anchor and above the per-case comment. The importer still derives a 15-minute row deadline (`max(15, 3 * 4)`). That floor is the CARD-1720 implementation fact, not a measured budget. Do not pass `--row-timeout`. Slot wait is separate. Record build, slot wait, and test time apart. If the first cold build of `tests/Antiphon.SessionRunner.Tests` exceeds 15 minutes, stop and raise `EstimatedMinutes` from that sample to about twice the build. A row over 30 minutes is a Debug timing task, not a retry.

## Verification design

V-1, V-2, and V-3 are the three methods above. R-1: the helper is called only from the Linux branch after `DirtAsync` and before `DetachReleaseHeadAsync`. R-2: the Windows checkout block is unchanged. R-3: the 21 existing methods are not edited. There is no positive-control execution in Code. A later Mutation can delete the readable-non-writable arm (V-1 and V-3 go red) or unlink mode `0000` (V-2 goes red). Those mutants are not CP-1.

The stated red run, after the S0 commit and before any S1 edit: `scripts/antiphon build-slot --label c2370-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests -- --treenode-filter '<CP-1 filter>'`. Native output. No `--output` and no `OutputPath`. Confirm the two `0444` failures are the quarantine assertions above, and V-2 passes. A build failure, a throw, or zero tests is not red.

### Checkpoints

One row. Native Linux. The class skips on any other OS, so a Windows run does not satisfy `Min`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.SessionRunner.Tests -> bin-c2370/ | head-reflog | `/*/*/C0824WorkspaceSlotResetTests/(C2370_Lease_reuses_a_free_slot_whose_head_reflog_is_not_writable*)\|(C2370_Unreadable_head_reflog_still_quarantines*)\|(C2370_Release_succeeds_when_head_reflog_is_not_writable*)` | V-1, V-2, V-3 | all listed, 0 failed | 3 | 4 | true |

The three method prefixes match only these methods. No other method in the class starts with `C2370_`. Quote the filter as one argument. Inspect the fresh TRX for three executed names and zero failed. `--list-tests` is not the receipt.

## Risks

Unlink after a passed unpushed check still drops reflog lines written in the race window. A later clean or checkout failure then quarantines a slot whose old `logs/HEAD` is already gone. The commits from the show were reachable from origin, or the file was not unlinked. A symlink `logs/HEAD` is left for today's checkout. Cold reset does not unlink. A root gc after this fix can recreate a uid-0 reflog on the next maintenance; the next reset unlinks it again only when it is readable and not writable.

## Restart and activation

This is a SessionRunner change. The running pool does not pick it up from a source land. Activation needs a session-runner restart on the Linux runners that host workspace slots. That restart is operator-held. This plan does not restart anything, does not change a setting, and does not require an AppHost restart. A master land is not activation.

## Operator note, out of scope

Investigate `cf477751`: the uid-0 `logs/HEAD` files were rewritten at 2026-12-08 09:04:43Z by a uid-0 `git gc --auto` (reflog expire). Runner maintenance skipped that hour (`outcome=skipped`, and `LastRunUtc` stayed on 2026-12-07). The runner log does not name the parent. Host docker audit, or `docker events` for an exec into that container around 09:04:43Z, or a host-root git with cwd `/work/repos/antiphon`, would name it. Proving that parent is not part of this slice.

## Complexity

One private helper and one call site. Three test methods. No new type, project, route, migration, or setting.
