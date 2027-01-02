# CARD-2946 Specialist seats

## Verification design

The dispatch brief and card supply the acceptance criteria. Reuse the dispatcher transaction, dead-session maintenance and attention feed. No change to runner input, session stopping, schema or ordinary Reply.

- V-1. Exhausted dispatch debt fails Check, Distill and Diagnose by task role. The next Check on the same seat delivers a whole prompt and its caller gets a reading.
- V-2. The first dead-session sweep closes Blocked specialists on failed or stopped sessions. Preserve live work, runner disagreement, completed readings and ordinary blocks.
- V-3. A specialist blocked longer than ten minutes or three consecutive checks without a reading yield a single actionable feed item naming the task. Recovery clears the item.
- V-4. Preserve ordinary retained input and delivery attempts. A second sweep cannot type, kill or create another terminal event.
- R-1. Run the affected delivery, specialist, reply, check and attention classes.
- R-2. Run the repository invariant namespaces and policy guards. The repository scans need all declarations but no full test assembly.
- R-3. Resolve the final task range after refreshing the impact index. Include matching rows, an analyzer-enabled build, evidence-diff and merge-tree.

Use the existing PostgreSQL fixture, test clock or seeded timestamps and fake terminal. No real interpreter, CLI children or timeout changes. Budget 15 minutes per cold project build and short in-process cases. Run serially in groups of at most 12. The pre-fix CP-1 through CP-3 selected the C2946 methods only. Rerun these methods within their full classes at Final. CP-1 keeps analyzers on. The build-slot index driver is the only separate build.

