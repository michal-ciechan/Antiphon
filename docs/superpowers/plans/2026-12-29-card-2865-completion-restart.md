# CARD-2865 Caller notes survive a server stop

Save a TaskCompletion obligation with every reported session settlement and cancellation. Use the settlement event as identity and keep the existing snapshot, mirror-warning and transcript receipt paths. A startup query on current tasks cannot recover an earlier attempt after Reply or Retry. The sourced-result backstop has neither Blocked questions nor cancellation text. No new table, scan or migration.

## Verification

- V-1 kills a server host after SaveChanges returns from PostgreSQL and before a queue insertion. Cover Blocked and Failed with and without a profile, Succeeded and Canceled. A new host sees one saved note keyed to the event.
- V-2 checks ordinary stop, repeated startup, and another restart after one submitted UserPrompt before confirmation. Require one queue identity and the exact transcript sequence. Record EF commands for the ordinary settle including immediate reconciliation.
- V-3 stops the caller. Keep the obligation unavailable without input or false receipt.
- R-1 preserves the inspection warning, question identity, retained report, profile header, shared commit and non-session behavior.
- R-2 covers the matching impacted-classes globs and Final guards.

## Performance budget

Use one PostgreSQL clone per independent case. Seed only the two sessions, task and turns. One owned dotnet child per hard stop under ProcessSpawnLimit, about 0.6 seconds of launch cost per child on Windows plus runtime setup. Other new cases run in process. Use file notification and the real post-save interceptor, with no timing race or sleeps. Share the analyzer-enabled Final build across main rows.

The initial CP-3 produced a 74 MiB TUnit report over the 25 MiB evidence limit. CP-3 and CP-9 through CP-12 partition the same 504 cases by class and method prefix. CP-13 through CP-16 cover the four spawn-limit roster files matched by the new process limiter.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Tests | crash-red | `/*/*/TaskCompletionRestartTests/*` | V-1, V-2, V-3 | Missing durable note on unprofiled or Blocked ends | 11 | 5 |
| CP-2 | Final | tests/Antiphon.Tests | restart | `/*/*/TaskCompletionRestartTests/*` | V-1, V-2, V-3 | One prompt per available caller | 11 | 5 |
| CP-3 | Final | CP-2 | settlement | `/*/*/(PhoneHomeRollingRunnerTests*)\|(VerificationRoundSettlementTests*)\|(BlockedReplyReportRetentionTests*)/*` | R-1 | All three classes | 103 | 12 |
| CP-4 | Final | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(ServerGitProcessTests*)/*` | R-2 | Guards and Git process class | 10 | 4 |
| CP-5 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | Fixture cleanup | 1 | 3 |
| CP-6 | Final | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-2 | Both classes | 2 | 3 |
| CP-7 | Final | tests/Antiphon.Server.Persistence.Tests | store | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9AgentTaskStoreTests*)\|(Phase9AgentTaskReplyStoreTests*)/*` | R-2 | Persistence model and both changed stores | 4 | 4 |
| CP-8 | Final | CP-2 | runner | `/*/*/RunnerTaskSettlementTests/*` | R-1 | Runner settlements including unprofiled divergence | 1 | 8 |
| CP-9 | Final | CP-2 | reply-9 | `/*/*/AgentTaskReplyIntegrationTests/a*` | R-1 | Reply partition | 119 | 5 |
| CP-10 | Final | CP-2 | reply-10 | `/*/*/AgentTaskReplyIntegrationTests/(C0*)\|(C1*)\|(C2*)\|(C6*)\|(C7*)\|(Cy*)` | R-1 | Reply partition | 99 | 5 |
| CP-11 | Final | CP-2 | reply-11 | `/*/*/AgentTaskReplyIntegrationTests/C5*` | R-1 | Reply partition | 125 | 5 |
| CP-12 | Final | CP-2 | reply-12 | `/*/*/AgentTaskReplyIntegrationTests/(u*)\|(c*)\|(t*)\|(b*)\|(r*)\|(D*)\|(I*)\|(G*)\|(P*)\|(m*)\|(s*)\|(g*)` | R-1 | Reply partition | 58 | 5 |
| CP-13 | Final | CP-2 | roster-13 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-14 | Final | tests/Antiphon.Tests.AssemblyCensus | roster-14 | `/*/*/CheckpointLaneCensusTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-15 | Final | tests/Antiphon.SessionRunner.Tests | roster-15 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |
| CP-16 | Final | tests/Antiphon.Agents.Pty.Tests | roster-16 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Spawn roster | 1 | 3 |

## Positive controls

PC-1 omits the session obligation for Blocked. PC-2 omits the cancellation obligation. PC-3 restores the profile requirement on Failed and Succeeded. Each uses the exact V-1 method. The [unbound candidates](../mutations/2026-12-29-card-2865-candidates.md) await SourceLanding Mutation.
