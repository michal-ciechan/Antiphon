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

This section replaces the plan-stage sketch. There is one `### Checkpoints` table. CP-1 is the eight methods named in Slices, on `tests/Antiphon.Tests.Scripts`, filter `/*/*/Card2269DiskCensusCommandTests/*`, Min 8, EstimatedMinutes 12, portable. Omit `--runner` and `--platform`. The 20 GiB `HoldFreeGiB` hold stays as shipped. CARD-2290 and CARD-2291 stay out of this slice. Ordinary scope is this class. S1's red compile is an unlisted witness with a reason; it is not a checkpoint row.

### Inspection

| Bodies read | Boundary |
|---|---|
| This plan at `ff9b9830398f74a3b7c04643d9330ed0c895271c`: D-1 through D-8, Census contract, Slices, Performance budget | V-1 through V-9 and R-1 through R-5. The sketch that stood here is replaced by this section. |
| `src/Antiphon.SessionRunner/WorkspaceSlotSeams.cs` `ObserveWithCapabilities`: argv `(path, caller pid, "0")`; exit 0; a line is `pid c` or `pid f` with pid > 0; anything else is an incomplete scan | Probe grammar for V-2, V-3, R-2, G-14. This card does not edit that file. |
| `tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj`: the `Antiphon.Scripts` reference is `ReferenceOutputAssembly="false"`, and `ServerTestsCommand.cs` is compiled in by a `Compile Include` link. `TestDataPruneCommandTests.Run` is the in-process command shape. `C849SavedDonorImportTests` is the in-memory filesystem shape. `DelegateScriptRunner.RepoRoot` is the checkout locator. | Type reachability for S1 and S2. No `DiskCensus` source and no census tests exist at this commit. |
| `docs/docker-stack.md` "Runner temp sweep" | Excluded. The S2 paragraph is documentation Code adds. CP-1 does not execute the sweep. |

Excluded from V/R: `AgentTaskDispatcher`, `WorkspaceDiskAlarmSettings`, `RunnerWorktreeRetentionService`, `RunnerTempSweep`, the residue journal, the preview and execute routes, `server/appsettings.json`, and the image probe binary. They stay as shipped.

### Delivery inventory

The census has no queue, no session input, and no async handoff. The producer is `DiskCensusCommand.Execute` in this process. The destination is the stdout writer and the report writer the caller passes. The persistence boundary is those two writers; a later housekeeping delegate reads a `complete=true` stdout list and is outside this slice. Recovery is fail-closed: `complete=false` leaves stdout empty and returns exit 1. The receipt is the text those writers hold after `Execute` returns, matched by the fixture path strings. The test's `StringWriter` pair is the declared substitute for a cross-process recipient. Request text, a queued row, and an ack are not the receipt. There is no `UserPrompt` transcript.

Stdout is only the delete list. The report writer receives `complete=true` or `complete=false` on the first line, then one verdict line per considered path. Verdict lines use `\n` on every platform. A verdict line is `eligible <path>`, `refused:<reason> <path>`, `keep <path>`, or `unclassified <path>`. The path is the canonical fixture string, ordinal-equal, with no trailing separator and no glob. When `complete=false`, stdout has zero path lines and the exit is 1. When `complete=true`, the exit is 0 and stdout is one canonical path per line. Tests strip one trailing newline and compare the remaining lines.

### Red before green

S1 adds `tests/Antiphon.Tests.Scripts/Scripts/Card2269DiskCensusCommandTests.cs` only. The class references `Antiphon.Scripts.DiskCensusCommand`. The scripts assembly is not a compile reference, and the two production files are absent, so the test project fails to compile. That compile is the red witness. It is unlisted because the checkpoint table starts at S2 and its Expect is green. Reason to report: `S1 red witness: DiskCensus is absent, so Card2269DiskCensusCommandTests does not compile`.

Run it through the host slot, native output, one build, only when `/proc/loadavg`'s first field is below 16:

