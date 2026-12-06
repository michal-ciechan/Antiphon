# CARD-2301 F1 round three verification

This round starts at a890df4d84a21dfc1e2aa0b327b26a9aa6f4810e. The original Code task and landing owner is 51c3eca3-75a3-4b2e-ac85-e74af2af2364. The [investigation](../../investigations/2026-12-06-restart-planner-timeout-credit.md) records the earlier production timeout witness.

A stopped chunk earns restart credit when the run identity agrees across its sources and positive evidence survives the reduction. A terminal failure requires an attributable later successful execution to clear it. The Impact selector witnesses cover independent run identity, partial restoration, two timing copies, unreadable or ambiguous summaries, and complete identities in torn summaries. The evidence table covers the five-source status product and verifies the later-success boundary.

## Performance budget

The changed files use portable parsing and the existing link-checked filesystem calls. The planner does not participate in startup. The named adjacent classes protect the stopped seed reader, the nightly output contract, the live lane, and the declared test-selection and fixture-custody invariants. The scope is bounded to those classes and the changed planner tests. Previous measurements were two minutes for the planner row, thirteen minutes for the Antiphon.Tests row and one minute for the invariant row, including builds. Use one isolated build per final project. Fixture roots belong to each test and the evidence product runs in process. Checkpoint reports retain build and slot time, and TRX retains each case duration. The estimates come from the prior Code and Review rows and are provisional rather than a measured p95. This round changes no test or checkpoint timeout. The standalone checkpoint commands are the fallback for the serving API's HTTP 422 on plan admission.

### Manual acceptance

- A. A valid neighboring seed conflicts with the independently resolved legacy directory. Refuse before writing any artifacts.
- B. The original failure seed survives a partial restore and the Impact selector schedules one execution.
- C. The bound sibling timeout survives an older running primary and the Impact selector schedules one execution.
- D. Duplicate summary keys and invalid UTF-8 each withhold credit and schedule one unrun execution.
- E. A complete foreign run ID after the bulk summary fields refuses before writing any artifacts.
- Parity. Compare compiled master and candidate on the original unaffected fixtures, the 456-chunk input, the one-shot watcher and fixed-clock observer. Verify the old reader accepts the new additive seed fields and that the 33 MiB summary retains its failure.
- Source. Check fresh TRX class and method identities, validate source-bound receipts, and verify the pushed ref, evidence diff and fetched-master merge tree.

The added selector witnesses run red against the pre-fix production code in a separate red checkpoint. The final rows below are the closed green set. SourceLanding Mutation owns any positive controls after Code and Review.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2301-r3-final/` | planner | `/*/Antiphon.Tests.Scripts/QualificationRestartTests/*` | A, B, C, D, E | All planner cases and the evidence product, 0 failed | 27 | 3 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2301-r3-final/` | compatibility | `/*/*/(RcStoppedRunSeedTests*)\|(NightlyCoreGoldenTests*)\|(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)\|(LiveLaneRunnerTests*)/*` | Stopped seed reader, nightly output, test selection, live lane | All five classes and C2082_Repository_readers_belong_to_the_invariant_namespace, 0 failed | 76 | 13 |
| CP-3 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2301-r3-final/` | fixture-custody | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | Fixture custody | Fixture cleanup invariant, 0 failed | 1 | 1 |
