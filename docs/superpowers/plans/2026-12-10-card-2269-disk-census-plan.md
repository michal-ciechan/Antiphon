# CARD-2269 read-only disk census

Base `21daf59ee1f4352d22e150e770c2258f00369198` (`origin/master` at plan time). No `CARD-2269` commit is on that tip. The parked census and delete branches `feat/card-task-31b4f119` (`62eb5968`) and `feat/card-task-b6896b86` (`2326fd30`) are not ancestors of it, and neither are the unlanded floor tips `effb32857d60bd06ba26546530972b49d3d80fc3`, `968ca6913c09d9a54df8c4698f83241a172b329f`, and `5028c2050b36166654769e37e9f002b441d59690`.

Complexity S. One new read-only CLI. No retention-service edit, no journal write, no Execute route, no settings change, no migration.

`GET /api/runner-defaults` was revision 2, global runner `server2`. `GET /api/session-runners` was read. These checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

## Decisions

D-1. The dispatcher free-space floor stays as shipped. `WorkspaceDiskAlarm:HoldFreeGiB` is 20 in `server/appsettings.json` and in `WorkspaceDiskAlarmSettings` (default 20). `AgentTaskDispatcher` returns `HoldKind.RunnerDisk` when `WorkspaceDiskPressure.Read(runnerId, retainStaleHold: true)` has `Hold` (`AgentTaskDispatcher.cs` around the seat check). `IncludeRootAndTemp` is true, so `/work`, `/`, and `/tmp` share that hold. The deployed server SHA `57d4ec4a22e205cd55f473aca6344f14b47f40f3` has the same `HoldFreeGiB` 20. This slice does not change it.

Rejected: raise the example 30 GiB floor, or add `SessionRunner:BuildSlots:MinFreeGiB`, in this slice. Those edits are the parked CARD-2290 soft floor. CARD-2291 owns the warm-worker checkpoint owner bug that showed up while that floor was being built. CARD-2290's own recommendation is that the 20 GiB hold is the working mechanism.

D-2. The only code in this card's next slice is `scripts/antiphon disk-census`. It is a local classifier plus a CLI. It does not call `RunnerWorktreeRetentionService`, the residue journal, `POST .../runner-retention/.../preview`, or `POST .../runner-retention/.../execute`.

Rejected: resume `feat/card-task-31b4f119` or `feat/card-task-b6896b86`. Review 019ea076 and Review 7f0e8960 found 14 blockers in that design, including an Execute handler that can start ordinary retention and a census that can report complete after an exhausted inventory.

D-3. Fail closed. The stdout delete list is empty unless the run's first report line is `complete=true`. `complete=false` when any in-population name is unclassified, the holder probe is missing, times out, or exits non-zero, a stat is unreadable, or an entry cap is hit. A known refusal (too young, holder present, wrong uid, symlink, not a directory, `owner_unproven`) classifies that path and does not by itself blank other eligible paths.

Rejected: print eligible paths beside an unknown. That is the truncated-census failure from Review 7f0e8960.

D-4. The population is direct children of `/work/evidence`, `/work/review-evidence`, `/work/code-evidence`, `/work/merge-evidence`, and `/work/test-evidence`, plus direct children of `/tmp` whose names start with `antiphon-`. An absent evidence root is empty and complete for that root. Known-keep names, which are not candidates and do not block `complete`, are `antiphon-pwsh-cache-*`, `antiphon-checkpoint-libgit2-noconfig-*`, `antiphon-git-config-probe`, `antiphon-libgit2-noconfig`, `antiphon-pty-hosts`, and `antiphon-pty-*`. The candidate grammar is `antiphon-` plus eight hex digits plus `-`. Every other `antiphon-*` name is unclassified. Evidence children are eligible only when a caller-supplied proof file names that exact path as terminal. This slice's proof file is optional and local. With no proof file, every evidence child is `owner_unproven`. The tool does not call the task API.

