# CARD-2495: orchestration sections live (safe readers first)

Follow-up of CARD-2467 / GitHub #264 slice 4. A section moves to live with `AddLiveOptions<T>()` and a
`SettingKeys.LiveSections` entry once every reader takes `.Value` per use; a key read once stays in `SettingKeys.RestartKeys`.
This slice converts the sections whose readers already read per use and leaves the rest restart-only, with the reason.

## Reader audit

| Section | Readers | Outcome |
|---|---|---|
| `BlockedTaskParking` | `BlockedTaskParkingService`, `TaskParkPublicationService`, `TerminalRunnerSeatReleaseService`, `AgentTaskReplyService` (`GetService` per call), `TaskParkPublicationPersistence` (passes the `IOptions` on) | Live: every read is `.Value` per call. |
| `WorkspaceAdmission` | `WorkspaceReservationJournal.AdmissionLock` (per acquire), `CardWorktreeMirrorCleanupStore` (passes the `IOptions` on) | Live. |
| `Attention` | `AttentionService`, `BlockedSeatEscalationNotifier` (scoped, copied per scope; every consumer is scoped), `SeatOccupancySampler` (per sample), `SeatOccupancyHostedService` | Live. Restart: `Attention:SeatWatchEnabled` (the loop returns at startup when off) and `Attention:OccupancySampleIntervalSeconds` (timer built once). |
| `ExpectationWatchdog` | `ExpectationWatchdogJob` (per run), `ExpectationWatchdogStatusService` (scoped, per call), `Program` (job registration), the `ExpectationTimingSettings` singleton | Live. Restart: `ExpectationWatchdog:Enabled` (the Hangfire job is registered at startup only while on; off applies at once through the job's own check) and `ExpectationWatchdog:Timing` (singleton built once). |
| `Watchdog` | `WatchdogService` (scoped per scan), `WatchdogHostedService` | Live. Restart: `Watchdog:Enabled` (the loop returns at startup when off; off applies at once through the scan's own check) and `Watchdog:ScanIntervalMs` (timer built once). Adds `WatchdogSettings.SectionName`. |
| `Landing` | `LandingVerifier`, `SessionRunnerBuildSlotGate` (per call), `AgentTaskLandingProtocol` (scoped), `PublishedBranchDeletionService` (options monitor), `Program` (job registration) | Live. Restart: `Landing:DeleteSourceBranchAfterPublication` (the deletion job is registered at startup only while on; off applies at once through the service's monitor read), `Landing:SourceBranchDeletionJobId`, `Landing:SourceBranchDeletionCron`. Adds `LandingSettings.SectionName`. |
| `StaleWorkingTranscript` | `StaleWorkingTranscriptRecovery` (singleton, copies `.Value` in its constructor), `StaleWorkingTranscriptHostedService` (reads once before its loop) | Restart-only. |
| `Delegation`, `Supervision` | 71 and 37 reader files | Restart-only; not audited in this slice (the card's second task). Known startup read: `ServerBootClock` takes `Supervision:ServerOutageCatchUpMinutes` once. |

## Slices

- S1: red witnesses `SettingOverridesTests.C2495_*` (keys live / restart) and `SettingOverridesApiTests.C2495_*` (served by
  `LiveOptions<T>`).
- S2: `AddLiveOptions<T>()` for the six sections, `LiveSections` and `RestartKeys` entries, `SectionName` on `WatchdogSettings`
  and `LandingSettings`, docs/settings-overrides.md.

### Checkpoints

One isolated build per After group. Class operands are unique prefixes (both class names grepped across `tests/`). Two methods in
`SettingOverridesTests` carry `[Arguments]` (8 + 5 cases): CP-2 counts 10 + 13 + 8 = 31.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ApiSettings.Tests -> bin-card-2495-api-cp-1/` | s1-red | `/*/*/SettingOverridesApiTests*/(C2495_*)\|(C2496_*)` | V-1, V-2, R-1 | Combined with CP-1-settings, 3 executed; 2 failed (both C2495 methods); C2496 guard passes | 2 | 14 | false |
| CP-1-settings | S1 | `tests/Antiphon.Server.Settings.Tests -> bin-card-2495-settings-cp-1/` | s1-red-settings | `/*/*/SettingOverridesTests*/(C2495_*)\|(C2496_*)` | V-1, V-2, R-1 | Run the selected settings cases. Apply the combined expectation in CP-1. | 1 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Server.ApiSettings.Tests -> bin-card-2495-api-cp-2/` | s2-green | `/*/*/SettingOverridesApiTests*/*` | V-1, V-2, R-1 | Combined with CP-2-settings, 31 executed, 0 failed | 11 | 14 | false |
| CP-2-settings | S2 | `tests/Antiphon.Server.Settings.Tests -> bin-card-2495-settings-cp-2/` | s2-green-settings | `/*/*/SettingOverridesTests*/*` | V-1, V-2, R-1 | Run the selected settings cases. Apply the combined expectation in CP-2. | 20 | 14 | false |
| CP-3 | S2 | CP-2 | s2-green | `/*/*/(AgentSessionRuntimeBoundedReadTests*)\|(C0824PublishedBranchDeletionTests*)\|(C1729LayeringGuardTests*)\|(Card1761RunnerReadPollTests*)\|(ClaudeDialogDeliveryTests*)\|(LandNonCodeSkipTests*)\|(LandVerificationBuildSlotTests*)\|(LandWarmArtifactsTests*)\|(TestLaneCategoryGuardTests*)\|(TrustedProxyCurrentUserTests*)\|(WatchdogServiceTests*)\|(WatchdogServiceUnitTests*)/*` | R-2 | 0 failed | 197 | 20 | false |
| CP-4 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2495-inv/` | s2-green | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 0 failed | 1 | 10 | false |

- V-1: the six sections' keys are live; the startup-read keys and the unconverted sections are not (`SettingKeys.IsLive`).
- V-2: the server serves the six sections' `IOptions<T>` as `LiveOptions<T>` and keeps `StaleWorkingTranscript` on the plain cache.
- R-1: the CARD-2496 guard (`C2496_every_live_options_registration_is_a_listed_live_section...`) holds: every `AddLiveOptions`
  type declares a `SectionName` listed in `LiveSections`, and every listed section is registered.
- R-2: the `scripts/antiphon impacted-classes --range e52aeddba8..HEAD` selection for the diff (the layering, lane-category and
  fixture-cleanup guards, and the readers of `AntiphonComposition.cs`, `LandingSettings` and `WatchdogSettings`) stays green. Min is
  the method count (each method runs at least one case).

PCs (pending for method-scoped SourceLanding Mutation):

- PC-1: drop one `AddLiveOptions<T>()` line (e.g. `LandingSettings`) -> `C2495_the_orchestration_sections_read_per_use_are_served_live`
  and the C2496 guard go red.
- PC-2: drop one `RestartKeys` entry (e.g. `Watchdog:ScanIntervalMs`) -> `C2495_the_orchestration_sections_read_per_use_are_live...` red.
- PC-3: drop one `LiveSections` entry (e.g. `BlockedTaskParking`) -> both C2495 key test and C2496 guard red.