`TEMP=/tmp ANTIPHON_LINUX_COMPILER_POLICY=0 scripts/antiphon build-slot --label c2269-s1-red -- dotnet build tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj -p:UseAppHost=false --nologo`

Pass no `-o`, `--output`, or `OutputPath`. The build exits non-zero and the log names `DiskCensus` or `DiskCensusCommand`. Exit 4 is a slot timeout: report the witness as not run. Do not retry it unleased or with `--no-slot`.

S2 adds `DiskCensus.cs` and `DiskCensusCommand.cs`, registers `disk-census` in `Program.cs`, adds the usage sentence, adds the docker-stack paragraph, and links the two new files into `Antiphon.Tests.Scripts.csproj` the way `ServerTestsCommand.cs` is linked:

`Compile Include="../../scripts/lib/Antiphon.Scripts/DiskCensus.cs"` and the matching line for `DiskCensusCommand.cs`, both `Link`ed under `Scripts/`.

Leave `ReferenceOutputAssembly="false"`. Do not link `Program.cs` (a second entry point). After that commit, CP-1 is the green witness: 8 executed, 0 failed, 0 skipped.

`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2269-disk-census-plan.md --expected-source-sha <full HEAD> --rows CP-1`

Head mode. Omit `--runner` and `--platform`. The checkpoint tool takes its own slot; do not wrap this command in `build-slot`. Start it only when the one-minute load is below 16. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run.

Each of the eight methods asserts an outcome the missing type cannot satisfy. S1 is red because the production type is absent. A compile that succeeded at S1 would mean the tests do not name that type.

### Test recipe

Call `DiskCensusCommand.Execute` in process. Pass a read-only IO double, a `TimeProvider` fixed at `2026-12-10T12:00:00Z`, a probe double, `ExpectedUid` 1654, and the production limits unless a cap arrangement overrides them. The production CLI parses `disk-census --root --temp [--probe] [--proof] [--report]`, uses real disk IO, `TimeProvider.System`, uid 1654, limits 10000 direct children per root, 100000 walked entries per candidate, and depth 8, and starts the probe binary only when that path exists. Tests pass writers and doubles, so CP-1 starts zero child processes and creates zero files under the live `/tmp` or `/work`. Fixture path strings use the prefixes `/fixture/work` and `/fixture/tmp`.

The IO double records every call and has no write method. `Stat` can throw `IOException` for one path. A node is a directory, a regular file, or a symlink whose target path is recorded and whose children are not walked. Age is the newest regular-file `LastWriteTimeUtc` at or after the clock minus 48 hours. A directory mtime is not an age. A symlink is not a regular file. Exactly 48 hours is eligible. 47 hours is `refused:too_young`. A candidate with no regular file is `refused:too_young` because the age is unproven, and that refusal leaves `complete=true`.

Temp population is the direct children of `--temp` whose names start with `antiphon-`. The candidate grammar is `antiphon-` plus eight hex digits plus `-`. Every other `antiphon-*` temp name is unclassified. `antiphon-pwsh-cache-*`, `antiphon-checkpoint-libgit2-noconfig-*`, `antiphon-git-config-probe`, `antiphon-libgit2-noconfig`, `antiphon-pty-hosts`, and `antiphon-pty-*` are `keep`. A temp name that does not start with `antiphon-` is outside the population: it is absent from the report and from stdout, and it leaves `complete` alone. Evidence population is every direct child of `evidence`, `review-evidence`, `code-evidence`, `merge-evidence`, and `test-evidence` under `--root`. Evidence children do not use the hex grammar. An evidence child is eligible only when the other eligible conditions hold and a proof line is ordinal-equal to that path. Any other proof line, including a proper prefix, a trailing slash, or a path outside those five roots, leaves `refused:owner_unproven`. An absent evidence root is an empty complete root.

A clear probe observation is: the probe path existed, the start was not cancelled, the exit is 0, and every stdout line is `pid c` or `pid f` with pid > 0, and there are zero such lines. A holder line is `refused:holder` and leaves `complete=true`. A missing path, a non-zero exit, a timeout result, or a malformed line (`42 x`, `0 f`) is unknown: `complete=false`, exit 1, stdout empty. Unknown, unclassified, a cap, and an unreadable stat are run-wide: one of them withholds every path, including an otherwise eligible sibling. A known refusal withholds only that path.