The repository invariant is agreement between the tracked source, projects and the tests that they discover. The owning Invariants namespaces, including linked policy guards, assembly census, mechanical, platform and layering tests, cannot be bounded to individual changed classes. Budget four minutes per namespace and ten for assembly census, plus slot admission. No whole Unit lane. The Linux rows below include the matching globs in tests/impacted-classes.json. Native Windows rows stay on their own lane. No assigned mutation controls.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | green | tests/Antiphon.Tests | Antiphon | `/*/*/(CheckNoteDeliveryHandoffTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)/*` | V-1, V-4, R-1, R-2, R-3 | pass | 6 | 7 |
| CP-2 | green | tests/Antiphon.Server.TaskReply.Tests | TaskReply | `/*/*/(AgentTaskDeadSessionReconciliationTests*)\|(TerminalTaskResidueTests*)\|(BlockedReplyReportRetentionTests*)\|(AgentTaskMidTurnRefineTests*)/*` | V-2, R-1, R-3 | pass | 4 | 7 |
| CP-3 | green | tests/Antiphon.Server.Attention.Tests | Attention | `/*/*/(SpecialistSeatAttentionTests*)\|(SpecialistHealthAttentionTests*)\|(StandingSpecialistHealthPolicyTests*)\|(AttentionFeedReadsTests*)\|(AttentionServiceTests*)/*` | V-3, R-1, R-3 | pass | 5 | 7 |
| CP-4 | green | tests/Antiphon.Server.TaskChecks.Tests | TaskChecks | `/*/*/(AgentTaskCheckInterpreterTests*)\|(AgentTaskCheckRemapTests*)\|(AgentTaskCheckSweepTests*)\|(AgentTaskLivenessTests*)/*` | R-1 | pass | 4 | 7 |
| CP-5 | green | tests/Antiphon.Server.Specialists.Tests | Specialists | `/*/*/(SpecialistAttemptEvidenceTests*)\|(SpecialistFailurePolicyTests*)\|(CheckSpecialistLaunchPolicyTests*)\|(CheckInterpretationValidatorTests*)/*` | R-1 | pass | 4 | 7 |
| CP-6 | green | tests/Antiphon.Server.SessionQueue.Tests | SessionQueue | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(DeliveryWatchdogConditionalFailTests*)\|(SessionMessageQueueWedgedHeadTests*)\|(SessionMessageQueuePhoneHomeDropTests*)/*` | R-1, R-3 | pass | 4 | 7 |
| CP-7 | green | tests/Antiphon.Server.DispatchPipeline.Tests | DispatchPipeline | `/*/*/(PreDispatchFailureDeliveryTests*)/*` | R-3 | pass | 1 | 4 |
| CP-8 | green | tests/Antiphon.Server.Expectations.Tests | Expectations | `/*/*/(ExpectationDebtTests*)/*` | R-3 | pass | 1 | 4 |
| CP-9 | green | tests/Antiphon.Server.Hosting.Tests | Hosting | `/*/*/(SessionQueueAbandonTests*)/*` | R-3 | pass | 1 | 4 |
| CP-10 | green | tests/Antiphon.Server.LandDelivery.Tests | LandDelivery-10 | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | R-3 | pass | 4 | 4 |
| CP-43 | green | tests/Antiphon.Server.LandDelivery.Tests | LandDelivery-43 | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | R-3 | pass | 4 | 4 |
| CP-44 | green | tests/Antiphon.Server.LandDelivery.Tests | LandDelivery-44 | `/*/*/(LandRefusalDeliveryWitnessTests*)/*` | R-3 | pass | 1 | 4 |
| CP-11 | green | tests/Antiphon.Server.LandPublication.Tests | LandPublication | `/*/*/(AgentTaskLandNotificationRecoveryTests*)/*` | R-3 | pass | 1 | 4 |
| CP-12 | green | tests/Antiphon.Server.Persistence.Tests | Persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-3 | pass | 2 | 4 |
| CP-13 | green | tests/Antiphon.Server.PhoneHome.Tests | PhoneHome | `/*/*/(PhoneHomeOutageMentionTests*)/*` | R-3 | pass | 1 | 4 |
| CP-14 | green | tests/Antiphon.Server.ReceiptScan.Tests | ReceiptScan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | R-3 | pass | 3 | 4 |
| CP-15 | green | tests/Antiphon.Server.RunnerSettlement.Tests | RunnerSettlement | `/*/*/(PhoneHomeRollingRunnerTests*)/*` | R-3 | pass | 1 | 4 |
| CP-16 | green | tests/Antiphon.Server.Sessions.Tests | Sessions | `/*/*/(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)/*` | R-3 | pass | 2 | 4 |
| CP-17 | green | tests/Antiphon.Server.StandingSessions.Tests | StandingSessions | `/*/*/(StandingSessionSwitchConcurrencyTests*)\|(SpecialistRoleContractTests*)/*` | R-3 | pass | 2 | 4 |
| CP-18 | green | tests/Antiphon.Tests.Tui | Tests | `/*/*/(CodexCliObservationGapTests*)/*` | R-3 | pass | 1 | 4 |
| CP-19 | green | tests/Antiphon.Tests | budgets | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C1149_C1150_Statement_budgets*)` | R-3 | pass | 1 | 4 |
| CP-20 | green | tests/Antiphon.Agents.Pty.Tests | invariants-antiphon.agents.pty.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-21 | green | tests/Antiphon.E2E | invariants-e2e | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-22 | green | tests/Antiphon.GitInProcess.Tests | invariants-antiphon.gitinprocess.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-23 | green | tests/Antiphon.MarkdownPdf.Tests | invariants-antiphon.markdownpdf.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-24 | green | tests/Antiphon.Messaging.Tests | invariants-messaging | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-25 | green | tests/Antiphon.PtyHost.Tests | invariants-antiphon.ptyhost.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-26 | green | tests/Antiphon.Resilience.Tests | invariants-antiphon.resilience.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-27 | green | tests/Antiphon.Server.DesktopLegacyRelease.Tests | invariants-antiphon.server.desktoplegacyrelease.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-28 | green | tests/Antiphon.Server.Git.Tests | invariants-antiphon.server.git.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-29 | green | tests/Antiphon.Server.PhoneHome.Tests | invariants-antiphon.server.phonehome.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-30 | green | tests/Antiphon.Server.RunnerSettlement.Tests | invariants-antiphon.server.runnersettlement.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-31 | green | tests/Antiphon.Server.TaskCommits.Tests | invariants-antiphon.server.taskcommits.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-32 | green | tests/Antiphon.Server.WorktreeCleanup.Tests | invariants-antiphon.server.worktreecleanup.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-33 | green | tests/Antiphon.ServerStack.Tests | invariants-antiphon.serverstack.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-34 | green | tests/Antiphon.SessionRunner.Tests | invariants-sessionrunner | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-35 | green | tests/Antiphon.TestHarness.Tests | invariants-antiphon.testharness.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-36 | green | tests/Antiphon.Tests.AssemblyCensus | invariants-antiphon.tests.assemblycensus | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 10 |
| CP-37 | green | tests/Antiphon.Tests.Invariants | invariants-antiphon.tests.invariants | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-38 | green | tests/Antiphon.Tests.Release | invariants-antiphon.tests.release | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-39 | green | tests/Antiphon.Tests.Scripts | invariants-antiphon.tests.scripts | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-40 | green | tests/Antiphon.Tests.Tui | invariants-antiphon.tests.tui | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-41 | green | tests/Antiphon.Tests | invariants-tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 4 |
| CP-42 | green | tests/Antiphon.Tests.Scripts | index | `/*/*/DerivedImpactIndexTests/*` | R-3 | pass | 1 | 6 |
