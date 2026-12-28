# CARD-2828 — Cancel during the final dispatch claim

The card, Code brief 58b28cbd and Review 8ccab520 note B specify this repair. Keep the final claim intact. Moving baseline capture out would split the leased Git pin and its claim, and special claims also protect released answers or specialist ownership. Bound cancellation's PostgreSQL row wait to 500 ms before reading the task. If dispatch won, release the row before taking the recipient gates and cancel the same attempt through its ordinary session stop. Otherwise keep the lock through the cancel commit. A route or tier change needs the queued revision through save, as refine already does.

## Verification design

- V-1 uses a real worktree dispatch and PostgreSQL blocker identity. Hold the waiting cancel until launch enqueue. Require one launch, one stop of that session, a stopped row, a canceled task and the same session in the response. Inspect the old behavior with the pool sweeps and a fake clock on the red commit.
- V-2 holds the row past the interactive wait. Cancel, reroute, escalate and refine must refuse clearly within two seconds and persist no edit.
- V-3 keeps an older tracked revision while another route change commits. Neither queued writer may change the winning revision or leave pending changes.
- R-1 covers the ordinary task actions, ownership, cancellation reasons, card settlement, replies and refinements.
- R-2 covers the parallel Antiphon.Tests invariant namespace, policy, generated index, cleanup, platform, mechanical contracts and layering. Classification and index consistency span the tracked tree and discovered classes. Budget eight minutes for the namespace.
- R-3 covers the task store and persistence model glob. No migration.
- R-4 covers reviewer retirement and dispatch concurrency. Check the diff selectors, evidence, merge tree and analyzer-enabled solution build at the end.
- V-4 holds the task row through the interactive deadline for card settlement, sweep and reviewer timeout. A separate database deadline exercises a refusal for each. A closed or archived card prevents dispatch under the claim, including a claim resumed after checkout. Post-close work stays eligible.
- V-5 uses the real desktop session service with in-process runner and adapter doubles. Cancel after claim commit, stop before the queue runs and stop during start. Check the generation, workspace and pool owner.
- V-6 checks the card command's distinction between a working task and a refused cancellation. Its transport runs in process.

### Cost

Reuse the assembly database and seed template, isolate schemas, and use the Git process limiter for the real checkout. Only the PostgreSQL lock observation polls. The stop and launch ports run in process. Provisional Linux estimates use the red direct build and the CARD-2802 guard estimates. Collect one green group, with the brief's 3600-second limit per row, and retain the separate admission wait. The initial CP-1 red and the method subsets for the fixture correction and stale route cases precede this green table. No mutation controls were commissioned.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | green | tests/Antiphon.Tests | launch | `/*/*/DispatchPreparationTests/*` | V-1, V-2, V-3 | pass | 10 | 7 |
| CP-2 | green | CP-1 | task-actions | `/*/*/(AgentTaskServiceIntegrationTests*)\|(AgentTaskCancelReasonTests*)\|(CardTaskSettlementTests*)\|(AgentTaskRetryLivingSessionTests*)\|(TaskSessionOwnershipTests*)\|(DefaultRunnerRerouteTests*)\|(AgentTaskRefineTests*)\|(AgentTaskMidTurnRefineTests*)\|(AgentTaskAnswerTests*)\|(AgentTaskReplyIntegrationTests*)/*` | R-1 | pass | 300 | 9 |
| CP-3 | green | CP-1 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 300 | 8 |
| CP-4 | green | CP-1 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 15 | 3 |
| CP-5 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | pass | 1 | 3 |
| CP-6 | green | tests/Antiphon.Server.Persistence.Tests | store | `/*/*/(Phase9AgentTaskStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-3 | pass | 4 | 4 |
| CP-7 | green | tests/Antiphon.Server.ReviewWeb.Tests | retirement | `/*/*/ReviewSignInApiTests/(Refresh_retires*)\|(Retirement_sweep*)` | R-4 | pass | 4 | 5 |
| CP-8 | green | tests/Antiphon.Server.DispatchConcurrency.Tests | dispatch | `/*/*/(DispatchConcurrencyDispatchTests*)\|(AgentTaskConcurrencyLimitTests*)/*` | R-4 | pass | 9 | 4 |
| CP-9 | green | CP-1 | cancel-races | `/*/*/DispatchCancellationTests/*` | V-4, V-5 | pass | 12 | 2 |
| CP-10 | green | tests/Antiphon.Tests.Scripts | close-result | `/*/*/CardCloseDeploymentPromptScriptTests/*` | V-6 | pass | 5 | 2 |
