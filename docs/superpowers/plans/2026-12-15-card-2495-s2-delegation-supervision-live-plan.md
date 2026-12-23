# CARD-2495 slice 2: Delegation and Supervision live

Second task of CARD-2495 (slice 1: `99a2fbd47`, plan `2026-12-15-card-2495-orchestration-sections-live-plan.md`). Built on
CARD-2494 (`36531fc2c`), which touched the same registration files. A section moves to live with `AddLiveOptions<T>()` and a
`SettingKeys.LiveSections` entry once every reader takes `.Value` per use, per scope or per job run; a key read once stays in
`SettingKeys.RestartKeys`. This slice also settles the slice-1 Review advisory (Review 841e5401 A-1) on `ExpectationWatchdog:Timing`.

## Reader audit

Readers were enumerated by `grep -rlE 'DelegationSettings\b|SupervisionSettings\b' server src` (108 and 45 files; no reader
outside `server/`), the sub-section types (`DeliveryVerificationSettings`, `PolicyRefreshSettings`, `ApiErrorRecoverySettings`, ...)
and direct configuration reads (`"Delegation:` / `"Supervision:`: only the binding and the deprecated
`Supervision:FreshAfterResumeFailures` startup warning). Lifetimes come from the registrations in `server/Composition`.

### Per scope or per request (live once the options are live, no change)

Every scoped service copies `.Value` in its constructor, once per scope: `AgentControlService`, `AgentService`,
`AgentSessionLaunchComposer`, `AgentSessionService`, `AgentSupervisorService`, `AgentTaskCheckService`, `AgentTaskDispatcher`,
`AgentTaskLandMonitorService`, `AgentTaskLandNotificationService`, `AgentTaskLandService`, `AgentTaskPipelineStatusService`,
`AgentTaskService`, `AppHostWatchdogStateAttentionService`, `AttentionService`, `AwayDigestProjection`, `CardDiagnosisSweep`,
`CardService`, `CheckCompactionContinuationService`, `CheckInterpreterProvisioner`, `ComplexityChainService`,
`ComplexityRoutingService`, `DelegateCheckProbe`, `DelegationOpenGate`, `DelegationWorktreeService` (also a monitor),
`DiagnoseProvisioner`, `DiagnoseService`, `DispatchConcurrencySettingsService`, `HerdrLane`/`HerdrSupervisionStateService`,
`HostBudgetService`, `LegacyCheckNotePublicationService`, `ModelAvailability`, `OrchestratorInstructionsSnapshotBuilder`,
`OrchestratorService`, `OutputDistillationService`, `OutputDistillerProvisioner`, `ParkedMessageSweepService`, `ProjectService`,
`ProjectSetupService`, `RefOnlyDesktopProvisioner`, `RemoteControlModalWatchService`, `RemoteControlRecoveryService`,
`RemoteWorkspaceService` (also a monitor), `RolePolicyReadService`, `RunnerDefaultSettingsService`, `SessionHealthService`,
`SettlementSyncRecoveryService`, `SpecialistExecutionEvidenceReader`, `SpecialistRequestService`, `StandingSpecialistHealthService`,
`StandingSpecialistRoutingService`, `StandingSpecialistSeatService`, `WorkspaceSlotReleaseService`, `WorktreeHealthService`, and
the scoped `ExpectationWatchdogService` factory (which builds `ExpectationSnapshotReader` per scope). The endpoints
(`CardEndpoints`, `OrchestratorInstructionsEndpoints`, `SessionRunnerEndpoints`, `AgentTaskEndpoints`) read per request. The static
helpers (`BlockedNote`, `CeilingHoldFacts`, `CheckSchedule`, `DelegationReportFormatter`, `TaskDeadlinePolicy`, ...) take the value
their caller passes. `DispatchConcurrencyPolicy.ImportSeed` imports `MaxOpenTasks`/`RolePolicy` into the database once, when no
document exists; a restart does not re-import either, and the per-scope readers (`DelegationOpenGate`, the pipeline status) read them
live.

### Singletons and hosted services that already read per use (no change)

