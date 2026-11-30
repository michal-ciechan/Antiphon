# Continuous master to rc impact flow: what exists, real size, cadence, gaps

Date 2026-11-30. Investigate task `8a647af3`. Read-only apart from this note. Code inspected at `origin/master`
`14f6931eb47b828e6b8f81d5f9af2283c12ef1bd`. Run evidence is `/work/evidence/run-419ed669-tail/summary.json` on server2, a copy of the
desktop summary of run `419ed669`, plus tasks `9f1dcf47`, `0ced5b3e` and `14a6ef67` from `GET /api/agent-tasks/{id}`. No run, cut, tag or build was made.

**Verdict.** All the pieces of "run only what changed" exist, and none of them is usable for a cut this week.
1. The strict Incremental executor (CARD-1836) is wired through the tests hop, but its CLI entry is closed and nothing in production writes its admission files.
2. Even if it were opened, its owner map makes every chunk dirty for almost any window.
3. The pre-land selector `impacted-classes` deliberately under-selects hub files.
4. The uncapped release mode answers `Full`.

Failed-first ordering is implemented for Full runs. The cheapest real lever this week is therefore Full plus a failed-first seed, followed by manual, evidence-only impact runs. Measured impact size is near Full for the current gap and about 1.4 to 9 h of the 13.6 h serial Full for a 10-commit window.

## A. What exists today

| Piece | Status | Evidence |
|---|---|---|
| `Full` (default) | Implemented, the only credited mode | `scripts/release-cut.ps1:43` and `scripts/nightly-run.ps1:110` have `ValidateSet('Full','Shadow','ChangeAware')`. `NightlyTestsOptions.cs:32` |
| `Shadow` | Proposal only. Effective mode stays Full | `ReleaseSelectionAttempt.cs:140-158` writes `effectiveMode`/`coverageScope` = `Full`. It adds `projectProposal` when the mode is not Full (`:143-144`) |
| `ChangeAware` | Same as Shadow, plus the reason `change-aware-unqualified` | `ReleaseSelectionAttempt.cs:146` |
| `Incremental` (CARD-1836 S6) | Library and tests hop wired. Entry closed | Admission is `RcIncrementalCut.cs:98-160`: `approval.json` (two shadow run ids, replay verdict, selector and trust hashes), a `last-full-sweep.json` younger than 7 days, and `comparison.json` (sealed inventory plus owed obligations). Executor: `NightlyTests.cs:188` and `NightlyDispatch.cs:262-300` (`RunIncremental`). The CLI refuses the mode: `ReleaseCut.cs:145-149` accepts only the three modes above, pinned by `ReleaseCutTests.cs:457-461` (`s6-default-full`). Only tests write those three files (grep over `scripts/`, `tools/`). Even when admitted, the run is qualification-only and never publishes (`RcIncrementalCut.cs:1-9`) |
| Carry unit and owner map | Chunk content digest. Wide roots | `scripts/lib/rc-input-owners.json` gives consumers `"*"` to `docs/**`, `**/*.md`, `scripts/**`, `client/**`, `tests/Shared/**`, `tests/derived-impact-index.json` and other roots. **99 of the 149 first-parent master commits** in `5c0883bf..14f6931e` touch one of them, so a multi-commit window carries about nothing. `rc-trusted-projects.json` has `entries: []` |
| Failed-first | **Implemented for Full** | `nightly-run.ps1:123-125` (`-PriorFailuresPath/-PriorFailuresDigest/-AcceptCrossCandidateSeed`). `NightlyDispatch.cs:167-176` (`PriorFailureHistory.Resolve`, priority members first). Seeds come from `export-nightly-prior-failures`, `export-nightly-stopped-run-seed` and `merge-nightly-seeds` (`NightlySeedCommands.cs:8-30`) |
| Impact-tier queue | Library only | `RcImpactQueue.cs:1-8`. Its only caller is `RcDirtyOrderCSharpTests` |
| `impacted-classes --range` | Pre-land selector. Capped | `ImpactedClasses.cs:905-925`: a capped path "keeps its most specific classes and owes the rest". Owed classes are **not** in `classes` |
| `impacted-classes --release-evidence` | Falls back to Full | Run today against `5c0883bf`..`d132000c`: `classes: []`, `complete: false`, `incompleteReasons: ["release-graph-unavailable"]`, `fallback: "Full"` |
| Suite subset | Suite granularity only | `nightly-run -Suites` (`NightlyRunOptions.cs:111`). There is no class filter on a qualification |
| Post-land early warning | Linux shards. No Windows, no credit | `docs/testing-and-build.md:2264`. Cap O-5 of 8 fast lands per run (`docs/orchestration-loop.md:708`) |
| Tag backing | Exact Full only | `docs/release-gates.md:692-693`. The chain form is compiled off |
| Supervisor and observer | Launch and observe only. Not involved in selection | `.claude/skills/antiphon-rc-qualification/SKILL.md:250-296` |

