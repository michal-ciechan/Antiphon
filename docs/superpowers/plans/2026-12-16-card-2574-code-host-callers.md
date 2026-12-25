# CARD-2574 GitHub HTTP caller attribution

Extend the [HTTP measurement baseline](2026-12-16-card-2574-code-host-metrics.md) across the review application and the GitHub adapter. Group requests by the operation responsible for each send, including nested owner lookups and calls made through callbacks. Keep the four instruments and their existing labels. Add a bounded caller label. Use a structured debug log for individual requests with a known run ID, event type and delivery UUID when available. Keep identifiers, credentials, user input and request content out of metric labels. Log only normalized routes and safe correlation fields.

Use an immutable diagnostic context scoped to the current async flow for log correlation. The GitHub adapter reads the same caller for metrics. Without this context every binding, wrapper and callback would need to carry correlation through unrelated business contracts. Keep it out of host targets, routing, cache keys and persisted state. Preserve HTTP sends, body reads, failure translation and cancellation. Leave call reduction, the operator page, refresh budgets and durable state to subsequent slices.

### Checkpoints

Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-16-card-2574-code-host-callers.md --after S1 --expected-source-sha <committed SHA>` for the witnesses and S2 for the implementation. CP-3 and CP-4 cover the three affected path-glob guards.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-callers-red/` | red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 9 missing caller and log assertions fail, 67 pass | 76 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2574-callers-green-rw-cp-2/` | green | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 76 passed | 76 | 14 | false |
| CP-3 | S2 | tests/Antiphon.Tests -> bin-c2574-callers-green/ | guards | `/*/Antiphon.Tests.Invariants/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-2 | 14 passed | 14 | 2 | false |
| CP-4 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2574-callers-cleanup/` | guards | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 passed | 1 | 2 | false |

### Verification

- V-1 checks intake, nested owner reads, direct reuse of the conditional cache and unscoped attribution on all four instruments.
- V-2 distinguishes the fix verifier from a direct comment listing and checks attribution when GitHub denies a checks read.
- V-3 overlaps two deliveries through the dispatcher, exercises thread sync and a write, verifies the exact metric labels and the structured log's correlation, normalization, bytes and failure outcomes. Check restoration of both outer and unscoped context.
- V-4 checks a throwing logger during a successful write and a transport error, including send count and independent metrics.
- V-5 scrapes the real Prometheus exporter for separate caller values without private paths or credentials.
- R-1 retains the adapter regressions including failing clocks, throwing listeners, 304s, cancellation, paged calls and bytes. Inspect all send sites, context entry and restoration, run and trigger boundaries and the label allowlist.
- R-2 checks layer boundaries, test classification and fixture cleanup. Inspect the final changed-path selection and OS witness declaration.

## Performance budget

Server unit cases use in-process handlers and deterministic ordering without sleeps or process starts. Thread sync stops on a posting-login failure before database access. Reuse the existing single isolated TestServer for the exporter. No new timeouts or external calls. Expect seconds of test work and one server build per phase, shared by the green adapter and layer/category rows. The baseline plan's 14 minute cold build and 2 minute guard estimates are provisional, with no measured p95. Collect this slice's slot, build, test and TRX timings in `.antiphon/checkpoints/` for CARD-2574. Keep default finite broker and execution bounds.

### Pending for SourceLanding Mutation

- PC-1 (V-1) omit intake attribution, flatten owner lookups into intake or split the ETag cache by caller.
- PC-2 (V-2) drop fix-check attribution or suppress checks labels on HTTP errors.
- PC-3 (V-3) use shared mutable correlation, lose the parent on scope exit, remove the run or delivery ID, expose a raw event value, attach identifiers to labels or omit GraphQL or write attribution.
- PC-4 (V-4) allow a logging exception to escape on completion or disposal, or let it suppress measurements.
- PC-5 (V-5) drop the caller dimension from the exporter.
