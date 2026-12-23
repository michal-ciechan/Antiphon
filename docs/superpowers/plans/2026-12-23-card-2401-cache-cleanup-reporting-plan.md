# CARD-2401 — Report desktop cleanup and expire abandoned land builds

Keep the three existing owners. Report logical checkout bytes on desktop release, surface removal siblings as held inventory and expire unreferenced `building` generations during normal cache preparation. TestDesign follows separately and should add its verification design around the single checkpoint manifest below.

## Ground truth

Based on [Investigate d4c77979](../../investigations/2026-12-23-card-2401-desktop-worktrees-for-finished-tasks-and-land-verify-generations.md) at `f3ca2bf809f52dd34292f83063528858d2bb3d07`, the three board cards and the sources below. The proposed implementation and test paths have no intervening master changes through `29d5afd4cded88d830438c16666adbc2b19ea742`.

| Card assumption | Observed behavior and consequence |
|---|---|
| All 206 tasks show cleanup pending. The 153 remote tasks should release 38.4 GB. | `DelegateCli.cs` shows landing cleanup. The [December 10 census](../../investigations/2026-12-10-desktop-disk-census.md) has **144 young, nine live and zero old** among those 153. A December 21 desktop run removed four and deferred 100. There is no verified reclaim forecast. |
| Add a post-sync remover using the owning repo and a literal `Synchronized` gate. | [DesktopLegacyReleasePolicyService](../../../server/Application/Services/DesktopLegacyReleasePolicyService.cs) already handles desktop checkouts for local and remote tasks. [SyncDebtRetentionPolicy](../../../server/Application/Core/SyncDebtRetentionPolicy.cs) governs unpaid debt. CARD-0824/2672 use the task repository, publication proof, SYSTEM filing, lease and guarded unregister. [CARD-2672](2026-12-22-card-2672-desktop-legacy-release-plan.md) landed including the late-deliverable repair. Normal/pressure caps are 50/100 with shipped settings. The run logs counts and timings without bytes. |
| An absent directory or completed retirement tells us what was freed. | [GuardedWorktreeRemoval](../../../server/Infrastructure/Git/GuardedWorktreeRemoval.cs) can leave a sibling after unregister. Its final `CustodyOf` already reads no-follow file lengths. [TryRetireCoreAsync](../../../server/Application/Services/TaskWorktreeRetirementService.cs) can return `WorktreeRemoval.Clean` from a durable command without deleting anything on this pass. |
| Seven October folders can be retried. | Six of ten match the historical Windows path-length failure. Four later causes are unresolved. CARD-1714 now refuses long paths before moving. Old four-field receipts lack the identity and manifests required by CARD-1717. [ScanResidueCandidatesAsync](../../../server/Infrastructure/Git/WorktreeManager.cs) skips dot siblings. Settled missing paths, exhausted attempts and absent owners can all evade task-based discovery. |
| The verifier never collects anything. | [LandVerificationArtifacts](../../../server/Application/Services/LandVerificationArtifacts.cs) already protects all target pointers and keeps the newest two owned, unreferenced `building` or `quarantined` generations per toolchain under CARD-1994. The 3,631 MB old build and one quarantine both fit. [LandingVerifier](../../../server/Application/Services/LandingVerifier.cs) preserves warm reuse on exits 0 and 1. The cause of the old unfinished mark is unproven. |

## Decisions

### D-1. Count payload only on confirmed retirement

Leave eligibility and execution with CARD-0824/2672. Keep the 48-hour terminal minimum, live-owner, dependent, pending-land, workspace, slot and sync-debt holds, task revision, handoff and missing-report checks, destination and exact rescue proof, protected contents, retention copies and salvage. Keep lease deferral, switch reads, pacing and mirror ownership intact. A separate settlement hook or raw `git worktree remove` could act on a reused path and bypass the recorded registration and sibling.

Reuse the existing approved-entry branch of `CustodyOf`. Return a local file-length sum alongside its refusal reason. Discard the pre-unregister result for accounting. Take the final sum immediately before `DeleteApproved` on **both** fresh and resumed paths. Use the existing `TryStamp` result for each present approved regular file, including disposable outputs and the source of copied evidence. Exclude directories, links, absent entries, the administrative `.git` entry, retired admin files, retained copies and remote mirrors. Introduce no listing, hash, Git call or receipt field. A sharing retry inside `DeleteSettled` uses that one sum. A later command measures only the surviving approved names.

Carry nullable, internal, non-positional `RemovedPayloadBytes` on [WorktreeRemoval](../../../server/Application/Dtos/WorktreeRemoval.cs). Populate it only after the existing successful delete and absence checks. No value on a refused directory pass, incomplete walk or absence-only recovery. Preserve the value through `CompleteBranchAsync`'s existing record copies. The retirement service already returns the actual removal result. Leave the shared `Clean` value unmeasured. Use 64-bit byte counts. An empty measured payload is zero.

Pass the value through private `ActOutcome` only for a clean removal after its candidate save. Extend the existing structured summary per `RunId` with `MeasuredRetirements` and `RemovedPayloadBytes`. Sum measured successes, keep `Retired` and all CARD-2672 fields intact. The difference in counts is unmeasured completions. Preview, dry, held, refused, deferred and partial work contribute zero. For attribution emit one structured detail per measured retirement with `ReleaseRunId`, `TaskId`, `RunnerId` and bytes. This lets operators isolate desktop copies of remote tasks. Reserve the existing `RunId` key for the single summary as required by `DesktopDisk.AssertLog`.

These are gross logical bytes of files removed from the checkout. Hard links, sparse allocation, retained evidence and unrelated volume activity make free-space deltas unreliable. Keep the current durable run counts and operator preview response. A database migration for a crash-proof ledger would require carrying measurements across command recovery and changing the read contract. The requested report fits the existing tick log.

### D-2. Report the sibling independently of the task

Use the existing immediate-directory loop in `WorktreeManager.ScanResidueCandidatesAsync`, before its ordinary leaf filter. Recognize the complete `.card-task-<8 lower hex>.removing-<16 lower hex>` name. Reconstruct the original sibling path from the leaf and compare against [WorktreeSetAside.SetAsidePath](../../../server/Infrastructure/Git/WorktreeSetAside.cs) once, using its platform path rules. Both task branch conventions use this directory form. Keep the naming logic in `WorktreeSetAside`. Require a real directory by no-follow metadata. Skip links, wrong keys, lookalikes and disappeared entries. Warn and continue on a candidate metadata I/O failure. Never descend, parse a sibling’s `.git`, open a receipt, resolve a short ID to an owner or invoke Git for this observation.

Mark the scan entry with an internal non-positional `IsSetAside` in [WorktreeResidueDtos.cs](../../../server/Application/Dtos/WorktreeResidueDtos.cs). Use the existing normalized path map, one observation per actual sibling, distinct from any recreated original or dangling branch. Represent unknown branch as empty at the non-null scan boundary. Keep this observation out of ordinary branch inference and matching.