`DiskCensusProbe.StartArguments(path, callerPid)` returns `(path, callerPid.ToString(), "0")`. The real start uses that triple and does not start a process when the probe path is absent. Tests assert the triple. They do not start `/usr/local/lib/antiphon-workspace-holder-probe`.

Cap arrangements pass a limit override of 2 and plant 3 entries. Production constants stay 10000, 100000, and 8. An override is how the row stays in seconds. Unreadable stat and every cap set one incomplete flag before stdout is built. Catching the `IOException` and continuing is a defect.

The class has eight `[Test]` methods and zero `[Arguments]` rows. Arrangements inside a method count as one executed result. `Min` is 8. Shouldly fails on the first assertion, so the order below is the positive-control reachability order.

### Proves it works now

- V-1 | `eligible_clone_is_listed_only_when_old_unheld_and_complete`. One temp child `antiphon-0123abcd-master.suffix`, uid 1654, one regular file at 49 hours (`2026-12-08T11:00:00Z`), probe clear. `complete=true`, exit 0, stdout is exactly `/fixture/tmp/antiphon-0123abcd-master.suffix`. The same shape at exactly 48 hours is the same single line. At 47 hours the verdict is `refused:too_young`, `complete=true`, stdout empty. A candidate with no regular file is `refused:too_young` and stdout is empty. Uid 1655 is `refused:wrong_uid`, `complete=true`, stdout empty.
- V-2 | `a_holder_line_refuses_the_candidate`. The V-1 tree with probe stdout `42 f` and exit 0, then again with `42 c`. Verdict `refused:holder`, `complete=true`, exit 0, stdout empty. `StartArguments("/fixture/tmp/antiphon-0123abcd-master.suffix", 4242)` is that path, `4242`, and `0`.
- V-3 | `missing_probe_is_unknown_and_prints_no_delete_list`. The V-1 tree is present. Four observations, each run-wide: probe path absent; exit 1 and empty stdout; timeout; malformed `42 x` and malformed `0 f`. Each ends `complete=false`, exit 1, stdout empty, and the eligible path is absent from stdout.
- V-4 | `unclassified_antiphon_name_blocks_the_delete_list`. World A is the plan's pair: `antiphon-rc25-abcdef12` beside the V-1 clone. `complete=false`, exit 1, stdout empty, report contains `unclassified /fixture/tmp/antiphon-rc25-abcdef12`. World B: `antiphon-0123abcd` (eight hex and no following hyphen) is unclassified and stdout is empty. World C: `antiphon-pty` (the keep globs do not cover it) is unclassified and stdout is empty.
- V-5 | `known_keep_names_are_not_candidates`. `antiphon-pwsh-cache-x`, `antiphon-checkpoint-libgit2-noconfig-1`, `antiphon-git-config-probe`, `antiphon-libgit2-noconfig`, `antiphon-pty-hosts`, and `antiphon-pty-1` are `keep`. They are absent from stdout. The V-1 sibling is the only stdout line and `complete=true`. `c2152-red-wt` is absent from the report and from stdout. A regular file nested under the eligible clone is not its own stdout line.
- V-6 | `evidence_child_without_proof_is_owner_unproven`. `/fixture/work/evidence/task-0123abcd` is old, uid 1654, unheld, and a directory. With no proof line: `refused:owner_unproven`, `complete=true`, stdout empty. A proof line that is a proper prefix of that path, the path plus a trailing slash, or `/fixture/work/retained/task-0123abcd` leaves the same refusal. The exact path as a proof line makes stdout that one path and `complete=true`. The other four evidence roots are absent and `complete` stays true.
- V-7 | `a_symlink_candidate_is_refused_and_not_followed`. The candidate name is a symlink to `/fixture/outside/secret`, which holds an old regular file. Verdict `refused:symlink`. The IO log has no stat or child listing of `/fixture/outside/secret`. `complete=true`. The symlink path is absent from stdout. A V-1 sibling on the temp root is the only stdout line. A second arrangement is a regular file whose name is the V-1 grammar: `refused:not_directory`, absent from stdout, `complete=true`.
- V-8 | `an_entry_cap_is_incomplete`. Production limits are 10000 children, 100000 entries, and depth 8. With the children limit overridden to 2, three in-population temp children yield `complete=false`, exit 1, stdout empty. The same outcome for an entry-count override of 2 with three nested regular files, and for a depth override of 2 with a regular file deeper than 2. A stat that throws `IOException` on one candidate, beside a V-1 sibling, yields `complete=false`, exit 1, and stdout that omits both paths.
- V-9 | The read-only snapshot of the IO double is equal before and after every method. `DiskCensus.cs` and `DiskCensusCommand.cs`, read from `DelegateScriptRunner.RepoRoot`, are free of the substrings `Directory.Delete`, `File.Delete`, `Directory.Move`, `File.Move`, `RunnerWorktreeRetention`, and `runner-retention`. `Program.cs` contains the command key `disk-census` and the usage sentence names `disk-census`. V-9's source assertions run inside the eligible-clone method after that method's age and uid arrangements.