## B. Run `419ed669` as the baseline

`5c0883bf` (rc/2026-12-07), 2026-11-27 00:23Z to 14:07Z. 49,452 s, 1,325 chunks, 1,317 pass and 8 FAIL, `harnessHang=completed-but-hung`.
The chunk wall times sum to 13.57 h, the run took 13.74 h, and `nativeActiveMax=1`: the run is serial. The prerequisite build took 524.6 s.

| Suite and chunk kind | Chunks | Wall h | | Suite and chunk kind | Chunks | Wall h |
|---|---|---|---|---|---|---|
| antiphon all-group | 148 | 5.99 | | session-runner group | 7 | 0.33 |
| antiphon all-profile | 841 | 3.25 | | antiphon split | 19 | 0.29 |
| e2e all-split | 64 | 2.84 | | e2e group | 13 | 0.20 |
| session-runner profile | 125 | 0.40 | | the other 10 suites | 108 | 0.27 |

**Gap to master.** `5c0883bf..14f6931e` has 959 commits, 149 of them first-parent, and 2,110 files: `tests/Antiphon.Tests` 628, `server/Migrations` 440 (migration squash), `docs/superpowers` 303, `server/Application` 183, `scripts/lib` 76, `client/src` 53, `server/Infrastructure` 49, `tests/Antiphon.SessionRunner.Tests` 40. A new required suite also arrives: `checkpoints` (CARD-1729, `tests/test-execution-policy.json:6`).

**Impact (the selector as it is).**
- `impacted-classes --range 5c0883bf..origin/master --json` selects **1,438 classes** in 11 projects, against about 2,748 classes carrying `[Test]`. Antiphon.Tests is 1,129 of 2,279, SessionRunner 115 of 214, E2E 30 of 38, Agents.Pty 24 of 127 and PtyHost 8 of 25.
- I mapped each chunk to classes by its recorded slowest tests (method names to declaring classes at master). **740 of 1,325 chunks** are dirty (723 matched plus 17 unmapped), **9.7 to 10.1 h of 13.6 h**.
- Group chunks are 140 of 148 dirty. Membership is a lower bound, because only up to 20 names are recorded per chunk.
- 53 more hub paths are *owed* and not counted: `AppDbContext.cs` and `ReviewEngineModel.cs` 590 each, `LandReceiptScanHarness.cs` 573, `TestDbFixture.cs` 500, `SessionRunnerContracts.cs` 423, `AgentTask.cs` 393, `DelegationSettings.cs` 338, `AGENTS.md` 209, `AgentTaskService.cs` 185, `docs/orchestration-loop.md` 174.

These are the ten largest impacted areas. For this gap the true run is effectively Full.

**Cadence sensitivity.** Windows of the most recent first-parent commits, same method, owed paths excluded:

| Window (first-parent offset, size) | 0, 5 | 0, 10 | 0, 20 | 30, 10 | 60, 10 | 90, 10 | 120, 10 |
|---|---|---|---|---|---|---|---|
| Classes / dirty chunks | 88 / 128 | 374 / 246 | 684 / 391 | 833 / 426 | 933 / 632 | 362 / 449 | 141 / 260 |
| Dirty wall h (of 13.6) | 1.4 | 4.4 | 5.9 | 7.1 | 9.0 | 5.1 | 2.1 |
| Largest owed path | AGENTS.md 209 | AppDbContext 590 | AppDbContext 590 | AppDbContext 590 | TestDbFixture 500 | LandingGit 49 | orchestration-loop 174 |

Master landed 149 first-parent commits in 3.4 days, about 44 a day or 1.8 an hour. Most windows touch `AppDbContext.cs`, through any migration or entity change.

**The eight failures and master (verified by ancestry).**

| Chunk | Cause | On master? |
|---|---|---|
| antiphon group-136 | Selector roster literal | Yes: `3f39c9b390`, `b8ad6b52e6` |
| antiphon group-138 | P2 admission matrix 30 s timeouts | Yes: `2b84ab3e4d` |
| antiphon profile-2353 | C849 WSL descendants, completed-but-hung | Yes: `1a2f2f2b76`, `30db50d31a`, `b71b580b19` |
| session-runner group-1, pty-host group-1 | Git budget row, Herdr clock | Yes: `ff7167d10a`, `27fe219e05`, `1d9e5813e6` |
| antiphon group-112 | Orchestrator brief says "repaired on master" | Not verified here |
| antiphon group-98 | `AdditiveMigrationRuleWitnessTests` | **No.** `d079390c73` exists only on `origin/feat/card-task-0ced5b3e` |
| antiphon group-73 | Grok spinner AlwaysOn fixture | **No.** `6bc92ec048` exists only on `origin/feat/card-task-14a6ef67` |