`RepositoryLeaseWaiters`, `GrokRulesRefreshService`, `OrchestratorInstructionsService`, `ProviderWaitWarningWriter`,
`AgentReportStore`, `WorkspaceSlotRoleGate` (monitor), `AgentTaskLandMonitorHostedService` (per loop), `CompletionNoteWorkHostedService`,
`OrchestratorInstructionsHostedService` (per sweep), `WorkspaceSlotReleaseHostedService` (per pass),
`AgentTaskLandNotificationHostedService`, `AgentTaskReplyService`'s `GetService` reads, `AgentProtocolAdapterFactory` (passes the
`IOptions` on).

### Singletons and long-lived objects that copied the value (converted to read per use)

| Reader | Lifetime | Copied | Change |
|---|---|---|---|
| `AgentTaskReplyService` | singleton | `DelegationSettings` | keeps the `IOptions`, reads `.Value` per use |
| `AreaMapLoader` | singleton | `DelegationSettings` (`AreasFileName`) | same; the cache is keyed by the resolved file path |
| `BootReplyWatchdogService` | singleton | `DelegationSettings` | same |
| `PtyDeliveryProfile` | singleton | `DelegationSettings` (ceilings) | same; caches only the probe verdict (backend, markers, reason) and builds the ceilings from `.Value` at every read, on every backend (Review 3924a055 D-1: the ceilings were built once in the constructor and only a ModernPty re-probe rebuilt them, so UnixPty and the inbox conhost kept the startup numbers) |
| `RemoteWorkspacePreparer` | singleton | `DelegationSettings` (backoff) | same |
| `SessionDeliveryProfile` | singleton | `DelegationSettings` (ceilings) | same |
| `SessionMessageQueueService` | singleton | `DelegationSettings`, `DeliveryVerification`, `ApiErrorRecovery` | same |
| `ChannelReplyDispatcher` | singleton | `DeliveryVerification` clock tolerance | same |
| `ApiErrorRecoveryService` | singleton | `SupervisionSettings`, `ApiErrorRecovery` | same |
| `CapacityRecoveryService` | singleton | `SupervisionSettings` | same |
| `HerdrStatusCorroborationService` | singleton | `HerdrCorroboration` | same |
| `OrchestratorInvestigationSweepService` | singleton | `SupervisionSettings` | same |
| `PolicyRefreshService` | singleton | `PolicyRefresh` | same |
| `QueuedInputWatchdogService` | singleton | `SupervisionSettings` | same |
| `RunnerClaudeAdapter`, `RunnerGrokAdapter` | per session (built by `AgentProtocolAdapterFactory`) | `DeliveryVerification` | same |
| `DelegationCostBackfillService` | hosted | `DelegationSettings` (`Pricing`) | same |
| `HostStatsPollService` | hosted | `MaxConcurrentTasks` (desktop capacity) | same |
| `AgentTaskDispatcherHostedService` | hosted | `DelegationSettings` (`StallDetection` per pass) | same; startup keys below |
| `AgentSupervisorHostedService` | hosted | `SupervisionSettings` (per-tick switches and sweep periods) | same; startup keys below |
| `SessionHealthHostedService` | hosted | `SupervisionSettings` (per-tick switches) | same; startup keys below |
| `AgentTaskCheckHostedService`, `AgentTaskLandSweepHostedService`, `DiagnoseHostedService`, `DiagnoseSweepHostedService`, `OutputDistillationHostedService`, `AppHostWatchdogStateHostedService` | hosted | startup switches and intervals only | keep the `IOptions`; their keys are restart keys |

### Restart keys (read once)