Rejected: ask the retention census or the task store for owner proof. That couples the tool to the service the reviews rejected.

D-5. A candidate's age is the newest regular-file mtime under it, following no symlink. Eligible requires at least 48 hours. That is the conservative end of the 2026-11-20 housekeeping rule.

Rejected: the sweep's 24-hour `MinAgeHours`, and the evidence lane's 7-day age, as this list's floor. Twenty-four hours is the sweep's own dry-run rule. Seven days would hide the fresh-clone leftovers this census exists to name. Evidence paths stay `owner_unproven` in this slice either way.

D-6. The holder check is the image binary `/usr/local/lib/antiphon-workspace-holder-probe`, argv `(path, caller pid, "0")`, the same contract as `ProcWorkspaceSlotProcessProbe.ObserveWithCapabilities`. Exit 0 and only `pid c` or `pid f` lines, with zero holders, is clear. Anything else is unknown. Tests inject a fake probe. A missing probe is unknown, not clear.

Rejected: scan `/proc` from the CLI. uid 1654 cannot read root descriptors. The probe exists so that scan is not repeated.

D-7. No `Execute=true`, no image rebuild, and no server restart. A later housekeeping delegate may delete only exact lines from a `complete=true` delete list, by literal path, under the 2026-11-20 rule. This plan does not run that delete.

Rejected: turn on `RunnerWorktreeRetention:Execute` or `TempSweep:Execute`, or call the one-shot execute route.

D-8. Item (3), a per-task evidence budget, and a distinct 8 percent alert, are not this slice. The 15 percent warning is already `WorkspaceDiskAlarm:UsedPercent` 85 (used at or above 85 percent). `WarnFreeGiB` 60, `MinFreeGiB` 40, and `HoldFreeGiB` 20 are the absolute steps under that. CARD-2126 stays the open card for the evidence budget and for separating Postgres from this volume. CARD-1895 stays parked; its revisit trigger is under 100 GiB free, and the measured free space is about 385 GiB.

Rejected: add an 8 percent band or a new budget setting beside the census. The percentage warning already fires at 15 percent free. The budget has an open owner.

## Ground truth

Measured 2026-12-10 from the runner container (uid 1654). `ssh mc@server2` failed host-key verification: this account has no `known_hosts`. `/`, `/work`, `/tmp`, and `/state` are the same ext4 LV `ubuntu-vg/ubuntu-lv`. `df -B1` on that LV: size 968012517376, used 514699993088, available 413911871488, 56 percent. `du -xhd 1`: `/work` 69G (`worktrees` 68G, `repos` 291M, `retained` 856M, `workspace-slots` 56K); `/tmp` 42G. The five evidence roots are absent. `/work/retained` exists. Host paths outside these mounts (images, homes, the journal) were not walked.

