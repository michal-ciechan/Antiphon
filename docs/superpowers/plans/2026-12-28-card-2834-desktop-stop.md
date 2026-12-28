# CARD-2834 first desktop stop

Code 6ef17fcc starts at `31f53d807823bca7151b620f08d03caf73054b0e`. The card and Code brief supply the acceptance cases. No separate TestDesign or numbered controls were supplied.

## Verification

- V-1 delays an active or terminal first stop until after a real same-id resume. Test both request and reply delay, and a late transport failure. Only the generation originally read may be killed, written, disposed or announced.
- V-2 waits for a resume of the second stalled session inside the first stop. Only the first entry ends. Also delay the second successful reply across resume to exercise the final write independently. A fresh scan must also spare the replacement.
- V-3 refuses an unsupported runner without either kill and raises one visible notice per session.
- R-1 covers same-generation success, false, thrown and canceled stops, canceled-turn rearming, stall storage, task settlement and delivery recovery.
- R-2 covers matching impact globs, the generated index, parallel repository invariants, policy, mechanical contract, platform and layering. Check the analyzer build, evidence-diff, merge-tree and Windows obligations.
- R-3 traces ID-only callers, runner routes and the operator action by inspection, including overlap with CARD-2828 and CARD-2144.

## Performance budget

Use the shared PostgreSQL template and isolated clones for competing scopes, one session per stop and two for ordering. Resume in the stop callback, with a fixed scan clock. New cases need zero child processes or sleeps. Provisional estimates below cover cold builds (10 minutes for the main graph) and execution. The reply class has a 562 s roster estimate, canceled turns 181 s. CP-6 scans the open set of repository policies and compiled metadata in the main project's Invariants namespaces. Share one main build across green rows. Use the brief's 3600 s ceiling for the busy host and keep case deadlines unchanged. Collect wall times and TRX in the task checkpoint folders, with uninstrumented phases unknown. No full lane.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | before | `/*/*/AgentSessionServiceIntegrationTests/C2834_*` | V-1, V-2, V-3 | before fix | 7 | 10 |
| CP-2 | green | tests/Antiphon.Tests | stops | `/*/*/(AgentSessionServiceIntegrationTests*)\|(RunAttemptStallDetectorTests*)\|(RunAttemptStallDetectorUnitTests*)\|(AgentSessionCancelledTurnTests*)/*` | V-1, V-2, V-3, R-1 | pass | 11 | 12 |
| CP-3 | green | CP-2 | settlement | `/*/*/AgentTaskReplyIntegrationTests/*` | R-1 | pass | 1 | 10 |
| CP-4 | green | tests/Antiphon.Server.SessionQueue.Tests | delivery | `/*/*/DeliveryFailurePageTests/*` | R-1 | pass | 1 | 5 |
| CP-5 | green | tests/Antiphon.Server.Persistence.Tests | storage | `/*/*/(Phase9RunAttemptStallStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-1, R-2 | pass | 3 | 5 |
| CP-6 | green | CP-2 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-7 | green | CP-2 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 4 | 4 |
| CP-8 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | pass | 1 | 3 |
| CP-9 | green | CP-2 | unsent | `/*/*/AgentSessionLaunchFailureTests/C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout` | R-1 | pass | 3 | 3 |
| CP-10 | green | CP-2 | live-lane | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-2 | pass | 2 | 3 |
| CP-11 | red | tests/Antiphon.Server.StandingSessions.Tests | attach-before | `/*/*/AgentAttachHerdrTests/*` | D-1 | before fix | 21 | 6 |
| CP-12 | green | tests/Antiphon.Server.StandingSessions.Tests | attach | `/*/*/AgentAttachHerdrTests/*` | D-1 | pass | 21 | 6 |
| CP-13 | green | CP-12 | switch | `/*/*/StandingSessionSwitchConcurrencyTests/*` | R-2 | pass | 1 | 5 |
| CP-14 | green | CP-2 | input | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)/*` | R-2 | pass | 5 | 6 |
| CP-15 | green | CP-4 | drop | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-2 | pass | 1 | 4 |
| CP-16 | green | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/AttentionServiceTests/*` | R-2 | pass | 1 | 5 |
| CP-17 | green | tests/Antiphon.Server.PhoneHome.Tests | mention | `/*/*/PhoneHomeOutageMentionTests/*` | R-2 | pass | 1 | 5 |
| CP-18 | green | tests/Antiphon.Server.Hosting.Tests | abandon | `/*/*/SessionQueueAbandonTests/*` | R-2 | pass | 1 | 5 |
| CP-19 | green | tests/Antiphon.Server.Runners.Tests | wire | `/*/*/SessionRunnerGenerationWireTests/*` | D-1 | pass | 10 | 4 |
| CP-20 | windows | tests/Antiphon.SessionRunner.Tests | generation | `/*/*/RunnerSessionGenerationTests/*` | D-1, R-1 | pass | 5 | 4 |
| CP-21 | green | tests/Antiphon.SessionRunner.Tests | portable-generation | `/*/*/RunnerSessionGenerationTests/(C502_V26_*)\|(C502_V27_*)` | D-1, R-1 | pass | 4 | 4 |

### Review 47947192 repair

CP-20 ran on Linux with four passes and the unmarked Windows-only C502_V25 skip. Receipt validation refused that skip. Keep the full class for Windows and collect the four portable cases in CP-21 on Linux.

D-1 uses the in-process runner and fake Herdr with a single pane. Assert the persisted start reaches a new attachment. Restart the runner with a legacy sidecar and check detach, process survival and row completion. A launched pane with no generation and a replacement attachment with a different generation must stay live. D-2 in CP-1 and CP-2 injects a transport failure before a genuine feature refusal for the same session. Check that the error reaches the operator and the single warning remains available. These cases add no shell processes, sleeps or polling. CP-10 records the original nightly cost roster impact. CP-13 through CP-18 cover the AgentControlService input-delivery-uncertainty glob.