| Key | Reader and reason |
|---|---|
| `Delegation:Enabled` | the dispatcher, check worker and land sweep loops return at startup while it is off (off still applies at once to every per-use reader) |
| `Delegation:PollIntervalSeconds` | the dispatcher's admission and maintenance loops take their interval once |
| `Delegation:CheckEnabled` | the check worker returns at startup while it is off |
| `Delegation:CheckInterpreterEnabled` | the check worker provisions the interpreter once, at startup |
| `Delegation:LandSweepSeconds` | the land sweep's `PeriodicTimer` is built once |
| `Delegation:DiagnoseEnabled`, `Delegation:DiagnoseSweepEnabled`, `Delegation:DiagnoseSweepMinutes` | the diagnose worker and sweep return at startup while off; the sweep timer is built once |
| `Delegation:OutputDistillerEnabled`, `Delegation:OutputDistillerQueueCapacity` | the distiller worker completes its queue at startup while off; the channel is bounded once |
| `Supervision:Enabled`, `Supervision:TickSeconds` | the supervisor and session health loops return at startup while off; the supervisor timer is built once |
| `Supervision:ServerOutageCatchUpMinutes` | the `ServerBootClock` singleton takes it once |
| `Supervision:AppHostWatchdogState:Enabled`, `Supervision:AppHostWatchdogState:PollSeconds` | the AppHost watchdog state loop returns at startup while off; its timer is built once |
| `Supervision:RcWatch:Enabled`, `Supervision:RcModalWatch:Enabled`, `Supervision:RcWatch:ProbeIntervalSeconds`, `Supervision:RcModalWatch:ProbeIntervalSeconds` | the session health loop returns at startup while both are off and sizes its timer from them once (each tick still checks the switches) |

`StaleWorkingTranscript` stays restart-only (slice 1).

### `ExpectationWatchdog:Timing` (Review 841e5401 A-1)

Slice 1 left it a restart key because `AddSingleton(sp => IOptions<ExpectationWatchdogSettings>.Value.Timing)` built one copy,
while the job and the status service read `.Value.Timing` live: after an override the status digest moved and the watchdog, nudge,
response and operator delivery services kept the startup timing. Every consumer of the `ExpectationTimingSettings` service is
scoped (`ExpectationWatchdogService` factory, `ExpectationNudgeDeliveryService`, `ExpectationResponseService`,
`ExpectationOperatorDeliveryService`), so it is now registered scoped from the live options and the key is live. It leaves
`RestartKeys`.

## Slices

- S1 (red): `SettingOverridesTests.C2495_delegation_supervision_and_expectation_timing_are_live_and_their_startup_keys_need_a_restart`,
  `SettingOverridesApiTests.C2495_delegation_and_supervision_are_served_live_and_expectation_timing_is_resolved_per_scope` and the
  guard `SettingOverridesApiTests.C2495_no_long_lived_reader_keeps_a_copy_of_the_delegation_or_supervision_settings`; the slice-1 key
  test drops its `Delegation:WorkspaceSlotRoles` and `ExpectationWatchdog:Timing:QueuedMinutes` rows (now live by design).
- S2: `SectionName` on both settings types, `AddLiveOptions<DelegationSettings>()` and `AddLiveOptions<SupervisionSettings>()`,
  `LiveSections`/`RestartKeys`, the scoped timing registration, the reader conversions above, docs/settings-overrides.md.
- S3 (red, Review 3924a055 D-1): `PtyDeliveryCeilingsTests.C2495_the_ceilings_follow_a_delegation_override_made_after_construction`
  builds the profile over a swappable `IOptions<DelegationSettings>`, replaces the value after construction (the `UnixPty*`, inbox
  and `ModernPty*` keys) and asserts `Ceilings` follows. Red at `3d0501821` (UnixPty kept 43 200 / 14 400 / 86 400).
- S4: `PtyDeliveryProfile` caches only the probe verdict and builds the ceilings from `.Value` at every read; the V-3 guard also
  flags a field holding a value the sections compute (the settings-namespace return type of a public member, such as
  `PtyDeliveryCeilings`) and a readonly `int`/`long`/`double`/`bool`/`TimeSpan` field unless named with its reason
  (`PtyDeliveryProfile._localForwardsMarkers`: from the process backend, not the settings); its limits are in the test and in
  docs/settings-overrides.md.

### Checkpoints

