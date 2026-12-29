# CARD-1945 and CARD-1983 test selection

Base `10f6257286f4c810ae7947f29344b1472583d3b2`. Code task `480ff248`. Restart none.

| ID | Acceptance |
|---|---|
| V-1 | The E2E source selects only its compiling project. A named class with no compiling project is refused by name. Check the six redundant project rows against the before/after inventory. |
| V-2 | A queue-service edit adds the exact C540 pre-typing witness to the Windows lane in both ordinary and Merge selection. |
| V-3 | Both runner compose selections preserve their actual file readers, schedule the wrapper, and scope the remote-script class. Unresolved and mixed edits retain broad selection. |
| V-4 | A child POST with the wrong requested role returns `handoff_scope_changed` and leaves the action unbound. |
| R-1 | Run the named policy, platform, layering and mechanical contract guards. |
| R-2 | Compare normalized per-file selections from the full base to the final source for all index paths. Account for every removal and the affected hand-table rows. Run evidence-diff and merge-tree. |

The invariant is that each affected reader still has a filter on its real test project and platform. No full assembly or unbounded class run is required. The selector runs in process. The handoff class uses isolated PostgreSQL and its existing in-process endpoint fixture. C540 uses the Windows-only land delivery fixture and takes its own slot. The changed script library shares the scripts project build with its selector tests and affected script rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests.Scripts | red-selector | `/*/*/ImpactedClassesSelectorTests/(C1945_dispatch_warning_source_selects_only_the_compiling_project*)\|(C1945_queue_service_selects_the_windows_pretyping_witness*)\|(A_selected_class_without_a_compiling_project_is_refused_by_name*)\|(C1983_runner_compose_selects_readers_and_binds_remote_methods*)` | V-1, V-2, V-3 | 5 executed, 5 fail | 5 | 4 | true |
| CP-2 | fix | tests/Antiphon.Tests.Scripts | selector | `/*/*/(ImpactedClassesSelectorTests*)\|(ImpactedClassesCensusTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-1, V-2, V-3, R-2 | all listed, 0 failed | 4 | 6 | true |
| CP-3 | fix | tests/Antiphon.Tests | handoff | `/*/*/PipelineHandoffPilotTests/*` | V-4 | PipelineHandoffPilotTests, 0 failed | 1 | 7 | true |
| CP-4 | fix | CP-3 | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1 | all listed, 0 failed | 9 | 5 | true |