In [WorktreeResidueSweepService](../../../server/Application/Services/WorktreeResidueSweepService.cs) consume that flag before the ordinary match in **both** paths.

* In `PersistRunAsync`, use the existing Inventory row writer for a held `set_aside_present` row with the sibling path (use only its exact leaf and a warning if the full path exceeds the existing 1,000-character column) and no branch, task, command or landing identity. Increment candidates, held and written rows once. No action, acceptance, task cursor or retry. Keep inventory visible on daily reads and preview, including when execution is off. These are filesystem observations in the existing root-wide inventory. An operator can page by run ID and compare paths across runs.
* In the legacy `RunAsync` path without retirement, append an Unknown, Keep row with the same reason before task matching and Git inspection. Exercise it with Execute on. A successful release or publication retry must still come exclusively from its original authority, never this row.

Report every sighting. An old directory timestamp can predate the rename. Repeated presence identifies stranded siblings without inventing an age or a cause. The scan may precede an authorized removal in that run. Preserve original retry, exhaustion, unsealed/mismatched receipt, evidence and registration rules. Do not enable the daily executor, re-seal an old receipt, hand-delete a tree or start a second job.

### D-3. Age out abandoned builds within the existing prune

Use a fixed **48 hours inclusive** since the `state` file's UTC last write. This matches the project's conservative housekeeping window and uses the existing sort timestamp. Sample UTC once per prune from an internal `TimeProvider` defaulting to `TimeProvider.System`, alongside the existing SDK test seam. No new setting, timer or cross-toolchain sweep.

1. Keep the land execution lock, active exclusion and complete pointer inventory ahead of candidate deletion. Protect `current`, `current-rc` and every `current-*` target, including a different lane still marked `building`. Compare referenced GUIDs case-insensitively so case variants cannot lose pointer protection. Use the existing small, regular, unlinked pointer read. If a pointer cannot be read or is not a valid N-format generation ID, skip pruning with a diagnostic. The selected lane's existing preparation and cold fallback rules stand.
2. Retain the existing direct child, GUID, link, owner and state checks. Carry the state already read into the candidate tuple. Ready, unknown, foreign, linked, unmarked and out-of-root entries stay outside the candidate list. Read marks before any reuse scan. Never scan a generation's payload to decide age.
3. In existing descending state-time and ordinal path order, delete an eligible `building` entry at or before the cutoff even within the first two. Only **survivors** consume the two retention positions. Apply the existing count bound to the remaining mixed set, including young builds. Quarantines have no age deadline. This keeps two useful older quarantines when a stale build expires and preserves normal count pressure on recent builds.
4. Use the same exact-path deletion and best-effort error handling for either reason. Keep the `land_artifacts pruned ` prefix and distinguish `reason=stale_building` from `reason=count` on success. A failed prune remains diagnostic. Keep interrupted-current quarantine, pointer replacement, ready reuse after compiler exit 1, disabled reuse and cold outputs unchanged.

An independent sweeper would lack the execution lock and pointer snapshot. Changing the cap alone would still retain a lone abandoned build. A blanket age rule would discard the crash diagnostics CARD-1994 keeps.

## Activation and acceptance

This document needs no activation. Master publication alone changes no running server. After reviewed Code lands, activate the qualified release containing the landed SHA through the [normal server procedure](../../orchestration-loop.md). Verify the active checkout, authenticated service and `GET /api/version` SHA and `land-v2`. **Server restart required. No migration, runner rollout, job change or switch flip.**

Observe a normal desktop run by ID and compare measured count, bytes, attributed tasks and durable removed rows. Use [residue preview and run paging](../../ops-http.md) to identify surviving siblings and compare later observations. On the next appropriate land for that toolchain check diagnostics and unchanged lane pointers for other targets. Record missing opportunities as unobserved. Do not force a live cleanup, manufacture a stuck build or delete operator evidence. Roll back via the normal server release path. A rollback cannot restore pruned cache data, which can be rebuilt.

## Known issues

* The byte total is conservative. A partial walk, branch failure, lost tick or busy finalization after actual deletion can leave bytes unreported. Replays cannot reconstruct them. Report measured and completed counts together. No historical backfill.
* Presence grants no custody. A fresh inventory on the owning host is needed to establish which historical paths remain. Some may require separate operator recovery. No work here on CARD-0669 refs/temp output, operator rc or rollout evidence, unrelated caches or runner retention.
* Expiry happens on the next reuse-enabled prepare of the same toolchain. Inactive roots can remain indefinitely. A malformed pointer can defer pruning until repaired. No immediate space guarantee.
* Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29), outside replacement of an admitted owned path or marker is unsupported and can invalidate accounting or cause loss. Keep the existing custody checks. Adding repeated scans, hashes, spawns or pointer reads per delete would add complexity without covering a supported writer.

## Slices

The following commits belong to Code after TestDesign. Push each one. Keep the two ordinary checkpoint runs on separate committed revisions.

| Slice | Files and work | Evidence |
|---|---|---|
| S1 | Strengthen/add the tests below. Include only the inert internal nullable result declaration in `server/Application/Dtos/WorktreeRemoval.cs` and unused clock seam in `server/Application/Services/LandVerificationArtifacts.cs` so typed red tests compile. Leave all behavior unchanged. | CP-1, seven assertion failures and three passing controls. |
| S2 | D-1 in `server/Infrastructure/Git/GuardedWorktreeRemoval.cs` and `server/Application/Services/DesktopLegacyReleasePolicyService.cs`. Leave command recording, DTO serialization, gate and delete implementation unchanged. | V-1–V-3, R-1 |
| S3 | D-2 in `server/Infrastructure/Git/WorktreeSetAside.cs`, `server/Infrastructure/Git/WorktreeManager.cs`, `server/Application/Dtos/WorktreeResidueDtos.cs` and `server/Application/Services/WorktreeResidueSweepService.cs`. | V-4, R-1–R-2 |
| S4 | D-3 in `server/Application/Services/LandVerificationArtifacts.cs`. Document summary fields, residue interpretation and cache policy in `docs/orchestration-loop.md` and operator paging in `docs/ops-http.md`. | V-5–V-6, R-3. CP-2 closes S2–S4 together. |

The two internal values travel over existing Core results. Without them the policy would have to measure a missing tree and the sweep would have to rediscover sibling identity. No new service, port, public wire member or project. Preserve the [architecture boundaries](../../architecture-principles.md) and existing Core friend access.

## Existing tests affected

The direct roster is nine methods in four files under `tests/Antiphon.Tests/`. Each prefix was checked against the project at the assigned base. The four class prefixes and six existing method prefixes each have one match. Reserve `C2401_*` for the three new methods only. TestDesign should pin case names and confirm the same totals before Code.