One isolated build per After group. Class operands are unique prefixes (both class names grepped across `tests/`).
`SettingOverridesTests` has 14 methods, two with `[Arguments]` (8 + 5 cases): 25 cases; `SettingOverridesApiTests` has 11.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ApiSettings.Tests -> bin-card-2495-api-cp-1/` | s1-red | `/*/*/SettingOverridesApiTests*/(C2495_*)\|(C2496_*)` | V-1, V-2, V-3, R-1 | Combined with CP-1-settings, 6 executed; 3 failed (the three new C2495 methods); slice-1 C2495 and C2496 pass | 4 | 14 | false |
| CP-1-settings | S1 | `tests/Antiphon.Server.Settings.Tests -> bin-card-2495-settings-cp-1/` | s1-red-settings | `/*/*/SettingOverridesTests*/(C2495_*)\|(C2496_*)` | V-1, V-2, V-3, R-1 | Run the selected settings cases. Apply the combined expectation in CP-1. | 2 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Server.ApiSettings.Tests -> bin-card-2495-api-cp-2/` | s2-green | `/*/*/SettingOverridesApiTests*/*` | V-1, V-2, V-3, R-1 | Combined with CP-2-settings, 36 executed, 0 failed | 14 | 14 | false |
| CP-2-settings | S2 | `tests/Antiphon.Server.Settings.Tests -> bin-card-2495-settings-cp-2/` | s2-green-settings | `/*/*/SettingOverridesTests*/*` | V-1, V-2, V-3, R-1 | Run the selected settings cases. Apply the combined expectation in CP-2. | 22 | 14 | false |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2495b-main/` | s2-green | `/*/*/(AgentTaskMidTurnRefineTests*)\|(AreaMapLoaderTests*)\|(AttentionServiceTests*)\|(C1729LayeringGuardTests*)\|(ChannelReplyDispatcherUnitTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(DelegationCostBackfillTests*)\|(ExpectationSchedulingTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(HerdrStatusCorroborationUnitTests*)\|(HostStatsPollServiceTests*)\|(LandRefusalDeliveryWitnessTests*)\|(PtyDeliveryCeilingsTests*)\|(QueuedInputWatchdogUnitTests*)\|(RemoteWorkspacePreparerTests*)\|(ServerGitProcessTests*)\|(SessionDeliveryProfileUnitTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | Combined with CP-3-phonehome, Combined with CP-3-sessionqueue, Combined with CP-3-hosting, Combined with CP-3-agentinstructions, Combined with CP-3-capacityrecovery, Combined with CP-3-orchestrator, Combined with CP-3-boot, 0 failed | 425 | 30 | false |
| CP-3-phonehome | S2 | `tests/Antiphon.Server.PhoneHome.Tests -> bin-c2495-phonehome-cp-3/` | s2-green-phonehome | `/*/*/PhoneHomeOutageMentionTests*/*` | R-2 | Run all selected cases. Apply the combined expectation in CP-3. | 8 | 10 | false |
| CP-3-sessionqueue | S2 | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2495-sessionqueue-cp-3/` | s2-green-sessionqueue | `/*/*/SessionMessageQueuePhoneHomeDropTests*/*` | R-2 | Run all selected cases. Apply the combined expectation in CP-3. | 5 | 10 | false |
| CP-3-hosting | S2 | `tests/Antiphon.Server.Hosting.Tests -> bin-c2495-hosting-cp-3/` | s2-green-hosting | `/*/*/SessionQueueAbandonTests*/*` | R-2 | Run all selected cases. Apply the combined expectation in CP-3. | 22 | 10 | false |
| CP-3-agentinstructions | S2 | `tests/Antiphon.Server.AgentInstructions.Tests -> bin-agentinstructions-cp-3/` | s2-green-agentinstructions | `/*/*/PolicyRefreshServiceUnitTests*/*` | R-2 | Run the selected agent instruction and role policy cases. Apply the combined expectation in CP-3. | 6 | 10 | false |
| CP-3-capacityrecovery | S2 | `tests/Antiphon.Server.CapacityRecovery.Tests -> bin-capacityrecovery-cp-3/` | s2-green-capacityrecovery | `/*/*/(ApiErrorRecoveryServiceTests*)\|(CapacityRecoveryServiceUnitTests*)/*` | R-2 | Run the selected capacity recovery cases. Apply the combined expectation in CP-3. | 38 | 30 | false |
| CP-3-orchestrator | S2 | tests/Antiphon.Server.Orchestrator.Tests -> bin-card-2495-orchestrator-cp-3/ | s2-green-orchestrator | `/*/*/OrchestratorInvestigationSweepUnitTests*/*` | R-2 | Run all selected orchestrator cases. Apply the combined expectation in CP-3. | 5 | 30 | false |
| CP-3-boot | S2 | `tests/Antiphon.Server.Boot.Tests -> bin-c2495-boot-cp-3/` | s2-green-boot | `/*/*/BootReplyWatchdogServiceUnitTests*/*` | R-2 | Run all selected boot cases. Apply the combined expectation in CP-3. | 2 | 30 | false |
| CP-4 | S2 | CP-3 | s2-green | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-2 | 6 executed, 0 failed | 6 | 10 | false |
| CP-5 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2495b-inv/` | s2-green | `/*/*/(CodexBoundaryGuardTests*)\|(HerdrBoundaryGuardTests*)\|(HostedPumpCancellationGuardTests*)\|(PostgresConnectionPolicyGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | 0 failed | 23 | 10 | false |
| CP-6 | S2 | `tests/Antiphon.Server.Git.Tests -> bin-c2495b-git/` | s2-green | `/*/*/(GitIndexLockTests*)\|(ServerGitAssemblyTests*)/*` | R-2 | 0 failed | 9 | 10 | false |
| CP-7 | S2 | `tests/Antiphon.Server.Runners.Tests -> bin-c2495b-run/` | s2-green | `/*/*/(AgentProtocolAdapterFactoryTests*)\|(GrokAdapterTests*)\|(RunnerGrokAdapterTurnCompleteTests*)/*` | R-2 | 0 failed | 19 | 10 | false |
| CP-8 | S2 | `tests/Antiphon.Tests.Tui -> bin-c2495b-tui/` | s2-green | `/*/*/(RunnerClaudeAdapterTrustPromptTests*)\|(RunnerClaudeAdapterVerifiedPromptTests*)\|(RunnerStartupStaleObservationTests*)/*` | R-2 | 0 failed | 28 | 10 | false |
| CP-9 | S2 | `tests/Antiphon.Server.Core.Tests -> bin-c2495b-core/` | s2-green | `/*/*/(DelegationLeaseSettingsTests*)/*` | R-2 | 0 failed | 5 | 10 | false |
| CP-10 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2495b-sr/` | s2-green | `/*/*/(HostStatsEndpointTests*)/*` | R-2 | 0 failed | 4 | 10 | false |
| CP-11 | S3 | `tests/Antiphon.Tests -> bin-c2495b-d1r/` | d1-red | `/*/*/PtyDeliveryCeilingsTests/C2495_the_ceilings_follow_a_delegation_override_made_after_construction` | V-4 | 1 executed; 1 failed | 1 | 10 | false |
| CP-12 | S4 | `tests/Antiphon.Tests -> bin-c2495b-d1/` | d1-green | `/*/*/(PtyDeliveryCeilingsTests*)\|(SessionDeliveryProfileUnitTests*)/*` | V-3, V-4 | Combined with CP-12-settings and CP-12-apisettings, 66 cases, 0 failed; off Windows 57 executed and 9 skipped (the Windows-only `PtyDeliveryCeilingsTests` and `SessionDeliveryProfileUnitTests` methods; a skip fails a receipt row, so the Linux run is a build-slot run) | 21 | 14 | false |
| CP-12-settings | S4 | `tests/Antiphon.Server.Settings.Tests -> bin-card-2495-settings-cp-12/` | d1-green-settings | `/*/*/SettingOverridesTests*/*` | V-3, V-4 | Run the selected settings cases. Apply the combined expectation in CP-12. | 22 | 14 | false |
| CP-12-apisettings | S4 | `tests/Antiphon.Server.ApiSettings.Tests -> bin-card-2495-api-cp-12/` | d1-green-apisettings | `/*/*/SettingOverridesApiTests*/*` | V-3, V-4 | Run the selected API cases. Apply the combined expectation in CP-12. | 14 | 14 | false |

- V-1: Delegation, Supervision and `ExpectationWatchdog:Timing` keys are live; the startup keys above are not (`SettingKeys.IsLive`).
- V-2: the server serves `IOptions<DelegationSettings>` and `IOptions<SupervisionSettings>` as `LiveOptions<T>`;
  `ExpectationTimingSettings` is registered scoped and is the live options' `Timing`.
- V-3: no singleton, hosted service or hand-built long-lived reader that takes these options keeps a copy of them or of a
  sub-section (exemption: `OutputDistillationQueue`, a restart key).
- V-4: an override of a pty ceiling key (`UnixPty*`, `BriefInlineMaxBytes`, `ReplyInlineMaxChars`, `PtySingleChunkBytes`,
  `ModernPty*`) changes `PtyDeliveryProfile.Ceilings` at the next read, with no restart and no re-probe (Review 3924a055 D-1).
- R-1: the CARD-2496 guard holds (`SectionName` on both types, listed in `LiveSections`).
- R-2: `scripts/antiphon impacted-classes --range 36531fc2c..HEAD` after S2. Its table rows (kinds `layering-guard`,
  `test-lane-category`, `test-fixture-cleanup`, `statement-budgets`, `server-git-start-sites`, `codex-real-cli-boot`,
  `input-delivery-uncertainty`) and the test classes that directly cover a converted reader run in CP-3 to CP-10 (each class
  name grepped across its project: no prefix clash). Min is the method count. Not run here, owed to the nightly / rc
  qualification (unbounded shared impact): the other ~170 derived `Antiphon.Tests` classes of the capped selection and the owed
  remainder of the hub paths (`DelegationSettings.cs` 375, `SupervisionSettings.cs` 178, `SessionMessageQueueService.cs` 129,
  `AgentTaskReplyService.cs` 46 classes); measured cost for comparable sets on loaded server2 is over 45 minutes per ~50 classes
  (`PromptSubmissionMatch` class set), so the whole selection is several hours. Also owed: `tests/Antiphon.E2E`
  `OutputDistillationApplyCanaryTests` (E2E rows on server2 leave Playwright residue and have no Chromium) and the Windows filters
  (`AgentSessionServiceIntegrationTests`, `GrokDelegateEndToEndTests`, `GrokSignInRuntimeTests`,
  `SessionMessageQueueGrokPtyIntegrationTests`, `SessionMessageQueuePtyIntegrationTests`, `SessionQueueReceiptPlumbingTests`,
  E2E `AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4*`) on the native Windows lane.

PCs (pending for method-scoped SourceLanding Mutation):

- PC-1: drop `AddLiveOptions<SupervisionSettings>()` -> `C2495_delegation_and_supervision_are_served_live...` and the C2496 guard red.
- PC-2: restore `_settings = settings.Value` in `AgentTaskReplyService` (or `_verification = ...DeliveryVerification` in
  `RunnerClaudeAdapter`) -> `C2495_no_long_lived_reader_keeps_a_copy...` red.
- PC-3: drop the `Supervision:TickSeconds` `RestartKeys` entry -> `C2495_delegation_supervision_and_expectation_timing...` red.
- PC-4: register `ExpectationTimingSettings` as a singleton again -> `C2495_delegation_and_supervision_are_served_live...` red.
- PC-5: keep only `_desktopCapacity` (no `IOptions<DelegationSettings>` field) in `HostStatsPollService` -> the guard red.
- PC-6 (D-1): restore the constructor-only ceilings in `PtyDeliveryProfile` (a `PtyDeliveryCeilings _ceilings` field set once in
  the constructor and only by `ProbeAsync`, returned by `Ceilings`) ->
  `/*/*/PtyDeliveryCeilingsTests/C2495_the_ceilings_follow_a_delegation_override_made_after_construction` red, and
  `/*/*/SettingOverridesApiTests/C2495_no_long_lived_reader_keeps_a_copy_of_the_delegation_or_supervision_settings` red
  (`PtyDeliveryProfile._ceilings keeps a PtyDeliveryCeilings derived from the settings`).
