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
| PC-5/a | Ignore the build owner recorded on lease release. | `/*/*/BuildSlotEndpointTests/A_recent_build_owner_can_reacquire_below_the_soft_floor` | The next checkpoint for the admitted task receives a 409 at 25 GiB. |
| PC-5/b | Skip the completion floor's emergency check. | `/*/*/BuildSlotEndpointTests/A_recent_build_owner_can_reacquire_below_the_soft_floor` | The broker grants a further lease at 1 GiB. |
| PC-5/c | Omit landing admission from the verifier's request. | `/*/*/LandVerificationBuildSlotTests/Land_verification_acquires_a_completion_slot_below_the_soft_floor` | Verification stops at the 25 GiB soft refusal. |
| PC-6/a | Apply disk admission before Shared task reuse. | `/*/*/PhoneHomeTaskDispatchProjectionTests/Low_desktop_disk_allows_standing_delivery_once_through_a_queue_restart` | The task never claims its standing session. |
| PC-7/a | Retain the cached admission reading after a probe failure. | `/*/*/HostStatsPollServiceTests/Admission_fails_open_on_unsupported_or_stale_disk_telemetry` | An unsupported probe keeps the runner on hold. |
| PC-7/b | Ignore the per-volume age cutoff. | `/*/*/HostStatsPollServiceTests/Admission_fails_open_on_unsupported_or_stale_disk_telemetry` | A fresh partial sample retains a stale low hold. |
| PC-8/a | Record disk refusal as terminal Refused instead of deferring. | `/*/*/ScheduleCardActionTests/a_one_shot_delegate_retries_the_same_fire_after_disk_recovery` | The fire never creates a task after recovery. |
| PC-8/b | Return exit 1 for the disk conflict. | `/*/*/DelegateScriptRunnerSwitchTests/A_disk_floor_conflict_has_a_distinct_deferral_exit` | The command returns 1 instead of 10. |
| PC-9/a | Coalesce pending alerts by severity on each volume. | `/*/*/HostStatsPollServiceTests/A_pending_critical_crossing_does_not_hide_a_second_crossing` | There is no second Critical crossing ID. |