## C. The loop

1. **Land fast on master.** Short checks only, as today.
2. **Cut.**
   - Trigger: `native-run.lock` is free **and** at least 12 first-parent commits **or** at least 8 h since the last cut, whichever comes first.
   - At 1.8 commits an hour a run of about 5 to 7 h settles to roughly 3 cuts a day.
   - Never cut while a qualification owns the lock (`docs/release-gates.md:102-113`: one native owner, never stolen). There is one Windows host.
3. **Run.** Execute the previously failed chunks first (exists), then the impacted classes **including owed classes**, then the unmapped and new-suite classes.
   - Expected: 1.5 to 7 h at 10 to 20 commits, plus about 9 min of build.
   - A window that touches `AppDbContext`, `TestDbFixture` or another hub runs the whole DB-fixture universe, about 8 to 10 h.
   - Once a week, a **Full** with a failed-first seed (13.7 h). It flushes cap and unmapped misses. It also keeps tag backing, which needs an exact Full, and the CARD-1836 7-day sweep current.
4. **Fail.** One Debug per failing chunk family, dispatched at once, **branched from master** (no `--start-ref`). Each lands by the fast path and rides the next cut. The `--start-ref <rc tip>` rule (`SKILL.md:106-110`) exists only because fixes used to land on the rc line. In this flow it applies only to a hot fix that must activate before the next cut.
5. **Activate.**
   - AppHost and server2 move to the rc tip only after its impact run has no product failure (test-only reds may carry). At most 2 activations a day, outside heavy dispatch.
   - Verify `/api/version` after every activation. Tags, publish and promote stay human-only and keep needing an exact Full.
   - **Database.** Production runs `5c0883bf`, which does not contain `197eba7d5` (`git merge-base` checked). The first activation of a post-squash rc therefore needs the one-time bridge in `docs/database-migrations.md:38-45`: a build at or after `197eba7d5` and before the squash `cb228e2357`, for example first-parent `ca87df5923`. The operator reports that the rehearsal passed.
   - Later cuts add only additive migrations. Group-98's witness guards that, and it is still unlanded.

## D. Gaps, ranked

| # | Slice | Size | Files | Depends | First red witness | Draft card |
|---|---|---|---|---|---|---|
| 1 | Land the group-98 and group-73 fixes | S (Merge) | branches `feat/card-task-0ced5b3e`, `feat/card-task-14a6ef67` | none | existing witnesses | **Land rc 419ed669 group-98/73 fixes.** Two reviewed fix branches never reached master. Merge them so the next cut can go green. |
| 2 | Release-mode selection including owed classes | M | `ImpactedClasses.cs`, `ImpactedClassesInputs.cs`, `tests/derived-impact-index.json` writer (uncapped owed list) | none | `--range` touching `AppDbContext.cs` in release mode must list all 590 owed classes (red today: only the first 25) | **impacted-classes --release-uncapped.** Emit every owed class of capped paths for qualification use. The pre-land cap stays unchanged. |
| 3 | `-SelectionMode Impact` qualification (class filter, no carry credit) | M | `NightlyTestsOptions.cs:32`, `ReleaseCut.cs:145-149`, `nightly-run.ps1:110`, `release-cut.ps1:43`, `LaunchPlanner.cs`, `NightlyDispatch.cs` | 2 | `ReleaseCutOptions.Parse(--selection-mode Impact)` succeeds, and the launch plan holds only the selected classes, split under the Windows 32,767-char command line (the Antiphon.Tests filter is 37,974 chars today) | **Impact-only rc qualification.** Run the selected classes plus prior failures, with `coverageScope=Impact` and `gateCredit=false`. Full stays the default. |
| 4 | Cut trigger and next-cut planner | S | new `RcCutPlanner` command (read-only plan: lock state, window, selection, seed) | 2 | refuses while `native-run.lock` has a live owner | **rc-cut-plan command.** Print whether to cut now and the exact launch record for an impact or Full run. |
| 5 | Automatic failure routing | S | `SKILL.md` steps 4 and 8, `docs/orchestration-loop.md` rc repair loop | none | doc-contract test on the start-ref rule | **Route rc failures to master Debug.** One Debug per failing chunk from master. Start-ref only for a hot-fix port. |
| 6 | Weekly Full plus a `last-full-sweep.json` writer | S | `NightlyRun.cs` (on complete-green Full), schedule | none | a Full completion writes the sweep record | **Weekly Full sweep record.** Record completed Fulls so the 7-day anchor exists. |
| 7 | Owner map: route `docs/**` and `*.md` to their real readers | M | `scripts/lib/rc-input-owners.json`, `RcInputInventory.cs` | decision | a docs-only window carries more than 0 chunks | **Narrow the CARD-1836 owner map.** Needed only if strict carry is wanted. Today every docs edit dirties the whole roster. |
| 8 | Parallel native lanes | L | `NightlyDispatch.cs`, process-spawn limits | decision | `nativeActiveMax=2` with no new reds | **Two native qualification lanes.** A serial run sums chunk walls exactly. Halving the wall beats selection on hub windows. |