| Card item | What master and the running tree do |
|---|---|
| (1) Holder check in the runner image | Present. `docker/session-runner-grok/Dockerfile` installs `/usr/local/lib/antiphon-workspace-holder-probe` with `cap_dac_read_search,cap_sys_ptrace=ep`. The running file is mode `0750` root:app, dated 2026-12-07 12:17Z, and `getcap` shows those two capabilities. `ProcWorkspaceSlotProcessProbe` uses it and treats a failed read as incomplete (`WorkspaceSlotSeams.cs`). |
| (2) Mirror retention and temp sweep, dry-run | Present and still dry-run. `server/appsettings.json` has `RunnerWorktreeRetention:Enabled=true`, `Execute=false`, `TempSweep:Enabled=true`, `TempSweep:Execute=false`, `EvidenceEnabled=true`, `claude-scratch` false, `review-clone` true. `docker-compose.server2-server.yml` sets `RunnerWorktreeRetention__Execute=false`. The same `Execute=false` is on deployed `57d4ec4a`. `docs/docker-stack.md` "Runner worktree retention (CARD-1677)" matches that. Standing runner features include `workspaceRetentionV1` and `tempSweepV1`. `evidenceRetentionV1` and `tempSweepAuthorityV1` were advertised on `server2-temp` and not on standing `server2`. |
| (3) Per-task evidence budget | Absent as a "10 GB must be declared" control. `WorktreeCleanup:MaxRetainedEvidenceBytes` is 64 MiB for retained ignored files inside a worktree cleanup, a different budget. The temp-sweep evidence lane exists and is dry-run. |
| (4) Dispatch free-space floor | Present at 20 GiB, not at the card's 30 GiB example. See D-1. Below 40 GiB is `Emergency` (attention Error, retention emergency budget). The checkpoint tool and build-slot broker have no `MinFreeGiB` on master. |
| (5) Alerts at 15 and 8 percent | 15 percent free is the 85 percent used warning (`IsWorkspaceDiskLow`, `AttentionKind.WorkspaceDiskLow`). `HostStatsPollService.PublishDiskAlertsAsync` raises Warning, Error, or Critical from Warn, Emergency, and Hold, through the existing alert sink. There is no 8 percent threshold. Pending alerts are in-memory on that poller. The durable ledger is the parked CARD-2290 work, not on master. |
| Fresh clones, the growth the card named | CARD-2274 is Done. On master, `--clean-source` is a deprecated no-op (`docs/testing-and-build.md`). Leftover `/tmp` trees are still there. Directory mtimes, uid 1654: `antiphon-d3005598-land.bIYSW6` 12G at 2026-12-09 02:38Z, `antiphon-1a73c408-land.gAPY9n` 11G at 02:58Z, `antiphon-77ea6da9-master.zN4vha` 4.8G at 02:33Z, `antiphon-rc25-9e44e4dd` 11G at 05:06Z. `c2152-red-wt` is 5.0G at 2026-12-10 00:41Z and is outside the `antiphon-*` population. `claude-1654` is 40M. Name counts under `/tmp/antiphon-*`: pty 40, pwsh 13, review 6, checkpoint 2, plus one each of rc25, libgit2, git, and the three eight-hex candidates. Directory mtime is not the newest-file age the tool uses. |

`/tmp/antiphon-rc25-*` and `/tmp/antiphon-review-*` are unclassified under D-4. A live run against this tree is expected to print `complete=false` and an empty delete list until a later grammar slice classifies them. That result is the fail-closed contract, not a defect in the tool.

## Closed work and open overlaps

| Item | Closed card that already covers it | Still open, not a duplicate to close 2269 with |
|---|---|---|
| (1) holder probe | CARD-1677 Done. The probe is in the image and on the running filesystem. | None for the probe binary. |
| (2) dry-run retention and temp sweep | CARD-1677 Done. CARD-1794 Done added the one-shot execute route and the absolute free-space alarm. Checked-in `Execute` stays false. | CARD-1896 is in Review: unregistered-prefix rows, fair order, and registering scratch clones. It does not replace this census. |
| (3) evidence budget | None. CARD-2251 Done prunes the review-engine artifact store, a different tree. | CARD-2126 is Backlog and overlaps (1)-(5), including the budget and a separate Postgres volume. It is not closed. CARD-1895 is Backlog and parked until free space is under 100 GiB. |
| (4) dispatch floor | The 20 GiB hold is on master. CARD-1794's alarm work is closed. | CARD-2290 Backlog: do not enable the soft floor. CARD-2291 Backlog: warm-worker owner-ended checkpoints. |
| (5) 15 percent alert | CARD-1677 S3 `WorkspaceDiskLow` at 85 percent, plus CARD-1794's GiB floors. | The 8 percent band and the durable alert ledger stay on CARD-2290. |
| Fresh-clone root cause | CARD-2274 Done. | Leftover trees are this census, not a reason to reopen 2274. |

## Census contract

Command: `scripts/antiphon disk-census --root <dir> --temp <dir> [--probe <path>] [--proof <file>] [--report <file>]`.

