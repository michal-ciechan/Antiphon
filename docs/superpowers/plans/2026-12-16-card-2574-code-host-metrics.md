# CARD-2574 • GitHub HTTP measurement baseline

The review adapter sends REST reads, REST writes and GraphQL requests. Count each send, measure the elapsed time through the body read and count request and response body bytes. Group the two repository address forms together. Export only the HTTP method, a fixed route template and a bounded status. Retain the current cache, endpoint checks, deadlines, error translation and request sequence. No change to caller attribution, polling or storage.

### Checkpoints

Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-16-card-2574-code-host-metrics.md --after S1 --expected-source-sha <committed SHA>` for red and use S2 for green. CP-3 and CP-4 cover the three matching path-glob guards in the Code stage contract.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-red/` | red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, R-1 | 61 existing cases pass, 4 new cases fail | 65 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-green-rw-cp-2/` | green | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, R-1 | 65 passed | 65 | 14 | false |
| CP-3 | S2 | tests/Antiphon.Tests -> bin-c2574-green/ | guards | `/*/Antiphon.Tests.Invariants/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-2 | 14 passed | 14 | 2 | false |
| CP-4 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2574-cleanup/` | guards | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 passed | 1 | 2 | false |

### Verification

- V-1 exercises one full and one short page plus a named-repository read. Check every sample, body-read duration, UTF-8 bytes without a length header, and the exact grouping of repository-wide comments.
- V-2 checks a conditional 304, a non-success body, a failed send and caller cancellation. Cached data contributes no downloaded bytes.
- V-3 checks the separate REST write and GraphQL POST paths, including payload sizes and all labels.
- V-4 scrapes the composed Prometheus endpoint after a file read with a private path and ref.
- R-1 retains the existing GitHub adapter cases. Inspect all send sites and the route allowlist for raw identifiers or fallback labels.
- R-2 checks layer edges, test categorization and fixture cleanup for the changed paths.

## Performance budget

Server unit tests use in-process handlers and a fake clock. One isolated TestServer exercises the exporter registration and route. No external network, process starts in the new cases, database or new timeouts. Expect seconds of test work. The provisional cold build estimate follows the CARD-2501 sibling row (784 s p90), with one shared green server build. Collect both runs' slot, build, row and TRX times under `.antiphon/checkpoints/` for CARD-2574. No measured p95 yet.

### Pending for SourceLanding Mutation

- PC-1 (V-1) split the repository aliases, omit a page, stop timing at headers or count characters.
- PC-2 (V-2) count cached bytes on 304 or skip failed sends.
- PC-3 (V-3) suppress either POST path or omit request bytes.
- PC-4 (V-4) remove the server meter registration.
