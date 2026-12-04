# CARD-2269 candidate controls

These method-scoped controls are pending for SourceLanding Mutation.

| Control | Compiling change | Exact treenode filter | Expected red |
|---|---|---|---|
| PC-1/a | Skip the queued-task disk hold. | `/*/*/PhoneHomeTaskDispatchProjectionTests/Disk_floor_defers_before_mirror_and_dispatches_after_recovery` | The low-volume tick does not report one held task. |
| PC-1/b | Skip the create-time disk check. | `/*/*/PhoneHomeTaskCreateTests/Disk_floor_conflict_names_selected_runner_before_creating_a_task` | A low-volume request creates a task instead of raising the conflict. |
| PC-2/a | Ignore the disk floor for new build slots. | `/*/*/BuildSlotEndpointTests/Disk_floor_refuses_new_slots_but_zero_disables_it` | A new holder at 25 GiB receives an HTTP grant. |
| PC-2/b | Apply the default floor when the configured floor is zero. | `/*/*/BuildSlotEndpointTests/Disk_floor_refuses_new_slots_but_zero_disables_it` | The disabled case receives the conflict. |
| PC-3/a | Keep the largest observed severity after partial recovery. | `/*/*/HostStatsPollServiceTests/Disk_alerts_cross_15_and_8_percent_and_rearm_independently` | The second critical crossing is suppressed. |
| PC-4/a | Map the disk conflict to generic checkpoint refusal. | `/*/*/BuildSlotClientTests/Disk_floor_refuses_immediately_with_its_own_exit_code` | The client returns exit 2. |
| PC-4/b | Remove special handling of the disk conflict in the build-slot wrapper. | `/*/*/BuildSlotScriptTests/Disk_floor_never_falls_back_to_an_unleased_child` | The wrapper runs a child after its transport fallback grace. |
| PC-4/c | Allow disk refusal to follow the server build path. | `/*/*/LandVerificationBuildSlotTests/Disk_floor_refusal_stops_the_verifier_before_starting_msbuild` | The fake build driver receives a command. |