Defaults for a real run are the five evidence roots under `--root` (default `/work`) and `--temp` default `/tmp`, probe default `/usr/local/lib/antiphon-workspace-holder-probe`. Tests pass a fixture root, a fixture temp, and a fake probe. The command never deletes, renames, or opens a retention URL.

Report, first line `complete=true` or `complete=false`, then one verdict line per considered path: `eligible`, `refused:<reason>`, `keep`, or `unclassified`. Stdout delete list, only when `complete=true`: one canonical literal path per line, direct children only, no globs. Exit 0 when `complete=true` (the delete list may still be empty). Exit 1 when `complete=false`. Exit 2 on usage. Caps, hit means `complete=false` and an empty delete list: 10000 direct children per root, 100000 walked entries per candidate, depth 8. A symlink at the candidate or inside it refuses that candidate (`symlink`) after the link is not followed. A candidate whose walk cannot be finished is unknown.

Eligible requires every one of: candidate grammar, canonical path equal to the printed string, directory, runner uid 1654 on the candidate, newest regular-file mtime at least 48 hours, holder scan complete and empty, and for an evidence child a proof-file line that is exactly that path. `c2152-red-wt` and other non-`antiphon-` temp names are outside the population. They are not unclassified and they are not eligible.

Architecture. This command is a new local seam, not a server seam. If it were deleted, the housekeeping delegate would have no fail-closed list and must not invent paths. The contract that justifies keeping it is an empty delete list unless `complete=true`. `RunnerTempSweep` stays the dry-run family sweeper. This command does not replace it.

This plan adds no session that waits for input.

## Slices

S1. Add `tests/Antiphon.Tests.Scripts/Scripts/Card2269DiskCensusCommandTests.cs`, namespace `Antiphon.Tests.Scripts`, `[Category("Unit")]`. Commit it red: the production type `Antiphon.Scripts.DiskCensus` does not exist, so the test project does not compile.

S2. Add `scripts/lib/Antiphon.Scripts/DiskCensus.cs` (the pure classifier) and `scripts/lib/Antiphon.Scripts/DiskCensusCommand.cs` (argv, probe process, report and delete list). Register `disk-census` in the `Commands` dictionary in `scripts/lib/Antiphon.Scripts/Program.cs` next to the operator-tool entries, and add the usage sentence in `WriteUsage`. Add one paragraph under the temp-sweep section of `docs/docker-stack.md`: unregistered historical `antiphon-*` trees and the five evidence roots are listed by `scripts/antiphon disk-census`, which does not call retention and prints no delete list unless `complete=true`. Commit green.

No edit to `RunnerWorktreeRetentionService.cs`, `RunnerTempSweep.cs`, `WorkspaceDiskPressure.cs`, `server/appsettings.json`, or the Execute endpoints.

`Card2269DiskCensusCommandTests` methods, eight `[Test]` methods and no `[Arguments]` rows:

1. `eligible_clone_is_listed_only_when_old_unheld_and_complete` — one direct child `antiphon-0123abcd-master.suffix`, uid of the fixture, newest file 49 hours old, fake probe exit 0 and no stdout. `complete=true` and the delete list is that one path.
2. `a_holder_line_refuses_the_candidate` — the same tree, probe stdout `42 f`. Verdict `refused:holder`. Delete list empty. `complete=true`.
3. `missing_probe_is_unknown_and_prints_no_delete_list` — probe path absent. `complete=false`, exit 1, empty delete list.
4. `unclassified_antiphon_name_blocks_the_delete_list` — `antiphon-rc25-abcdef12` beside an otherwise eligible eight-hex clone. `complete=false`, empty delete list, the rc25 path marked `unclassified`.
5. `known_keep_names_are_not_candidates` — `antiphon-pwsh-cache-x`, `antiphon-pty-hosts`, and `antiphon-pty-1` are `keep`. They do not block an eligible sibling.
6. `evidence_child_without_proof_is_owner_unproven` — `evidence/task-0123abcd` old and unheld. Verdict `refused:owner_unproven`. `complete=true` when nothing else is unknown. A proof file containing that exact path makes it eligible.
7. `a_symlink_candidate_is_refused_and_not_followed` — the candidate name is a symlink. Verdict `refused:symlink`. The target is not walked.
8. `an_entry_cap_is_incomplete` — the walk reports the cap hit. `complete=false`, empty delete list.

