# CARD-2773 — Preserve terminal drafts and require a current transcript

Code task `44c57db5` starts at `8b30e71d5a7dbf615c1d37a16e4278f2f922af09`. The brief and card supply the design.

- V-1 keeps a used Failed seat with unsent input. Clearing it allows the established clean-mirror release.
- V-2 holds a Failed seat on a failed read or a reader still behind. Keep one Attention item. A successful next sweep can release with no new transcript entries. Cover the case where CARD-2767 already attempted the read.
- V-3 protects drafts at the ordinary Succeeded and Canceled idle limit, then allows retirement when clear.
- R-1 covers the existing pool, ghost and dispatch recovery boundaries. R-2 covers policy, mechanical contracts, platform guidance, layering and the derived index through the main project's parallel invariant row and additional policy cases. R-3 covers the remaining portable impacted classes after index generation. No assigned mutation controls.

Use the existing isolated PostgreSQL fixture, a two-entry completed turn, in-process runner and fake time. No per-case child starts or sleeps. Expect seconds per case on a busy host. Keep one build per green project. Keep the full Antiphon.Tests invariant namespace for guards over all tracked files and discovery, including partial classes. Its provisional estimate is eight minutes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Server.RunnerCapacity.Tests | pool-red | `/*/*/GhostSeatReleaseTests/C2773_*` | V-1, V-2, V-3 | unexpected release or kill | 6 | 3 |
| CP-2 | green | tests/Antiphon.Server.RunnerCapacity.Tests | pool | `/*/*/GhostSeatReleaseTests/*` | V-1, V-2, V-3, R-1 | pass | 30 | 3 |
| CP-3 | green | tests/Antiphon.Tests | recovery | `/*/*/(AgentTaskPoolTests*)\|(DelegationDispatchRecoveryBoundaryTests*)/*` | R-1, R-3 | pass | 100 | 8 |
| CP-4 | green | CP-3 | parallel-invariants | `/*/*.Invariants/*/*` | R-2, R-3 | pass | 50 | 8 |
| CP-5 | green | CP-3 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 15 | 3 |
