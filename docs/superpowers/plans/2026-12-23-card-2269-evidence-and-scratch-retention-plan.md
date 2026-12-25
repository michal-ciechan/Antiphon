# CARD-2269 | Bound checkout, scratch and evidence growth

Prevent a second build tree before it fills a slot. Leave existing files with their owners. **No new deletion, no Execute request and no settings change.** A dry run can identify old bytes. It cannot recover them or guarantee database headroom.

Antiphon board, CARD-2269 revision 12. The [CARD-2126 measurements](../../investigations/2026-12-23-card-2126-server2-disk-filled-by-unbounded-task-evidence-postgres-crashed.md) came with base `04ace8d81740635c05e9400637cf9ebea2fe5d9f`. Checked the implementation against `origin/master` at `d954d954dc5934509b2721a15aa396679f8c84bb`. This extends the [December 10 census plan](2026-12-10-card-2269-disk-census-plan.md) and covers the per-task evidence budget for both cards. Leave database protection as a separate follow-up.

## Ground truth

| Card assumption or question | Observation and current owner | Consequence |
|---|---|---|
| Old evidence roots explain the current growth | On December 23 worktrees reached **347.97 GiB**, up 4.97 GiB in 12 min 56 s. The five evidence roots plus Debug held steady at 1.39 GiB. Of 17 slots, five open quarantines held 133.89 GiB, seven Free held 122.84 GiB and five Leased held 87.26 GiB. | The three Review subtrees total **46.35 GiB inside** the quarantines. Never add these figures together. This short window gives no forecast. |
| Task source proof still requires fresh clones | CARD-2274 already uses HEAD, tracked changes and hidden index flags. `server/Bundles/stage-review.md` puts scratch under ignored `.antiphon/<name>/`. `CheckpointApp.StartAsync` and `RowCommand.RunAsync` accept the chosen repository. A clean second copy at the right SHA can pass. | Reviews left `verify2531/s1`, `r2667-final/s1` and `round2-7b3ed682`. Two releases reported `nested_unpushed`, the third a changed esbuild entry. Don't attribute every quarantine to Git. |
| Finished or pushed means disposable | `WorkspaceSlotNestedRepositories.CustodyAsync` compares against each nested repo's own remote-tracking refs. `RunnerWorkspaceSlotPool` locks and rehomes on refusal. Warm reset keeps native outputs. The pool budget constrains overflow creation. | An unavailable origin or local-only commit requires preservation. Even the observed 200 GiB pool setting permits the measured total. Existing verified automatic quarantine release is independent of `ScheduledExecute`. |
| The image lacks a holder probe and registered patterns cover task scratch | The [runner image](../../../docker/session-runner-grok/Dockerfile) installs the capability-scoped holder helper. The executable is present. Of **118.92 GiB** in temp, 11 task-prefixed children held 20.27 GiB. Zero matched the four CARD-2126 historical expressions. `RunnerTempSweep.RegisteredFamilies` requires a dot and six characters after `master`, and has no task `-s1-<8>` form. | `antiphon-1f38be41-master` alone was 15.20 GiB. Neither its name nor age proves terminal custody. The legacy `ReviewScratch` marker and `RunnerScratchClonePolicy` are a different contract. |
| A pack limit covers the task | `Evidence/EvidenceContentPolicy.cs` defaults to 25 MiB/file, 256 MiB/pack and 100,000 entries. Validation follows output. `RunnerWorkspaceSlotPool.RetainEvidence` counts existing retained bytes before copying selected reports, with separate 25/256 MiB limits. Task `09d46cb1` already had 1,059,018,618 logical bytes, only 6,091,651 in that copy layout. | No aggregate producer limit across packs. `RunnerEvidenceRetention` matches only 25 of 119 immediate children in five roots. Another 94 held 557,273,088 allocated bytes. Debug is outside those roots. Retained reached 11.07 GiB. |
| Scheduled retention bounds storage | `server/appsettings.json`, `docker-compose.server2-server.yml` and `RunnerWorktreeRetentionService.cs` give a 30-minute schedule, mirror age 12 h and 25 requests, temp/evidence 128 entries and 12 GiB, emergency 200 and 20 GiB. Heavy children wait 24 h, receipts at least 168 h, historical clones 48 h. | Both Execute flags default false. Emergency changes pass limits only. Effective server overrides and actual last sweep mode remain unverified. A 15.20 GiB tree cannot fit a 12 GiB pass. |
| Add 15% and 8% alerts and a dispatch floor | `WorkspaceDiskPressure.cs`, `AgentTaskDispatcher.cs` and `HostStatsPollService.cs` already implement runner warning at ≥85% used or <60 GiB available, Critical at ≥92% used or hold, emergency at <40 GiB and runner dispatch/preparation hold at <20 GiB. A stale low sample can retain a hold. Establishing a hold requires a reading. | The three watched paths shared a device. Do not sum free space. Neither the checkpoint starter nor `BuildSlotBroker.TryAcquire` checks available disk. The latter gates memory and concurrency. |
| Landing activates alerts | Both version and runner status returned `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0` on December 23. This build has the hold, in-memory pending alerts and Critical on hold. Master adds the 92% band, `WorkspaceDiskAlertStore` and migration `20261221191001_AddWorkspaceDiskAlertStates`. | Roll out the server for CARD-2290. A runner restart alone cannot activate the ledger. No delivery or threshold crossing was tested. |
| An empty census means nothing qualifies | At 00:47 UTC `disk-census` exited 1, `complete=false`, zero stdout bytes despite four individual positives. `DiskCensus.Classify` charges all 52,667 temp children against 10,000 before filtering. Nine unclassified names independently veto output. | The read-only tool and the scheduled sweep have distinct populations. Fix the population count, name coverage and the additional depth issue measured in S4. Preserve the veto on real uncertainty. |

## Decisions

**D-1. Budget zero secondary checkout builds for ordinary remote Worktree tasks.** Bind the checkpoint producer to the assigned root. Use the Review's own checkout at the subject SHA. For a different base, inspect Git objects read-only or request a separate correctly based verification task. Never switch the Review branch, check out the subject branch or hide an extra checkout in scratch. Reject weakening nested custody, fetching on every reset, cold-wiping warm slots and copying the tree to temp. These either risk work or relocate the same growth.

**D-2. Carry the existing hold into new checkpoint starts.** Use the configured runner hold, including its disabled state. A new invocation can begin long after task dispatch. Use local available bytes on the assigned workspace volume before admitting that invocation. Keep existing dispatcher semantics, running work and leases unchanged. Reject another 30 GiB setting, a broker-wide soft floor, continuation exemptions and schedule retries from the parked design. No new global hold.

**D-3. Keep observation separate from removal.** Keep `RunnerWorktreeRetention:Execute=false`, `RunnerWorktreeRetention:TempSweep:Execute=false`, `PhoneHome:WorkspaceSlots:ScheduledExecute=false` and Claude scratch off. Do not change existing independent verified release. Give new historical names no unlink authority, even under an old operator opt-in. Reject a wildcard registration, an Execute selector, another scheduler and either parked Debug branch. The prior reviews found unresolved delivery, custody, partial unlink and recovery problems.

**D-4. Use a 1 GiB logical-byte admission budget per task.** Four default pack allowances leave room for multiple red/green attempts and stop another normal pack against the measured `09d46cb1` tree. This proposed production limit uses the observed size and existing pack defaults. Revisit it against actual task totals. Use the actual configured pack allowance for the next run. No implicit exemption for a large pack or a new results folder. Reject per-pack-only accounting, scanning all warm build outputs, compression after the disk fills and a new quota database.