The red commit's failure is that `DiskCensus` is missing, so the class does not compile. S2 makes these eight methods pass. A new test that only compares the tool to itself is not in this list.

## Existing tests affected

None. No migration, public DTO, route, operation label, remote script function, or statement budget. `scripts/lib/Antiphon.Scripts/Program.cs` is not a path in [tests/impacted-classes.json](../../../tests/impacted-classes.json). The new files are not either. Ordinary Code scope is `Card2269DiskCensusCommandTests`. Merge and rc use that table only if a later edit touches a listed path.

## Performance budget

Selection: `/*/*/Card2269DiskCensusCommandTests/*` on `tests/Antiphon.Tests.Scripts`. One class, eight tests, no arguments, so eight executed results. No AppHost, container, migration, database, or network. Each test builds a few fixture directories and runs the classifier in process, with a fake probe that is a no-op or a missing path. Setup is per test. There is no shared host. Build and build-slot wait are outside the test body.

No measured p95 exists for this class. `EstimatedMinutes` 12 is a provisional build-dominated ceiling, chosen to stay on the importer's 15-minute advisory (`max(15, 3 * 12)` = 36 minute row timeout). It is not a measured p95 and not a 2x body timeout. The test body should be seconds. Code records the CP-1 wall in the checkpoint line. TestDesign replaces 12 if that wall, or a later sample, says the row needs a different estimate. No new `[Timeout]` on the class. No run over 30 minutes is expected. No Debug task is owed for duration unless CP-1 exceeds 30 minutes.

Recording: the checkpoint TRX under the row's run directory. Phase times are the checkpoint line's build and test fields. External calls: none in the unit tests. The live probe is not part of CP-1.

## Activation

| Change | Class |
|---|---|
| Land the CLI | No server restart and no runner image rebuild. A checkout on the Linux runner runs it. |
| Live census | The delegate who has the volume runs the command. It does not delete. |
| Delete | Later housekeeping delegate, operator rule 2026-11-20, exact paths from a `complete=true` list only. Not this slice. |
| `Execute=true` for mirror retention or the temp sweep | Operator-only. Not this plan. |
| Soft floor, checkpoint `MinFreeGiB`, durable 8 percent ledger | CARD-2290 and CARD-2291. Operator-only to resume. |
| Further LV growth | Already extended. Another extend is operator-only. |

## Verification design

V-1. An old, unheld, canonical eight-hex clone is the only delete-list line when the run is complete.
V-2. A holder, a symlink, a too-young tree, or an evidence child without proof is a known refusal and is not on the delete list.
V-3. A missing probe, an unclassified `antiphon-*` name, or an entry cap yields `complete=false`, exit 1, and an empty delete list.
V-4. Known-keep names do not become candidates and do not hide an eligible sibling.
V-5. The command source does not reference `RunnerWorktreeRetentionService`, the residue execute route, or an unlink API. The tests do not create files under the real `/tmp` or `/work`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c2269-census/` | disk-census | `/*/*/Card2269DiskCensusCommandTests/*` | V-1, V-2, V-3, V-4, V-5 | all 8 methods, 0 failed | 8 | 12 |

`Min` is 8 executed tests. `EstimatedMinutes` is the provisional 12 minute wall, including the build. Cost's ordinary floor for Code is 12 minutes plus authoring. One build, native output, this worktree, head mode, `--expected-source-sha` the committed HEAD. Omit `--runner` and `--platform`.

### Cost

Code floor: 12 minutes from the table, plus authoring the two commits. No second project. No live `du` of `/work` or `/tmp` in the checkpoint.
