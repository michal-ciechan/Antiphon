# CARD-1945 and CARD-1983 test selection

Base `10f6257286f4c810ae7947f29344b1472583d3b2`. Code task `480ff248`. Restart none.

| ID | Acceptance |
|---|---|
| V-1 | The E2E source selects only its compiling project. A named class with no compiling project is refused by name. Check the six redundant project rows against the before/after inventory. |
| V-2 | A queue-service edit adds the exact C540 pre-typing witness to the Windows lane in both ordinary and Merge selection. |
| V-3 | Both runner compose selections preserve their actual file readers, schedule the wrapper, and scope the remote-script class. Unresolved and mixed edits retain broad selection. |
| V-4 | Locked task admission refuses recovery of an already-bound child with the wrong role using `handoff_child_mismatch`. The existing HTTP recovery case still enforces the same invariant. |
| R-1 | Run the named policy, platform, layering and mechanical contract guards. |
| R-2 | Compare normalized per-file selections from the full base to the final source for all index paths. Account for every removal and the affected hand-table rows. Run evidence-diff and merge-tree. |

Round 2 repair starts at `37ea4e92cfe1f03bbbc1daca6f104dc54a3457db` (Code `c0692117`).
V-5 covers automatic Compose reader selection after additions and renames.
V-6 requires the priced rows to preserve each selector row by project and platform,
including partial declarations, shared names and method prefixes. Refuse a difference by name.
Compare the cut range `da3bc3e5b5608e7db75595c1bd32349756c6d33e..812a013327b42071fa8e8bb919451f30638be162`
against the discovery inventory of task `a80b0f1b`. CP-9 is the repair red row.
CP-2 and CP-10 include those cases on green. CP-1 is historical.

The invariant is that each affected reader still has a filter on its real test project and platform. No full assembly or unbounded class run is required. The selector runs in process. The handoff class uses isolated PostgreSQL and its existing in-process endpoint fixture. C540 uses the Windows-only land delivery fixture and takes its own slot. The changed script library shares the scripts project build with its selector tests and affected script rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests.Scripts | red-selector | `/*/*/ImpactedClassesSelectorTests/(C1945_dispatch_warning_source_selects_only_the_compiling_project*)\|(C1945_queue_service_selects_the_windows_pretyping_witness*)\|(A_selected_class_without_a_compiling_project_is_refused_by_name*)\|(C1983_runner_compose_selects_readers_and_binds_remote_methods*)` | V-1, V-2, V-3 | 5 executed, 5 fail | 5 | 4 | true |
| CP-2 | fix | tests/Antiphon.Tests.Scripts | selector | `/*/*/(ImpactedClassesSelectorTests*)\|(ImpactedClassesCensusTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-1, V-2, V-3, R-2 | all listed, 0 failed | 4 | 6 | true |
| CP-3 | fix | tests/Antiphon.Tests | handoff | `/*/*/PipelineHandoffPilotTests/*` | V-4 | PipelineHandoffPilotTests, 0 failed | 1 | 7 | true |
| CP-4 | fix | CP-3 | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1 | all listed, 0 failed | 9 | 5 | true |
| CP-5 | fix | CP-2 | generated-index | `/*/*/DerivedImpactIndexTests/*` | V-1, V-3, R-2 | DerivedImpactIndexTests, 0 failed | 1 | 7 | true |
| CP-6 | fix | tests/Antiphon.Tests.Invariants | invariants | `/*/*/(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | R-1, R-2 | both classes, 0 failed | 2 | 5 | true |
| CP-7 | fix | tests/Antiphon.Tests.Release | legacy-restart | `/*/*/C2607ImpactReleaseTests/C2607_RestartAttemptMatchesExecutor` | R-2 | C2607_RestartAttemptMatchesExecutor, 0 failed | 1 | 6 | true |
| CP-8 | windows | tests/Antiphon.E2E | native-delivery | `/*/*/DispatchBaseWarningDeliveryE2ETests/C540_PreTypingCrashRecoversWarnings` | V-2 | C540_PreTypingCrashRecoversWarnings, 0 failed | 1 | 7 | true |
| CP-9 | repair-red | tests/Antiphon.Tests.Scripts | repair | `/*/*/(ImpactedClassesSelectorTests*)\|(MergeSubsetPlanTests*)/(C1983_compose_follows*)\|(C2881*)` | V-5, V-6 | 3 executed, 3 fail | 3 | 4 | true |
| CP-10 | fix | CP-2 | plan | `/*/*/(MergeSubsetPlanTests*)\|(MergeHighRadiusSubsetTests*)/*` | V-6 | both classes, 0 failed | 2 | 6 | true |
| CP-11 | last-repair-red | tests/Antiphon.Tests.Scripts | last-repair | `/*/*/(ImpactedClassesSelectorTests*)\|(MergeSubsetPlanTests*)/(C1983_compose_keeps_a_reader_implemented_in_another_class*)\|(C2881_explicit_live_lane_method_is_absent_from_filters_and_minimums*)` | V-5, V-6 | 2 executed, 2 fail | 2 | 4 | true |

CP-8 uses the real Windows pty path in `LandDeliveryFixture.InitializeAsync`. The Linux
worktree can verify the emitted Windows filter. Native execution requires a Windows runner.
The paired Compose fixture reads both YAML files through `C1008ComposeSeed` and the Node
model renderer. The selection test exercises filters in process and does not launch the
script or a container. Remote-script, retention and Docker tests already have their own
test bodies and enter the Compose filter when their inputs are changed.