### Guards the regression

- R-1 | `complete=false` yields exit 1 and zero stdout paths, including when an otherwise eligible sibling exists. Methods for V-3, V-4, and V-8.
- R-2 | A probe observation that is not a clear empty scan is unknown. A holder line stays a known refusal. Methods for V-2 and V-3.
- R-3 | Too young, wrong uid, holder, symlink, non-directory, and missing exact proof each withhold that path and leave a completed run's other eligible path on stdout. Methods for V-1, V-2, V-6, and V-7.
- R-4 | An unclassified `antiphon-*` name withholds the whole stdout list. A temp name outside `antiphon-*`, and a nested path, stay off the report and off stdout. Methods for V-4 and V-5.
- R-5 | The IO snapshot is unchanged and the two new source files are free of unlink and retention tokens. V-9.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-3. Stdout is empty unless the report's first line is `complete=true`. `complete=false` returns exit 1. | PC-1 |
| G-2 | D-6. Missing probe, non-zero exit, timeout, and a malformed line are one unknown predicate, not a clear scan. | PC-2 |
| G-3 | D-3 and D-6. A `pid c` or `pid f` line with pid > 0 is `refused:holder` and leaves `complete=true`. | PC-3 |
| G-4 | D-3 and D-4. Any other in-population `antiphon-*` name is unclassified and withholds stdout. | PC-4 |
| G-5 | D-4. The six keep patterns are `keep` and leave an eligible sibling listable. | PC-5 |
| G-6 | D-4. An evidence child is eligible only when a proof line is ordinal-equal to that path. | PC-6 |
| G-7 | D-3. A symlink candidate is `refused:symlink` and the target is not walked. | PC-7 |
| G-8 | D-3. A child cap, an entry cap, a depth cap, or an unreadable stat sets one incomplete flag and withholds stdout. Production limits stay 10000, 100000, and 8. | PC-8 |
| G-9 | D-4. A temp child outside `antiphon-*`, and a path that is not a direct child of an allowed root, is absent from the report and from stdout. | PC-9 |
| G-10 | D-5. Eligible age is at least 48 hours on the newest regular file. 47 hours and a missing regular file are `refused:too_young`. | PC-10 |
| G-11 | Census contract. Eligible uid is 1654. Any other uid is `refused:wrong_uid`. | PC-11 |
| G-12 | D-2 and D-7. The command deletes nothing: the IO snapshot is unchanged, and the two new files are free of unlink and retention tokens. | PC-12 |
| G-13 | D-3. A candidate that is a regular file is `refused:not_directory`. | PC-13 |
| G-14 | D-6. Probe start arguments are `(path, caller pid, "0")`. | PC-14 |