**Runbook: an impact-shaped rc this week with what exists**
1. Merge gap 1 (the group-98 and group-73 branches) onto master. Record master tip `C`.
2. Have the authority that cuts rc refs (not this task) create `rc/<date>` at `C`, then run `scripts\antiphon.cmd release-candidate --ref rc/<date>` (`docs/release-gates.md:546`).
3. On the desktop, confirm that no live owner holds `C:\Antiphon\verification\native-run.lock`.
4. `scripts\antiphon.cmd export-nightly-prior-failures --run-directory C:\Antiphon\releases\candidates\rc-2026-12-07-5c0883bf203d\logs\2026-11-27-0023-419ed669 --output-path <task-dir>\seed.json`, and note `HISTORY SHA256`.
5. Launch through the supervisor set (`SKILL.md:244-296`) with `nightlyArguments` = `-Profile rc -Trigger rc -SelectionMode Full -RunId <new> -ReleaseRoot C:\Antiphon\releases -PriorFailuresPath <seed> -PriorFailuresDigest <sha> -AcceptCrossCandidateSeed -SeedSourceCandidateId rc-2026-12-07-5c0883bf203d`. The 8 old failures run first, so read their verdict within the first hour.
6. For each later cut while no qualification is live, run `scripts\antiphon.cmd impacted-classes --range <last-cut>..<new-cut> --json`. If `owed` names `AppDbContext.cs` or `TestDbFixture.cs`, run the whole `antiphon` suite (`nightly-run -Suites antiphon,...`). Otherwise run each project's filter, split into at most 150 classes per row, through `scripts\antiphon.cmd build-slot --label rc-impact -- dotnet run --project tests\<P> -c Release -- --treenode-filter "<row>" --report-trx`. These runs are evidence only: no journal, no credit, and no expected-skip custody. A red goes to a Debug and a green is not credit.
7. Activate hosts from the rc tip per C.5. Tag only after an exact Full.

## E. Risks of impact-only runs and the cheapest guard

| Miss | Guard |
|---|---|
| Capped hub fan-out (`AppDbContext` 590 and others) | Gap 2. Until then, any owed hub runs its whole suite |
| `Antiphon.sln` allowlisted (`skippedByCap`), new project or suite (`checkpoints`) | A new or changed `.csproj`, `.sln` or policy JSON runs that suite whole |
| E2E and browser (2.84 h; 30 of 38 classes impacted through shared fixtures) | Run E2E whole when `tests/Antiphon.E2E/**`, `client/**` or `server/Api/**` changes, and always in the weekly Full |
| Generated files (`derived-impact-index.json`, land-graph records) | Already Merge-guarded. Never a reason to skip; treat as a no-op for selection |
| Migrations | Always run `Antiphon.Migrations.Tests` plus `AdditiveMigrationRuleWitnessTests` (gap 1) |
| Windows-only suites and native boundaries (WSL, junctions, conpty) | `windowsFilters` from the selector run every cut. Unmapped chunks (17) run every cut |
| Load flakes (30 s timeouts, completion grace) | Failed-first rerun of the same chunk once in the next cut. Repeats go to Debug. Never widen timeouts |
| Selector false negatives over time | Weekly Full, plus a why-missed note when Full finds a red that an impact run skipped |

**Not done, noted.** No class-level Windows timing exists for an exact estimate, because the desktop TRX and timing roots were unreachable. A per-class cost refresh from run `419ed669` would tighten section B.

**Remaining uncertainties.**
- Group membership is a lower bound.
- Group-112's fix was not traced.
- Whether production already ran the `197eba7d5` bridge is the operator's statement, not verified here.
