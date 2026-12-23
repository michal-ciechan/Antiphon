# CARD-2143 — Admit card-file sync against the board's repository

**Plan, 2026-12-23. Next stage is TestDesign.** Base `65a6a862546a8e563088b250b516ccbd10a78e28` contains the [Investigate report](../../investigations/2026-12-23-card-2143-card-file-mutation-can-proceed-without-its-repository-lease-root-resolved-once.md). No product change in this stage.

For a real sync, take the project lease, resolve the board's effective checkout once and take its Git toplevel lease before inspecting contents or changing ownership. Keep both until reconciliation returns or unwinds. A missing lease must also prevent cleanup of an opted-out board. A child directory stays the base for files and the stored pin. Its enclosing Git root is the lock key.

## Ground truth

Service paths below are relative to [server/Application/Services](../../../server/Application/Services). The figures are from the Windows probe on `0732632d29d11c326b499a6d2e9d09c5e855e6b5`, AutoCommit off. The probe establishes reachability. Production frequency is unknown.

| Card assumption | Code and observed result | Consequence |
|---|---|---|
| An enclosing checkout must appear during sync. | [EnterBoardAsync and EnterProjectAsync](../../../server/Application/Services/CardTaskFilePolicy.cs#L11) use the project path. A null or ordinary exception contributes no root. [GetRepoToplevelAsync](../../../server/Application/Services/GitWorkspaceService.cs#L119) maps the [simulated timeout](../../../server/Application/Services/GitWorkspaceService.cs#L1302) `(-1, "", "timeout")` to null. With a stable checkout and the parent held, sync deleted one file and wrote two. | A single failed lookup is sufficient. Cancellation already propagates. |
| A project lease or successful membership check covers the write. | [Project and repository keys](../../../server/Application/Services/CardTaskFileSyncGate.cs#L37) are independent. [Inspection](../../../server/Application/Services/CardTaskFilePolicy.cs#L169) uses `CardFilesRepositoryPath ?? Project.LocalRepositoryPath`. A seeded pin below another checkout gave the same 2 writes and 1 deletion while its parent was busy. Normal [project moves](../../../server/Application/Services/ProjectService.cs#L145) drain and clear pins. | Take the actual target's lease even for a legacy pin. Membership alone gives no lock key. |
| A miss followed by initialization always writes. | The [CARD-2137 test](../../../tests/Antiphon.Tests/Application/CardTaskFileServiceTests.cs#L579) initializes **before** sync. After a miss, init alone failed [HEAD inspection](../../../server/Infrastructure/Git/CardFileRepository.cs#L58) with `git_error`. Adding an empty initial commit allowed 2 writes and 1 deletion. | A miss must close that attempt even if later operations would succeed. |
| A guard at file publication suffices. | [SyncBoardAsync](../../../server/Application/Services/CardTaskFileService.cs#L86) can persist pins, remove temporary files, delete, unstage and commit removals before publishing. [SyncAllAsync and SweepRepositoryAsync](../../../server/Application/Services/CardTaskFileService.cs#L50) both call it. | One admission point covers manual sync, the hosted tick and repository sweep. |
| Preview can take the same refusal path. | With a successful lookup the probe saw 2 writes and 1 deletion when free, `card_file_sync_running` when busy. A timed-out **dry run** still projected 2 writes and 1 deletion, leaving only `old.md`. | Preserve the current best-effort preview gate and the [read-only contract](../../card-file-privacy.md#api-and-explicit-reads). |

## Decisions

### D-1. Give mutating sync its own short admission path

Keep the feature-disabled check first. For dry run retain `EnterBoardAsync(boardId, false, ct)` and its current inspection and projection. Leave public `EnterBoardAsync`, `EnterCardAsync` and `EnterProjectAsync` semantics intact. The same helpers serve status, settings, card edits, disable/repair and sorted old/new project moves. Making them all strict would change unrelated recovery paths. Do not take the best-effort project-plus-repository lease and then try to acquire the same non-reentrant semaphore again.

For real sync use these steps in the existing partial service.

1. Use `FindProjectIdAsync` with the existing missing-board 404, then `_gate.EnterProjectAsync(projectId, wait: false, ct)` or `Busy()`. Read the board with project under that gate for **routing only**. This replaces the current project-path SELECT. [FindBoardAsync](../../../server/Infrastructure/Data/CardTaskFileStore.cs#L21) includes the project without tracking. Use neither the sweep snapshot nor a discovery cache to admit a write.
2. Share the current effective path expression and the root preamble of `InspectBoardAsync` in `CardTaskFilePolicy.cs`. Keep null-coalescing semantics, full-path normalization, root safety validation before Git, directory existence and the existing worktree eligibility question. A blank target or missing/non-worktree directory takes the existing non-mutating inspection result in D-3. Only an eligible directory advances. Preserve both existing questions once each on this path. Membership determines the non-repository skip, and the toplevel names the shared lock. Never fall back from a broken pin to the project.
3. For that directory call the direct `_git.GetRepoToplevelAsync(target, ct)` **once** under the project lease. This supplies the repository identity that `IsRepositoryAsync` cannot supply. On null, blank or a lookup fault decline immediately. Otherwise use `_gate.EnterRepositoryAsync(toplevel, wait: false, ct) ?? throw Busy()`. Let the gate normalize its own key. Do not also lease an unrelated project checkout. No second resolution, polling, cached miss or retry inside this call.
4. Keep the authoritative `ReadBoardAsync` **after** acquiring both gates. Capture lookup generation/reinspection as today before this read. Bind that row to the admitted project ID and effective configured path using scalar equality (ordinal path, same pin-first selector). If either differs, decline this attempt. The two reads serve different purposes. The first locates the lock. The second supplies policy, slug and current ownership for publication. [CardFilePrivacyRecoveryTests](../../../tests/Antiphon.Tests/Application/CardFilePrivacyRecoveryTests.cs#L20) revokes policy at first path validation. Reusing the routing row would publish stale data. The happy path still has three store calls before inspection, with a wider routing read in place of `FindProjectPathAsync`.
5. Pass the resolved target into the existing inspection/reconciliation body. A small private target value can carry the validated full path or the existing pathless/non-repository outcome. Reuse it for post-effect status within this call. Read-only callers resolve normally. Keep board-directory containment, sibling conflicts, ignore rules, card projection, cleanup ordering and post-effect state inspection. The status refresh observes changes made by sync itself. It needs no new root/membership probe. Keep the configured child as `BoardInspection.Root`, including for pinning, relative paths and Git operations.
6. Use lexical `using` scopes for both leases through the final status and bookkeeping, releasing repository then project on every exit. Keep a single owner of the mutation body for live and projected work. No new gate, public lease token, mutable service field or second implementation of reconciliation. The existing private `Busy()` supplies the conflict. Never catch a busy error as a Git failure.

### D-2. Limit the change to the service

[Architecture principles](../../architecture-principles.md) favor the existing ports. The application partial owns admission, `CardTaskFileSyncGate` owns exclusion, `IGitWorkspace` answers Git questions and `ICardFileRepository` performs managed operations. A search of server C# callers found the [manual endpoint](../../../server/Api/Endpoints/CardFileSyncEndpoints.cs#L43), [hosted sweep](../../../server/Infrastructure/Orchestration/CardTaskFileSyncHostedService.cs#L73) and [pre-commit composition](../../../server/Composition/AntiphonComposition.cs#L1037). Keep all three on `SyncBoardAsync`. No public seam, project reference, gate ordering for moves, ignore installation, runner or retry policy changes. Replacing the global Git probe or widening the repository interface would introduce unrelated caller risk.

### D-3. Preserve observable refusals

| Condition | Required outcome |
|---|---|
| Disabled, missing board, busy project or resolved repository, unsafe path or overlapping owner | Keep current exceptions and codes, including nonblocking 409 `card_file_sync_running`. Preserve cancellation as `OperationCanceledException`. Keep store failures outside the Git failure catch. |
| No configured target | Existing `no_repository_path`, no effects, both pending flags false. |
| Missing directory or negative worktree check | Existing `not_a_git_repository`, cleanup unknown/required, no effects. Do not turn a pathless or negative inspection into permission. |
| Eligible target but toplevel missing, failed or unusable, or authoritative target differs | Reuse the existing sanitized inspection-failure result. HTTP 200, both skip reasons `git_error`, non-null generic error, null SHA, zero written/deleted/unchanged, ineligible `status_unavailable`, warning codes including `git_error`, null pending flags so `RemovalPending` stays true. No raw path or exception text from the failure. Do not pin, invalidate ownership, mark clean or attempt cleanup/publication. Let a later ordinary call retry. |
| Dry run | A resolvable busy project-path root still conflicts. A missed project lookup still allows read-only projection when inspection succeeds. No pin, temporary cleanup, file, index, HEAD, clean-skip or warning-cache changes. |

Retain the current per-board conflict wrapping in `SyncAllAsync` and the existing exception/result distinction of direct callers. **Round 1 repair (37cca80f).** A failed inspection alone must not veto unrelated commits. When Git cleanup is unknown, the pre-commit sweep must establish whether the refused board's managed markdown is dirty. Use one read-only, scoped Git status across those boards, including untracked files because one caller stages everything. Limit the selection to immediate markdown children of each pinned or computed board directory. A clean selection permits the commit. Changed managed paths or an unavailable selection raise `card_file_cleanup_required` before committing or staging anything further. Preserve working and staged bytes for a fresh ordinary retry. Never retry the failed identity lookup inside that sweep.

The only production caller is the scoped callback in AntiphonComposition. CardFilePreCommitSweep awaits it and propagates conflicts to both GitWorkspaceService.CommitOnlyAsync without paths and GitService.CommitAllChangesAsync. Explicit pathspecs bypass this sweep. No signature, endpoint, hosted sweep or lease changes. An outside writer changing the selection after the check remains unsupported.

## Known issues

Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29), an outside writer initializing a nested repository, replacing a directory or changing Git metadata after successful admission is unsupported and can invalidate the chosen key. No supported writer warrants another toplevel lookup, hash or lease probe per effect. Those checks would add complexity. The late-init case below models a failed admission followed by usable state, without requiring an outside writer. Incidence of divergent pins and timeouts is unknown. This is process-local exclusion and keeps the existing limits on cross-process coordination.

## Slices

- **S1, failing witnesses.** Add only `tests/Antiphon.Tests/Application/CardFileSyncAdmissionTests.cs` with the nine methods below, local fixture and doubles. Commit and push, then run CP-1 against unchanged production code. Require the six specified failures and three compatibility passes. An unrelated failure or a fixture that cannot actually reach the old mutations is inconclusive.
- **S2, admission.** In `server/Application/Services/CardTaskFilePolicy.cs` factor the effective target and existing root eligibility logic, allow inspection/status to consume that result and reuse the existing refusal shapes. In `server/Application/Services/CardTaskFileService.cs` separate live admission from preview, bind the authoritative board and scope both leases over the existing effects. Correct the unconditional two-leases comment. Commit and push, then run CP-2. Preserve all nine oracles. Report the measured store/Git work and any variance.
- **Publication.** Code and Review retain `scripts/antiphon evidence-diff --base <task-base> --head <pushed-sha>` and after `git fetch origin master` require a clean `git merge-tree --write-tree origin/master HEAD`. Report full source, master and tree IDs. No merge in this stage. A master-only land needs no restart. Activate the server fix by restarting the server on the qualified rc carrying it and verifying the running SHA via `GET /api/version`. No runner rollout or publication-setting change.

### Existing tests affected

No existing test edits planned. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) has **none** for migrations, public DTOs/routes, operation labels, remote script functions or statement budgets. The [static table](../../../tests/impacted-classes.json) maps the intended paths to `C1729LayeringGuardTests`, `TestLaneCategoryGuardTests` and `TestFixtureCleanupGuardTests`. The [derived index](../../../tests/derived-impact-index.json#L39337) lists `CardFileBoardLookupTests`, `CardTaskFileServiceTests`, `ProjectSetupServiceTests` and `WorktreeDefaultCallerTests` for both partials.

Preserve `CardTaskFilePostgresTests.C2137_Card_file_sync_takes_repository_lease_after_an_enclosing_init`, `CardFilePrivacyOwnershipTests` (child projects), `CardFilePrivacyRecoveryTests` (fresh policy), `CardFilePrivacyConcurrencyTests` (release), `CardFilePrivacySyncTests` (dry run and cleanup), `CardFileSyncEndpointTests` and `CardFilePrivacyHostedServiceTests`. Leave broader coverage to rc per [standing rule 8](../../orchestration-loop.md#standing-operating-rules).

**Windows only.** No new native work. The existing `CardFilePrivacyPathTests.Reparse_alias_refuses_sync_and_content_mutations_before_pinning_or_touching_outside_bytes` uses Windows junctions at root, cards and board. Keep those three cases in native Windows qualification. The historical Windows probe needs no repeat.

## TestDesign handoff

These are the planned witnesses and fault controls. TestDesign owns the separate verification section, precise fixture recipes, coverage bindings and final costs. Retain one checkpoint table.

Use the real service, singleton-style gate shared by each case's contenders, lookup, [in-memory store](../../../tests/Antiphon.Tests/TestHelpers/Ports/InMemoryCardTaskFileStore.cs) and `Database.OpenUnitOfWork()` with `InMemorySetBasedWriter` as in [the sync fixture](../../../tests/Antiphon.Tests/Application/CardTaskFileServiceTests.cs#L528). A local `GitWorkspaceService.RunAsync` override answers membership and toplevel by working directory, including a single injected timeout, without falling through to a child. Return real result tuples so production conversion to null runs. A local `ICardFileRepository` double supplies working, index and HEAD state, records effects and updates the model. The existing `CardFileTestRepository` forwards to real Git. Avoid it here. Assert outcomes and lock ownership, independently of Git argument spelling.

Use real empty per-case directories for `Directory.Exists`. Seed project A and, when needed, a pin at B/child with parent B. Use one board `lease`, one eligible `CARD-0001` titled `Demo`, effective ignore protection, writable target and `docs/cards/lease/old.md` in the working set. Default AutoCommit off. On refusal compare stored pins, lookup generation, working bytes, index and HEAD with their initial values and require an empty effect log including temporary cleanup, delete, unstage, both kinds of commit and write. Include an unpinned case so a stray database update is visible. Seed failures with usable state after the failed lookup so an accidental retry can be observed. Record observations from callbacks and assert outside the service's exception handlers. Use immediate nonblocking gate probes and dispose any successfully obtained probe lease.

| ID | Exact method in `CardFileSyncAdmissionTests` | Setup and decisive outcome | CP-1 |
|---|---|---|---|
| V-1 / R-1 | `C2143_Timeout_blocks_pin_and_files` | Unpinned child, parent held, first toplevel returns −1 with timeout, membership true. Require D-3 Git failure and no pin or effects. Remove the fault and holder, then require 2 writes, 1 deletion and a child pin. | Red, initial write/delete and pin |
| V-2 / R-2 | `C2143_Miss_cannot_admit_late_checkout` | Parent held. Return 128 on the first toplevel request, make later reads usable with a valid empty HEAD tree. No effects or fallback in that call. An init-only model with failing HEAD must also leave the sentinel intact. | Red, usable HEAD permits writes |
| V-3 / R-3 | `C2143_Fault_blocks_sweep_cleanup` | Opted out, AutoCommit on, working residue plus distinct index-only and committed removals. Throw an ordinary I/O exception during root lookup in `SyncAllAsync`. Require failure, unknown pending flags and no cleanup. Next fault-free sweep must revisit the board, delete, unstage and commit removal. | Red, cleanup attempted |
| V-4 / R-4 | `C2143_Pinned_child_contends_on_parent` | A free, B held, child pin in B. Record outcome without assuming a throw. Require `card_file_sync_running` and no effects. Also hold the enclosing root of an ordinary unpinned child to isolate canonical-key selection. | Red, first call succeeds |
| V-5 / R-5 | `C2143_Leases_span_reconciliation` | A free, B free, pin B/child. Capture project and B contention at repository inspection, cleanup, publication commit and final status. AutoCommit on with stale HEAD and public additions. Require exclusion throughout, child-relative files, removal before publication, both gates free afterwards. | Red, B available inside sync |
| V-6 / R-6 | `C2143_Routing_change_refuses` | Supply inconsistent store snapshots by editing the copied row's source at first root validation. Change just the effective pin, then in an independent example change just the project ID with the same path. Require D-3 failure and no service effects. Compare pins to the injected state. | Red, newly read target used without its lease |
| V-7 / R-7 | `C2143_Policy_is_current` | Revoke board opt-in at first validation without changing the target. Use AutoCommit on and start without residue. Require `board_not_opted_in`, zero public writes and no publication commit. | Pass |
| V-8 / R-8 | `C2143_Dry_run_keeps_projection` | First project successfully on a free target. Then hold the parent, inject the one-shot timeout on the project path and allow membership. Require dry projection of 2 writes and 1 deletion, `dry_run`, unchanged bytes, pins and caches. A fresh resolved busy preview still conflicts. | Pass |
| V-9 / R-9 | `C2143_Admission_exits_release` | Independent examples for disabled, missing board, pathless, non-repository, unsafe root, project busy and cancellation during lookup and during inspection. Keep the unsafe path fault active. Assert distinct codes or propagated cancellation, no effects and reacquisition of all gates after unwinding and releasing any external holder. | Pass |

### Guard inventory and positive controls

One proposed compiling defect per guard, keyed to the exact method above. TestDesign binds these to the final design. Only a separately commissioned post-land Mutation may execute them. Use the [method-scoped procedure](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with `/*/*/CardFileSyncAdmissionTests/<exact method>` on each bound snapshot, baseline green, mutant red on the named assertion, restore exact source and require green. One executed, zero skipped per phase. A build error, timeout, fixture failure or missing result earns no credit. No mutation in Code or Review.

| Guard and control | Local variant | Expected witness |
|---|---|---|
| G-1 / PC-1 project exclusion | Allow a null project lease to continue on contention. | V-9 project-busy outcome loses the conflict. |
| G-2 / PC-2 pin precedence | Route admission through the project path alone with the authoritative selector unchanged. | V-4 busy B becomes success or a target mismatch instead of the busy code. |
| G-3 / PC-3 canonical key | Enter the child path key in place of the returned Git root. | V-4 ordinary held parent no longer blocks. |
| G-4 / PC-4 missing identity | Substitute the configured child for a null toplevel. | V-1 records pin/effects despite timeout. V-2 also reaches this guard. |
| G-5 / PC-5 lookup fault | On the ordinary exception path use the child as a fallback lock key. | V-3 first-sweep cleanup log becomes nonempty. |
| G-6 / PC-6 repository contention | Let a null repository lease through the busy branch. | V-4 loses `card_file_sync_running` with B occupied. |
| G-7 / PC-7 path binding | Drop the effective-path comparison only. | V-6 pin-only change reaches effects. |
| G-8 / PC-8 project binding | Drop the project-ID comparison only. | V-6 project-only change reaches effects. |
| G-9 / PC-9 current policy | Use the routing board for policy after identity comparison. | V-7 publishes after revocation. |
| G-10 / PC-10 lease lifetime | Dispose the repository lease immediately after admission. | V-5 admits the competing B probe during inspection. |
| G-11 / PC-11 unwind | Remove disposal of the acquired repository lease. | V-9 cannot reacquire after inspection cancellation. |
| G-12 / PC-12 preview isolation | Run the live reconciliation body after admitting a free preview. | V-8 records pin or file effects on its first projection. |
| G-13 / PC-13 cancellation | Convert cancellation at the root lookup into the ordinary failure result. | V-9 no longer observes cancellation. |

Thirteen guards have thirteen distinct proposed controls. The same admission controls cover pinning, opt-out cleanup and publication. Do not add per-effect production guards or duplicate mutants for them.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). One **server** batch per SHA, `Category("Unit")`, exact new class only. `tests/Antiphon.Tests` references `server/Antiphon.Server.csproj` directly. The service uses Core ports, with Persistence and GitOperations implementations linked into their own projects. No graph changes. Record graph, transitive consumers, platform and batch membership with the run. Broader downstream coverage belongs to rc, falling back to Full there for unknown ownership. No slower component needs extraction.

- **Measurement.** The investigation's 499 s Windows scratch probe was one mixed run, with a simulated Git timeout. It gives no per-test p95. The [CARD-2269 Linux proxy](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) covers 352 verified analyzer-off Antiphon.Tests pairs, 1–16 green results, December 14–22, Debian 12, 24 cores, load 2.06–61.81. Median pair 568.7 s. Nearest-rank p95 build 782.4 s, driver 140.6 s, paired execution 859.8 s, combined wait 210 s. Pair reference `20261219-150330-04ec` CP-2, `532bea52b91f02b13071ffedaee39f314d7b328d`. Provisional for this filter and Windows. Under CARD-2143/1404 collect up to 20 comparable routine successes per platform/filter over 14 days, keep reds separate and recalibrate to about twice p95. No timing-only runs.
- **Phases.** Per row allow 470 s for the build, 90 s for host/discovery and assembly setup, 9 s for nine tests, 16 s for host teardown and 15 s for other work, 600 s in all. Each case gets an estimated 0.2 s for private directories and in-memory seed, 0.7 s body and 0.1 s teardown. Container start, readiness, web host, DB migrations, clone/restore, network and external Git are unnecessary. Share assembly setup and compiled projection once per run. Isolate the gate, store, fake state and small temporary tree per independent case. Directories need only exist, with no CLI seeding. Independent methods may overlap. Process each collection once in the test oracle, using keyed state for expected files. No growing histories or nested scans. No process limiter needed for zero setup/product/teardown child starts per method on either OS, including launcher descendants (0 s at 0.6 s/start). Build and driver are per row.
- **Bounds and evidence.** Immediate gate attempts, synchronous injected results and callback cancellation replace elapsed-time races. No product deadline is exercised or changed. Propagate the test token. Budget 2 s per method provisionally for local operations, without a host-speed assertion. Record per-case durations, preparation, body, cleanup, file calls and outcomes, simulated Git outcomes, actual process starts, discovery, queue, build, run wall and remainder separately. Keep fresh `rows/<id>/run.trx`, phase journal, logs and `report.json` in ignored `.antiphon/checkpoints/<run-id>/` joined by run, SHA, host/load, OS, group and exact filter. Unavailable measurements are unknown. Preserve unedited CHECKPOINT lines, source cleanliness, build provenance, counts and reruns.
- **Timeouts.** Per single-row invocation pin the imported manifest's `timeouts.rowMinutes` to 27 for build, each checkpoint's `timeoutMinutes` to 5 for its driver and `build.slotWaitMinutes` to 7 for admission. These round up twice the respective proxy p95s. Cap charged execution at 29 min and wall at 36 min. One row derives 30 min by default, the whole table 50 min. Supply the single-row override reason below. Treat exit 4 as unrun. Send any selection, batch, row or run expected or observed above 30 min to Debug with filter, timings, SHA, run ID and host/load before repeating. Do not combine the independent Mutation runs into a long batch.

### Cost

| Scope | Filter and calculation | Floor excluding admission |
|---|---|---:|
| Code, ordinary V/R | CP-1 and CP-2, same exact class on different commits, 10 + 10 | 20 min |
| Separate Mutation if commissioned | 13 exact-method PCs × (12 baseline + 12 mutant + 1 edit/restore + 12 restored) | 481 min |
| Combined | 2 ordinary invocations and 39 independent PC phases | 501 min |

Mutation uses the [43 single-result Linux pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost) as a provisional forced-build proxy, median 700.29 s, p95 936.44 s, load 4.08–45.11. Keep each build and driver together, remeasure per phase. No sharing across changed inputs. A single class selection keeps the two builds required by the distinct source SHAs. Compared with nine filters sharing one build per SHA, this saves 16 driver launches. Their marginal time is unknown. Excludes bootstrap, authoring, binding, queue waits, reporting and reruns.

### Checkpoints

Closed list, **Any** lane for both rows. On December 23 the runner defaults and session runner catalogue showed an eligible Linux default and eligible Windows capacity. Omit runner and platform pins. The exact namespace and class had no existing match in `tests/` at the base. No suffix OR or argument expansion. Verify all nine method names in each fresh TRX. CP-1 is intentionally non-green and must be reported as such.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2143-red/` | any-lease-red | `/*/Antiphon.Tests.Application/CardFileSyncAdmissionTests/*` | V-1 through V-9, R-1 through R-9 | 9 executed, V-1 through V-6 fail as specified, 3 pass, 0 skipped | 9 | 10 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2143-green/` | any-lease-green | `/*/Antiphon.Tests.Application/CardFileSyncAdmissionTests/*` | V-1 through V-9, R-1 through R-9 | 9 passed, 0 failed or skipped | 9 | 10 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2143-commit-red/` | any-commit-red | `/*/Antiphon.Tests.Application/CardFileBoardLookupTests/C2143_*` | V-10 through V-14, R-10 through R-14 | 4 red on HEAD, unrelated control passes | 5 | 10 |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2143-commit-green/` | any-commit-green | `/*/Antiphon.Tests.Application/CardFileBoardLookupTests/*` | V-10 through V-15, R-10 through R-15 and existing callers | 51 passed, 0 failed or skipped | 51 | 10 |
| CP-5 | S3b | `tests/Antiphon.Tests -> bin-c2143-pin-red/` | any-pin-red | `/*/Antiphon.Tests.Application/CardFileBoardLookupTests/C2143_Invalid_pin_cannot_supply_a_Git_pattern` | V-15, R-15 | 1 red, missing unsafe pin refusal | 1 | 10 |

Import with `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2143-card-file-lease-admission-plan.md --out .antiphon/c2143-plan.yaml`. Apply the timeout pins above in that ignored manifest. Run in the assigned worktree with `row` set to CP-1 after S1, then CP-2 after S2, one isolated build and one filter per invocation. The build labels identify distinct inputs. Use the runner's native output and build slots. Follow `wait` through exit 75. No other ordinary builds, tests or PC runs.

```sh
scripts/antiphon checkpoints run .antiphon/c2143-plan.yaml --rows "$row" \
  --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 29m \
  --total-timeout-override-reason "CARD-2143 one build and driver at twice the 859.8 s paired p95" \
  --hard-wall-timeout 36m
```

## Verification design

### Inspection

Read at `b44a3a5d2092d3b7dbbc2a559755842408709b5e`. S1 adds the entire test class. There are no changed test bodies at this revision. Reachability below follows the source and the [Windows investigation](../../investigations/2026-12-23-card-2143-card-file-mutation-can-proceed-without-its-repository-lease-root-resolved-once.md). CP-1 must establish it on the actual fixture.

| Bodies and nearest fixtures read | Boundary → witnesses |
|---|---|
| CardTaskFileServiceTests first sync, skips, dry run, sweep and World, CardTaskFilePostgresTests.C2137, CardFilePrivacyOwnershipTests subdirectory case, RecordingGitWorkspaceService | EnterBoardAsync → EnterProjectAsync, GitWorkspaceService direct reads and timeout conversion, CardTaskFileSyncGate keys → V/R-1, 2, 4, 5, 8, 9. C2137 initializes before admission. |
| CardFilePrivacyRecoveryTests revocation and FaultRepository, CardFilePrivacyWorld, InMemoryCardTaskFileStore, [InMemoryRows](../../../tests/Antiphon.Tests.Support/TestHelpers/Ports/InMemoryRows.cs), [InMemorySetBasedWriter](../../../tests/Antiphon.Tests.Support/TestHelpers/Ports/InMemoryTransactions.cs#L239), CardTaskFileStore.FindBoardAsync | Project ID, copied board with project, stored pin update, InspectBoardAsync and policy → V/R-1, 6, 7. |
| CardFilePrivacySyncTests removal, unstage and preview, CardFilePrivacyConcurrencyTests cancellation, CardFileTestRepository, CardFileBoardLookupTests repair cases | SyncBoardAsync through final StatusUnderGateAsync, repository state, NoteSkipReason, SyncAllAsync and clean skips → V/R-3, 5, 7–9. |
| CardFileSyncEndpoints POST, CardFilePrivacyHostedServiceTests tick, hosted ExecuteAsync, AntiphonComposition pre-commit callback and SweepRepositoryAsync | Common awaited service entry → V/R-1–9. V/R-3 exercises the sweep loop. HTTP mapping, timer and pre-commit wiring stay unchanged. |

### Delivery inventory

Zero new or changed asynchronous deliveries or recovery protocols. The endpoint awaits the board result, the tick awaits SyncAllAsync and the pre-commit callback awaits SweepRepositoryAsync. No queue, session input, enqueue failure or crash handoff. Observe completed effects by board ID, stored child pin, relative paths and model commit identity. V-3 retries on the next ordinary call with the same lookup. It substitutes direct invocation for the timer, memory for persistence and model Git state for external I/O. Restart durability is outside this proof.

### Fixture and common assertions

Use the [S1 fixture](#testdesign-handoff) in nine parameterless Unit tests. Keep variants inside their method. Give each independent example fresh rows, gate, lookup, model and disposable temporary tree. Retain them across calls within a retry. Use enabled settings, unarchived rows, Private repository visibility, opt-in, Inherit visibility, valid IDs and `LabelsJson = "[]"`. Default to an unpinned A/child project with toplevel A. For a divergent pin use project path A and pin B/child with slug lease. Create only the needed directories. Both checkouts must be usable independently. No sibling owner.

- Use the [override signature](../../../tests/Antiphon.Tests/TestHelpers/RecordingGitWorkspaceService.cs#L31) locally. Record intent, full working directory and outcome. For eligible targets answer membership true even before the scripted miss. For missing or negative targets answer any legacy identity question with a miss. Consume a fault only on the intended toplevel question, then return the real parent on every later question. Never call the base runner. Record unexpected requests for failure outside the service catches. A missing injection cannot pass. In V-1 through V-6 count one direct identity resolution per eligible attempt while the project is held. In V-5 require one membership decision across both inspections. Count logical questions after the decisive observations, independently of CLI spelling. Record the old second membership read in V-7 without failing that compatibility case.
- Return copied working paths, index and HEAD dictionaries from InspectAsync. Model a valid empty HEAD separately from a failed HEAD read. Use child-relative slash keys under `docs/cards/lease/`, converting absolute paths at the port. Ignore protection succeeds, desired paths are unignored, missing reads return null. Record attempted effects before applying them. Delete and write update working bytes, unstage removes index entries, and commits apply exactly their null removals or non-null additions to index and HEAD. Return distinct successful removal and publication SHAs. Check contents by identity and normalized text. Preserve raw bytes for unchanged snapshots.
- **No effects** means unchanged stored slug/path, lookup generation and reinspection, working bytes, index, HEAD and commit identity, plus no temporary cleanup, delete, unstage, commit, write or ignore installation. Take independent snapshots before retry. For routing refusal also require no repository content inspection. **Unavailable** adds D-3's complete failure shape on the requested board, including both git_error skips, counts (0,0,0), null SHA, generic error without injected diagnostic or path, ineligible status_unavailable, git_error in warnings, both pending flags null and RemovalPending true. A caught sweep exception with card_file_sync_error fails this check.
- Verify external holders were acquired. Use the raw shared gate with wait false and a live token for probes. Dispose successful probes immediately, release holders in finally and check reacquisition after unwind. Record observations in callbacks and assert after awaiting the call. Keep an unexpected exception distinct from a returned result. Require the named callbacks to have fired before interpreting probes. No waiting on a held key.

### Proves it works now

Both [checkpoint rows](#checkpoints) select this service class. Call SyncBoardAsync live unless specified. Each V and matching R share one method. Assert the R observation first after fixture prerequisites, so a missing guard fails for the intended reason.

| ID | Method | Case and expected outcome after S2 |
|---|---|---|
| V-1 | `CardFileSyncAdmissionTests.C2143_Timeout_blocks_pin_and_files` | Hold A. Return (−1, empty, timeout) once through the Git override. Require unavailable and no effects. Release A. The next call resolves afresh, pins A/child and lease, invalidates ownership once, deletes old.md and writes only CARD-0001-demo.md and INDEX.md. Counts (2,1,0), autocommit_disabled. |
| V-2 | `CardFileSyncAdmissionTests.C2143_Miss_cannot_admit_late_checkout` | Hold A. At the first identity request return 128 with empty output and make subsequent reads usable immediately, including a valid HEAD tree with no entries. Require unavailable and no effects. Repeat independently with InspectAsync configured to throw on unborn HEAD. Neither arm may reach content inspection. |
| V-3 | `CardFileSyncAdmissionTests.C2143_Fault_blocks_sweep_cleanup` | Opt out, pin A/child and lease, enable AutoCommit. Add staged.md only to index and retired.md to HEAD and index beside working-only old.md. Hold A and throw a tagged IOException once on toplevel. SyncAllAsync must return one unavailable board with no effects. Check NeedsInspection on its opted-out entry before releasing A. Next sweep deletes old.md, unstages only staged.md, commits only retired.md removal, publishes nothing and returns the removal SHA. All sets empty, both flags false and NeedsInspection now false. |
| V-4 | `CardFileSyncAdmissionTests.C2143_Pinned_child_contends_on_parent` | Hold B only. Capture three independent outcomes in order for the divergent pin, unpinned project B/child and unpinned project B. Require three 409 card_file_sync_running conflicts and no effects. The direct-root case separates key selection from ignoring contention. |
| V-5 | `CardFileSyncAdmissionTests.C2143_Leases_span_reconciliation` | Divergent pin, no holder, AutoCommit on. Put old.md in working, index and HEAD. At first inspection, removal commit, writes, publication commit and post-publication inspection require both project and B unavailable. A remains free. Require temporary cleanup, deletion and successful removal commit before either write, then publication of both desired files with the second SHA returned. All managed operations use B/child. Final status eligible and drained, both leases released. |
| V-6 | `CardFileSyncAdmissionTests.C2143_Routing_change_refuses` | Start pinned A/child with project path A/child. On first root validation only, use Boards.Edit to change just the pin to B/child. Independently change just ProjectId to a second seeded project with identical path and visibility. Keep both gates free initially. Each call must be unavailable with no effects relative to the injected state. |
| V-7 | `CardFileSyncAdmissionTests.C2143_Policy_is_current` | Start pinned, AutoCommit on, empty model. At first root validation change only SyncCardFiles to false in storage. Expect board_not_opted_in, no writes, no publication or SHA. Normal temporary cleanup is allowed. |
| V-8 | `CardFileSyncAdmissionTests.C2143_Dry_run_keeps_projection` | Preview free, then preview under held A with one project toplevel timeout. Both return DryRun true, (2,1,0), dry_run and no commit SHA with no effects. With A still held let resolution succeed and require the busy conflict. Require the same with a divergent pin and A held, B free. On a clean opted-out board require NeedsInspection to remain true. |
| V-9 | `CardFileSyncAdmissionTests.C2143_Admission_exits_release` | Independently hold the project only, cancel during identity lookup, then cancel at first inspection. Require busy, propagated cancellation, propagated cancellation respectively. Also cover disabled (409 card_file_sync_disabled), missing board (404 not_found), pathless (no_repository_path, both false), missing directory and negative membership (not_a_git_repository, cleanup unknown and required), unsafe root (409 unsafe_card_file_path). No effects, both keys free after each exit. |

### Guards the regression

| ID | Method | Decisive observation and reachability on S1 |
|---|---|---|
| R-1 | `CardFileSyncAdmissionTests.C2143_Timeout_blocks_pin_and_files` | First pin pair must remain null and the effect log empty. The real timeout conversion returns null. The old project-only lease admits pinning, one deletion and two writes. Assert before the successful retry. |
| R-2 | `CardFileSyncAdmissionTests.C2143_Miss_cannot_admit_late_checkout` | First check no deletion or writes in the usable-HEAD arm. S1 loses the sentinel and publishes both files after the miss. Init alone can already fail with git_error during inspection and cannot establish the regression. |
| R-3 | `CardFileSyncAdmissionTests.C2143_Fault_blocks_sweep_cleanup` | First sweep log must be empty. S1 swallows the lookup exception and attempts temporary cleanup, deletion, unstage and removal commit. NeedsInspection must still be true on refusal. A later index probe could otherwise hide a false clean mark. |
| R-4 | `CardFileSyncAdmissionTests.C2143_Pinned_child_contends_on_parent` | Compare the complete outcome triple before checking effects. S1 returns success with two writes and one deletion for the divergent pin because A is free. Both ordinary controls conflict. |
| R-5 | `CardFileSyncAdmissionTests.C2143_Leases_span_reconciliation` | First inspection must deny a B probe. S1 holds the project and A, so B can be entered. Require every later phase and the final state as well. A successful commit alone says nothing about exclusion. |
| R-6 | `CardFileSyncAdmissionTests.C2143_Routing_change_refuses` | Capture both examples before asserting the pair of effect logs empty. S1 reads the edited row after validation and reconciles both. InMemoryRows copies scalars, so editing the stored row leaves the routing copy intact. |
| R-7 | `CardFileSyncAdmissionTests.C2143_Policy_is_current` | S1 passes. Assert zero writes first. The stored opt-out leaves the identity unchanged and the card otherwise publishable. Reusing the earlier policy would write both files. |
| R-8 | `CardFileSyncAdmissionTests.C2143_Dry_run_keeps_projection` | S1 passes. Check free-preview effects first. Seed NoteSkipReason(boardId, child, sentinel) before projection and repeat it afterwards expecting false. This detects clearing or changing the board-specific cache. Use NeedsInspection on the opted-out entry, since opted-in boards always need inspection. |
| R-9 | `CardFileSyncAdmissionTests.C2143_Admission_exits_release` | S1 passes. Check the project conflict with repository free. Cancel a linked token and throw from the selected callback only, probing with an uncancelled token afterwards. Require contention on both keys at inspection before cancellation. Keep unsafe validation throwing every time because the legacy best-effort helper swallows its first ordinary failure. |

### Guard inventory

The [proposed controls](#guard-inventory-and-positive-controls) are finalized here. These are the same thirteen guards. Identity, exclusion and lifetime protect all downstream effects, including opt-out cleanup.

| Guard | Plan decision and invariant | Control |
|---|---|---|
| G-1 | D-1.1 Project contention stops entry | PC-1 |
| G-2 | D-1.2 The pin takes precedence | PC-2 |
| G-3 | D-1.3 The returned Git root names the lock | PC-3 |
| G-4 | D-1.3 Missing identity closes this attempt | PC-4 |
| G-5 | D-1.3 An ordinary lookup fault cannot authorize cleanup | PC-5 |
| G-6 | D-1.3 Repository contention stops entry | PC-6 |
| G-7 | D-1.4 Effective configured paths must match | PC-7 |
| G-8 | D-1.4 Project IDs must match | PC-8 |
| G-9 | D-1.4 Publication uses current policy | PC-9 |
| G-10 | D-1.6 Both leases span reconciliation and status | PC-10 |
| G-11 | D-1.6 Unwind releases acquired leases | PC-11 |
| G-12 | D-1.5 and D-3 Preview is read-only | PC-12 |
| G-13 | D-3 Cancellation propagates | PC-13 |

### Positive controls

**Binding required after Code.** Each row is one recipe, variant **a**, classified `higher-tier-required` (`binding-missing`). The case is the matching V/R fixture above. Edit just the named production decision in the S2 partials, retaining every other check. For the three-way comparison, busy always means the exact conflict, success requires the expected effects and unavailable means the D-3 result. Capture the outcomes before checking their secondary details.

| ID | Compiling defect and discriminating case | Detecting filter | First decisive red, expected → mutant |
|---|---|---|---|
| PC-1 | Keep the nonblocking project acquisition but allow a null lease to continue. Only the project is held. | `/*/*/CardFileSyncAdmissionTests/C2143_Admission_exits_release` | Project busy → success. |
| PC-2 | Set the configured routing value to the project path alone, retaining the pin-first comparison on the authoritative row. A is free. | `/*/*/CardFileSyncAdmissionTests/C2143_Pinned_child_contends_on_parent` | Three busy → unavailable, busy, busy. |
| PC-3 | Pass the validated target directory to repository acquisition in place of the resolved root. Child keys are free. | `/*/*/CardFileSyncAdmissionTests/C2143_Pinned_child_contends_on_parent` | Three busy → success, success, busy. |
| PC-4 | Coalesce a null toplevel to the validated child before the missing-root branch. The held parent does not cover that key. | `/*/*/CardFileSyncAdmissionTests/C2143_Timeout_blocks_pin_and_files` | First stored pins (null, null) → (A/child, lease). The same defect permits the late-checkout deletion in R-2. |
| PC-5 | In the ordinary lookup catch assign the child as lock key and continue. Opt-out still permits removal. | `/*/*/CardFileSyncAdmissionTests/C2143_Fault_blocks_sweep_cleanup` | Empty first log → temporary cleanup, delete, unstage and removal commit. |
| PC-6 | Keep repository acquisition but allow its null lease to proceed for all resolved targets. B itself is held. | `/*/*/CardFileSyncAdmissionTests/C2143_Pinned_child_contends_on_parent` | Three busy → three successes. |
| PC-7 | Remove only the path inequality from the mismatch refusal. Project ID stays equal in the first case. | `/*/*/CardFileSyncAdmissionTests/C2143_Routing_change_refuses` | Effects present (false, false) → (true, false). |
| PC-8 | Remove only the project inequality. Both paths match in the second case. | `/*/*/CardFileSyncAdmissionTests/C2143_Routing_change_refuses` | Effects present (false, false) → (false, true). |
| PC-9 | Pass the routing copy to policy inspection after successful binding. That copy is opted in. | `/*/*/CardFileSyncAdmissionTests/C2143_Policy_is_current` | Written 0 → 2 after revocation. |
| PC-10 | Dispose the acquired repository lease immediately after admission. The gate lease tolerates later disposal. | `/*/*/CardFileSyncAdmissionTests/C2143_Leases_span_reconciliation` | B acquired by first inspection probe false → true. |
| PC-11 | Omit repository disposal on unwind by retaining acquisition and dropping its using scope. Cancel inside inspection. | `/*/*/CardFileSyncAdmissionTests/C2143_Admission_exits_release` | A reacquired after inspection cancellation true → false. |
| PC-12 | Pass false for dryRun into reconciliation after successful preview admission. Free unpinned target runs first. | `/*/*/CardFileSyncAdmissionTests/C2143_Dry_run_keeps_projection` | Empty first effect log → temporary cleanup, deletion and two writes. |
| PC-13 | Return the ordinary unavailable result from the lookup cancellation branch. Leave inspection cancellation intact. | `/*/*/CardFileSyncAdmissionTests/C2143_Admission_exits_release` | Lookup OperationCanceledException → returned git_error. |

Code runs V/R only. Review judges ordinary receipts and this design before land. At confirmed operation O and verified landed L, the [binder](../../mechanical-pc-contract.md) must resolve reviewed source, exact symbols, unique byte replacements, allowed files, hashes, assertion sites, commands, outputs and identities against L. No Low execution from prose. Separately commissioned SourceLanding Mutation runs **all 13** one at a time with the [checkpoint driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451), exact filter above, Min 1, no suffix. For each forced build and run require one named execution, zero skips. Baseline exit 0 passes, mutant exit 1 fails only the named assertion, restore exact bytes even on failure, rebuilt green exit 0 passes. Wrong red, missing callback, survival, stale output, failed build or roster drift earns no credit. Use fresh external phase evidence and restoration records. No snapshot commits or pushes.

### Out of scope

No changes to status, settings, repair, move ordering, Git process timeout handling, or cross-process ownership. The timeout is a result injection. A late usable model follows a miss and never changes an admitted directory. Repeating root probes, hashes or lease checks per effect against outside writers on owned paths is complexity under CARD-2590. Post-effect inspection observes reconciliation's own changes.

### Existing tests affected

Retain the [CARD-1782 inventory](#existing-tests-affected) and rc callers above. No existing edits or migration, public DTO/route, operation label, remote script function or statement-budget impacts. Only the new class is in ordinary scope.

**Windows only.** Native junctions in CardFilePrivacyPathTests.Reparse_alias_refuses_sync_and_content_mutations_before_pinning_or_touching_outside_bytes (root, cards, board) stay in Windows rc. The portable fault in V-9 checks refusal and release only. No Windows-specific CP or mutant.

### Checkpoint evidence

Keep the single [closed table and invocation](#checkpoints) above. Use one isolated, slot-gated build per committed input and the same exact class filter once per row, `--min-executed 9`. No argument expansion or other Unit shards. Inspect all nine distinct names in each fresh TRX. CP-1 must show precisely R-1 through R-6 red, 3 passes, 0 skips. CP-2 requires 9 passes, 0 failures, 0 skips. Import confirms manifest shape only. Retain provenance, logs, phase timings and the actual failure observations separately for each SHA.

The Windows import read both rows in 144 s including cold launcher and tool setup (59 s for the checkpoint tool). In the ignored YAML change `build.slotWaitMinutes` from 45 to 7, `timeouts.rowMinutes` from 15 to 27 and both `timeoutMinutes` from 30 to 5. The [scheduler](../../../tools/Antiphon.Checkpoints/Execution/RunScheduler.cs#L384) uses the larger allowance for the build. Keep the [single-row total override](#checkpoints) and its reason. The serialized `totalMinutes: 90` default is separate from the [selected execution budget](../../../tools/Antiphon.Checkpoints/CheckpointApp.cs#L727).

### Cost

- **Ordinary V/R floor (Code) 20 min** = 2 × 10 min for `/*/Antiphon.Tests.Application/CardFileSyncAdmissionTests/*`. Per row 470 s build + 90 s setup/discovery + 9 s tests + 16 s teardown + 15 s remainder = 600 s. The [352-pair proxy](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) gives 568.7 s median rounded up to 10 minutes for planning. Deadlines use twice measured p95, rounded up. Build 782.4 s → 27 min, driver 140.6 s → 5 min, paired 859.8 s → 29 min, combined wait 210 s → 7 min. Keep the explicit single-row override reason and 36 min hard wall above. Default derived total is max(30, 2 × 20 + 10) = 50 min for the manifest, 30 for each separate invocation.
- **Mutation floor 481 min** = 156 baseline + 156 red + 13 edit/restore + 156 green. For each exact filter in Positive controls allow 12 min per forced build with setup and driver, plus one minute per control. The [43 single-result pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost) give median 700.29 s and p95 936.44 s (run `20261219-204525-7f3c`, SHA `1d2ec58bb678212c5133e002a679a5af350db586`). Driver p95 239.76 s supports about 8 min separately. Twice the pair p95 is 31.2 min, a tail estimate for binding, never a combined cycle deadline. Apply R1 to any selection or run forecast or observed over 30 min. **Combined floor 501 min** across independent invocations, excluding admission, bootstrap, binding and reruns.
- **[R10 and R11](../../test-performance-standards.md#r11-stage-checklists), questions 1–6.** Every method and internal example has 0 setup + 0 product + 0 teardown child starts including launchers, 0 s on Linux and at 0.6 s/start on Windows. Assembly discovery and projection compilation are shared. SharedStoreWarmup has no default-store consumer. One board, one card and one stale working entry suffice. Add only the paths or second project needed to distinguish the named branch. Direct seed, in-process Git answers, empty directories and callback cancellation need no history, CLI contract, clock, polling or sleep.
- **Questions 7–12.** Reuse the admitted target through final status. Preserve the fresh policy read. Index state by relative path and compare sets once, avoiding per-item rescans. Independent fixtures can overlap without a process limiter. Keep successive attempts in one fixture serial. Two distinct build inputs require two builds. Both use native outputs so the second can reuse warm state. The single class covers all changed decisions and the common caller boundary. It saves 16 driver launches versus nine filters per SHA. Credit **0 minutes** of savings because marginal startup is unmeasured and changed PC inputs require rebuilds.
- No missing seam or blocking budget gap. All phase splits and Windows estimates remain provisional. Keep the [measurement plan](#performance-budget) under CARD-2143/1404, separating CP-1 reds and slot waits. Report store and Git decisions, setup, I/O, actual starts and unknown timings with each run. Recalibrate from up to 20 routine successes per platform/filter over 14 days.

**Handoff** — guards=13, mapped=13, missing=0, duplicate PC maps=0. Code owns CP-1 and CP-2. Post-land Mutation owns all 13 PCs.

## Round 1 repair verification (CARD-2143, 37cca80f)

The S1 and S2 results, costs and controls above remain historical. S3 adds [five integration cases](../../../tests/Antiphon.Tests/Application/CardFilePreCommitAdmissionTests.cs) in the existing CardFileBoardLookupTests partial. Run CP-3 against unchanged production. S4 changes only SweepRepositoryAsync in CardTaskFileService. Replay CP-1 and CP-2 green on the repair tip alongside CP-4 and the Final profile's named guards and impacted rows, sharing one build per project. Retain the same timeout pins. The CP-4 class includes the entire CP-3 selection. No manual or OS-specific change.

Use the shared scratch Git template, in-memory opted-out ownership, libgit2 seed and independent HEAD/index reads. Timeout one toplevel lookup in the real sweep. Both commit recipients must observe the conflict, keep HEAD at the original commit, leave the export and notes intact with their original staging, then commit just the notes on retry after cleanup. Verify the new commit's parent and actual bytes. The single unrelated success needs no retry.

| IDs | Exact method in CardFileBoardLookupTests | Distinguishing input and S3 observation |
|---|---|---|
| V-10 / R-10 | `C2143_Commit_only_refuses_staged_export` | No pathspec, staged notes and pinned export under the old board name. Export enters HEAD. |
| V-11 / R-11 | `C2143_Commit_all_refuses_staged_export` | Staged export and unstaged notes. Export enters HEAD. |
| V-12 / R-12 | `C2143_Commit_all_refuses_untracked_export` | Unpinned board, untracked export in its computed directory. Export enters HEAD. |
| V-13 / R-13 | `C2143_Unavailable_change_list_refuses_commit` | Also fail scoped status. Export enters HEAD. |
| V-14 / R-14 | `C2143_Unrelated_changes_can_commit_after_lookup_failure` | Only nested markdown and notes are changed. Both reach HEAD on the first attempt. Pass. |
| V-15 / R-15 | `C2143_Invalid_pin_cannot_supply_a_Git_pattern` | S3b, invalid stored slug containing a wildcard. On lookup failure the existing inspection never checks the slug. Require `unsafe_card_file_path` before forming a pathspec. S3b returns normally. |

CP-3 at S3 (`8c70e08d97`) ran five methods with four HEAD failures and one pass in 314.188 s. S3b adds only the pathspec prerequisite case and shares fixture setup. Run just CP-5 for this new red (one extra 10 min budget, no Git write). CP-4 includes both red selections. A later CP-3 replay expands to six.

Additional method-scoped controls for SourceLanding Mutation, each variant a, higher-tier-required until bound. Use the exact V/R method in `/*/*/CardFileBoardLookupTests/<method>` with the same baseline, red, restoration and green requirements above.

| Guard | Control | Compiling defect | Decisive assertion |
|---|---|---|---|
| G-14 | PC-14 | Ignore the refused result when collecting managed paths. | R-10 first HEAD contains the export. |
| G-15 | PC-15 | Select the current name instead of the pinned directory. | R-11 first HEAD contains the export. |
| G-16 | PC-16 | Skip unpinned boards when collecting paths. | R-12 first HEAD contains the export. |
| G-17 | PC-17 | Treat a null change list as clean. | R-13 first HEAD contains the export. |
| G-18 | PC-18 | Refuse even an empty change list. | R-14 receives a conflict. |
| G-19 | PC-19 | Omit the slug check in the pre-commit path. | R-15 observes no conflict. |

Provisional repair budget under CARD-2143/1404 uses the same paired proxy. Allow 10 minutes per main build with its first driver, plus 2 minutes per additional shared driver and a separate invariants build. Six more independent PC cycles add 222 minutes at the original rate. The template costs three Git calls once. In-process seed and assertions avoid replaying export history. Allow up to 22 Git calls per staged retry case including the real cleanup and commit, 13 for working-only retry, 6 for the unrelated case and one membership question for the malformed pin, about 0.6 s per call on the Windows proxy. Only production CLI recipients and cleanup need real Git in this integration class. Its existing Git limiter, per-case repository, event-free fault injection and unchanged product deadlines apply. Keep the same timing collection window and record actuals in the repair report. All 19 controls remain pending.
