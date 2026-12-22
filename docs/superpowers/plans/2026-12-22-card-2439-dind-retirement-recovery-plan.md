# CARD-2439 — Recover a retired temp runner after a Docker-in-Docker refusal

Choose **option (b)**. Document how to recognise `dind-unknown` and establish whether the existing retired-temp fallback can safely reclaim the outer volume. Keep the classifier, removal commands and authority unchanged. Only the runbook and two existing documentation tests change. CARD-2438, live cleanup and rollout work are out of scope.

## Ground truth

Checked master `f36aab020026cd9e132b6eff87695fa89170b272`. The six files below are unchanged since Investigate checked `e03480136bdd28abbaaba2281d71d11a1c632b38`. No fix landed. [Investigation 46fa7f38](https://github.com/michal-ciechan/Antiphon/blob/e16adfd3f2ad209b1f03d6fccf1494a1a2d6487e/docs/investigations/2026-12-22-card-2439-temp-retirement-refuses-an-orphaned-empty-inner-volume-in-the-dind-volume.md) supplies the fixture results. The December incident details come from the card.

| Card premise or proposed change | What the source establishes |
|---|---|
| An orphaned, logically empty PostgreSQL cluster blocked retirement. | The [scanner](../../../scripts/c1008-volume-metadata.sh#L77) allows an anonymous 64-character lowercase hex directory with at most an empty `_data`. For `PG_VERSION` or an empty `base/`, [VolumeRetirementContentTests](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementContentTests.cs#L486) requires exit 2, no Ready and no removal. Container entries and unknown stores can give the same diagnosis. |
| Apply could not finish. | [Preview](../../../scripts/c590-remote.sh#L9647) can refuse before Ready or a receipt. [Apply audit](../../../scripts/c590-remote.sh#L8899) can include the [first audit line](../../../scripts/c1008-retirement.sh#L427). Its literal `status=0` accompanies a refusal. The incident summary cannot establish which stage failed. |
| Add the diagnosis and audited recovery. | [Trusted origins](../../docker-stack.md#temp-retirement-trusted-origins-card-1689) omits it. [DockerStackDocumentationTests](../../../tests/Antiphon.Tests.Invariants/DockerStackDocumentationTests.cs#L230) pins seven distinct reasons in order and their emitters. The [fallback](../../docker-stack.md#audited-manual-removal-fallback-2026-11-16) audits outer references and work repositories but gives no inner-data decision rule. |

## Decisions

- **D-1. Keep automatic refusal.** Reject (a). The investigator's `notes.txt` fixture had empty `containers/` and no `.git`. The proposed rule could discard those notes or a real database. A PostgreSQL marker cannot establish ownership or disposability either. `--accept-listed-loss` covers only listed Git exits 3 and 4.
- **D-2. Extend the existing fallback once at admission.** Record evidence before the first removal. Deleting inner files to obtain Ready would destroy evidence and bypass the audit. Reuse the four-name procedure and receipt rules. No new removal path, scripts or repeated scans.

## Slices

1. **S1 — red.** Change only `tests/Antiphon.Tests.Invariants/DockerStackDocumentationTests.cs`. Commit and push before CP-1 against unchanged docs.
   - **V-1** in `Temp_retirement_trusted_origins_registry_is_documented`, append the eighth reason after `proof-exchange`. Require an actual diagnosis row linking to the fallback. Check the dind audit literal in `scripts/c1008-volume-metadata.sh`. Preserve the six `c1008-retirement.sh` checks, the `withdrawn-ref` check in `C1609HostProof.cs` and all stage pins.
   - **V-2** in `Retired_temp_cleanup_and_retirement_gates_match`, scope assertions to the fallback before removal. Require the read-only inner inventory, positive disposal evidence and explicit Git and uncertainty stops. Use existing document readers. **R-1** retains both methods' prior checks.
2. **S2 — green.** Change only `docs/docker-stack.md`. Commit and push before CP-2.
   - Broaden the exchange-only introduction and append one row for `RecycleGitAuditUnknown reason=dind-unknown`. Include the Apply form `RecycleGitAuditUnknown audit check=dind status=0 repo=. reason=dind-unknown`. Explain the ambiguous causes, link to the fallback and retain gate 9's one fresh preview, Apply only if Ready, then Debug on persistent refusal.
   - In **Audited manual removal FALLBACK**, add a precondition for this case under existing retired-temp authority. After retirement, zero-work and all-state reference checks, obtain the mount from `docker volume inspect antiphon-runner-temp_dind-data`. Inventory offline, read-only, without following links. Record the operation, outer identity, empty inner `containers/` and every `volumes/<id>/_data` tree including hidden entries. Retain evidence outside the targets, without secrets.
   - Require evidence linking each payload to a finished disposable fixture, such as the creating test run's volume ID and cleanup policy. Stop and retain on **any inner `.git` of any type**, container entries, links, unexpected mounts or stores, unreadable evidence, unknown ownership or potentially valuable data. No daemon restart, inner edits or prune. Preserve the work/publication, backup, exact removal and absence checks.
   - Keep the refusal. Link receipt-less previews to the [lifecycle exemption](../../docker-stack.md#crash-resume-after-sigkill-card-1956) and leave existing receipt and audited Close rules intact. Manual removal cannot complete gate 9. After reconciliation and proven absence, follow gate 9 afresh including already-absent cleanup with a new Ready token. Retained volumes still block deployment.

**Existing tests affected.** [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) lookup on both paths selects `test-fixture-cleanup` and derived readers for rc. No migrations, DTOs, routes, operation labels, remote functions or statement budgets change. Leave scanner tests untouched.

## Known issues

If provenance is missing the rollout can remain blocked. An outside writer changing an owned tree after admission can invalidate evidence. Such writes are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Repeating the inner scan adds complexity without resolving that race.

## Performance budget

One tooling batch per SHA, `Unit` / `RepositoryInvariant`. Invariants references Support.Core, Nightly and Checkpoints. Downstream `Antiphon.Tests` census coverage stays with rc. Share one build, discovery and assembly setup per row. Each method reads local files into independent strings. No containers, data prep, migrations, clones, network, product clock or child starts per case on either OS.

Retained checkpoint `report.json` proxy, Dec 15–22 through 11:46 UTC, Debian 12, 24 cores, load 2.92–64.74. Across 193 clean verified Invariants rows with 1–5 executed tests, exit 0 and analyzers off, nearest-rank p95 was 85 s build, 30 s driver (6.1 s startup, 17.1 s body, 1.1 s teardown plus overhead), 105 s paired execution and 315 s separate summed slot wait. Paired sample `20261216-113700-d152` at `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`. Budget 2 min per row, 4 min total excluding admission. The shared timeout flag gives both build and driver 3 min for the slower build. Allow 4 min total execution plus 11 min for admission per invocation, rounding up twice each p95.

Exact pair and Windows estimates are provisional under CARD-2439. Expect under 1 s per method, no new test timeout. Refine from red, green and the next three comparable receipts per OS. Retain SHA, load, roster, per-test TRX, phases, slot waits and local I/O within body timing under ignored `.antiphon/checkpoints/<run-id>/`. Any selection or run over 30 min needs Debug with timing evidence.

## Verification design

### Inspection

Read at `233e60abde94de00d63e9a4314a4964a2ae79e32`.

| Bodies read | Boundary |
|---|---|
| Both [documentation tests](../../../tests/Antiphon.Tests.Invariants/DockerStackDocumentationTests.cs), local `Read` and `Section`, [DockerStackDocuments.Read and FindRoot](../../../tests/Antiphon.Tests/Infrastructure/DockerStackDocuments.cs), Invariants assembly hooks | V-1/V-2 and R-1 read tracked files under the solution root. The local reader collapses whitespace, losing table boundaries. `Section` runs to EOF if its end marker is missing. |
| Gate 9, trusted origins, crash resume, retired-temp recovery and fallback in [docker-stack.md](../../docker-stack.md), `VolumeRetirementApplyGateTests.Apply_gate_is_checked_before_every_volume_removal` | V-1 links the diagnosis to V-2's admission decision. R-1 retains gate and publication requirements. |
| `c1609_dind_bookkeeping`, `c1609_scan_dind`, `c1609_role_metadata`, preview and `c1008_audit`, `c1609_audit_failure_detail`, `c1609_listed_loss`, exchange stages and `C1609HostProof` | V-1/R-1 check the documentation against the correct producers. A metadata refusal can precede Ready. Apply can surface the first audit line. |
| `VolumeRetirementContentTests.Pristine_inner_docker_layout_is_disposable_and_bound_into_the_inventory`, `PlantPristineDind`, `All_target_roles_are_classified`, `VolumeRetirementFixture.DindMount/Preview/AuditText` | D-1 context only. Empty anonymous storage can pass. A child such as `PG_VERSION` or `base/`, a container entry or an unknown store can refuse. Keep that Linux fixture outside these checkpoints. |

### Delivery inventory

None. The two tests read local text synchronously. No producer, recipient, queue, persisted transition, recovery worker or session input changes. No delivery substitute or runtime receipt claim.

### Proves it works now

| ID | Unit / RepositoryInvariant witness | CP-1 on S1 | CP-2 on S2 |
|---|---|---|---|
| V-1 | `DockerStackDocumentationTests.Temp_retirement_trusted_origins_registry_is_documented` | Assertion `c2439-diagnosis-row` expects one matching row and finds zero. | One linked diagnosis row covers both forms. Eight distinct reasons and all emitter checks pass. |
| V-2 | `DockerStackDocumentationTests.Retired_temp_cleanup_and_retirement_gates_match` | At assertion `c2439-before-removal` the required inner audit is missing before removal. | The scoped admission and recovery clauses below all pass. |

**V-1.** Keep raw lines for the table and gate 9. Within the trusted-origins section take the contiguous rows under `| Diagnosis | Cause and next step |`. Count the row with the exact preview diagnosis in its first cell and the link to `#audited-manual-removal-fallback-2026-11-16` in the same row. Assert the count before indexing it or comparing the reason list. Require it after the proof-exchange row. Check the full S2 Apply form in that row and its literal `audit check=dind status=0 repo=. reason=dind-unknown` in `c1008-volume-metadata.sh`. Check that the row explains refusal despite status zero, names nonempty inner data, container entries and unknown stores as possible causes, and gives G-3's next step. A prose mention or a link elsewhere cannot supply this evidence.

**V-2.** Bound the fallback by its heading and the next section. Assert the end boundary and first removal exist. Locate the dind precondition between the all-state reference prerequisite and the first removal. Use its case marker alone for the placement assertion so later clause defects reach their own assertions. Assert G-5 through G-9 there. Match short phrases connecting each condition to its action, including the stop and retain instruction. Isolated words such as `.git` elsewhere in the work audit cannot pass. Check G-10 through G-12 against the fallback's recovery instructions. Normalize line endings and fold whitespace only for prose. Review the full wording for contradictions and any expansion of authority.

### Guards the regression

| ID | Same CP-2 execution | Decisive retained assertions |
|---|---|---|
| R-1 | `DockerStackDocumentationTests.Temp_retirement_trusted_origins_registry_is_documented` | Keep the registry command, gate link, schema and operator pins. Compare the ordered distinct reasons and check each producer and all six stage meanings and assignments. |
| R-1 | `DockerStackDocumentationTests.Retired_temp_cleanup_and_retirement_gates_match` | Preserve the existing cleanup, absence, drain, retention, Close, dry-run, exit and operation-token pins and both obsolete-caveat exclusions. |

The first distinct reason is in the registry introduction. Keep `registry-missing`, `inventory`, `registry-invalid`, `registry-project`, `withdrawn-ref`, `unapproved-origin`, `proof-exchange`, then `dind-unknown`. Both dind forms contribute one distinct value. Exclude only `withdrawn-ref` and `dind-unknown` from the six `c1008-retirement.sh` reason checks. Keep `RecycleOriginMoved reason=withdrawn-ref` in `C1609HostProof.cs` and the `request`, `response`, `binding`, `freshness`, `digest`, `record` pairs. The diff must preserve the worktree, publication, stash, backup, four literal targets in order and absence procedure.

### Guard inventory

These are the safety decisions in the new guidance. R-1 retains the existing contracts. There are no new executable removal guards.

| Guard | Plan and required decision | Control |
|---|---|---|
| G-1 | D-1/V-1. The preview refusal routes to the audited retired-temp procedure from the diagnosis table. | PC-1 |
| G-2 | D-1/V-1. The Apply form matches the scanner. Literal status zero still denotes refusal and the reason alone cannot identify disposable data. | PC-2 |
| G-3 | D-1/V-1. One fresh preview, Apply only on Ready, then Debug on persistent refusal. `--accept-listed-loss` cannot waive this diagnosis. | PC-3 |
| G-4 | D-2/V-2. Require the inner audit for this refusal only under retired-temp authority after zero work and all-state reference checks, before any removal. | PC-4 |
| G-5 | D-2/V-2. Use the inspected mount of `antiphon-runner-temp_dind-data` offline, read-only, without following links. No restart, inner edits or prune. | PC-5 |
| G-6 | D-2/V-2. Record the operation, outer identity, empty `containers/` and every `volumes/<id>/_data` tree including hidden entries. Keep evidence outside the targets without secrets. | PC-6 |
| G-7 | D-2/V-2. Require positive evidence for every payload linking it to a finished disposable fixture. Empty containers plus no Git cannot establish disposability. Neither can a PostgreSQL marker. | PC-7 |
| G-8 | D-2/V-2. Any inner `.git` of any type independently requires stopping and retaining the volumes. | PC-8 |
| G-9 | D-2/V-2. Stop and retain on container entries, links, unexpected mounts or stores, unreadable evidence, unknown ownership or potentially valuable data. | PC-9 |
| G-10 | D-2/V-2. A receipt-less preview qualifies only under the [lifecycle exemption](../../docker-stack.md#crash-resume-after-sigkill-card-1956). Require that link and condition in the fallback. | PC-10 |
| G-11 | D-2/V-2. Preserve the refusal and existing receipt. After proven absence require audited Close for `Applying`, `Partial`, `PartialRefused` or a `Refused` receipt with any effect or intent. | PC-11 |
| G-12 | D-2/V-2. Manual removal leaves gate 9 incomplete. After reconciliation and proven absence, even already-absent cleanup needs a fresh Ready token. Retained volumes block deployment. | PC-12 |

### Positive controls

**12 guards, 12 mapped, 0 missing, 0 duplicate PC maps.** Each row is one variant `a`, one parameterless case. All are `higher-tier-required` (`binding-missing`), **binding required after Code**. At confirmed O and landed L bind the unique replacement, preimage, hashes, phase commands, case and first failing assertion per the [mechanical contract](../../mechanical-pc-contract.md). Only `docs/docker-stack.md` changes per variant. Tests, scripts and all other clauses stay fixed. Use the labels below as assertion messages.

| PC | Compiling defect and why it reaches the assertion | Exact detecting filter | Sole red |
|---|---|---|---|
| PC-1 | Move the dind row into prose immediately below the table. Keep both strings, order and link so the distinct list still matches. | `/*/*/DockerStackDocumentationTests/Temp_retirement_trusted_origins_registry_is_documented` | `c2439-diagnosis-row` finds 0 linked rows, expected 1. |
| PC-2 | Change only the Apply example from `status=0` to `status=2`. The preview cell, link and reasons survive. | `/*/*/DockerStackDocumentationTests/Temp_retirement_trusted_origins_registry_is_documented` | `c2439-apply` misses the scanner's status-zero form. |
| PC-3 | In the dind row allow Apply without Ready. Leave the generic gate 9 row and retry count intact. | `/*/*/DockerStackDocumentationTests/Temp_retirement_trusted_origins_registry_is_documented` | `c2439-ready` misses the Ready-only condition. |
| PC-4 | Move the complete dind precondition below the four removals. Its text survives in the fallback. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-before-removal` finds no prior audit. |
| PC-5 | Change the inner inspection to read-write. Keep the correct mount and the other restrictions. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-read-only` misses read-only inspection. |
| PC-6 | Exclude hidden entries only from the inner tree inventory. Keep both paths and the evidence destination. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-inventory` misses hidden entries. |
| PC-7 | Accept known ownership alone for a payload with empty containers and no Git. Drop the requirement to prove the fixture finished and was disposable. Keep the inventory and stop list. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-provenance` misses disposal proof for every payload. |
| PC-8 | Narrow the Git stop to directories. Keep the literal `.git` and all outer work checks. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-git` misses the any-type stop. |
| PC-9 | Remove only unexpected mounts from the mandatory stop list. Leave the link ban and every other stop intact. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-retain` misses the unexpected-mount stop. |
| PC-10 | Exempt every receipt-less preview unconditionally. Keep the lifecycle link and its destination intact. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-lifecycle` misses conditional eligibility. |
| PC-11 | In the Refused case change “any effect or intent” to “any effect”. The other Close cases and command survive. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-close` misses the outstanding-intent case. |
| PC-12 | Reuse the refused operation's token for already-absent cleanup. Keep the original failure, reconciliation and gate 9 text elsewhere. | `/*/*/DockerStackDocumentationTests/Retired_temp_cleanup_and_retirement_gates_match` | `c2439-fresh` misses the new Ready token. |

Code runs V/R only. Review judges ordinary evidence and pending controls before land. Post-land SourceLanding Mutation runs all 12 separately against L with the [method-only driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) on `tests/Antiphon.Tests.Invariants`, Min 1. For each, run green baseline, break, observe named red, restore exact bytes and rebuild green. Require one execution per phase, exits 0/1/0, passes 1/0/1, failures 0/1/0, no skips or companions. A lookup exception, unrelated failure, stale build or wrong roster earns no credit.

Use local inherited children and fresh phase builds and results. Record the actual runbook input identity alongside build provenance since the test reads Markdown at runtime. Keep TRX, logs, receipts and restoration evidence in the assigned external root. No snapshot commit or push.

### Out of scope

No classifier, script, authority, removal command, rollout, live-volume or CARD-2438 changes. These are documentation witnesses. The investigation supplies examples. The incident stage remains unknown. Repeating the scan for outside writes on owned paths would add complexity under CARD-2590. See Known issues.

### Existing tests affected

Only `DockerStackDocumentationTests` changes. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) selects `TestFixtureCleanupGuardTests` and [derived readers](../../../tests/derived-impact-index.json), including `VolumeRetirementApplyGateTests`, for rc. Leave `VolumeRetirementContentTests` untouched. No migrations, public DTOs or routes, operation labels, remote script functions or statement budgets change.

### Cost

- **Ordinary V/R floor (Code) = 4 + 4 = 8 minutes.** Keep the two-minute expected execution per SHA above. Reserve four minutes per row in EstimatedMinutes, rounding up twice the 105 s paired p95. One flag sets three minutes each for build and driver because twice the slower build p95 is 170 s. Per invocation allow four minutes charged and 15 minutes wall, including 11 minutes of admission headroom from twice 315 s. Default total `max(30, 2 × 8 + 10)` is 30 minutes, also 30 for either selected row. Use the single-row override below.
- **PC floor (Mutation) = 72 minutes.** Allow two minutes per exact-filter phase including forced build, assembly setup, discovery and execution, using the same paired proxy with rounding room for the small edit and restore. Three phases per PC cost six minutes. PC-1 to PC-3 cost 18 minutes and PC-4 to PC-12 cost 54. **Combined floor = 80 minutes**, plus five minutes for discovery of omitted controls and reporting. Exclude authoring, binding, cold launcher setup, slot waits and retries. Run the cycles separately. Under R1, route any selection, batch or run expected or observed over 30 minutes to Debug with run ID, host/load, SHA, filter and phase timings. This includes a combined battery.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams), 1–4.** Both cases start 0/0/0 children in setup/body/teardown including launcher descendants, zero spawn seconds on Linux or Windows. One assembly sweep, roster and root discovery per host. Read final tracked state directly. V-2 needs one runbook (~270 kB). V-1 needs that file and three emitter sources (~178 kB combined). No fixture history or infrastructure. [Historical pre-move class maxima](2026-11-26-card-2082-class-timing.md#L226) were 0.102 s Windows and 0.184 s Linux rounded up. Keep the provisional sampling plan above.
- **5–8.** File contents decide each result in process. No CLI replay, command-count assertions, product deadline, fake clock, polling or sleeps. Reuse raw lines for table and gate checks, folding the same text for prose. Read each emitter once. Fixed checks on bounded sections scale linearly with file size. Keep the six existing script checks fixed in number. Time each local read with `TestTrace.Span` and retain phase timings with the row. The synchronous reader has no per-read cancellation. Bound it by the driver and report missing spans as unknown and unattributed time as remainder.
- **9–12.** The pair owns independent strings and may overlap without a process limiter. One build and host serve both methods per SHA, two verified builds across the commits, at most one cold start with native intermediate reuse. No Unit shards or additional callers. Pairing avoids two separate builds versus one per method per SHA, about 170 s at the build p95. Credit zero measured minutes saved pending comparable runs. No missing test seam or blocking budget gap.

### Checkpoints

totalTimeoutMinutes: 4
totalTimeoutOverrideReason: CARD-2439 single row near twice measured proxy p95

**Any lane**, default placement. Run CP-1 after pushing S1 and CP-2 after pushing S2. Use the assigned worktree at the corresponding clean committed HEAD. The build labels distinguish the two receipts. Use native `bin/` and `obj/`.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2439-dind-retirement-recovery-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 3m --total-timeout 4m --hard-wall-timeout 15m --total-timeout-override-reason "CARD-2439 single row near twice measured proxy p95"
```

Replace CP-1 with CP-2 only after the two intended failures. On exit 75 continue `scripts/antiphon checkpoints wait --run <run-id> --expected-source-sha <same-sha>` to completion. Exit 4 means unrun. Keep each unedited CHECKPOINT line, report and fresh `rows/<CP-n>/run.trx`. Require clean source and verified builds, exactly one result for each named method, no extra prefix matches or skips. Min counts executed results. Only the two missing-document assertions above count as red.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2439-red/` | dind-red | `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/(Temp_retirement_trusted_origins_registry_is_documented*)\|(Retired_temp_cleanup_and_retirement_gates_match*)` | V-1, V-2 | 2 executed, both fail on missing diagnosis and audit respectively | 2 | 4 |
| CP-2 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2439-green/` | dind-green | `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/(Temp_retirement_trusted_origins_registry_is_documented*)\|(Retired_temp_cleanup_and_retirement_gates_match*)` | V-1, V-2, R-1 | 2 passed, 0 failed or skipped | 2 | 4 |
