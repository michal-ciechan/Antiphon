# Startup, temp rollout and parked attention repairs

Baseline `d065151830e76bff03f3b4fcdb759e2fafb8578a`. The original observations are in the [investigation](../../investigations/2026-12-28-old-cards-f.md).

- V-1 proves PostgreSQL accepts the rewritten connection and honors JIT suppression when a short switch takes `--` as its argument. It also covers the fail-safe for an unrecognized switch.
- V-2 proves the deploy wrapper refuses invalid saved temp settings before any drain mutation or cache seed.
- V-3 proves the server counts Critical parked rows beyond the loaded page and the client uses that count in both existing badges.
- R-1 runs the named integration classes, the impact rows matched by file globs and the brief's guard batch. The shell test file also matches the native Linux gate roster and fixture cleanup. The Unit lane runs in nightly and rc. Every affected invariant has a bounded class or method selection.

The PostgreSQL regression uses a shared PostgreSQL 16 test container, three switch spellings, and standalone unknown-switch and genuine-terminator controls. The test composes both application JIT and connection timeout policies before opening the connection. [PostgreSQL 16 switch parser](https://github.com/postgres/postgres/blob/REL_16_STABLE/src/backend/tcop/postgres.c#L3645-L3653)

The rollout fixture uses the existing in-process wrapper world to observe every POST and host call. A daemon-free bash witness runs the saved setting readers with a missing file and one invalid assignment for each of the four readers. The attention regression uses a private schema and a first page of one row, and reads both pages through the service. A channel-bound abandoned rules row controls the Error subtotal. The client fixture drives the existing badge computations with the server's census and mixed loaded rows.

The method-scoped [Mutation candidates](../mutations/2026-12-29-old-cards-f-candidates.md) await SourceLanding.

The mixed startup and guard row passed all 248 cases but produced a 25.88 MiB JSON receipt. CP-24 gives the refinement class its own receipt under the existing 25 MiB per-file cap. The two rows share the analyzer build.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.Tests | postgres | `/*/*/PostgresJitPolicyTests/option_argument_that_looks_like_a_terminator_keeps_startup_working` | V-1 | PostgreSQL startup and JIT policy | 2 | 5 | |
| CP-2 | Red | tests/Antiphon.Tests | postgres | `/*/*/PostgresJitPolicyTestsSetup/suppress_leaves_unrecognized_switches_unchanged` | V-1 | Preserve unrecognized switches | 1 | 1 | |
| CP-3 | FixAndRed | tests/Antiphon.Tests | postgres-fixed | `/*/*/PostgresJitPolicyTests*/*` | V-1 | PostgreSQL policy classes | 3 | 5 | |
| CP-4 | FixAndRed | tests/Antiphon.Tests.Scripts | deploy-red | `/*/*/Server2RollingDriverTests/Invalid_temp_settings_refuse_before_drain_and_cache_seed` | V-2 | Ordinary and retired wrappers refuse before effects | 4 | 3 | |
| CP-5 | FixAndRed | tests/Antiphon.ServerStack.Tests | settings-red | `/*/*/RemoteScriptContractTests/C1952_Temp_settings_preflight_uses_saved_readers_without_deploying` | V-2 | Saved settings preflight | 1 | 3 | |
| CP-6 | FixAndRed | tests/Antiphon.ServerStack.Tests | bridge-red | `/*/*/C590BridgeTests/A_live_case_without_the_stub_runs_the_bridge` | V-2 | Preflight is routed to the live bridge | 4 | 2 | |
| CP-7 | FixAndRed | tests/Antiphon.Server.Attention.Tests | attention-red | `/*/*/AttentionServiceTests/Parked_census_includes_channel_replies_beyond_the_loaded_page` | V-3 | SQL-backed later-page Critical count | 1 | 4 | |
| CP-8 | FixAndRed | n/a | client-red | `scripts/antiphon test-client attentionVisuals.test -t "counts parked critical rows" --json-result-path ../.antiphon/ea8754a6-evidence/attention-client-red.json` | V-3 | Both badge counts use the Critical subtotal | n/a | 3 | |
| CP-10 | Final | tests/Antiphon.Tests.Scripts | deploy | `/*/*/(Server2RollingDeployTests*)\|(Server2RollingDriverTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-2, R-1 | Rollout driver, captured traces and live lane | 4 | 5 | |
| CP-11 | Final | tests/Antiphon.ServerStack.Tests | bridge | `/*/*/C590BridgeTests/*` | V-2, R-1 | Staged preflight routing | 1 | 3 | |
| CP-12 | Final | tests/Antiphon.ServerStack.Tests | remote | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)\|(C1952_Temp_settings_preflight_uses_saved_readers_without_deploying*)\|(C849_Seed_publishes_complete_payloads_before_its_marker*)` | V-2, R-1 | Strict readers and remote deploy contracts | 7 | 4 | |
| CP-13 | Final | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/(AttentionServiceTests*)\|(AttentionApiTests*)\|(AttentionServiceStoreUnitTests*)/*` | V-3, R-1 | Attention census, paging and API | 3 | 6 | |
| CP-14 | Final | n/a | client | `scripts/antiphon test-client attentionVisuals.test AttentionPanel.test --json-result-path ../.antiphon/ea8754a6-evidence/attention-client-final.json` | V-3 | Client count calculations and panel | n/a | 3 | |
| CP-9 | Final | tests/Antiphon.Tests | startup-guards | `/*/*/(PostgresJitPolicyTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(UnmarkedWaitingContractTests*)\|(AdvisoryChangePolicyTests*)\|(C1729LayeringGuardTests*)\|(MechanicalPcContractTests*)\|(NativeLinuxPolicyWitnessTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestLaneCategoryGuardTests*)/*` | V-1, R-1 | Named startup, delivery and guard classes | 16 | 8 | |
| CP-24 | Final | tests/Antiphon.Tests | refine-delivery | `/*/*/AgentTaskMidTurnRefineTests/*` | R-1 | Refinement delivery and input uncertainty | 1 | 5 | |
| CP-15 | Final | tests/Antiphon.E2E | contracts | `/*/*/ContractSnapshotTests/*` | V-3, R-1 | Server-client contract snapshots | 1 | 7 | |
| CP-16 | Final | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(PostgresIdleTransactionTests*)/*` | V-1, R-1 | Model checks and PostgreSQL timeout policy caller | 3 | 5 | |
| CP-17 | Final | tests/Antiphon.Server.Hosting.Tests | hosting | `/*/*/(SessionQueueAbandonTests*)\|(PostgresStartupSafetyTests*)/*` | V-1, R-1 | Startup and queue abandonment | 2 | 5 | |
| CP-18 | Final | tests/Antiphon.Server.PhoneHome.Tests | phonehome | `/*/*/PhoneHomeOutageMentionTests/*` | R-1 | Input delivery uncertainty | 1 | 3 | |
| CP-19 | Final | tests/Antiphon.Server.SessionQueue.Tests | sessionqueue | `/*/*/SessionMessageQueuePhoneHomeDropTests/*` | R-1 | Input delivery uncertainty | 1 | 3 | |
| CP-20 | Final | tests/Antiphon.Server.StandingSessions.Tests | standing | `/*/*/StandingSessionSwitchConcurrencyTests/*` | R-1 | Input delivery uncertainty | 1 | 4 | |
| CP-21 | Final | tests/Antiphon.Tests | windows-roster | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | R-1 | Source gate roster | 1 | 3 | |
| CP-22 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | Fixture cleanup invariant | 1 | 4 | |
| CP-23 | CompatibilityRed | tests/Antiphon.Tests | postgres-compatibility | `/*/*/PostgresJitPolicyTests/option_argument_that_looks_like_a_terminator_keeps_startup_working` | V-1 | Compose the application and timeout policies for valid PostgreSQL options | 3 | 4 | |