14 guards, 14 controls, none missing, no control mapped twice. The four unknown observations share G-2's predicate. The three caps and the unreadable stat share G-8's flag. Code keeps those shared sites so one defect reaches every arrangement of that guard. If Code splits a shared site, binding adds one variant per branch before Mutation; that split is `adequacy-gap` until the extra variant exists.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, method-scoped, one variant at a time, on the landed SHA. The filter for a variant is `/*/*/Card2269DiskCensusCommandTests/<method>`. Each variant is a baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. These payloads are unbound: **binding required after Code**. Classification of every row is `higher-tier-required` with reason `binding-missing`. Bind file, context, preimage, and the assertion text at the landed sources. Local inherited phases only.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
|---|---|---|---|---|
| PC-1 | v1 | `unclassified_antiphon_name_blocks_the_delete_list` | After the report is `complete=false`, still write the eligible sibling to stdout. | World A step "stdout empty" fails. `complete=false` and the unclassified line still hold, so the earlier assertions pass. |
| PC-2 | v1 | `missing_probe_is_unknown_and_prints_no_delete_list` | The shared clear predicate returns clear when there are zero holder lines, ignoring missing, exit, timeout, and malformed lines. | The missing-probe arrangement fails at `complete=false`. The other three share that predicate and would fail next. A clear-scan arrangement is not in this method, so a holder line cannot mask it. |
| PC-3 | v1 | `a_holder_line_refuses_the_candidate` | Ignore holder lines and treat that observation as clear. | The `42 f` arrangement fails at `refused:holder`. `42 c` is the same site. |
| PC-4 | v1 | `unclassified_antiphon_name_blocks_the_delete_list` | Skip names that would be unclassified, as if they were outside the population. | World A fails at `complete=false` because the rc25 name was skipped and the sibling stayed eligible. |
| PC-5 | v1 | `known_keep_names_are_not_candidates` | Empty the keep matcher so every former keep name is unclassified. | The first keep name fails at verdict `keep`. |
| PC-6 | v1 | `evidence_child_without_proof_is_owner_unproven` | Treat a missing proof line as a match. | The no-proof arrangement fails at `refused:owner_unproven`. |
| PC-6 | v2 | `evidence_child_without_proof_is_owner_unproven` | Replace ordinal equality with `candidate.StartsWith(proofLine)`. | The no-proof arrangement still refuses. The proper-prefix proof line then fails at `refused:owner_unproven`. |
| PC-7 | v1 | `a_symlink_candidate_is_refused_and_not_followed` | Follow the symlink and classify the target as the candidate directory. | Fails at `refused:symlink`. The target-open log is the next assertion if a mutant labels the link and still walks. |
| PC-8 | v1 | `an_entry_cap_is_incomplete` | Ignore the shared incomplete flag and write eligible paths. | The children-limit arrangement fails at `complete=false`. Entry cap, depth, and unreadable stat set that same flag. |
| PC-8 | v2 | `an_entry_cap_is_incomplete` | Catch `IOException` from stat and continue the run. | The cap arrangements still withhold stdout. The unreadable arrangement fails at `complete=false`. |
| PC-8 | v3 | `an_entry_cap_is_incomplete` | Change the production children constant from 10000 to 100000. | Fails at the production-limit assertion. The override-2 arrangements still withhold stdout. |
| PC-9 | v1 | `known_keep_names_are_not_candidates` | Treat every direct temp child as in population. | The six keep assertions still pass. `c2152-red-wt` then fails the absence assertion. |
| PC-10 | v1 | `eligible_clone_is_listed_only_when_old_unheld_and_complete` | Set the minimum age to zero. | The 49-hour and exact-48-hour arrangements stay eligible. The 47-hour arrangement fails at `refused:too_young`. |
| PC-11 | v1 | `eligible_clone_is_listed_only_when_old_unheld_and_complete` | Skip the uid comparison. | The age arrangements stay as they are. Uid 1655 fails at `refused:wrong_uid`. |
| PC-12 | v1 | `eligible_clone_is_listed_only_when_old_unheld_and_complete` | In `DiskCensus.cs`, add a private const whose text contains `Directory.Delete`, referenced by a condition that is never true. | Age and uid assertions pass. The source scan fails on `Directory.Delete`. A live `Directory.Delete` of a `/fixture` path throws and is not this variant. A concatenated token is an equivalent mutant the scan does not see; binding records that limit. |
| PC-12 | v2 | `eligible_clone_is_listed_only_when_old_unheld_and_complete` | The same shape with text `RunnerWorktreeRetentionService`. | The unlink scan still passes. The retention scan fails. |
| PC-13 | v1 | `a_symlink_candidate_is_refused_and_not_followed` | Treat a regular file as a directory and apply the eligible rules. | The symlink arrangement still refuses. The file arrangement fails at `refused:not_directory`. |
| PC-14 | v1 | `a_holder_line_refuses_the_candidate` | Return `"1"` as the probe's third argument. | The `42 f` and `42 c` refusals still hold. `StartArguments` fails at the third value `0`. |

