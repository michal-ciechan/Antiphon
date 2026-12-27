# CARD-0731 — Report corrections the delegate missed

Code task `4c810dde` starts at `523937e7988c90000f8970af629fe311dfd54683`. The card and brief supply the design. The 2026-12-27 [investigation](../../investigations/2026-12-27-task-25ba704b-stuck-agent-cards.md#card-0731--partly) found a warning based on the current queue. Preserve the warning times, verdict and next stage. Use the selected report's prompt span and persist the result in existing completion evidence with the queue changes.

- V-1 covers a real mid-turn refine, fresh services after enqueue, success, Blocked and Failed. Check the note, API summary, next stage and empty terminal after a flush.
- V-2 covers full prompts before and after the report, one seen out of two, prior attempts, cancellations and unrelated replies. Exercise Claude's drained queued command and Codex and Grok user prompts.
- V-3 checks the `delegate status` warning through the compiled command.
- R-1 covers reply settlement and concurrency, catch-up, attribution, dispatcher, running checks, refinement, formatting, task service and CLI.
- R-2 covers the main project's parallel repository invariants, including discovery, mechanical contracts, platform guidance and layering, plus the remaining policy classes and impact index. The invariant scanners depend on all tracked files. Budget eight minutes for the namespace.
- R-3 covers matched globs in `tests/impacted-classes.json` and the land graph. Run the impact generator and land-graph check through the slot gate, then a final analyzer-enabled build of Antiphon.Tests. No assigned mutation controls.

## Performance budget

The new cases use the existing PostgreSQL fixture with unique session/task ids, a small temporary directory per case, a fake terminal or an in-process command transport. The compiled cases start no per-case CLI children on Linux or Windows. No sleeps or new deadlines. The empty repository has no reported paths. The two test hosts share their respective builds across rows at one SHA. Provisional costs use the first Linux red run (5m40 build and 68s for seven integration cases including startup, 1s CLI test host). Allow the brief's 3600s checkpoint limit. Capture slot wait and case durations in the checkpoint output and TRX.

CP-1 and CP-2 first ran against the test-only commit `8bc8ecc81d98ab41f18b8e69bf3e92eef88a2003` expecting missing flags and spurious warnings. Repeat at the implementation tip, then run the remaining listed classes. No Unit lane.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | green | tests/Antiphon.Tests | report | `/*/*/AgentTaskReplyIntegrationTests/C0731_*` | V-1, V-2 | pass | 7 | 7 |
| CP-2 | green | tests/Antiphon.Tests.Scripts | status | `/*/*/DelegateCommandTests/C0731_*` | V-3 | pass | 1 | 3 |
| CP-3 | green | CP-1 | settlement | `/*/*/(AgentTaskReplyIntegrationTests*)\|(AgentTaskCatchUpSettlementTests*)\|(AgentTaskSettlementRaceTests*)\|(AgentTaskRefineTests*)\|(AgentTaskMidTurnRefineTests*)\|(AgentTaskCheckSweepTests*)\|(TaskReportTurnSelectorTests*)\|(DelegationReportFormatterTests*)\|(AgentTaskServiceIntegrationTests*)\|(AgentTaskDispatcherPredicateTests*)\|(AgentTaskDispatcherWiringTests*)/*` | V-1, V-2, R-1 | pass | 150 | 12 |
| CP-4 | green | CP-2 | delegate | `/*/*/(DelegateCommandTests*)/*` | V-3, R-1 | pass | 10 | 2 |
| CP-5 | green | CP-1 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-6 | green | CP-1 | policy-impact | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)\|(ServerGitProcessTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-2, R-3 | pass | 15 | 5 |
| CP-7 | green | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-3 | pass | 2 | 4 |
| CP-8 | green | tests/Antiphon.E2E | contracts | `/*/*/(ContractSnapshotTests*)/*` | R-3 | pass | 5 | 6 |
| CP-9 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | pass | 1 | 3 |