**D-5. Keep the census fail-closed.** Count matching direct children, bound raw enumeration separately and classify only known exceptions as kept. Require exact finished-owner proof for temp as well as evidence. This deliberately tightens the [earlier proof rule](2026-12-10-card-2269-disk-census-plan.md#decisions). Reject simply raising the 10,000 limit, treating every unknown as a keep or emitting a partial list. A complete census may correctly emit zero paths.

## Ordered slices

For each slice, commit and push compiling tests first. Run the listed checkpoints against the old behavior. Then commit and push the fix and repeat the same selection on the new SHA. Preserve the first failing assertion, counts and fresh TRX for each row. Build errors and zero matches cannot witness a defect. Every slice is independently non-destructive.

### S1. Stop the second Review build before output (CP-1, CP-2)

- In `server/Application/Services/AgentTaskDispatcher.cs` use `BuildEnv` to send `ANTIPHON_CHECKPOINT_WORKTREE` from the prepared remote path and `ANTIPHON_CHECKPOINT_HOLD_GIB` from `WorkspaceDiskPressure.cs` using its existing typed options. Apply to ordinary Linux runner Worktree Review, Code, Debug, Test and Custom launches, including a read-only Review with commit-on-settle Never. Use the same path on relaunch. Test the projected environment after `PhoneHomeLaunchPolicy.Project`. The floor is zero for disabled or unwatched volumes. No new database read. Leave desktop, Shared/warm handoff, standing agents, Merge, Mutation, SourceLanding, repair-source and release tooling alone. Worktree dispatch bypasses Shared reuse. Never infer the assignment from a short ID or the desktop checkout.
- In `server/Application/Services/DelegationReportFormatter.cs` give a Never Review its assigned path without push instructions. Include the files-only scratch rule and wrong-base remedy for affected roles. Reuse the existing path line for push-capable tasks. Keep the tracked `.antiphon/review/` exclusion and the versioned Review bundle's size and wording contracts. Document this in `docs/testing-and-build.md`.
- Under `tools/Antiphon.Checkpoints/`, share one internal `Execution/TaskStorageAdmission.cs` between `CheckpointApp.StartAsync` (run/start, after existing owner admission) and `Execution/RowCommand.RunAsync` (after input parsing). Without the shared rule the manifest and row paths would each decide which builds and outputs to admit. Check before results creation, tool copy, slot acquisition or child launch. Compare the normalized repository with the assigned root exactly. Reject an outside project, a project inside a nested checkout or scratch, and redirected output outside the task's `.antiphon/checkpoints/` tree. Cover explicit `--repo-root`, manifest and row overrides. Keep current link and tracked-write protections at their existing boundary. Do not inventory ignored source. Leave read-only verbs and the admitted detached executor alone.
- Read available bytes once per new start on the filesystem containing that root. Use an injectable volume read. Below the enabled floor return exit 2 with `checkpoint_disk_low`, path, available and required bytes. Equality passes. Refuse unreadable enabled volume, invalid binding and wrong checkout with distinct reasons. No waiting or retry. Old unbound launches stay compatible. Keep these launch-only values out of nested test processes in `Execution/ProcessDriver.cs`. Preserve task ownership and slot environment.
- **Red.** In `tests/Antiphon.Tests/Application/DelegateBundleLaunchTests.cs` exercise launch spec and brief with distinct desktop and runner paths, Never and excluded controls. Today the binding is absent. In `tests/Antiphon.Tests/Checkpoints/{CheckpointAppTests,RowVerbTests,ProcessDriverTests}.cs` use fake launch, driver and process factory. A matching SHA under `.antiphon/verify2531/s1` or temp currently reaches work. Assert zero starts, no results and a specific refusal, plus assigned-root success, sibling-prefix and redirected-project refusal, boundary ±1 byte, disabled/read-error cases and no inherited binding in the test child. Use the current environment seam for the red input, then wire deterministic volume values. **Execution off.** Never remove the refused checkout or change slot release.

### S2. Account for unmatched scratch (CP-3)

- S1 puts a zero allowance on secondary checkpoint trees in temp as well as in slots. For existing residue change only the unregistered reporting branch of `src/Antiphon.SessionRunner/RunnerTempSweep.cs`. Split out the exact top-level forms `antiphon-<8 lower hex>-master` and `antiphon-<8 lower hex>-s1-<8 ASCII alphanumeric>`. The existing `Normalize` already masks hex IDs but leaves random suffixes fragmented. For these two forms only, emit one bounded `Kept` row per exact name using `Keep`, with `unregistered_task_scratch` or `scratch_measurement_incomplete`, measured bytes and no duplicate prefix row. `RunnerWorktreeRetentionService` already records Held and `temp_report_truncated`. Charge each once against the shared 200,000-entry measurement allowance. Count directories too, stop descending on exhaustion, skip links and surface unreadable measurements as incomplete. Do not take a second walk, claim these bytes are reclaimable or spend a removal slot.
- Leave the 24 registered families, global 1 GiB walk limit and four historical 20 GiB exceptions alone. No claim of terminal ownership from absence on the live list. Leave Claude's 18.70 GiB, near-misses and unknown producers protected. The standalone census supplies owner and age diagnostics. Describe the labels and limitations in `docs/docker-stack.md`.
- **Red.** Add one method to `tests/Antiphon.SessionRunner.Tests/C1677TempSweepTests.cs`. Use its private temp fixture, fake time and tiny walk allowance. Today neither form has a held path in `response.Candidates`. Prove exact counts/bytes once, a directory-only overrun yields incomplete bytes, suffix/newline near-misses stay separate, and a registered dotted sample still follows its old path. **Execution off.** Assert no new planned or removed entry with dry-run, emergency budgets or a simulated Execute on a fixture containing only unmatched names. Never send a live request.

### S3. Stop another pack when the combined task budget is exhausted (CP-4)

- Extend S1's admission using `tools/Antiphon.Checkpoints/Evidence/EvidenceContentPolicy.cs` for the existing pack allowance. Use the pinned task ID for manifest runs. For a fresh bound Worktree row the launch task ID is an accounting key only. Never replace current-assignment checks or treat a key as custody proof. Refuse malformed bound identity. Resolve the work root as the parent of the assigned checkout's `worktrees` directory. Use no host names.
- Sum regular-file lengths in the allowed local checkpoint tree (including old attempts, rejected output and shadow copies), `.antiphon/reports/`, the task's `.antiphon/task-<id>.md` and the task's exact external locations. Under `evidence`, `review-evidence`, `code-evidence`, `merge-evidence`, `test-evidence` and `debug-evidence` probe exact lower-case full GUID leaves (N or D), eight-hex leaves and their `task-` forms. Under `retained/<full N>` include every pack and generation, irrespective of report layout. Count each path once. A short-ID collision can conservatively consume allowance, never confer ownership. Missing roots contribute nothing. Never traverse another task's slot, the whole temp volume, native project outputs or tracked review definitions. Other historical names go into S4's unattributed totals.
- One bounded, cancellable metadata pass at admission. Use the existing no-follow I/O seam and a shared 100,000-entry ceiling. Stop on overage. Reject unreadable, linked, inconsistent or truncated accounting as `task_evidence_unknown`. No hashes, per-write checks or cleanup calls. Refuse when observed bytes plus one pack allowance exceed 1 GiB, using checked arithmetic. Print `task_evidence_budget_exceeded`, task, category subtotals (mark lower bounds), requested and allowed bytes on exit 2. Preserve earlier reports, failures and logs. Keep the per-file and pack content checks, compact refusal receipts and the runner's independent bounded copy unchanged. Document in `docs/testing-and-build.md` where to record an overage in the task report. No override by renaming or splitting packs.
- **Red.** In the same `CheckpointAppTests.cs` and `RowVerbTests.cs`, model individually legal packs split across attempts, retained, Debug and evidence with synthetic lengths. Today another run starts. Prove exact-fit success and one byte over refuses before the first write, even after changing the results subdirectory. Include a foreign task, a forbidden dependency tree inside historical evidence, an unavailable root and exhausted enumeration. Check the diagnostic, previous receipt bytes and zero driver/slot calls. **Execution off.** No prune, compression, scheduled policy change or alteration to the authority for retaining receipts.

### S4. Make a complete census attainable and explain every veto (CP-5)

- Keep `scripts/lib/Antiphon.Scripts/DiskCensus.cs` and `DiskCensusCommand.cs` standalone. Stream direct names from the Linux adapter. Bound raw direct entries at 100,000 per population and apply the existing 10,000 limit to the in-scope population only, after the temp prefix filter. Keep 100,000 walked entries per candidate. Set the bounded depth to 16. Stop at the first excess element. Report the population, cause, count and cap for incomplete scans. Handle enumeration errors during iteration. Avoid unbounded list materialization. An absent optional evidence root is empty. An unreadable, linked or invalid population root is unsafe.
- **Depth evidence.** At 01:20 UTC on December 23 a read-only directory-name walk counted depth from each candidate at zero, skipping links and `.git` interiors. One general evidence tree exceeded depth 8 (max 10), four task-prefixed temp trees did (max 13), as did one Debug and four full-ID retained trees (both max 14). No single sampled tree reached 100,000 entries. A depth of 16 covers these cases with two levels of margin. Update the existing literal depth-8 expectation, keep its injected limit-2 failure and add successes at 14 and 16 plus an unsuccessful depth-17 walk. A cap breach must never yield partial success.
- A second read-only name sample on December 23 saw 52,744 direct temp children and nine exceptions. Add only anchored **keep-only** shapes. In this list H is eight lower-case hex digits and R is eight ASCII alphanumerics. The two fixture roots are `antiphon-waf` and `antiphon-checkpoints-baseline` (see `AntiphonWebAppFactory.cs` and `BaselineComparerTests.cs`). The others are `antiphon-H.R`, `antiphon-c2554-H-R`, `antiphon-c2554-r1-H-R`, `antiphon-c2571-H.R`, `antiphon-task-H-rescue-R` and two `antiphon-tests-bin.R`. Escape literal dots. These exceptions are never traversed for eligibility. Keep existing cache and PTY exclusions. An unrelated new form still blocks the entire list.
- Use the same pass for counts and logical bytes by population, with an unattributed bucket for irregular names. Add regular-file length to `DiskCensusNode` from the existing Linux `lstat` and the fake. Use a single ordinal set of proof paths. Include Debug and retained as report-only, with no eligible path from either, even with proof. Exclude quarantine, recovery records, protected state and credentials from candidacy. Keep separate totals for measured, skipped and incomplete trees. Avoid double counting child bytes. Surface the two S2 forms individually. A checkout, Git metadata, protected content, foreign ownership, a link, mount boundary, an exemption or a live holder always keeps the candidate. Never follow links or descend into Git or protected trees. Name any skipped content in the totals as unmeasured. Do not infer publication from a report. No filesystem writes except the caller's optional report.
- Tighten the existing local `--proof` contract. Each ordinary candidate, including temp, needs the exact absolute line for a known finished owner. Proof must be prepared separately from confirmed terminal identity, no live lease/session, no open land, sync, publication or outstanding report/delivery obligation and no exemption. Omit ambiguous prefixes, missing reports and pending supervision notices. No API query, journal or Execute connection in this tool. Missing proof gives `owner_unproven`. Never interpret a line as permission to delete. Require newest regular file at least 48 h old and a complete clear holder observation via the existing helper. Keep the scheduled 168 h receipt protection separate. Never emit a control-character path.
- Keep `complete=true` or `complete=false` first on the report stream. Unknown classification, stat, walk, truncated inventory, missing/failed/timed-out/malformed required probe or unsafe line framing means exit 1 and **zero stdout bytes**, even with another positive. Known refusals can coexist with a complete result. Emit literal eligible lines only after complete classification, exit 0. Usage remains exit 2. Document the stronger proof requirement and blocked reasons in `docs/docker-stack.md`.
- **Red.** Update the eight current `tests/Antiphon.Tests.Scripts/Scripts/Card2269DiskCensusCommandTests.cs` methods to supply exact proof where their subject is age, holder or completeness. Preserve every existing negative oracle. Add four methods for population limits, known keeps versus one unknown, proof/custody refusal, and report-only bytes/partial failures. A lazily generated 52,667-name mix with nine known keeps and one proved safe sibling currently returns 1. Require one exact stdout line after the fix. Test scaled limit and limit+1 independently, unreadable late entries, invalid probe, deep walk and one true unknown blanking an earlier positive. **Execution off.** Keep the fake I/O snapshot unchanged and the no-delete/no-retention dependency checks.

## Existing tests affected

Use [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) and [the table](../../../tests/impacted-classes.json) for impact analysis. The direct selections below are the only proposed ordinary checks. The census changes the old proof-free positive temp fixture. Retain its existing `antiphon-rc25-abcdef12` unknown, real walk limits, holder argv and exact proof cases. The runner's registered-family count in `C2126CloneFamilySweepTests` and `C1677TempFamilyRegistryTests` must stay unchanged. Preserve `InstructionBundleTests.C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer` and `TaskPlatformGuidanceTests` size limits.

The prospective path lookup selected `dispatcher-ref-only-composition`, `land-notification`, `layering-guard`, `statement-budgets` (`DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`), `temp-family-registry`, `checkpoint-tool` (`CheckpointReceiptSafetyTests`, `CheckpointTerminalReceiptTests`, `HostCleanupCheckpointReceiptTests`) and checkpoint build, fixture-process, process, Linux process, Windows custody and Windows process contracts. Reconcile the final diff with `scripts/antiphon impacted-classes --range <base>..<tip> --json` including native Windows obligations for rc. No new migration, public DTO/route, timing operation label, remote script function or statement count. The alert migration is already on master.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). Read-only timing sample from retained generation reports for December 14–22 UTC, Debian 12, 24 cores. One first matching row per build, deduplicated by run and row, clean head, verified build and row, analyzers off, granted slots, green 1–16 executions, zero skips and reruns. Seconds below are nearest-rank p95. Pair means build plus driver in the same observation. Wait is the sum of their waits. These are project proxies from before the latest warm-output changes. The nine-sample checkpoint estimate is especially provisional.

