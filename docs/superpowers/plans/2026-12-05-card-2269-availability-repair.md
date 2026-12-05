# CARD-2269 availability repair

Repairs the blockers from Final Review `19cbe0be` at `ad2f5bf07a7ea4bbfd3d60f7189e95ceaa942fd3`. The [S1 plan](2026-12-04-card-2269-disk-admission.md) records the original checkpoint groups.

| ID | Acceptance |
|---|---|
| V-9 | A lease grants at 30 GiB. After release, the same task can acquire a new lease at 25 GiB while a new task is refused. The emergency floor and the expiry of the admission window still refuse a further lease. The landing verifier uses the completion floor and remains leased. |
| V-10 | A queued task waits for its busy standing desktop recipient. Once the place becomes available at 25 GiB, reuse commits the brief to the real queue. A restarted queue delivers one complete matching UserPrompt to the intended session. A fresh runner launch still waits before mirror preparation. |
| V-11 | A recent disk reading survives a partial sample. Unsupported telemetry releases the hold and logs and raises one warning. Recovery rearms admission, and a missing volume ages out independently. |
| V-12 | A one-shot delegate refused for disk pressure keeps the fire ID, number and due time. It retries after backoff and creates one task after recovery. The CLI reports the disk conflict with exit 10. |
| V-13 | A second critical crossing creates a separate alert while the first is awaiting acknowledgement. Each retry uses its own crossing ID. |
| R-9 | Run the complete touched classes. Preserve both floor-setting parameter cases and the registered production Linux disk probe on an existing temp filesystem. |

All selections are bounded by class or exact method. The runner build and loopback rows are budgeted at four minutes. The server build dominates at five to eight minutes in the pre-fix measurements, with shared isolated PostgreSQL, loopback runner and real message queue setup. The server row is budgeted at nine minutes before slot wait. The real-volume endpoint test drives the production Linux registration here. Windows retains its existing volume stat path and is covered by native rc qualification.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Witnesses | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r2-runner-red/` | lease-red | `/*/*/BuildSlotEndpointTests/A_recent_build_owner_can_reacquire_below_the_soft_floor` | V-9 | assertion refusal | 1 | 4 | true |
| CP-2 | Witnesses | `tests/Antiphon.Tests -> bin-c2269-r2-server-red/` | land-red | `/*/*/LandVerificationBuildSlotTests/Land_verification_acquires_a_completion_slot_below_the_soft_floor` | V-9 | assertion refusal | 1 | 6 | true |
| CP-3 | Witnesses | `CP-2` | standing-red | `/*/*/PhoneHomeTaskDispatchProjectionTests/Low_desktop_disk_allows_standing_delivery_once_through_a_queue_restart` | V-10 | assertion hold | 1 | 2 | true |
| CP-4 | Witnesses | `CP-2` | telemetry-red | `/*/*/HostStatsPollServiceTests/(Admission_fails_open_on_unsupported_or_stale_disk_telemetry*)\|(A_pending_critical_crossing_does_not_hide_a_second_crossing*)` | V-11, V-13 | both guarded assertions fail | 2 | 2 | true |
| CP-5 | Witnesses | `CP-2` | schedule-red | `/*/*/ScheduleCardActionTests/a_one_shot_delegate_retries_the_same_fire_after_disk_recovery` | V-12 | assertion refusal | 1 | 2 | true |
| CP-6 | Witnesses | `CP-2` | delegate-cli-red | `/*/*/DelegateScriptRunnerSwitchTests/A_disk_floor_conflict_has_a_distinct_deferral_exit` | V-12 | assertion exit mismatch | 1 | 2 | true |
| CP-7 | Repair | `tests/Antiphon.SessionRunner.Tests -> bin-c2269-r2-runner/` | runner | `/*/*/BuildSlotEndpointTests/*` | V-2, V-5, V-9, R-9 | all cases pass | 11 | 4 | true |
| CP-8 | Repair | `tests/Antiphon.Tests -> bin-c2269-r2-server/` | server | `/*/*/(LandVerificationBuildSlotTests*)\|(PhoneHomeTaskDispatchProjectionTests*)\|(HostStatsPollServiceTests*)\|(ScheduleCardActionTests*)\|(DelegateScriptRunnerSwitchTests*)\|(PhoneHomeTaskCreateTests*)\|(HostStatsCacheTests*)\|(SchedulePolicyTests*)/*` | V-1, V-3, V-4, V-9, V-10, V-11, V-12, V-13, R-9 | all selected classes pass | 30 | 9 | true |
| CP-9 | WitnessFixture | `tests/Antiphon.Tests -> bin-c2269-r2-standing-red/` | standing-red | `/*/*/PhoneHomeTaskDispatchProjectionTests/Low_desktop_disk_allows_standing_delivery_once_through_a_queue_restart` | V-10 | assertion hold | 1 | 6 | true |
| CP-10 | DeliveryFixture | `tests/Antiphon.Tests -> bin-c2269-r2-queue/` | standing-queue | `/*/*/PhoneHomeTaskDispatchProjectionTests/*` | V-1, V-10, R-9 | all selected methods pass | 20 | 9 | true |
| CP-11 | InlineFixture | `tests/Antiphon.Tests -> bin-c2269-r2-inline/` | standing-inline | `/*/*/PhoneHomeTaskDispatchProjectionTests/*` | V-1, V-10, R-9 | all selected methods pass | 20 | 9 | true |

CP-9 reruns CP-3 with the missing dispatcher fixture registration supplied. CP-3's
original fixture failure remains in the first run's evidence.

CP-10 reruns the affected class after binding the fake adapter's supported Claude dialog
observation on both sides of the queue restart. The queue's normal input gate uses that
observation to permit typing. The other seven classes use their CP-8 evidence.

CP-11 uses the existing inline-delivery fixture ceilings so the complete goal stays in the
UserPrompt. CP-10 reached a Delivered verdict with the default spill pointer and failed the
inline-body assertion. The queue and its delivery gates use the same production code in both rows.