| ID | Test file and method | Required observation |
|---|---|---|
| V-1 | `Application/C0824DesktopLegacyReleasePolicyTests.cs` · strengthen `Ignored_content_goes_through_the_evidence_step` (two arguments) | Use `DesktopDisk.Configure` and its recording logger. Assert field presence before indexing in both log tests. Seed a listed runner's desktop control with a mirror. Independently sum the tiny fixture's payload before acting. Require the one or two correct measured removals, per-task attribution and exact run sum, no protected bytes or mirror deletion. Preserve all evidence-copy and protected-refusal assertions. |
| V-2 | Same file · strengthen `C2672_LeaseDeferral` | Deferred, actual and replay ticks have distinct run IDs. The ordinary successful removal measures once. A durable busy command finalized on replay still retires, with zero measured count and bytes on the busy and replay ticks. Check a dry preview also reports zeros. Read each logger before the existing service restart replaces it. |
| V-3 | `Infrastructure/LandingRemovalPolicyControlTests.cs` · strengthen `C1717_B5_PartialUnlinkOfApprovedFileResumes` | Keep the existing interruption and missing approved file. Also inject a failed delete after custody via `RemovalFixture.FailDelete`, then heal it. Both interrupted passes have null bytes. Only the surviving approved file contributes on success. |
| V-4 | `Application/WorktreeResidueSweepTests.cs` · add `C2401_SetAsideInventory` | Real managed temp root, original absent and one reused, missing and legacy receipts, unrelated dot folder, wrong key and link to a sentinel. Use the real manager scan, durable preview and executing sweep with no authorized releases. Compare rows and counters in fresh scope, including repeat visibility, with zero accepted actions. Exercise legacy execution with those scan entries and recording manager. No inspection or removal of siblings, no sibling cursor, file or receipt changes. |
| V-5 | `Application/LandWarmArtifactsTests.cs` · add `C2401_BuildingExpiry` | Use `Prepare` with fixed UTC and whole-second state times. Test equality, one second younger, old, future, ready and old quarantine. Separate tiny roots for the lone stale build, two surviving older quarantines and count pressure. Assert exact remaining IDs, reasons and warm reuse. |
| V-6 | Same file · add `C2401_PointerProtection` | Master, rc and hashed target. While one lane prepares, preserve other stale building pointers, including a case variant. A malformed or oversized other pointer skips even count pruning with three otherwise eligible entries. With valid pointers prune the unreferenced stale control only. Verify sentinel content, pointer values, diagnostics and no cold fallback. |
| R-1 | `Infrastructure/LandingRemovalPolicyControlTests.cs` · `C1717_D4_UnsealedReceiptIsNotDeleted` | Legacy record still refuses and preserves payload. |
| R-2 | `Application/WorktreeResidueSweepTests.cs` · `C1213_ResidueBothFormsKeepsDirectory` | Both delegate branch forms retain their original paths. |
| R-3 | `Application/LandWarmArtifactsTests.cs` · `C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape` | Existing count, foreign owner, non-generation, active and linked-root sentinels remain decisive. |

For V-4 use no live job. `DesktopLegacyWorld` provides a scoped retirement service and empty task set. Supply a real `WorktreeManager` with an isolated worktree root, no live repo metadata and a four-field `WorktreeSetAside.Record` fixture under a private common directory. Copy a discovered entry with a synthetic long path and pass it through the recording manager and `InMemoryWorktreeResidueSweepStore` to exercise the column bound. Assert the exact leaf before database persistence, independent of OS path limits. Record `InspectResidueAsync` calls in the existing nested `RecordingResidueWorktrees` fake. Assert against persisted rows by run ID, independent of page ordering. Include one synthetic coincident task path without a release to prove the observation survives a unique match. Filter sibling rows when comparing separate ordinary task counts.

The prospective [CARD-1782 lookup](../../../tests/impacted-classes.json) on the twelve source/test paths plus both owner docs selected contracts, layering-guard, server-git-start-sites, test-fixture-cleanup and test-lane-category. The derived union covers 94 classes across six projects, including `ContractSnapshotTests`, `C1729LayeringGuardTests`, `ServerGitProcessTests`, `GitIndexLockTests`, `ServerGitAssemblyTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`. Native Windows `AgentSessionServiceIntegrationTests` is an rc obligation. Reconcile the actual range using [impacted classes](../../testing-and-build.md#impacted-classes-card-1782). No migration, public DTO shape, route, timing operation label, remote script function or statement budget change. Keep these broader checks outside ordinary Code.

## Guard and positive-control design

These are proposed compiling defects for a separately commissioned Mutation after landing. Each ID maps to the exact method above, one guard per variant. Keep real effects inside private fixtures. For each, require baseline green, the specified assertion red and restored green with `/*/*/ClassName/ExactTestMethod`. V-1 executes both arguments. Bind edits against implemented code. Preserve clean fixture paths and require each test to reach the named decision. Build, fixture, discovery or skip failures provide no control evidence. Code and Review run no mutants.

| Guard | PC | Break and expected failure |
|---|---|---|
| G-1 · approved file lengths | PC-1 | Ignore disposable output in the sum. V-1 evidence total is short by the fixture output bytes. |
| G-2 · run aggregation | PC-2 | Overwrite with the last contribution. V-1 two-success total misses the control. |
| G-3 · clean outcomes only | PC-3 | Credit a refused action with a measured zero. V-1 protected case sees two measured instead of one. |
| G-4 · remote copy attribution | PC-4 | Drop the measured detail for the retention-owned runner. V-1 loses the control's task and runner join. |
| G-5 · replay is unmeasured | PC-5 | Default missing bytes on clean replay to a measured zero. V-2 sees one measured retirement on finalization. |
| G-6 · delete completion | PC-6 | Publish the custody sum before the delete succeeds. V-3 reports bytes on the failed walk. |
| G-7 · resume measures remaining names | PC-7 | Drop the resumed contribution. V-3 loses the surviving file's length. |
| G-8 · no legacy authority | PC-8 | Treat the unsealed pending receipt as completed. R-1 loses the exact refusal. |
| G-9 · independent discovery | PC-9 | Require an existing original. V-4 loses the detached sibling. |
| G-10 · deterministic name | PC-10 | Accept a different digest of the correct width. V-4 includes the decoy. |
| G-11 · no linked sibling | PC-11 | Admit a directory link as inventory. V-4 gains the sentinel link. |
| G-12 · distinct inventory identity | PC-12 | Suppress a sibling on a unique task match. V-4 loses a held row. |
| G-13 · inventory only | PC-13 | Charge the reported sibling as an accepted action in executing mode. V-4 sees a nonzero action count. |
| G-14 · legacy keep path | PC-14 | Route the flagged entry through ordinary Git inspection. V-4 records inspection of the sibling. |
| G-15 · inclusive age | PC-15 | Change the expiry comparator to strict older-than. V-5 keeps the boundary build. |
| G-16 · grace period | PC-16 | Expire builds at 47 h 59 min 59 s. V-5 loses the younger build under cap. |
| G-17 · building only | PC-17 | Include quarantines in age expiry. V-5 loses an old quarantine under cap. |
| G-18 · survivors consume positions | PC-18 | Spend a retention position on the expired build. V-5 loses the second older quarantine. |
| G-19 · all lanes protected | PC-19 | Collect only the active ID. V-6 loses a referenced stale build. |
| G-20 · ambiguous pointer stops pruning | PC-20 | Ignore malformed pointer contents. V-6 observes pruning in the invalid-pointer root. |
| G-21 · existing ownership boundary | PC-21 | Admit a foreign owner in the candidate loop. R-3 loses the foreign generation. |
| G-22 · existing count bound | PC-22 | Keep three set-asides. R-3 retains a third candidate. |
| G-23 · ready state | PC-23 | Admit old ready entries as building. V-5 loses the unreferenced ready sentinel. |
| G-24 · pointer identity | PC-24 | Compare referenced IDs with case-sensitive strings. V-6 loses the generation named in uppercase by another lane. |
| G-25 · bounded inventory | PC-25 | Omit the leaf fallback on a synthetic long path. V-4 sees an overlong path on the candidate before save. |

25 guards, 25 distinct controls. Tests also retain the existing lease, evidence, publication and no-follow protections. No new release permission, session, queue, endpoint or asynchronous delivery. Do not recreate the CARD-2672 battery or design controls for unsupported outside writers.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). Each checkpoint selects the **Any** lane, one Server/Git Integration batch in `Antiphon.Tests` through `Antiphon.Server`, linked Core DTOs, Git and persistence dependencies. The runner-defaults and session-runners GETs showed an available default and both OS lanes. Omit host and OS pins. Record actual project references and downstream membership for rc. No new project split, application host, browser, real runner or full-suite run.