18 variants. Each baseline and restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, and the failed assertion is the one named for that variant.

### Out of scope

A live walk of today's `/tmp` and `/work`. Those trees contain unclassified `antiphon-rc25-*` and `antiphon-review-*` names, so a live `disk-census` is expected to print `complete=false` and an empty delete list. That walk is the contract applied to the measured tree. It is not CP-1, and it is not a delete. Exit 2 usage parsing beyond the registered command key, the image probe process, a real uid lookup, `HoldFreeGiB`, CARD-2290, CARD-2291, retention Execute, and the housekeeping delete that may later consume a `complete=true` list.

### Existing tests affected

None. No migration, public DTO, route, operation label, remote script function, or statement budget. The new class is `Card2269DiskCensusCommandTests`. `Program.cs` and the new files are not rows in `tests/impacted-classes.json`.

### Cost

Ordinary Code floor is the table sum, 12 minutes, plus authoring S1 and S2. The S1 red witness is one extra native `build-slot` build of `tests/Antiphon.Tests.Scripts`, provisional 8 minutes, unlisted with the reason above. It is not part of the 12. No second test project. No live `du` of `/tmp` (measured 42G) or `/work` (measured 69G): that omission saves the whole unbounded walk, counted here as zero checkpoint minutes.

CP-1 has no measured p95. EstimatedMinutes 12 stays. It is a build-dominated ceiling under the importer's 15-minute advisory. The derived row timeout is `max(15, 3 * 12)` = 36 minutes. The derived total is `max(30, 2 * 12 + 10)` = 34 minutes. No `totalTimeoutOverrideReason`. The 34-minute total is the tighter deadline, and a build plus a seconds-long body fits in it. The test body is in process: 0 git, dotnet, shell, or probe starts per test; per-test setup is the IO double and the fixed clock; there is no shared host and no new `[Timeout]`. R10 is met by that double. A real directory, a real symlink, a chmod, or a 100000-entry tree would make the row depend on host speed and privileges, so those are not the fixture.

Each PC phase rebuilds through its own slot and runs one method. Provisional 10 minutes per phase, same build-dominated shape as the 12-minute row, with no measured phase p95. 18 variants × 3 phases × 10 minutes = 540 minutes. The variants edit one classifier, so they run one at a time. The saving against a class-wide or full-suite phase is the unrun remainder of `Antiphon.Tests` (about 25.5 minutes) and of this class's other seven methods; the build remains. Start every build and every CP-1 only when the one-minute load is below 16. One build at a time in this worktree. Exit 4 ends that phase as not run.

Code floor 12 minutes. S1 witness 8 minutes. PC floor 540 minutes. Total verification time 560 minutes before authoring and before slot queue time. All 18 variants run at Mutation. guards=14, mapped=14, missing=0, duplicate PC maps=0.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c2269-census/` | disk-census | `/*/*/Card2269DiskCensusCommandTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-9, R-1, R-2, R-3, R-4, R-5 | all 8 methods, 0 failed, 0 skipped | 8 | 12 |