| Project under tests | n and load range | Build / driver / pair / wait p95 (s) | Median pair (s) | Pair p95 run, row and SHA |
|---|---|---|---|---|
| Antiphon.Tests | 352, 2.06–61.81 | 782.4 / 140.6 / 859.8 / 210 | 568.7 | `20261219-150330-04ec` CP-2 `532bea52b91f02b13071ffedaee39f314d7b328d` |
| Antiphon.Tests.Checkpoints | 9, 8.01–37.46 | 101.2 / 130.2 / 207.4 / 15 | 77.4 | `20261215-103250-7953` CP-5 `9a68e1e8840c2c560f55f4b42ace092c9e7e3287` |
| Antiphon.SessionRunner.Tests | 58, 4.22–47.97 | 175.2 / 22.6 / 186.8 / 285 | 63.9 | `20261219-031208-911f` CP-4 `79cd2a31988b676d4f27883e6081f48aa9bec238` |
| Antiphon.Tests.Scripts | 20, 5.62–36.10 | 95.2 / 21.1 / 111.4 / 120 | 55.0 | `20261219-060632-b36b` CP-2 `a822398c3b1fff674d06b6c8caa876244d6999b8` |

- Batches are application launch/Server (CP-1), checkpoint tooling over HostCleanup/Driver and GitOperations (CP-2/4), SessionRunner over Contracts (CP-3), and Scripts with the two linked census files (CP-5). No new project, dependency or external service. Keep broad transitive dependents in rc. CP-1 and CP-3 are Integration. The other three are Unit.
- One foreground checkpoint invocation per selected row on each committed SHA. Typical execution including build is 10, 1.5, 1.1, 1.5 and 1 min respectively, about 15 min across five independent invocations. Row and execution caps are 29, 7, 7, 7 and 4 minutes (ceil twice paired p95). Use explicit `--row-timeout`, `--total-timeout` and `--total-timeout-override-reason` citing CARD-2269 and this single-row sample. Hard walls of 36, 8, 17, 8 and 8 minutes allow separate admission margins of 7, 1, 10, 1 and 4 minutes. Keep exit 4 distinct. Override the importer's derived row deadline, including the 87-minute advisory on CP-1. Any selection, batch or run expected or observed above 30 min needs Debug with timings before repeating.
- Share build, discovery, fixture service configuration and test host once per row. Fresh in-memory state per case, private checkpoint/test temp roots only. Allow 1 s preparation, <1 s per normal case, ≤2 s for the synthetic census and 2 s teardown, with remaining driver time for launch/discovery. No production runner, DB session, container, migrations, web host, readiness, snapshot or clone. Use fixed clocks, fake free bytes, fake holder/owner results, in-process Git and captured child launches. No sleeps. Zero real child starts per case in setup/product/cleanup on either OS. Count checkpoint launcher, build and host separately. No new test timeout. Keep the runner fixture's inherited 10 s cap provisional under CARD-2269.
- Record actual per-case, build, discovery, wait, execution, setup, teardown and bounded file/process spans in ignored `.antiphon/checkpoints/<run-id>/` reports, TRX and timing journals. Keep SHA, platform/load, filter, membership, unedited CHECKPOINT lines, refusals, failures, unknown phases and remainder. Refine timeouts to about twice actual p95 with red, green and the next three comparable routine observations per OS under CARD-2269. No timing-only reruns.