**Measured proxy.** The [CARD-2269 sample](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) has 352 green, clean, verified, analyzer-off Linux build/driver pairs for 1–16 results, December 14–22, Debian 12, 24 CPUs, load 2.06–61.81. Median pair 568.7 s. Nearest-rank p95 build 782.4 s, driver 140.6 s, pair 859.8 s and admission 210 s. Pair p95 was `20261219-150330-04ec` CP-2 at `532bea52b91f02b13071ffedaee39f314d7b328d`. These are project proxies. Exact roster and Windows p95 remain provisional under CARD-2401/1404.

**Expected phases.** About 8 minutes build plus 1–2 minutes driver per row and independent run, roughly 20 minutes across both revisions before queues. Driver allowance in seconds is 10 discovery, 5 shared DB start, 10 readiness, 10 template migration or restore, 10 clones and data setup, 60 overlapping bodies and 15 teardown. No web host or live HTTP. Share the assembly DB, schema template and Git seed once. Own one clone/schema, clock, temp root, lease and logger per independent world. Reuse that world within an ordered replay. No fresh process per test. Seed files and refs in process. Preserve the Git-only limiter (width 2–4 by default) and warm-artifact class's width-one process limiter.

| Results | Expected body each on Linux | Estimated Git calls per result, setup / product / observation / teardown |
|---|---:|---|
| V-1 × 2, V-2 × 1 | 5–25 s | 14 / up to 170 / 12 / 0. Real local Git needed for actual registration and branch effects. |
| V-4 × 1 | 2–10 s | 12 / 0 / 0 / 0 with empty managed root metadata and no repo on the synthetic task. Reuse scan entries for legacy. |
| R-2 × 1 | 1–5 s | 12 / 6 / 0 / 0 for the existing real branch scanner. |
| V-3, V-5, V-6, R-1, R-3 | under 1 s | 0 / 0 / 0 / 0. Use the controlled remover, tiny directories and direct `Prepare`, without initializing a Git repository or running an SDK. |

