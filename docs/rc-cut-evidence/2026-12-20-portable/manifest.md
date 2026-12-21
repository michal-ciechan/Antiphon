# Linux checkpoint receipts for the 2026-12-20 rc cut

32 of 33 portable rows validated at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`. Across these rows, 2394 tests passed, 0 failed and 5 were skipped.

Desktop task `9bdb52ca` supplied the plan at `7475fbbd14ee0389d0226660f37613d5ff113074`. The 18 project groups cover the selector’s 32 filters and one derived index check. The brief counted 30 rows. This manifest accounts for every ID in the supplied table and CSV.

The Linux runner used strict source checks, strict admission hashing, analyzers and separate build slots for each driver. The 11 compiled invariant inventories contain 731 case IDs. The validator compared invariant TRX identities with the expected cases. The validation column gives the exit code on the original receipt. The pack column gives the exit code on the transferred copy with `--verify-pack`.

## Transfer

The archive is `/work/evidence/da8b1f16/portable-transfer.tar.gz`.
It contains 942528 bytes. Its SHA-256 is `226cfcf38ae427aa6e4afa9bb112a0c51a71287aff400ec397dd88ce2fb2a024`.
The checksum sidecar is `/work/evidence/da8b1f16/portable-transfer.tar.gz.sha256`.

This branch carries the Markdown reports. The archive contains the original JSON receipts, TRX files, manifests, build stamps, discovery inventories, validation output and file checksums.

After extraction, run `cd transfer && sha256sum -c SHA256SUMS`. The machine-readable manifests are `manifest.csv` and `manifest.json`. The JSON records original absolute paths and relative transfer paths. The reports retain the original Linux paths. The invariant validator reads TRX files at those absolute paths. To repeat that check away from the runner, make the copied TRX files available at the recorded paths on Linux.

## Findings

The initial inventory parser omitted five case IDs with multiline display names. The first validation of CP-invariants-antiphon.tests.invariants returned 2 for an unexpected case. Parsing full records from the original discovery logs restored two IDs in that row and three in CP-invariants-tests. Revalidation of the unchanged 296-case receipt returned 0. The archive preserves the first inventory and validator result under `original-inventory/`.

- [CP-merge-subset-antiphon.tests.checkpoints in 20261221-045026-991c](reports/20261221-045026-991c.md) returned 2 for the project and 2 for validation. The row produced no TRX. `CHECKPOINT SOURCE INVALID reason=report_failed sourceMode=strict`.
  The strict inventory refused the hard-linked npm esbuild binaries before compilation. No test ran. The refusal log is `receipts/20261221-045026-991c/builds/bin-9bdb-l-tests-checkpoints/build.log`. The ignored dependency cache and native build caches were staged outside the checkout for subsequent groups and restored after the runs.
- [CP-merge-subset-antiphon.tests.checkpoints.contracts in 20261221-055526-c5fd](reports/20261221-055526-c5fd.md) returned 0 for the project and 0 for validation. The TRX is `receipts/20261221-055526-c5fd/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx`. `CHECKPOINT SOURCE VALID source=f7201d37f7ac3a994164026e3bc4c2aa92e5abd0 rows=1 sourceMode=strict`.
  The TRX lists `windows_seal_adopts_an_overwrite_before_exit_and_keeps_a_later_write` (NotExecuted), `windows_set_clock_and_foreign_dacl_are_not_adopted` (NotExecuted), `windows_copied_old_change_time_is_adopted` (NotExecuted), `windows_sharing_violation_retries_then_adopts` (NotExecuted), `windows_confined_build_leaves_use_app_host_unset` (NotExecuted).

The five skips are Windows-only tests listed in the pinned WindowsUnitSkipRoster. They pass the repository placement check and remain findings under this brief. The Windows selector includes the four OutputCleanupContractTests methods. It omits CheckpointOutputConfinementTests.windows_confined_build_leaves_use_app_host_unset. Check the native Windows evidence separately.

The first Checkpoints row stopped on refusal as directed. A recovery would require a fresh output directory and the original filter, minimum of 10, strict settings and source pin. Set aside the ignored npm cache before that run to avoid the esbuild hard links. No test assertion failed.

The nine-row Antiphon.Tests group took 37m27s including a 9m43s build and source check. This exceeds the 30-minute performance review threshold. Individual timings appear in its report.

## Row results

The JSON and TRX paths below are relative to the extracted `transfer/` directory. Each run ID links to its original Markdown report.

| Row | Passed | Failed | Skipped | Validation | Pack | Run | Receipt | TRX |
|---|---:|---:|---:|---:|---:|---|---|---|
| `CP-invariants-antiphon.agents.pty.tests` | 16 | 0 | 0 | 0 | 0 | [20261221-050436-4ea3](reports/20261221-050436-4ea3.md) | `receipts/20261221-050436-4ea3/report.json` | `receipts/20261221-050436-4ea3/rows/CP-invariants-antiphon.agents.pty.tests/run.trx` |
| `CP-invariants-e2e` | 2 | 0 | 0 | 0 | 0 | [20261221-050732-aed5](reports/20261221-050732-aed5.md) | `receipts/20261221-050732-aed5/report.json` | `receipts/20261221-050732-aed5/rows/CP-invariants-e2e/run.trx` |
| `CP-invariants-antiphon.gitinprocess.tests` | 3 | 0 | 0 | 0 | 0 | [20261221-051406-14e7](reports/20261221-051406-14e7.md) | `receipts/20261221-051406-14e7/report.json` | `receipts/20261221-051406-14e7/rows/CP-invariants-antiphon.gitinprocess.tests/run.trx` |
| `CP-invariants-antiphon.markdownpdf.tests` | 1 | 0 | 0 | 0 | 0 | [20261221-050301-afaa](reports/20261221-050301-afaa.md) | `receipts/20261221-050301-afaa/report.json` | `receipts/20261221-050301-afaa/rows/CP-invariants-antiphon.markdownpdf.tests/run.trx` |
| `CP-invariants-messaging` | 3 | 0 | 0 | 0 | 0 | [20261221-051807-5944](reports/20261221-051807-5944.md) | `receipts/20261221-051807-5944/report.json` | `receipts/20261221-051807-5944/rows/CP-invariants-messaging/run.trx` |
| `CP-invariants-antiphon.ptyhost.tests` | 4 | 0 | 0 | 0 | 0 | [20261221-052540-5e6a](reports/20261221-052540-5e6a.md) | `receipts/20261221-052540-5e6a/report.json` | `receipts/20261221-052540-5e6a/rows/CP-invariants-antiphon.ptyhost.tests/run.trx` |
| `CP-invariants-antiphon.resilience.tests` | 2 | 0 | 0 | 0 | 0 | [20261221-052724-e1ed](reports/20261221-052724-e1ed.md) | `receipts/20261221-052724-e1ed/report.json` | `receipts/20261221-052724-e1ed/rows/CP-invariants-antiphon.resilience.tests/run.trx` |
| `CP-invariants-antiphon.server.git.tests` | 3 | 0 | 0 | 0 | 0 | [20261221-053602-5f2c](reports/20261221-053602-5f2c.md) | `receipts/20261221-053602-5f2c/report.json` | `receipts/20261221-053602-5f2c/rows/CP-invariants-antiphon.server.git.tests/run.trx` |
| `CP-invariants-sessionrunner` | 48 | 0 | 0 | 0 | 0 | [20261221-054720-e395](reports/20261221-054720-e395.md) | `receipts/20261221-054720-e395/report.json` | `receipts/20261221-054720-e395/rows/CP-invariants-sessionrunner/run.trx` |
| `CP-invariants-antiphon.tests.invariants` | 296 | 0 | 0 | 0 | 0 | [20261221-054953-bef3](reports/20261221-054953-bef3.md) | `receipts/20261221-054953-bef3/report.json` | `receipts/20261221-054953-bef3/rows/CP-invariants-antiphon.tests.invariants/run.trx` |
| `CP-invariants-tests` | 353 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-invariants-tests/run.trx` |
| `CP-merge-subset-antiphon.agents.pty.tests` | 20 | 0 | 0 | 0 | 0 | [20261221-050436-4ea3](reports/20261221-050436-4ea3.md) | `receipts/20261221-050436-4ea3/report.json` | `receipts/20261221-050436-4ea3/rows/CP-merge-subset-antiphon.agents.pty.tests/run.trx` |
| `CP-merge-subset-e2e` | 8 | 0 | 0 | 0 | 0 | [20261221-050732-aed5](reports/20261221-050732-aed5.md) | `receipts/20261221-050732-aed5/report.json` | `receipts/20261221-050732-aed5/rows/CP-merge-subset-e2e/run.trx` |
| `CP-merge-subset-antiphon.gitinprocess.tests` | 125 | 0 | 0 | 0 | 0 | [20261221-051406-14e7](reports/20261221-051406-14e7.md) | `receipts/20261221-051406-14e7/report.json` | `receipts/20261221-051406-14e7/rows/CP-merge-subset-antiphon.gitinprocess.tests/run.trx` |
| `CP-merge-subset-messaging` | 2 | 0 | 0 | 0 | 0 | [20261221-051807-5944](reports/20261221-051807-5944.md) | `receipts/20261221-051807-5944/report.json` | `receipts/20261221-051807-5944/rows/CP-merge-subset-messaging/run.trx` |
| `CP-merge-subset-antiphon.migrations.tests` | 28 | 0 | 0 | 0 | 0 | [20261221-052004-68e5](reports/20261221-052004-68e5.md) | `receipts/20261221-052004-68e5/report.json` | `receipts/20261221-052004-68e5/rows/CP-merge-subset-antiphon.migrations.tests/run.trx` |
| `CP-merge-subset-antiphon.resilience.tests` | 60 | 0 | 0 | 0 | 0 | [20261221-052724-e1ed](reports/20261221-052724-e1ed.md) | `receipts/20261221-052724-e1ed/report.json` | `receipts/20261221-052724-e1ed/rows/CP-merge-subset-antiphon.resilience.tests/run.trx` |
| `CP-merge-subset-antiphon.server.agenttui.tests` | 3 | 0 | 0 | 0 | 0 | [20261221-053218-4c22](reports/20261221-053218-4c22.md) | `receipts/20261221-053218-4c22/report.json` | `receipts/20261221-053218-4c22/rows/CP-merge-subset-antiphon.server.agenttui.tests/run.trx` |
| `CP-merge-subset-antiphon.server.git.tests` | 11 | 0 | 0 | 0 | 0 | [20261221-053602-5f2c](reports/20261221-053602-5f2c.md) | `receipts/20261221-053602-5f2c/report.json` | `receipts/20261221-053602-5f2c/rows/CP-merge-subset-antiphon.server.git.tests/run.trx` |
| `CP-merge-subset-antiphon.server.hosting.tests` | 22 | 0 | 0 | 0 | 0 | [20261221-053803-2934](reports/20261221-053803-2934.md) | `receipts/20261221-053803-2934/report.json` | `receipts/20261221-053803-2934/rows/CP-merge-subset-antiphon.server.hosting.tests/run.trx` |
| `CP-merge-subset-antiphon.server.persistence.tests` | 35 | 0 | 0 | 0 | 0 | [20261221-054233-0bd8](reports/20261221-054233-0bd8.md) | `receipts/20261221-054233-0bd8/report.json` | `receipts/20261221-054233-0bd8/rows/CP-merge-subset-antiphon.server.persistence.tests/run.trx` |
| `CP-merge-subset-sessionrunner` | 42 | 0 | 0 | 0 | 0 | [20261221-054720-e395](reports/20261221-054720-e395.md) | `receipts/20261221-054720-e395/report.json` | `receipts/20261221-054720-e395/rows/CP-merge-subset-sessionrunner/run.trx` |
| `CP-merge-subset-tests` | 717 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-tests/run.trx` |
| `CP-merge-subset-tests-land-1` | 32 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-tests-land-1/run.trx` |
| `CP-merge-subset-tests-land-2` | 104 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-tests-land-2/run.trx` |
| `CP-merge-subset-tests-land-3` | 187 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-tests-land-3/run.trx` |
| `CP-merge-subset-antiphon.tests.checkpoints` | 0 | 0 | 0 | 2 | 2 | [20261221-045026-991c](reports/20261221-045026-991c.md) | `receipts/20261221-045026-991c/report.json` | None |
| `CP-merge-subset-antiphon.tests.checkpoints.contracts` | 241 | 0 | 5 | 0 | 0 | [20261221-055526-c5fd](reports/20261221-055526-c5fd.md) | `receipts/20261221-055526-c5fd/report.json` | `receipts/20261221-055526-c5fd/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx` |
| `CP-merge-subset-antiphon.tests.scripts` | 3 | 0 | 0 | 0 | 0 | [20261221-055320-9086](reports/20261221-055320-9086.md) | `receipts/20261221-055320-9086/report.json` | `receipts/20261221-055320-9086/rows/CP-merge-subset-antiphon.tests.scripts/run.trx` |
| `CP-merge-subset-DelegationDispatchRecoveryBoundaryTests` | 14 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-DelegationDispatchRecoveryBoundaryTests/run.trx` |
| `CP-merge-subset-ReleaseGatePlatformTests` | 3 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-ReleaseGatePlatformTests/run.trx` |
| `CP-merge-subset-RemoteScriptContractTests` | 5 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-merge-subset-RemoteScriptContractTests/run.trx` |
| `CP-cut-derived-index` | 1 | 0 | 0 | 0 | 0 | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | `receipts/20261221-060025-5dd0/report.json` | `receipts/20261221-060025-5dd0/rows/CP-cut-derived-index/run.trx` |

## Project timings

The wall time covers the checkpoint executor. Startup is the elapsed time from the driver invocation to the executor’s recorded start, rounded to the nearest second.

| Project | Run | Startup (s) | Wall time (s) | Exit |
|---|---|---:|---:|---:|
| `tests/Antiphon.Tests.Checkpoints` | [20261221-045026-991c](reports/20261221-045026-991c.md) | 8 | 191 | 2 |
| `tests/Antiphon.MarkdownPdf.Tests` | [20261221-050301-afaa](reports/20261221-050301-afaa.md) | 7 | 83 | 0 |
| `tests/Antiphon.Agents.Pty.Tests` | [20261221-050436-4ea3](reports/20261221-050436-4ea3.md) | 7 | 160 | 0 |
| `tests/Antiphon.E2E` | [20261221-050732-aed5](reports/20261221-050732-aed5.md) | 8 | 378 | 0 |
| `tests/Antiphon.GitInProcess.Tests` | [20261221-051406-14e7](reports/20261221-051406-14e7.md) | 7 | 227 | 0 |
| `tests/Antiphon.Messaging.Tests` | [20261221-051807-5944](reports/20261221-051807-5944.md) | 8 | 102 | 0 |
| `tests/Antiphon.Migrations.Tests` | [20261221-052004-68e5](reports/20261221-052004-68e5.md) | 8 | 322 | 0 |
| `tests/Antiphon.PtyHost.Tests` | [20261221-052540-5e6a](reports/20261221-052540-5e6a.md) | 8 | 90 | 0 |
| `tests/Antiphon.Resilience.Tests` | [20261221-052724-e1ed](reports/20261221-052724-e1ed.md) | 8 | 279 | 0 |
| `tests/Antiphon.Server.AgentTui.Tests` | [20261221-053218-4c22](reports/20261221-053218-4c22.md) | 8 | 211 | 0 |
| `tests/Antiphon.Server.Git.Tests` | [20261221-053602-5f2c](reports/20261221-053602-5f2c.md) | 6 | 106 | 0 |
| `tests/Antiphon.Server.Hosting.Tests` | [20261221-053803-2934](reports/20261221-053803-2934.md) | 8 | 256 | 0 |
| `tests/Antiphon.Server.Persistence.Tests` | [20261221-054233-0bd8](reports/20261221-054233-0bd8.md) | 7 | 274 | 0 |
| `tests/Antiphon.SessionRunner.Tests` | [20261221-054720-e395](reports/20261221-054720-e395.md) | 8 | 138 | 0 |
| `tests/Antiphon.Tests.Invariants` | [20261221-054953-bef3](reports/20261221-054953-bef3.md) | 7 | 195 | 0 |
| `tests/Antiphon.Tests.Scripts` | [20261221-055320-9086](reports/20261221-055320-9086.md) | 8 | 112 | 0 |
| `tests/Antiphon.Tests.Checkpoints.Contracts` | [20261221-055526-c5fd](reports/20261221-055526-c5fd.md) | 8 | 286 | 0 |
| `tests/Antiphon.Tests` | [20261221-060025-5dd0](reports/20261221-060025-5dd0.md) | 7 | 2247 | 0 |