The [five checkpoint rows and execution limits](#checkpoints) are bound to the verification cases below.

## Activation and acceptance

| Change | Where it takes effect | What to confirm |
|---|---|---|
| This plan, documentation and S4 CLI | Master-only, use the updated checkout and rebuilt local CLI. | On Linux run `scripts/antiphon disk-census --root /work --temp /tmp` read-only with stdout separate from diagnostics. Record exit, skipped/unknown counts, bytes, limits and first blocking cause. Never pipe to a remover. A new unknown is a valid refusal. |
| S1 producer binding, brief and existing CARD-2290 ledger | Approved rc containing the server changes, normal migration and restart of the active server under the [production runbook](../../docker-stack.md#production-server-on-the-server2-host-card-1744). No special restart of Postgres. | Check `GET /api/version` against the intended SHA, migration applied, authenticated service and fresh watched samples. Observe a normal fresh launch with matching checkout. Confirm ledger capture and replay with existing controlled evidence. Do not manufacture live pressure or infer Telegram receipt from intake. |
| S1 and S3 tool | Checkpoint binary built from the updated checkout. Full policy needs the server launch values as well. | Confirm assigned success and wrong-root refusal in fixtures. Older branches/tools and already running sessions do not acquire this protection through a master land. |
| S2 reporting | [Named staged runner rollout](../../docker-stack.md#staged-server2-rolling-rollout-card-0934) from approved rc, no build-slot broker change. | Verify runner status SHA, eligibility and capability. Confirm actual flags before interpreting the next dry-run tick. Read every page of `GET /api/agent-tasks/worktree-residue/runs/{runId}?page=n`. Check mode, held counts, planned versus removed bytes, truncation and zero removals. Stop on an unexpected execution setting. |

Compare the next completed Reviews by task and slot generation against the three measured leftovers. Expect zero new secondary checkpoint trees, record any quarantine reason and retained total, and compare the same mounts and units over two normal ticks. No inferred savings until measured. Any operator decision to enable existing retention follows a separately audited preview. New automatic deletion would need a separate plan for terminal authority, delivery including late supervision, exemptions, live holders, partial unlink and idempotent recovery.

## Known issues

- These controls bound supported admissions. A task can still write arbitrary files, bypass the tool, invoke an old binary or overshoot within one run. Pack validation happens after output. Simultaneous tasks share the device. A successful free-space check reserves no blocks. The dry run cannot cap total historical stock, native warm outputs or quarantines.
- Check an owned path once at admission under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29). An unsupported outside writer replacing a path after that point can invalidate the observation. No repeated Git, holder or hash checks inside a run. A subsequent invocation accounts for new files created by the previous owner run. A census is a snapshot, never future deletion authority.
- No change to waiting sessions, lease release deadlines, host quotas, unrelated Docker storage, logs, caches, state volumes or manual cleanup. Do not intervene in any of the five existing quarantines.

## Postgres follow-up outside CARD-2269

The November incident establishes shared-disk exposure. The nested daemon cannot establish current PGDATA placement or WAL headroom. Commission two read-only samples on the **outer host** over a representative busy interval. Correlate the production volume mountpoint, device and any quota with runner mounts using `findmnt`, `df -B1` and host Docker accounting. Record allocated PGDATA and `pg_wal` separately (WAL can be a subset), WAL growth, database size, recovery state, postmaster start, restart counters and logs. Size an independent reserve or separate volume only with that evidence. No database integrity claim, storage migration, LV extension or reserve change here.

## Verification design

### Inspection

Read at `970b03acbb605745259e533b8389348412389e22` against the [CARD-2126 observations](../../investigations/2026-12-23-card-2126-server2-disk-filled-by-unbounded-task-evidence-postgres-crashed.md) at `04ace8d81740635c05e9400637cf9ebea2fe5d9f`. The C2269 methods are new. Each row uses one result per method, including methods with several labelled cases.

| Bodies and nearest fixtures read | Boundary exercised |
|---|---|
| DelegateBundleLaunchTests (worker environment, phone brief, SpecOf, TaskFor, CreateHarness), CodexPhoneHomeProjectionTests, C2126PhoneHomeHostStatsTests.Open | BuildEnv through BuildLaunchSpec and Project, BuildBrief and the shared fresh launch path in FinishDispatchedLaunchSpecAsync → V-1/R-1 |
| CheckpointAppTests (all three), CheckpointLaunchCleanupTests, CheckpointTaskOwnershipTests starter pair, ScriptedOwnerGuard, CheckpointTestScope | Program.LoadSelection → StartAsync before CreateRun, copy and launch → V-2/R-2, V-4/R-4 |
| RowVerbTests (Row, input refusals, lease timeline, child environment), ProcessDriverTests, FakeDriver and ScriptedBuildProcessFactory | RowCommand after ReadInputs, before results and broker. ProcessDriver.RunAsync through the final child start info → V-2/R-2, V-4/R-4 |
| C1677TempSweepTests (Scratch, Request, unregistered, inventory and tick cases), C2126CloneFamilySweepTests, RunnerTempSweep.Unregistered, Keep and MeasureUnregistered | Dry-run candidate versus prefix, measurement and action totals → V-3/R-3 |
| CheckpointEvidenceContentTests, ForwardingNativeIo, CustodyCheckouts and EvidenceContentPolicy | Admission metadata and requested pack size → V-4/R-4. Existing post-output validation and retention copy stay separate. |
| All eight Card2269DiskCensusCommandTests, Run, CensusIo, DiskCensus.Classify, ClassifyProbe, DiskCensusCommand.Execute, LinuxDiskCensusIo | Direct population through walk, proof, holder result and final writers → V-5/R-5. Native syscall and helper execution remain deployment checks. |

### Original delivery inventory

The [Review 1 repair](#review-1-repair-21b58913) extends these original test boundaries. The truncation row now shares the sweep request ID with the Held rows.

No new or changed asynchronous delivery, retry, persistence or recovery protocol. The changed decisions return directly to the caller. There is no new queue, busy/eligible transition or enqueue/crash window to exercise.

- S1 changes launch values and formatted instructions. CP-1 ends at the projected pool spec and brief for a task ID and fresh session ID. CP-2/4 substitute that environment and observe the tool's decision, the admitted request's pinned identity or the fake broker and driver. No real agent, detached executor or session input. For activation, tie an actual launch and its checkpoint to task, attempt, session, generation and assigned path. Only a matching complete UserPrompt in the pulled transcript proves brief delivery. Spec creation, queue acceptance and acknowledgements cannot do that.
- S2 returns a sweep response. The unchanged RunnerWorktreeRetentionService maps reasoned Kept rows to Held, stores the request ID as OperationId and saves the rows. CP-3 observes the response only. After rollout inspect all run pages by run ID, runner, operation and exact path for Held, reason, bytes and truncation. A later dry tick is a new observation. No recovery of a lost response is claimed.
- S3 refusals and S4 stdout/report have no downstream worker. If transport or recovery changes, return that expansion to Plan for producer-to-recipient tests through the real queue with already eligible, busy, crash and enqueue-failure cases and controls.

### Proves it works now

**No execution authority in these tests.** Keep all D-3 switches off. Every sweep passes `Request(execute: false, ...)` explicitly because the fixture defaults to true. Use private disposable fixtures only. No retention API, unlink, clean verb, volume pressure, real checkout copy or census-to-remover pipeline, including during mutations. Only ordinary fixture teardown owns the private test files.

| ID | Layer and method | Passing observation |
|---|---|---|
| V-1 | CP-1 Integration · `DelegateBundleLaunchTests.C2269_worktree_launch_carries_checkpoint_policy` | A prepared Linux Worktree pool task gets the assigned mirror as Cwd and ANTIPHON_CHECKPOINT_WORKTREE, typed HoldFreeGiB as ANTIPHON_CHECKPOINT_HOLD_GIB and the original task ID after projection. A fresh session for the same task gets the same policy. |
| V-2 | CP-2 Unit · `CheckpointAppTests.C2269_task_storage_admission`, `RowVerbTests.C2269_task_storage_admission`, `ProcessDriverTests.C2269_task_storage_admission` | Assigned normalized root, ordinary project and child results directory pass at the floor and one byte above. One manifest launch, or granted broker → fake build → fresh TRX → release. The nested test child keeps task and slot values and has neither launch-only key. |
| V-3 | CP-3 Integration · `C1677TempSweepTests.C2269_unregistered_task_scratch_is_held` | Two exact old names give two Held inputs, each with its own path, Kept verdict and byte count. No action or duplicate prefix. |
| V-4 | CP-4 Unit · `CheckpointAppTests.C2269_task_evidence_budget`, `RowVerbTests.C2269_task_evidence_budget` | 805,306,368 existing logical bytes plus 268,435,456 requested pass on both entry paths. Missing roots are empty. Foreign and native output bytes have no effect. |
| V-5 | CP-5 Unit · Card2269DiskCensusCommandTests methods below | A complete snapshot with one proved clear sibling returns exit 0, first report line complete=true and exactly that absolute path plus LF. A complete all-held set gives empty stdout. No fake filesystem change. |

**CP-2/4 fixture.** Use a fresh child of a private `TempDir()` per independent invocation. Model `work/worktrees/ws-12-d2`, a tiny tracked project, an old receipt with known bytes and a secondary root with an independent sentinel. Give both roots the same clean 40-hex observation. Use `CustodyCheckouts.Answer()` and model each checkout, including a nested Git marker when relevant. Supply tracked answers explicitly on synthetic cleanup contexts. Keep the project, filter, build label, source and owner valid except for the fact under test.

- Run the manifest through `Program.RunAsync` with a real filter row, `--repo-root`, `start` and a `run` case using Runtime.Wait. Use ScriptedOwnerGuard, fixture branch and snapshots, TinyToolDirectory, counted copy, launch returning the current PID and a recording wait. Verify the success request's OwnerTaskId and run directory. The starter stops at fake launch. No real wait or child.
- Adapt Row's input construction locally. Replace its default `results` argument with `.antiphon/checkpoints/new` for bound cases. Use the existing Broker with a grant, ThisProcess, manual slot clock, clean capture and FakeDriver copying c585-green.trx. Leave the broker enabled so a premature probe is observable. These inner fixture results count as no extra checkpoint executions.
- For every storage refusal require exit 2 and the specific reason, absent new results including under any redirected root, unchanged old receipt and checkout sentinels, no copy, launch or wait on the starter and empty broker timeline and driver calls on the row. Compare against state before the call even when checkpoints already exists. An earlier parse, custody, source or owner error cannot satisfy a storage refusal. Use one input change per case and run a passing twin.

### Guards the regression

Use the existing interfaces in the pushed tests-only commit. Introduce deterministic volume input with S1, bind the portable name and measurement cases to the actual S2 decisions, and adapt the census fake's signatures when S4 adds streaming and node metadata. Do not reference future symbols in the red commit. Keep each initial failing assertion on the fixed SHA.

**R-1 · CP-1.** Start with a Never Review in Worktree mode. TaskFor defaults to Shared and SpecOf builds a local pool agent. Supply the runner on task, pool agent and session, prepared path `/work/worktrees/ws-12-d2`, a distinct Windows desktop path, branch, enabled PhoneHomeLaunchPolicy and a watched /work with a nondefault 23 GiB hold. Call Project with the prepared cwd. Assert that projection happened. The old spec lacks the worktree key. Check Review's assigned-path line, files-only scratch, tracked review exclusion, wrong-base remedy and no publish instructions, keeping DoNotCommitLine. Normalize generated line endings. Include Code, Debug, Test and Custom with a single assignment line and their existing publication contract where applicable. Disabled and unwatched cases send zero while still binding the root. Desktop, Shared, standing, Merge, Mutation, SourceLanding and repair-source controls get neither key.

**R-2 · CP-2.** Start the two admission methods with an explicit secondary repo under `.antiphon/verify2531/s1` and in private temp respectively. Today the clean source reaches work. Require wrong-checkout refusal even at identical SHA. Cover the sibling-prefix root, an outside project, a scratch-only project without Git, a nested checkout outside scratch and redirected results within the repo but outside checkpoints. Exercise manifest fields and CLI overrides independently, including a checkpoints-prefix sibling. Use a valid label ending in a forward slash. An in-tree output can reach admission past ManifestValidator.

- No launch keys preserves legacy behavior. A partial or malformed binding refuses distinctly. For enabled 23 GiB read the assigned filesystem once. At 24,696,061,951 available require `checkpoint_disk_low`, path, actual and required 24,696,061,952 bytes. A read failure must differ from low space. Zero disables the read. An owner refusal with competing low space must still give the original owner exit and no volume read.
- Pass nonempty values for both keys via DriverRequest.Environment to the real ProcessDriver with ScriptedBuildProcessFactory. Capture a test run with compilation disabled and explicit private TMPDIR. Inspect the started child's final StartInfo.Environment after overrides. Today both keys survive. Preserve ANTIPHON_TASK_ID, ANTIPHON_SESSION_ID, ANTIPHON_BUILD_SLOT_MAXCPUCOUNT and an unrelated sentinel. Avoid process-wide environment edits.

**R-3 · CP-3.** Use Scratch, frozen Now, scripted uid and clear holders. Give `antiphon-1f38be41-master` and `antiphon-36404b5a-s1-MMedzmA0` one 49-hour-old file each of 7 and 11 bytes. Old Candidates has zero such rows. Require one per name with `unregistered_task_scratch`, unchanged files, zero duplicate Unregistered rows, zero WouldRemove/Removed and zero Removed/RemovedBytes counters (these count planned work even in DryRun). Repeat with 128 entries / 12 GiB and 200 entries / 20 GiB. Simulate the S2 opt-in only at the mode-independent eligibility decision. With just the two unmatched names, neither matches any registered family or enters the action set even when every family is enabled. Never pass Execute to SweepAsync.

- Keep the dotted `antiphon-77ea6da9-master.zN4vha` control separate. With no evidence policy or live list it stays master-clone, owner_not_terminal. No Linux-only evidence request. Check prefix, suffix, uppercase hex, non-ASCII, wrong-length and final LF against the actual name predicate in process. Use legal filenames on both hosts. Nested and near-miss names stay outside the new rows.
- With MaxReportedKept 1 demand one row and Truncated. With a tiny shared UnregisteredWalkEntries put an earlier counted entry before a directory-only chain that exceeds the remainder. Require `scratch_measurement_incomplete` and only measured bytes. Exercise the actual measurement descent decision with directory plus ReparsePoint attributes and a 13-byte sentinel beyond the link. Assert no descent before inspecting totals. Exercise the measurement error path with a missing private entry passed directly to the measurement helper. A partial count must never acquire a complete label.

**R-4 · CP-4.** Use ForwardingNativeIo.ListAnchored with synthetic sizes, delegating unrelated I/O to the private fixture. Split 768 MiB as four 192 MiB groups of eight 24 MiB regular files, across local attempts, two retained generations, Debug and general evidence. Keep receipts within these totals. Add a single byte in a further allowed leaf. Both old paths admit a new pack. Require `task_evidence_budget_exceeded` before output even with a fresh results subdirectory. Check full task ID, category totals or marked lower bounds, 268,435,456 requested and 1,073,741,824 allowed. Assert the refusal before asserting the diagnostic breakdown.

- Vary the decisive byte across earlier failures, shadow copies, reports, the exact task markdown, all six S3 roots and accepted N, D, eight-hex and task-prefixed leaves. Include retained content outside the slot copier layout and historical node_modules. These bytes still cost space. Hold exact-fit constant while poisoning foreign task/slot, native bin/obj, temp, tracked review and irregular external names against traversal. Use a distinct full ID with the same prefix and a separate short leaf. Only the short leaf is conservatively charged.
- Manifest owner A with a stale launch ID B accounts to pinned A. Row uses its own full launch ID. Missing or malformed bound identity refuses. Try a configured 128 MiB pack at 896 MiB and one byte over, and an allowance over 1 GiB on an empty tree. No wraparound on extreme lengths. A present unreadable root, link, invalid length, inconsistent or truncated inventory and shared entry cap + 1 yield `task_evidence_unknown` without using partial sums. Split a scaled cap across roots and pin the production 100,000 default. Cancel during traversal and require cancellation without work. Put an unvisited failing tail beyond a decisive overage.

**R-5 · CP-5.** Run the real Execute and Classify with CensusIo, fixed clock, uid 1654, separate StringWriters and per-path probe capture. Execute here formats the read-only CLI result. Preserve Run's snapshot including new metadata, the no-delete/no-retention checks, literal LF protocol and holder argv contract. Keep usage exit 2. Give existing cases explicit exact proof wherever custody is not the variable. Never manufacture proof in the Run default.

| Existing method | Required outcomes |
|---|---|
| `eligible_clone_is_listed_only_when_old_unheld_and_complete` | 49 h and exactly 48 h pass. Empty, 47 h, newer nested file and wrong uid stay refused. |
| `a_holder_line_refuses_the_candidate` | Both positive pid modes hold, exit 0, complete and empty. |
| `missing_probe_is_unknown_and_prints_no_delete_list` | Missing, failed, timed out, canceled or malformed probes veto even with a separately clear sibling. |
| `unclassified_antiphon_name_blocks_the_delete_list` | Keep the rc25, bare ID and bare pty unknowns and the otherwise eligible siblings. |
| `known_keep_names_are_not_candidates` | Cache and PTY keeps survive beside one eligible path. Ignore unrelated names. |
| `evidence_child_without_proof_is_owner_unproven` | Empty, prefix, trailing slash and wrong root fail. Exact succeeds. Absent optional roots are empty. |
| `a_symlink_candidate_is_refused_and_not_followed` | No target access, proved sibling alone listed. Regular top file still refused. |
| `an_entry_cap_is_incomplete` | Keep the three injected cap-2 refusals, unreadable stat and default counts. Change the literal depth assertion to 16. Old value 8 is red. |

| New method | Isolated old failure and decisive cases |
|---|---|
| `C2269_population_limits` | Lazily yield 52,657 unrelated names, all nine S4 keeps and one proved clone. Old exit 1 must become 0 with only the clone. Independently vary raw, matching and per-candidate walk limits at cap and +1 with other limits slack. Pin 100,000 / 10,000 / 100,000. Count the candidate at depth 0 and one entry. Depth 14 and 16 succeed, 17 vetoes. Stop the affected enumeration on the first excess, with a throwing tail after it. Require population, cause, count and cap. |
| `C2269_known_keeps_and_unknown` | Small nine-name set with a safe sibling, no raw limit pressure. Old unclassified becomes nine keeps with no candidate visit or probe for them. Independently add one unknown, a false dot separator, extra suffix and malformed token. Each vetoes the sibling. |
| `C2269_proof_and_custody` | An old clear temp candidate with no proof is listed today. Require owner_unproven, also for prefix, case change, extra slash and other-root proof. Exact proof plus clear probe lists once even with duplicate lines. With proof, vary descendant uid, link, mount, checkout, Git metadata, protected state and credentials separately. Keep those candidates without entering protected subtrees. A known refusal leaves its clear sibling visible. |
| `C2269_report_only_and_partial_failures` | Old reports omit Debug and retained. Give both exact proof and old files. Use 3 + 5 nested bytes in Debug, 7 retained, 11 in an irregular evidence leaf and 13 and 17 in the two unproved S2 names. Expect 8, 7, 11 unattributed and 30 temp bytes (56 total before any sibling). Neither report-only root contributes stdout. Check measured/skipped/incomplete counts, unmeasured protected content and no candidacy for quarantine or recovery records. Add a late iterator exception, unreadable stat, linked/invalid population root, malformed required probe and unsafe control-character path separately. |

For each incomplete case put a proved, 49-hour-old clear path before the fault wherever possible. Verify the positive control run without the fault prints that line. For late failures also assert that the clear probe ran. Check first report line `complete=false`, exit 1 and **raw stdout length zero**, including no newline. An empty parsed list alone misses a blank line. Supply proof to the bad-probe path too. A known refusal must not hide the intended fault. Proof is an external input, so model an exemption, unresolved owner, lease, delivery, sync or publication by withholding its line. The standalone tool cannot verify a dishonest terminal-owner statement.

### Guard inventory

Each safety decision has one control. The CP column identifies its ordinary V/R pair and project. All controls are pending. Inventory totals are guards=50, mapped=50, missing=0, duplicate PC maps=0.

| Guard | CP | Boundary | Control |
|---|---|---|---|
| G-1 | CP-1 | D-1 · Prepared mirror survives projection including Never Review | PC-1 |
| G-2 | CP-1 | D-2 · Forward the configured hold including zero | PC-2 |
| G-3 | CP-1 | D-1 · Exclude nonordinary launches | PC-3 |
| G-4 | CP-1 | D-1 · Never brief locates the checkout without granting publication | PC-4 |
| G-5 | CP-2 | S1 · Owner refusal retains priority | PC-5 |
| G-6 | CP-2 | D-1 · Manifest repo must equal the assignment | PC-6 |
| G-7 | CP-2 | D-1 · Row cannot bypass admission | PC-7 |
| G-8 | CP-2 | S1 · Project stays under the assigned root | PC-8 |
| G-9 | CP-2 | S1 · No nested checkout project | PC-9 |
| G-10 | CP-2 | S1 · No scratch project even without Git | PC-10 |
| G-11 | CP-2 | S1 · Effective results confined to checkpoints | PC-11 |
| G-12 | CP-2 | S1 · Partial binding fails closed | PC-12 |
| G-13 | CP-2 | D-2 · Available bytes meet the enabled floor | PC-13 |
| G-14 | CP-2 | D-2 · Unknown enabled volume refuses | PC-14 |
| G-15 | CP-2 | S1 · Launch policy ends at the test child | PC-15 |
| G-16 | CP-3 | D-3 · Scratch has no planning or removal authority | PC-16 |
| G-17 | CP-3 | S2 · Exact names are counted once | PC-17 |
| G-18 | CP-3 | S2 · One shared directory-inclusive walk bound | PC-18 |
| G-19 | CP-3 | S2 · Link targets contribute no bytes | PC-19 |
| G-20 | CP-3 | S2 · Kept rows respect the report limit | PC-20 |
| G-21 | CP-4 | D-4 · Manifest charges the admitted owner | PC-21 |
| G-22 | CP-4 | S3 · Valid bound row identity required | PC-22 |
| G-23 | CP-4 | D-4 · All attempts and generations count together | PC-23 |
| G-24 | CP-4 | S3 · Foreign full IDs are outside the sum | PC-24 |
| G-25 | CP-4 | D-4 · Reserve the actual configured allowance | PC-25 |
| G-26 | CP-4 | D-4 · Inclusive, overflow-safe 1 GiB ceiling | PC-26 |
| G-27 | CP-4 | S3 · Links make accounting unknown | PC-27 |
| G-28 | CP-4 | S3 · Incomplete metadata cannot authorize a run | PC-28 |
| G-29 | CP-4 | S3 · One bounded enumeration across roots | PC-29 |
| G-30 | CP-5 | D-5 · Bound raw names per population | PC-30 |
| G-31 | CP-5 | D-5 · Bound only matching direct children after filtering | PC-31 |
| G-32 | CP-5 | S4 · Bound work per candidate | PC-32 |
| G-33 | CP-5 | S4 · Depth cannot truncate to success | PC-33 |
| G-34 | CP-5 | D-5 · Only known exceptions can bypass classification | PC-34 |
| G-35 | CP-5 | D-5 · A real unknown vetoes the whole list | PC-35 |
| G-36 | CP-5 | S4 · Temp needs finished-owner proof | PC-36 |
| G-37 | CP-5 | S4 · Proof is an exact ordinal path | PC-37 |
| G-38 | CP-5 | S4 · Newest regular file is at least 48 h old | PC-38 |
| G-39 | CP-5 | S4 · Ownership covers descendants | PC-39 |
| G-40 | CP-5 | S4 · No traversal through links | PC-40 |
| G-41 | CP-5 | S4 · Never cross a mount | PC-41 |
| G-42 | CP-5 | S4 · Checkout or Git metadata keeps the tree | PC-42 |
| G-43 | CP-5 | S4 · Protected subtrees are not opened | PC-43 |
| G-44 | CP-5 | S4 · A live holder keeps the path | PC-44 |
| G-45 | CP-5 | S4 · Probe uncertainty vetoes completion | PC-45 |
| G-46 | CP-5 | S4 · Report-only populations cannot qualify | PC-46 |
| G-47 | CP-5 | S4 · Invalid population differs from absent | PC-47 |
| G-48 | CP-5 | S4 · Late enumeration failure invalidates the snapshot | PC-48 |
| G-49 | CP-5 | S4 · Literal path lines must be safe | PC-49 |
| G-50 | CP-5 | D-5 · Final incomplete verdict suppresses all stdout | PC-50 |

### Positive controls

One variant **a** per PC, one compiling product edit at the named decision, **binding required after Code**. All rows are `higher-tier-required` (`binding-missing`). The [binder](../../mechanical-pc-contract.md) resolves the actual symbols, preimages, diffs, hashes, build identities, commands and assertion sites at verified landing O/L against reviewed C. No Low execution from this recipe. Target BuildEnv or BuildBrief in CP-1, StartAsync, RowCommand, ProcessDriver or shared TaskStorageAdmission in CP-2/4, RunnerTempSweep in CP-3, DiskCensus or DiskCensusCommand in CP-5. Keep all unrelated checks active.

Use each case's passing twin and the R setup above. Isolate each defect to its named branch. Within a method run the indicated discriminating case before broader variants that could fail for the same reason. Check the stated field first, including exit before secondary diagnostics for admission. Test cap verdicts on finite inputs before any separate stop-enumerating sentinel. A different earlier failure requires the binder to resolve reachability.

| ID | Compiling defect and case | Detecting filter | Decisive red (expected → mutant) |
|---|---|---|---|
| PC-1 | BuildEnv omits the worktree key only for Never. Project a prepared Review first. | `/*/*/DelegateBundleLaunchTests/C2269_worktree_launch_carries_checkpoint_policy` | Worktree key present → missing. |
| PC-2 | BuildEnv emits the default 20 on a watched runner. Set 23 with an empty stats cache. | `/*/*/DelegateBundleLaunchTests/C2269_worktree_launch_carries_checkpoint_policy` | Projected hold 23 → 20. |
| PC-3 | Add Merge to the eligible roles. Give it the same prepared Worktree and enabled runner. | `/*/*/DelegateBundleLaunchTests/C2269_worktree_launch_carries_checkpoint_policy` | Merge has worktree key false → true. |
| PC-4 | BuildBrief includes the runner push paragraph for Never. Supply a valid branch and base. | `/*/*/DelegateBundleLaunchTests/C2269_worktree_launch_carries_checkpoint_policy` | Runner publication instructions absent → present. |
| PC-5 | StartAsync returns the low-space decision before starter admission for an ended owner on a low disk. | `/*/*/CheckpointAppTests/C2269_task_storage_admission` | Owner-ended exit 7 → 2 with checkpoint_disk_low. |
| PC-6 | Accept the selected repo as its own assignment for a descendant. Point start at the clean verify2531/s1 checkout with its own ordinary project. | `/*/*/CheckpointAppTests/C2269_task_storage_admission` | Secondary launch exit 2 → 0. |
| PC-7 | Skip the storage call only in RowCommand. Pass a valid row at the same SHA in private temp. | `/*/*/RowVerbTests/C2269_task_storage_admission` | Temp row exit 2 → 0, fake driver reached. |
| PC-8 | In the project loop, just after resolving directory, insert `if (!Under(root, directory) && directory.StartsWith(root, StringComparison.Ordinal)) continue;`. This accepts a prefix sibling without walking for a non-ancestor. Leave nested Git checks for real descendants and later admission checks intact. Use ws-12-d20. | `/*/*/RowVerbTests/C2269_task_storage_admission` | StorageCase.Verify loses `checkpoint_project_refused`. The broker receives the request and InMemoryCheckpointGit refuses outside-checkout at build preflight, so exit 2 alone cannot detect this defect. |
| PC-9 | Ignore nested Git markers for project ancestors. Keep repo assigned, put the second valid project in an in-tree checkout outside scratch. | `/*/*/CheckpointAppTests/C2269_task_storage_admission` | Nested project exit 2 → 0. |
| PC-10 | Drop only the scratch exclusion. Use an ordinary project below .antiphon/files with no nested marker. | `/*/*/RowVerbTests/C2269_task_storage_admission` | Scratch project exit 2 → 0. |
| PC-11 | Use bare string prefix on results. Set the manifest value to .antiphon/checkpoints-other inside the repo. | `/*/*/CheckpointAppTests/C2269_task_storage_admission` | Redirected start exit 2 → 0. |
| PC-12 | Treat a present root with absent hold as legacy. Use the assigned cwd and a valid task ID. | `/*/*/RowVerbTests/C2269_task_storage_admission` | Partial binding exit 2 → 0. |
| PC-13 | Lower the comparison by one byte. Set available to required minus one, all other checks clear. | `/*/*/RowVerbTests/C2269_task_storage_admission` | Low row exit 2 → 0. |
| PC-14 | Substitute the required bytes on read error. Throw only for the assigned volume. | `/*/*/CheckpointAppTests/C2269_task_storage_admission` | Unreadable volume exit 2 → 0. |
| PC-15 | ProcessDriver leaves the worktree key in the merged test environment. Seed it through the request. | `/*/*/ProcessDriverTests/C2269_task_storage_admission` | Final worktree key absent → present. |
| PC-16 | In the unregistered branch return WouldRemove for bare master instead of Kept. Keep the real sweep in DryRun and use an old clear tree. | `/*/*/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | Master verdict Kept → WouldRemove. |
| PC-17 | Fall through to prefix aggregation after reporting the S1-suffix scratch name. Use only the two exact names. | `/*/*/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | Unregistered count 0 → 1. |
| PC-18 | Stop charging directories. Make a directory-only chain exceed the shared remainder by one. | `/*/*/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | scratch_measurement_incomplete → unregistered_task_scratch. |
| PC-19 | Include a reparse-point directory in the measurement descent decision. Use a link-shaped entry with a 13-byte sentinel beyond it and spare budget. | `/*/*/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | Decision to descend false → true, before any target access. |
| PC-20 | Raise the kept list limit by one. Give the pair a one-row limit. | `/*/*/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | Reported count 1 → 2. |
| PC-21 | Use launch B instead of pinned A. Only A has an over-budget retained generation. | `/*/*/CheckpointAppTests/C2269_task_evidence_budget` | Pinned-owner exit 2 → 0. |
| PC-22 | Treat a malformed launch task ID as unbound. Keep root, floor and empty inventory valid. | `/*/*/RowVerbTests/C2269_task_evidence_budget` | Malformed-ID exit 2 → 0. |
| PC-23 | Count only the most recent retained generation. Put 96 MiB in the earlier one, total 768 MiB + 1 byte. | `/*/*/CheckpointAppTests/C2269_task_evidence_budget` | Combined exit 2 → 0. |
| PC-24 | Include a foreign full leaf with the same eight digits. Put one byte there beside an exact fit, no ambiguous short leaf. | `/*/*/RowVerbTests/C2269_task_evidence_budget` | Exact fit exit 0 → 2 with overage. |
| PC-25 | Use 256 MiB despite a configured 128 MiB. Supply exactly 896 MiB across small packs. | `/*/*/RowVerbTests/C2269_task_evidence_budget` | Configured fit exit 0 → 2. |
| PC-26 | Allow one extra byte in the comparison. Use a new results name and default request. | `/*/*/RowVerbTests/C2269_task_evidence_budget` | One-byte overage exit 2 → 0. |
| PC-27 | Skip a symlink entry as zero. Only this synthetic entry is uncertain, all lengths small. | `/*/*/CheckpointAppTests/C2269_task_evidence_budget` | Linked inventory exit 2 → 0. |
| PC-28 | Treat an I/O exception listing a present Debug leaf as absence. Leave the rest empty. | `/*/*/RowVerbTests/C2269_task_evidence_budget` | Unreadable leaf exit 2 → 0. |
| PC-29 | Reset entry count per root. Together two individually fitting zero-byte trees exceed the scaled bound by one. | `/*/*/CheckpointAppTests/C2269_task_evidence_budget` | Truncated inventory exit 2 → 0. |
| PC-30 | Drop the raw cap. Add one unrelated name after a proved candidate at the scaled raw limit, matching count low. | `/*/*/Card2269DiskCensusCommandTests/C2269_population_limits` | Raw +1 complete=false → true. |
| PC-31 | Charge unrelated temp names to the matching cap. Use the 52,667 mix with other limits slack. | `/*/*/Card2269DiskCensusCommandTests/C2269_population_limits` | Mixed population exit 0 → 1. |
| PC-32 | Permit one additional walked node. Use a shallow tree of exactly cap + 1 with proof and clear probe. | `/*/*/Card2269DiskCensusCommandTests/C2269_population_limits` | Walk +1 complete=false → true. |
| PC-33 | Admit a file at depth 17 with the default limit still 16. All parents are ordinary. | `/*/*/Card2269DiskCensusCommandTests/C2269_population_limits` | Depth 17 complete=false → true. |
| PC-34 | Accept any separator in the tests-bin pattern. Replace the literal dot by x in one otherwise exact name. | `/*/*/Card2269DiskCensusCommandTests/C2269_known_keeps_and_unknown` | False dot complete=false → true. |
| PC-35 | Ignore the unclassified flag at completion. Use a new unknown after a proved sibling, before testing the false dot. | `/*/*/Card2269DiskCensusCommandTests/C2269_known_keeps_and_unknown` | Unknown complete=false → true. |
| PC-36 | Restrict the proof requirement to evidence. Supply one old clear temp clone with no line. | `/*/*/Card2269DiskCensusCommandTests/C2269_proof_and_custody` | Expected owner_unproven → eligible. |
| PC-37 | Allow a proof prefix to match an evidence path. Use the existing one-character-short line. | `/*/*/Card2269DiskCensusCommandTests/evidence_child_without_proof_is_owner_unproven` | Expected owner_unproven → eligible. |
| PC-38 | Use 47 hours. Supply exact proof for the existing 47-hour case and clear probe. | `/*/*/Card2269DiskCensusCommandTests/eligible_clone_is_listed_only_when_old_unheld_and_complete` | Expected too_young → eligible. |
| PC-39 | Check uid only on the candidate. Use a 1654 root with one old 1655 file. | `/*/*/Card2269DiskCensusCommandTests/C2269_proof_and_custody` | Foreign descendant path absent → listed. |
| PC-40 | On the root symlink branch stat the recorded non-null target before returning the same refusal. CensusIo has the outside sentinel. | `/*/*/Card2269DiskCensusCommandTests/a_symlink_candidate_is_refused_and_not_followed` | Calls containing /fixture/outside 0 → 1. |
| PC-41 | Ignore the device change on one child directory with one old file, same uid and proof. | `/*/*/Card2269DiskCensusCommandTests/C2269_proof_and_custody` | Mounted candidate absent → listed. |
| PC-42 | Let a .git file pass as ordinary metadata. Use an old pointer file beside a plain payload and no other protector. | `/*/*/Card2269DiskCensusCommandTests/C2269_proof_and_custody` | Checkout path absent → listed. |
| PC-43 | Remove credentials from the protected-name decision. Use a plain old file there and record directory visits. | `/*/*/Card2269DiskCensusCommandTests/C2269_proof_and_custody` | Credentials subtree listing absent → present. |
| PC-44 | Classify a valid single holder as clear. Use the first proved 42 f case. | `/*/*/Card2269DiskCensusCommandTests/a_holder_line_refuses_the_candidate` | Expected holder → eligible. |
| PC-45 | Accept invalid holder mode x as clear. Give both paths proof and only the second probe output 42 x. | `/*/*/Card2269DiskCensusCommandTests/missing_probe_is_unknown_and_prints_no_delete_list` | Malformed probe complete=false → true. |
| PC-46 | Send Debug through ordinary evidence eligibility. Use a task-shaped old Debug directory with exact proof and a clear probe. | `/*/*/Card2269DiskCensusCommandTests/C2269_report_only_and_partial_failures` | Debug path absent → listed. |
| PC-47 | Treat a linked optional root as absent. Leave the first clear temp positive intact. | `/*/*/Card2269DiskCensusCommandTests/C2269_report_only_and_partial_failures` | Linked population complete=false → true. |
| PC-48 | Treat an IOException from the next name as end-of-sequence. Yield one proved candidate first. | `/*/*/Card2269DiskCensusCommandTests/C2269_report_only_and_partial_failures` | Iterator failure complete=false → true. |
| PC-49 | Drop the control-character veto. Supply a candidate name with embedded LF after the clear sibling. Leave its proof absent. | `/*/*/Card2269DiskCensusCommandTests/C2269_report_only_and_partial_failures` | Unsafe framing complete=false → true. |
| PC-50 | Make Execute print the first clear sibling even on incomplete classification, keeping the report and exit. Trigger the late-iterator error after its clear probe. | `/*/*/Card2269DiskCensusCommandTests/C2269_report_only_and_partial_failures` | First line complete=false and exit 1 still pass, raw stdout length 0 → positive. |

Code runs ordinary V/R only. Ordinary Review judges the diff, results and pending recipes. Post-land SourceLanding Mutation runs **all 50** on the bound pack, each with its one literal filter and minimum 1. Follow the [phase and restoration contract](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) using only inherited local execution. Use fresh external baseline, mutant and restored evidence directories per attempt. Verify one baseline pass at exit 0, break the guard, force a build and require exit 1 with exactly that method executed and failed at the stated assertion. Restore exact bytes even after failure, rebuild and verify one pass at exit 0. Zero skips in every phase. Retain hashes, loaded output identity, CHECKPOINT lines, TRX and restoration record externally. No snapshot commits. Missing cases, stale builds, setup errors, timeouts, survivors and unrelated red do not count.

### Out of scope

- D-3 settings, registration, removal, holder acquisition, quarantine release, pack publication, alerts and database recovery are unchanged. No settings mutation, destructive control or claim of reclaimed bytes. Native deployment checks remain in [Activation and acceptance](#activation-and-acceptance).
- Check storage admission once before the first write. Repeating Git, hash, free-space or holder checks for outside writes to owned paths is unnecessary complexity under CARD-2590. The risk stays in [Known issues](#known-issues).
- The local proof file cannot establish terminality. Its preparation remains independent. No new authority, live API lookup, journal or recovery test.

### Existing tests affected

The six direct classes above are the whole Code selection. CP-5 keeps all eight existing methods alongside four new ones. For CARD-1782 see [the impact inventory](#existing-tests-affected) and reconcile final paths at Code. The dispatcher path selects `DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` even though the new policy needs zero statements. No migration, public DTO/route, operation label or remote script function changes. Leave InstructionBundleTests, TaskPlatformGuidanceTests, C1677TempFamilyRegistryTests, C2126CloneFamilySweepTests, CheckpointEvidenceContentTests, ProcessSpawnLimitTests and existing platform contracts to rc. No limiter change.

### Cost

**Code floor 54 min** per pass, 108 min for the prescribed red and green. **Mutation floor 1,175 min** for 50 separate baseline/red/restored cycles. **Combined floor 1,229 min**, or 1,283 min including the initial Code red. These are summed allowances across independent invocations, excluding admission, authoring, binding and reporting. No one driver or batch gets this aggregate deadline.

The [performance budget](#performance-budget) refinement uses retained generation report.json timing fields for December 14–22 UTC, Debian 12, 24 cores. The sample includes successful reports with a single row, clean verified head, analyzers off, verified build and row, both leases granted, 1–16 green results, no skips or reruns, deduplicated by run and row. Seconds below are nearest ranks from executedSeconds excluding wait. Pair sums the two observations before ranking. Load is one-minute load average. The narrow samples are provisional project proxies, including test host startup. No exact new-method or Windows p95 exists yet.

| CP | n · load | Median build / driver / pair (s) | Pair p95 / wait p95 (s) | Pair p95 run · row · SHA |
|---|---|---|---|---|
| CP-1 | 69 · 3.47–43.29 | 438.0 / 73.0 / 530.4 | 901.8 / 210 | 20261219-024226-fb1d · CP-5 · `79cd2a31988b676d4f27883e6081f48aa9bec238` |
| CP-2, CP-4 | 2 · 25.93–28.32 | 64.0 / 12.6 / 77.4 | 113.8 / 0 | 20261220-182732-6af7 · CP-2 · `50117f97b940e879b98ee99c3807d605d03a83b9` |
| CP-3 | 10 · 4.22–41.98 | 41.8 / 9.5 / 52.3 | 119.8 / 0 | 20261220-154439-7c25 · CP-2 · `909c9a33a354e87ee113998586f3f9527b3831bb` |
| CP-5 | 5 · 14.25–36.10 | 47.1 / 15.2 / 66.5 | 72.2 / 0 | 20261219-065041-8504 · CP-6 · `862a2eb1e464c84f6627b309d5cbb502bd4099e9` |

Typical pairs sum to 804 s (13.4 min per pass, 26.8 min red plus green). Retain the larger Plan cohorts for bounds. CP-1's explicit **29m** is twice 859.8 s rounded up and close to twice the narrower p95. Keep 7m, 7m, 7m and 4m from the original paired p95s. Each PC budgets three project builds and exact-method drivers at the corresponding cap plus one provisional minute for backup, edit, restoration and checks. The median-pair projection is 316.4 min including those 50 minutes. Forced rebuilds may cost more. No unverified reuse or parallelism savings credited.

| Filters in Positive controls | CP | Minutes per phase | Cycles × minutes | Total min |
|---|---|---|---|---|
| PC-1 through PC-4 | CP-1 | 29 | 4 × 88 | 352 |
| PC-5 through PC-15 | CP-2 | 7 | 11 × 22 | 242 |
| PC-16 through PC-20 | CP-3 | 7 | 5 × 22 | 110 |
| PC-21 through PC-29 | CP-4 | 7 | 9 × 22 | 198 |
| PC-30 through PC-50 | CP-5 | 4 | 21 × 13 | 273 |

**[R10 and R11](../../test-performance-standards.md#testdesign)**

- **1–4.** Every selected method targets 0/0/0 setup/product/teardown child starts, including launcher descendants, on both systems. Windows start penalty 0 s at 0.6 s/start. Count checkpoint bootstrap, build, driver and test host separately once per invocation. Keep CreateHarness store-free for this path. Its TestDbFixture.ConnectionString lambda can trigger SharedStoreWarmup, so use inert provider options on the projection path. No container, web host, migration, readiness, seed or clone needed. A small direct tree, two tiny payloads, synthetic metadata and one lazy incident-size stream suffice. No history replay.
- **5–8.** Use the pressure fixture's fake time, manual broker clock, Scratch.Clock, frozen census clock and scripted probe outcomes. Observe completed calls and sentinels, no sleep or elapsed-time assertion. Use fake child start info, source, anchored metadata and an in-process holder result. No CLI contract or new exact command-string assertions. Share each measurement and ordinal proof set. Counts and bytes come from the same walk. Avoid per-candidate proof rescans, repeated subtree sums and eager enumeration past the limit. Doubling input should roughly double work up to the caps.
- **9–12.** Independent methods own their roots, clocks, IDs, writers and request environments. Use normal concurrency and keep the existing assembly-local CheckpointToolSpawnLimit (2–3) on CheckpointAppTests and ProcessSpawnLimit (1) on C1677TempSweepTests for their existing peers. No new child or shared resource needs another limiter. Four distinct projects can start cold. Five builds and drivers per pass, ten across the changed SHAs. CP-2 and CP-4 have different After groups. Each shares its own build across the exact Unit methods. Compared with running one driver per method on those two builds this saves three extra drivers per pass, about 38 s using the narrow medians. CP-5 needs the full changed class. No wider filter.
- **Recording and gaps.** The planned S1 volume function and S4 streaming metadata are needed for deterministic cases. Use the production S2 name and measurement decisions for portable input, without a native permission dependency. No extra service or process seam needed. Target 1 s preparation, under 1 s per normal method, 2 s for the large census, 2 s teardown inside the driver. Keep inherited 10 s scratch timeout provisional. Track fixture, build, admission, discovery, body, bounded I/O, process and teardown spans, source, OS/load, group, run, unknown phases and remainder as in Performance budget. Reconcile using Code red/green and the next three routine matching observations per OS under CARD-2269. No timing-only reruns. Any selection, batch or run expected or observed over 30 min goes to Debug with timings before repetition.

### Review 1 repair (21b58913)

The original 19 passes and cost samples above describe the first implementation. For this repair the following cases extend that selection.

- CP-2 adds both bound baseline verbs with unbound twins, three unsafe manifest IDs beside a valid row, and a safe second ID. Require refusal before output, copy, launch or wait. CP-5 rejects equality and nesting in either direction before listing, with zero bytes and empty stdout. A disjoint prefix sibling keeps the exact seven report-only bytes.
- CP-3 adds native Linux metadata loss after a successful attributes read. Preserve seven measured bytes and distinguish a known device. CP-6 sends a real dry-run response through the scripted peer and checks the saved Held and truncation rows by operation, runner, path, reason and bytes.
- CP-6 also takes the projected launch through the remote queue, scripted terminal and transcript pull. Cover an eligible retry after failed insertion and a busy recipient after a lost launch acknowledgement and server graph recovery. Check actual launch values at storage admission, the spill before input, session generation, task and attempt, one complete UserPrompt and rejection of stale identity. Run on Linux for the bound path. Keep deployment acceptance pending.
- CP-6 uses the existing isolated Postgres schemas and phone-home fixtures. Only the two delivery cases require the tiny private Git fixture and its real Git children, under ProcessSpawnLimit. No provider or checkpoint process starts inside them. Use the CP-1 build and limits for the same project. CP-1 and CP-4 are unchanged companions required on green. The repair total is 30 cases.

### Checkpoints

This is the sole ordinary selection. Use Linux for the native CP-3 and CP-6 observations. Plan checked `GET /api/runner-defaults` (revision 2) and `GET /api/session-runners` with both OS lanes available. Omit placement flags. The build labels identify receipts. Use native warm outputs. Min sets `--min-executed`. Verify the exact declaring class and method identities in each fresh TRX, including both class OR filters. No skipped, extra or duplicate results.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2269-launch/` | launch | `/*/Antiphon.Tests.Application/DelegateBundleLaunchTests/C2269_worktree_launch_carries_checkpoint_policy` | V-1, R-1 | 1 executed, 0 failed | 1 | 29 |
| CP-2 | S1 | `tests/Antiphon.Tests.Checkpoints -> bin-c2269-root/` | assigned-root | `/*/Antiphon.Tests.Checkpoints/(CheckpointAppTests*)\|(RowVerbTests*)\|(ProcessDriverTests*)/C2269_task_storage_admission*` | V-2, R-2 | 9 executed, 0 failed | 9 | 7 |
| CP-3 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-scratch/` | scratch | `/*/Antiphon.SessionRunner.Tests/C1677TempSweepTests/C2269_unregistered_task_scratch_is_held` | V-3, R-3 | 1 executed, 0 failed | 1 | 7 |
| CP-4 | S3 | `tests/Antiphon.Tests.Checkpoints -> bin-c2269-budget/` | aggregate | `/*/Antiphon.Tests.Checkpoints/(CheckpointAppTests*)\|(RowVerbTests*)/C2269_task_evidence_budget` | V-4, R-4 | 2 executed, 0 failed | 2 | 7 |
| CP-5 | S4 | `tests/Antiphon.Tests.Scripts -> bin-c2269-census/` | census | `/*/Antiphon.Tests.Scripts/Card2269DiskCensusCommandTests/*` | V-5, R-5 | 14 executed, 0 failed | 14 | 4 |
| CP-6 | S1 | `tests/Antiphon.Tests -> bin-c2269-launch/` | recipient | `/*/*/(CodexCliObservationGapTests*)\|(C1677TempSweepServerTests*)/C2269_*` | V-1, R-1, V-3, R-3 | 3 executed, 0 failed | 3 | 29 |

Original execution record (before Review 1). Commit and push each tests-only slice first. Run CP-1 and CP-2 separately at S1, then the corresponding row for each of S2–S4. On each fix commit push and repeat that slice's selection with fresh run IDs. Expect tests-only exit 1 at R-1 (missing binding), R-2 (both secondary roots and child key), R-3 (missing held paths), R-4 (both over-budget starts) and R-5 (depth default and four new census cases). Existing green companions must stay green. A compile, fixture, timeout or selection failure cannot witness red. Green requires exit 0 and 19 total passes across five rows.

In the assigned worktree run the following once per selected row with committed HEAD. Shown for CP-1. Change the row ID, both caps and wall together per the table, including the `m` suffix. Bare numbers parse as seconds.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-2269-evidence-and-scratch-retention-plan.md \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 29m --total-timeout 29m \
  --total-timeout-override-reason "CARD-2269 single row, twice paired p95" \
  --hard-wall-timeout 36m
```

| Row | Derived single-row total | Cap for row and execution | Admission margin | Hard wall |
|---|---|---|---|---|
| CP-1 | 68m | 29m | 7m | 36m |
| CP-2 | 30m | 7m | 1m | 8m |
| CP-3 | 30m | 7m | 10m | 17m |
| CP-4 | 30m | 7m | 1m | 8m |
| CP-5 | 30m | 4m | 4m | 8m |
| CP-6 | 68m | 29m | 7m | 36m |

The default total is `max(30, 2*sum+10)` (176m if all six were selected). Supply the CLI override reason per invocation. The 87m CP-1 and CP-6 import advisory is expected. Use **29m** for both actual CP-1 and CP-6 limits. Each invocation takes its own slot. Exit 4 means no run. On exit 75 wait on the same run until terminal. Preserve full tested SHA, unedited CHECKPOINT lines, first failing assertion, validated build provenance, counts and `.antiphon/checkpoints/<run-id>/rows/<id>/run.trx` with the report for each SHA. Leave generated evidence ignored.

TestDesign verified the five rows with `scripts/antiphon checkpoints import --plan <plan> --out <ignored-yaml>`. The tool bootstrap took 67 s separately. Import validates the roster shape only. Code must demonstrate discovery and outcomes.