Allow one shared Git version probe and eleven cold template calls. [CARD-2672 cost](2026-12-22-card-2672-desktop-legacy-release-plan.md#cost) estimates ~4 ms per Git call on Linux and measured 115–140 ms per Windows invocation. At 196 calls that is ~0.8 s versus 23–28 s. Windows launcher stress at three processes and 0.6 s per start is up to 588 starts / 353 s for that case, 36 / 22 s for V-4 and 54 / 33 s for R-2. Trace actual descendants separately. Reprice before slow-host use. Assert effects, never command strings or elapsed time. Use the world clock for pacing, no fixture pause and fixed UTC for cache age. No new timeout per method. Keep the policy class's 90 s limit based on the [Windows timing in its class header](../../../tests/Antiphon.Tests/Application/C0824DesktopLegacyReleasePolicyTests.cs#L32).

**Limits.** Round twice the proxy p95 up to 27 min build, 5 min driver, 29 min charged and 7 min admission margin, 36 min hard wall. The importer's 87-minute automatic row limit exceeds this budget. Use the overrides below. Record red, green and the next three comparable routine samples per OS under CARD-2401, then update estimates and timeouts from measured p95. No calibration-only builds. If a selection, row, batch or run is forecast or observed above 30 min, refer to Debug with roster, SHA, run ID, host/load and phase timings before repeating.

Retain ignored `.antiphon/checkpoints/<run-id>/` reports, fresh TRX, phase journals and logs with membership, SHA, OS/load and actual slot, build, discovery, DB, migration/restore, clone, setup, body and teardown times. Separate CLI starts, file I/O, DB, HTTP and other spans from wall time. Mark unavailable splits unknown and keep the remainder. Preserve failures, counts, unedited CHECKPOINT lines and build provenance.

### Cost

* **Ordinary V/R floor 58 min** = 29 + 29. Add authoring and expected admission separately. Two builds total, one per committed revision. Grouping four classes avoids six more builds versus separate class invocations.
* **Mutation floor 925 min** = 25 × (12 baseline + 12 red + 1 restore + 12 green). Each method-filtered phase includes a forced build and driver. [CARD-2605 calibration](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost) measured 43 Linux single-result pairs with median 700.29 s at load 4.08–45.11. Provisional 12 min also for V-1's two arguments. No shared build across mutations. **Combined floor 983 min** before authoring, admission, binding, discovery and reporting. Separate invocations, no Mutation in ordinary checkpoints.

## Verification design

### Inspection

Read at `edd4d909fd3d62f5b9350444b12661108edc53f1`. The three C2401 methods are new. The six existing methods in the [roster](#existing-tests-affected) and their fixtures give these entry points.

| Test bodies and fixtures read | Boundary and witnesses |
|---|---|
| Both ignored-content cases, listed mirror, lease deferral and cadence, DesktopLegacyWorld, DesktopDisk, RecordingLogger, SettledRemovalHarness and LandingSafetyHarness restart | DesktopLegacyReleasePolicyService.RunTickCoreAsync → ActAsync → TaskWorktreeRetirementService.TryRetireCoreAsync and PersistRemovalOutcomeAsync → saved candidate and tick log. V-1, V-2 |
| Partial unlink, lasting delete error and unsealed receipt, RemovalFixture and RecordingRetention | GuardedWorktreeRemoval.RemoveDirectoryAsync, EntryManifest, CustodyOf, DeleteApproved, WorktreeNoFollowDelete.TryStamp and DeleteSettled, then CompleteBranchAsync. V-1, V-3, R-1 |
| Both-forms scan, real execute and RecordingResidueWorktrees, C459 in-memory setup, C1446 held-row test and both sweep stores | WorktreeSetAside.SetAsidePath and Record → WorktreeManager.ScanResidueCandidatesAsync → PersistRunAsync or legacy RunAsync. V-4, R-1, R-2 |
| C1994 prune, lane, mark-first, failed and killed build cases, LandingGitFixture and Compiler | LandVerificationArtifacts.Prepare → PointerFor, ReadSmall, RequireOwner and Prune. V-5, V-6, R-3. LandingVerifier's exit handling is unchanged. |

### Delivery inventory

Zero new or changed asynchronous deliveries. All three observations finish in the call. No session input, recipient queue, enqueue, acknowledgement or new recovery protocol exists here.

* V-1/V-2 join the logger substitute to independently reloaded rows by run and task. Only the command components and existing run data survive restart. The same attempt and intent can finalize without another delete or a byte ledger.
* V-4 reads a fresh database page and files after the sweep. Another run observes the sibling again under a new ID. The recording manager and in-memory store isolate legacy routing and the column limit only.
* V-5/V-6 inspect the actual generation IDs, marker bytes and surviving files after preparation. A later prepare can retry a skipped prune. No SDK, land job or real operator workspace is involved.

### Proves it works now

Use the single [checkpoint manifest](#checkpoints) twice. S1 adds only the two inert production seams in [Slices](#slices). The first failing assertions below distinguish the seven expected failures from setup errors. All ten results must pass at S4.

| ID | Integration method | First pre-fix failure |
|---|---|---|
| V-1 | `C0824DesktopLegacyReleasePolicyTests.Ignored_content_goes_through_the_evidence_step` | Both evidence-allowlisted and protected lack MeasuredRetirements in the run summary. |
| V-2 | `C0824DesktopLegacyReleasePolicyTests.C2672_LeaseDeferral` | The run retiring the second task lacks MeasuredRetirements. |
| V-3 | `LandingRemovalPolicyControlTests.C1717_B5_PartialUnlinkOfApprovedFileResumes` | Clean resume returns null instead of the surviving 12 bytes. |
| V-4 | `WorktreeResidueSweepTests.C2401_SetAsideInventory` | Scan finds zero occurrences of the detached sibling instead of one. |
| V-5 | `LandWarmArtifactsTests.C2401_BuildingExpiry` | The sole unreferenced build at exactly 48 hours still exists. |
| V-6 | `LandWarmArtifactsTests.C2401_PointerProtection` | A malformed pointer for another lane allows count pruning. The third quarantine disappears. |

#### V-1 and V-2 · measured desktop removals

Configure DesktopDisk and use direct ticks on the world clock. Capture structured entries before any provider restart. After the existing outcome checks, select exactly one summary by `RunId`. Assert presence of `MeasuredRetirements` first, then `RemovedPayloadBytes`, before reading either. Compare measured count, long byte total, then the details by `ReleaseRunId`. Require one per measured task and none extra. Each must carry the saved `TaskId`, `RunnerId` (including null) and that task's long `RemovedPayloadBytes`. Details must omit `RunId`. Reconcile `Retired` with the tick and stored Removed count. Keep DesktopDisk.AssertLog and its existing fields.

**V-1.** Use the two pushed checkouts already aged 60 and 49 hours. Add the older control's runner ID to `w.Retention.Value.Runners` and point its `RemoteWorktreePath` at a private mirror containing a sentinel outside both checkouts. From literal fixture names sum lengths before the tick for each checkout separately. Include keep.txt, fixture-owner.txt, .gitignore and the task's `<id8>.txt`. For the subject include the two one-byte disposable files and the existing UTF-8 evidence or protected file. Exclude the administrative .git file. Call the nonzero totals C and S. Use actual file lengths so checkout line endings cannot change the verdict.

* For `evidence-allowlisted` expect two measured removals and C + S, with one retained copy identical to the source and neither output retained. Run the log assertions before the existing early return.
* For `protected` expect one measured removal and C. The refused row keeps ignored_content_preserved, original bytes, registration, ref, active release and retry debt. In both cases require the control's runner_mirror_owned_by_retention row, unchanged mirror path and sentinel. Check each completed SYSTEM release, absence of checkout, registration and local ref, and unchanged origin.

**V-2.** Keep cap one and AlignClock. Advance the fake clock between distinct runs. Require distinct run IDs. Capture entries along the way and start the new log assertions with the successful second tick. Compare triples (retired, measured, bytes).

1. Hold the repository lease. A files once and defers without an attempt. B is over cap. Expect (0, 0, 0).
2. Release the lease. Unseen B retires ahead of A. Expect (1, 1, B's pre-tick payload) and only B's detail. Save both runs' log states before RestartServicesAsync.
3. Trigger registration-result and the admission probe. A's one CommandStarted attempt has three durable successes and its checkout, registration and branch are absent. Both the busy tick and still-busy resume defer with (0, 0, 0). Preserve the cursor, no-refusal and no-new-precheck assertions.
4. Clear the probe. While that intent is pending, preview with execution enabled and run dry with Execute off. Both return would_release and (0, 0, 0). Restore execution. Finalize A with the original release, attempt and intent IDs and (1, 0, 0). No detail on any unmeasured run.

#### V-3 · interrupted deletion

Use the fixture's valid publication, lease and two-file tracked listing. Keep the AfterUnregister exception, incomplete result and recorded sibling. Require null bytes. Model partial progress by removing only keep.txt as in the existing test. Clear the cut and use `FailDelete(_ => DeleteRefusal("disk-full"))` on the resumed walk. Require one delete attempt, worktree_removal_incomplete, null bytes, receipt, branch and intact notes/keep-too.txt. HealDelete and resume through RemoveAsync. Require clean, exactly the UTF-8 length of “also private”, no sibling, receipt or branch. The missing file has the same length, so using the original payload would double the result. In a fresh tiny fixture use the same cut and remove its sole approved file. Completing that empty walk measures 0L. The shared Clean result stays null.

#### V-4 · sightings without authority

* Use a private empty worktree base. Create two populated siblings A and B with SetAsidePath for `card-task-aaaaaaaa` and `card-task-bbbbbbbb`. A has no original or receipt. B has a four-field receipt under a separate private common directory and a recreated original O with different contents. Add an unrelated dot folder, directory W with the last hex digit of A's digest changed, and L, a correctly keyed directory link for `card-task-cccccccc` to a populated sentinel outside the base. Use no known repos or metadata. Assert A once first, then W and L absent, B once, and exactly A, B and O in the scan. A and B have empty branch, null repo, DirectoryExists true and Registered false. Find them by path in S1. Copy real entries with `with` to carry the eventual internal flag without referencing it on red. Remove the test link itself in finally before fixture disposal.
* Use DesktopLegacyWorld and a single 49-hour terminal checkout task with shape none, path B, null repo and branch, no release or landing. This uniquely matches B by path. O remains ordinary. Supply the real manager, EF store, unit of work and scoped retirement service. Run preview, a report-only daily run and an executing daily run with positive action budget. Identify RunAsync's new run by ID difference since it returns a legacy projection. In fresh contexts compare unordered run rows and the preview page. First require exactly A and B in Inventory/Held with reason `set_aside_present`, full paths, null branch, task, retirement, operation, landing, request, action key and acceptance time. Require no removal flags, retry or sibling cursor. Check ActionsAccepted zero before other totals.
* With only O as ordinary inventory, expect four candidates and four held each time. O is identity_unknown. The task is separately release_required. Expect 4, 4, 3 written rows respectively, since only the unchanged task row is suppressed. Check logged rows, one task cursor after daily execution, no queued, partial, refused or removed work, no command, and identical sentinels and receipt bytes. A stays receipt-free.
* Replay the scan through RecordingResidueWorktrees with Execute true and no retirement service. Record inspection paths and both removal overloads, including the default interface overload. Assert zero sibling inspections first and one inspection of O. Require two Unknown, Keep sibling rows with the same reason, no task, zero eligible and no removal requests. Separately preview a copy of A with an absolute synthetic path over 1,000 characters and its original leaf. InMemoryWorktreeResidueSweepStore.Candidates.Snapshot must contain the exact leaf and the logger a warning. This observes the value supplied to storage without a database length exception or a real long path.

#### V-5 and V-6 · warm cache

Use LandingGitFixture without InitializeAsync. Give each case a private common directory. Prepare with reuse on, a literal toolchain and fake UTC fixed at `2030-01-10T12:00:00Z`. Put a sentinel in the selected generation and complete it. Copy its owner.json into direct children with distinct lowercase N-format IDs and tiny payloads. Set each state file's UTC write time last and verify the exact fixture timestamp. Keep directory and payload times independent of age. Collect diagnostics only on the next Prepare. Require the same active path, warm diagnostic, building mark and intact active payload. Check the decisive path before reading files or checking secondary diagnostics. Compare the entire surviving ID set including the active ID, and the exact path/reason pairs under `land_artifacts pruned `. No cold fallback.

**V-5.** Use these roots in order. B means building, Q quarantined and R ready. Numbers are hours before the fixed instant.

| Case | Unreferenced inputs | Survivors besides active | Pruned |
|---|---|---|---|
| Equality | B48 | none | B48 stale_building |
| Grace | B at 48 h minus one second, B one hour in the future | both | none |
| State | Q72, R96 | both, check Q first | none |
| Positions | B49, Q60, Q72 | Q60 and Q72 | B49 stale_building |
| Pressure | Q1, B2, B3 | Q1 and B2 | B3 count |

**V-6.** Prepare master with `current` valid. In the first root put `bad-id` in `current-rc` and give Q1, Q2, Q3 otherwise valid markers. Assert Q3 still present first. Repeat with 4,097 ASCII bytes in the other pointer and B49, Q60, Q72 to expose age pruning inside the first two positions. Require all three intact, unchanged pointers, a prune-skipped diagnostic and zero prunes for each. Oversize alone already fails ReadSmall on the base and cannot expose missing GUID validation.

In a valid root point current-rc at B72 in lowercase and the PointerFor of a non-rc topic at B96 in uppercase. Choose a fixed ID containing letters whose directory spelling is lowercase. Leave B60 unreferenced. Assert B72 then B96 survive with their marks and payloads, then that only B60 is removed for stale_building. Keep all pointer contents byte-identical. Repeat with rc selected and master as the lowercase nonselected pointer to cover protection of bare current. Only the selected pointer needs to resolve on disk using its stored spelling.

### Guards the regression

| ID | Existing method | Decisive assertion on both revisions |
|---|---|---|
| R-1 | `LandingRemovalPolicyControlTests.C1717_D4_UnsealedReceiptIsNotDeleted` | The source has moved and registration is absent. IsClean is false, residue is set_aside_unsealed and the sibling still holds “private work”. |
| R-2 | `WorktreeResidueSweepTests.C1213_ResidueBothFormsKeepsDirectory` | Exactly the two delegate branches map to card-task-deadbeef and card-task-cafebabe. Exclude the bare card branch, keep orphans and remove zero in preview. |
| R-3 | `LandWarmArtifactsTests.C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape` | Among four young mixed candidates keep ages 1 and 2, remove ages 4 and 5 with two prune lines. Preserve active, foreign, non-GUID, link and outside bytes. |

### Guard inventory

The [25 proposed pairs](#guard-and-positive-control-design) are the inventory. The table below specifies their execution cases. D-1 covers G-1 through G-7, D-1/D-2 share the existing G-8 refusal, D-2 covers G-9 through G-14 and G-25, and D-3 covers G-15 through G-24. **guards=25, mapped=25, missing=0, duplicate PC maps=0.** Every guard has a planned witness. Execution is pending. Existing authority checks stay independent of reporting. Repeating Git, hash, path or marker checks for outside writes to owned paths would add unsupported complexity under CARD-2590.

### Positive controls

One variant **a** per row. All 25 recipes are `higher-tier-required` (`binding-missing`), **binding required after Code**. The [binder](../../mechanical-pc-contract.md) must resolve reviewed C and verified landing O/L, the unique production edit, allowed file, preimage and mutant hashes, commands, expanded cases, assertion site and output identities. Keep every unrelated check intact. Resolve any masking before execution. These recipes grant no Low execution authority.

| ID | Guard and compiling production change | Detecting filter | First decisive failure (correct → mutant) |
|---|---|---|---|
| PC-1 | G-1 · In CustodyOf omit lengths under bin-test/ and obj/ while still approving deletion. | `/*/*/C0824DesktopLegacyReleasePolicyTests/Ignored_content_goes_through_the_evidence_step` | evidence-allowlisted run bytes C + S → C + S − 2. |
| PC-2 | G-2 · In RunTickCoreAsync assign the latest measured value instead of adding it. C retires first. | `/*/*/C0824DesktopLegacyReleasePolicyTests/Ignored_content_goes_through_the_evidence_step` | evidence-allowlisted run bytes C + S → S. |
| PC-3 | G-3 · Include a saved Refused row as a measured zero in the policy count. Leave Retired alone. | `/*/*/C0824DesktopLegacyReleasePolicyTests/Ignored_content_goes_through_the_evidence_step` | protected measured count 1 → 2. |
| PC-4 | G-4 · Suppress only the policy detail for a retention-owned mirror. Keep summary totals. | `/*/*/C0824DesktopLegacyReleasePolicyTests/Ignored_content_goes_through_the_evidence_step` | Both arguments lose the control's task/runner tuple, multiplicity 1 → 0. |
| PC-5 | G-5 · In ActAsync coalesce null bytes to 0L only on clean outcomes. The journal supplies Clean. | `/*/*/C0824DesktopLegacyReleasePolicyTests/C2672_LeaseDeferral` | Final A measured count 0 → 1 despite no second attempt. |
| PC-6 | G-6 · Return the pending custody sum on the resumed delete I/O catch in RemoveDirectoryAsync. | `/*/*/LandingRemovalPolicyControlTests/C1717_B5_PartialUnlinkOfApprovedFileResumes` | Disk-full pass bytes null → 12 while the survivor remains. |
| PC-7 | G-7 · Discard the measured value only on the successful pending-sibling return. | `/*/*/LandingRemovalPolicyControlTests/C1717_B5_PartialUnlinkOfApprovedFileResumes` | Healed resume bytes 12 → null. |
| PC-8 | G-8 · In the pending custody refusal return Finish(null) for set_aside_unsealed. This bypasses the second refusal inside DeleteApproved. The fixture permits branch completion. | `/*/*/LandingRemovalPolicyControlTests/C1717_D4_UnsealedReceiptIsNotDeleted` | IsClean false → true before the exact residue check. |
| PC-9 | G-9 · Require the reconstructed original to exist in ScanResidueCandidatesAsync. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | A occurrences 1 → 0. B still has O. |
| PC-10 | G-10 · In WorktreeSetAside accept shape alone by dropping only the computed-key equality. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | W occurrences 0 → 1. |
| PC-11 | G-11 · Accept link as well as dir in the scanner's no-follow kind decision. L has a valid digest. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | L occurrences 0 → 1. |
| PC-12 | G-12 · Apply the ordinary single-match skip before flagged inventory in PersistRunAsync. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | Preview B held sightings 1 → 0 despite the separate task row. |
| PC-13 | G-13 · Increment actions per flagged inventory entry when executing in PersistRunAsync. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | Executing ActionsAccepted 0 → 2. Neither task nor landing can act. |
| PC-14 | G-14 · Remove the flagged early continue in legacy RunAsync and let those entries reach ordinary inspection. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | Sibling inspections 0 → 2 alongside the inspection of O. |
| PC-15 | G-15 · Use a strict less-than comparison against the cutoff in Prune. | `/*/*/LandWarmArtifactsTests/C2401_BuildingExpiry` | Equality B48 exists false → true under cap. |
| PC-16 | G-16 · Move the inclusive cutoff forward one second in Prune. | `/*/*/LandWarmArtifactsTests/C2401_BuildingExpiry` | Grace younger build exists true → false. |
| PC-17 | G-17 · Apply age expiry to quarantines too, retaining the candidate-state gate. | `/*/*/LandWarmArtifactsTests/C2401_BuildingExpiry` | State Q72 exists true → false. |
| PC-18 | G-18 · Consume a retention position for stale buildings before continuing the sorted walk. | `/*/*/LandWarmArtifactsTests/C2401_BuildingExpiry` | Positions Q72 exists true → false after B49 and Q60. |
| PC-19 | G-19 · Read and validate all pointers but add only the active ID to the protected set. | `/*/*/LandWarmArtifactsTests/C2401_PointerProtection` | Valid master case B72 exists true → false. |
| PC-20 | G-20 · Continue past an invalid N-format ID in Prune. Keep ReadSmall and its size bound. | `/*/*/LandWarmArtifactsTests/C2401_PointerProtection` | Short-invalid Q3 exists true → false by count. |
| PC-21 | G-21 · Omit RequireOwner only in the candidate loop. The foreign child has a valid name, state and oldest eligible time. | `/*/*/LandWarmArtifactsTests/C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape` | Foreign directory exists true → false. |
| PC-22 | G-22 · Change KeepSetAside from two to three. All four candidates are inside grace. | `/*/*/LandWarmArtifactsTests/C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape` | The four-hour older directory exists false → true. |
| PC-23 | G-23 · Map ready to building before the candidate-state filter, leaving selected-lane preparation intact. | `/*/*/LandWarmArtifactsTests/C2401_BuildingExpiry` | State R96 exists true → false. |
| PC-24 | G-24 · Use ordinal case-sensitive membership on raw pointer and directory names. Preserve all lane reads. | `/*/*/LandWarmArtifactsTests/C2401_PointerProtection` | Valid master B72 survives but B96 exists true → false. |
| PC-25 | G-25 · Use the full scan path unconditionally for the held inventory candidate. | `/*/*/WorktreeResidueSweepTests/C2401_SetAsideInventory` | Synthetic candidate Path equals the exact leaf → over 1,000 characters. |

Code runs V/R only. Review judges these cases and ordinary receipts before land. Post-land SourceLanding Mutation runs **all 25** [method-scoped cycles](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) in tests/Antiphon.Tests. Use a fresh external attempt per PC, forced baseline build and green, apply the bound defect, rebuild red, restore exact bytes even on failure, rebuild green. Require exits 0/1/0, no skips. PC-1 through PC-4 each execute both arguments every phase. Only the named argument fails for PC-1 through PC-3. Both fail for PC-4. All other filters execute one result with one mutant failure. Require the stated assertion in fresh TRX. No credit for a different failure, setup, build, missing link capability, timeout or empty selection. Preserve commands, build identities, logs, TRX, hashes and restoration evidence in the assigned external root. No snapshot commits.

### Out of scope

No live cleanup, historical byte estimate, free-space measurement or durable byte backfill. V-1 observes ownership and mirror preservation locally. The existing phone-home tests own transport. Keep CARD-2672's age, debt, task revision, handoff, publication, lease, pacing and salvage decisions, CARD-1717's receipt and deletion checks and CARD-1994's lock, lane selection, interrupted-current quarantine, compiler exits and cold behavior unchanged. Their wider suites remain with rc. The fixtures exercise neither outside replacement races nor a second cleanup job.

### Existing tests affected

Change only the four roster classes. Preserve the shared RecordingResidueWorktrees defaults for WorktreeResidueSweepUnitTests. The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the 14 proposed paths confirms 94 classes in six projects, including ContractSnapshotTests, C1729LayeringGuardTests, ServerGitProcessTests, GitIndexLockTests, ServerGitAssemblyTests, TestFixtureCleanupGuardTests and TestLaneCategoryGuardTests. AgentSessionServiceIntegrationTests remains owed on Windows for rc. No migration, public DTO or route, timing operation label, remote script function or statement budget changes. No extra ordinary rows.

### Cost

* **Code floor 58 min** for CP-1 and CP-2, 29 each. The [352 paired Linux observations](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) in the performance budget give ceil(2 × 859.8 / 60) = 29 minutes per build and driver together. Doubling the separate p95s and rounding up gives 27 build, 5 driver and 7 admission minutes. The pair cap governs even if the phase limits sum higher. The full table derives 126 minutes, a single selected row 68. Use the documented single-row override reason below for 29 charged and 36 wall. At the 568.7 s median expect about 19 minutes across the two independent runs.
* **Mutation floor 925 min** using [43 Linux single-result pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost), median 700.29 s including setup and driver, rounded up to 12 min per phase. The paired p95 was 936.44 s. Use 12 minutes for planning only. Each variant costs 12 baseline + 12 red + 1 edit/restore + 12 restored = 37 min. The exact filters above cost V-1 4 × 37 = 148, V-2 37, V-3 74, R-1 37, V-4 259, V-5 185, V-6 111 and R-3 74 minutes. No mutation for R-2. Budget 75 forced builds and drivers with no reuse credit.
* **Combined floor 983 min** before authoring, admission, binding, discovery, reporting or reruns. The estimates span separate invocations. Refer any single selection, batch, row or run expected or observed over 30 minutes to Debug with ID, SHA, host/load, roster and timing evidence.

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams), questions 1–4.** Refine the planning envelopes using [CARD-2672](2026-12-22-card-2672-desktop-legacy-release-plan.md#cost). Counts are estimated Git calls per result with optional terminal-image capture off. Linux allows 4 ms per call. Windows stress assumes three starts per call at 0.6 s each. Observed Windows command times of 115–140 ms already include launchers.

| Case | Setup / product / observation / teardown | Linux seconds | Windows starts / stress seconds |
|---|---|---:|---:|
| Evidence argument | 14 / 160 / 10 / 0 | 0.74 | 552 / 331 |
| Protected argument | 14 / 125 / 14 / 0 | 0.61 | 459 / 275 |
| Lease sequence, dry ticks on existing intent | 14 / 170 / 12 / 0 | 0.78 | 588 / 353 |
| Sibling inventory | 12 / 0 / 0 / 0 | 0.05 | 36 / 22 |
| Both branch forms | 12 / 6 / 0 / 0 | 0.07 | 54 / 33 |
| Each controlled removal and Prepare method | 0 / 0 / 0 / 0 | 0 | 0 / 0 |

Share the Git version probe and 11-command cold seed, PostgreSQL startup, migration and template per assembly. Include clone index refreshes in setup. Use libgit2 for task commits and pushes. Keep the two real checkouts for aggregation or fairness. One reused original and one missing original distinguish inventory from task matching. Seed tiny markers directly. Three candidates suffice to cross the cap. No per-case shell, dotnet or new application host.

**5–8.** The fake world clock drives age and pacing with pauses disabled. Advance at completed ticks and use the journal cut for admission. Fake UTC drives expiry. Use controlled Git and delete faults for receipt recovery and the recording manager for inspection counts. Real Git outside the CLI project is needed for actual registrations, publication, ref outcomes and the existing branch scan. Judge effects, never argv or speed. Share the final custody stamps, normalized path map, pointer set and candidate states. Avoid a payload walk per generation or a task search per sibling. Repeating linear scans per item would quadruple work on doubled inputs.

**9–12.** Independent schemas, cloned repos, roots, clocks, probes and logs may overlap under GitProcessSpawnLimit (2–4 for Git-only classes). Keep dependent ticks serial and the warm class's existing ProcessSpawnLimit of one for its wider child-spawning cases. Two different committed inputs require two build receipts, at most two cold builds. Sharing one build across the four classes per revision saves six builds, about 48 minutes at the plan's 8-minute estimate. No Unit shards. Source inspection found one match per existing prefix and no C2401 methods. Require the three new methods only under that prefix. Compare the exact nine methods and ten results in each fresh TRX.

The existing seams suffice. Exact roster, forced rebuild, two-argument and Windows timings remain provisional. Follow the [phase and sample plan](#performance-budget) for admission, setup, calls, descendants, test and teardown times, including unknown spans. Reprice before slow Windows use since launcher stress exceeds the current 90-second class limit. Keep the limit unchanged.

### Checkpoints

Closed list for Code, **Any** lane. TestDesign should keep this one table, refine the control bindings and place the verification section before it. One isolated build and one exact filter per row. Use the assigned worktree's native `bin/` and `obj/`. Distinct build labels isolate receipts.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2401-red/` | any-cleanup-red | `/*/*/(C0824DesktopLegacyReleasePolicyTests*)\|(LandingRemovalPolicyControlTests*)\|(WorktreeResidueSweepTests*)\|(LandWarmArtifactsTests*)/(Ignored_content_goes_through_the_evidence_step*)\|(C2672_LeaseDeferral*)\|(C1717_B5_PartialUnlinkOfApprovedFileResumes*)\|(C1717_D4_UnsealedReceiptIsNotDeleted*)\|(C2401_*)\|(C1213_ResidueBothFormsKeepsDirectory*)\|(C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape*)` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2, R-3 | 10 executed, 7 named V failures, 3 R passes, 0 skipped | 10 | 29 |
| CP-2 | S2-S4 | `tests/Antiphon.Tests -> bin-c2401-green/` | any-cleanup-green | `/*/*/(C0824DesktopLegacyReleasePolicyTests*)\|(LandingRemovalPolicyControlTests*)\|(WorktreeResidueSweepTests*)\|(LandWarmArtifactsTests*)/(Ignored_content_goes_through_the_evidence_step*)\|(C2672_LeaseDeferral*)\|(C1717_B5_PartialUnlinkOfApprovedFileResumes*)\|(C1717_D4_UnsealedReceiptIsNotDeleted*)\|(C2401_*)\|(C1213_ResidueBothFormsKeepsDirectory*)\|(C1994_PruneKeepsTwoNewestSetAsideAndNeverTheActiveOrAnEscape*)` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2, R-3 | 10 passed, 0 failed or skipped | 10 | 29 |

Import with `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2401-cache-cleanup-reporting-plan.md --out .antiphon/checkpoints/c2401.yaml`. In the ignored manifest set `build.slotWaitMinutes` to 7, `timeouts.rowMinutes` to 27 and each row's `timeoutMinutes` to 5. Select CP-1 after S1 and CP-2 after S4, once each with the actual pushed HEAD.

```sh
scripts/antiphon checkpoints run .antiphon/checkpoints/c2401.yaml \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --total-timeout 29m --hard-wall-timeout 36m \
  --total-timeout-override-reason "CARD-2401 single committed row at twice paired p95 of 859.8 seconds"
```

Each invocation leases its own slots. Freeze tracked source through completion. Continue exit 75 with `scripts/antiphon checkpoints wait <run-id>`. Exit 4 means unrun. Require the exact names and counts in the fresh TRX. Expected red is missing byte telemetry (V-1/2), absent resumed length (V-3), missing inventory (V-4), retained expired build (V-5) and count pruning despite a malformed other pointer (V-6, assert this first). Only the specified assertions count. Validate the clean green receipt at its own SHA. Code and Review run `scripts/antiphon evidence-diff --base <assigned-base> --head <tip>` and check `git merge-tree --write-tree origin/master HEAD` after fetching master. Require a clean tree and report the actual IDs.
