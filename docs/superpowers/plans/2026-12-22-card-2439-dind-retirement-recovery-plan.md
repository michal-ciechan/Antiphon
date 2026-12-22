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

### Checkpoints

**Any lane**, default placement. Medium requires separate TestDesign. Add the verification design above this single table. Both prefixes resolve uniquely in the selected class. Require both methods in fresh TRX. Only the two missing-document assertions count as red.

Run once per committed slice with `scripts/antiphon checkpoints run --plan <this-plan> --rows <CP-n> --expected-source-sha <full-HEAD> --row-timeout 3m --total-timeout 4m --hard-wall-timeout 15m --total-timeout-override-reason "CARD-2439 single row near twice measured proxy p95"`. Wait through exit 75. Exit 4 means unrun.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2439-red/` | dind-red | `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/(Temp_retirement_trusted_origins_registry_is_documented*)\|(Retired_temp_cleanup_and_retirement_gates_match*)` | V-1, V-2 | 2 executed, both fail on missing diagnosis and audit respectively | 2 | 2 |
| CP-2 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2439-green/` | dind-green | `/*/Antiphon.Tests.Invariants/DockerStackDocumentationTests/(Temp_retirement_trusted_origins_registry_is_documented*)\|(Retired_temp_cleanup_and_retirement_gates_match*)` | V-1, V-2, R-1 | 2 passed, 0 failed or skipped | 2 | 2 |
