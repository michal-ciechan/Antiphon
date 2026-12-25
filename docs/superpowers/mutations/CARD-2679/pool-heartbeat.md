# CARD-2679 pool heartbeat mutation candidate

Code owner `b48d0c53-3047-42e2-a13c-f889aa2bc05a`. All 46 guards have one
variant A each, `higher-tier-required` with `binding-missing`. All phases
are pending. The [plan](../../plans/2026-12-23-card-2679-pool-heartbeat-disk-floor-plan.md#positive-controls)
owns the exact method filters, setup, defect and first failing assertion for each variant.
Bind against verified landed bytes under the [mechanical contract](../../../mechanical-pc-contract.md).
Keep the pack, evidence and restore records outside the snapshot. Require one result
per phase, fresh baseline, named assertion failure, byte restoration and fresh green.
V-3 and V-4 need a custody-compatible isolated database. A fixture failure earns no credit.

## Production sites for binding

The runner files are under `src/Antiphon.SessionRunner`. The live receiver is in
`server/Infrastructure/Agents/SessionRunner`. The projection and alarm services are
in `server/Application/Services`. Bind one defect at a time.

| Variant A | Case | Site and distinction |
|---|---|---|
| PC-1 | R-1a | In `RunnerWorkspaceSlotPool.RequirePoolAdmission` prefer `_ledger.LastCommittedSummary` to the fresh state. Keep the fallback for an unobserved ledger. |
| PC-2 | R-1a | Move the entry check in `LeaseAsync` above replay. Leave `PickAsync` alone. |
| PC-3 | V-1 | Allow the disk branch in `RequirePoolAdmission` to return before the shared throw. The held branch then refuses. |
| PC-4 | R-1a | Swallow volume I/O only around the admission call to `WithVolume`. |
| PC-5 | V-3 | In `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs`, change the count boundary in `WorkspaceSlotPoolSummary.Reason`. |
| PC-6, PC-7 | R-1a | Force one `HeartbeatDisk.Volume` call on the count-breached or empty fast path of `ObserveWorkspaceSlotPoolAsync` respectively. The probe records even a throwing call. Catch the injected I/O error so the first decisive failure remains the call delta. |
| PC-8, PC-9 | R-1a | In `WorkspaceSlotLedgerState.PoolSummary` move only byte accumulation before the open guard, or separately replace the overflow omission with `long.MaxValue`. |
| PC-10, PC-11 | R-1a | In `RunnerWorkspaceSlotLedger.Write` move publication before the temporary write, or separately retain the previous estimate in the published copy. Keep `ObservePool` intact. |
| PC-12, PC-13 | R-1a | In `PhoneHomeConnectionWriter.SendAsync` remember a busy heartbeat before waiting and discard it inside the acquired gate, or separately swallow only heartbeat write I/O. Always release the gate. |
| PC-14, PC-15 | V-2 | In `PhoneHomeCommandDispatcher.ObserveWorkspaceSlotPoolAsync` return the local summary on probe failure, or separately remove the cancellation exclusion. |
| PC-16 | V-2 | Pass `WorkspaceRoots(...).Allowed` to the heartbeat probe. Leave the admission path intact. |
| PC-17, PC-18 | V-2, V-1 | In `RunnerWorkspaceSlotPool.FreeFloorBytes` drop the minimum or separately round the percentage up. |
| PC-19 | V-1 | Cache the first successful enriched result on the dispatcher. Keep the admission reads fresh. |
| PC-20 | V-1 | Change the disk comparison in `WorkspaceSlotPoolSummary.Reason` to refuse equality. |
| PC-21 | R-1a | Rename the serialized maximum with a property attribute on the positional parameter. The old reader in the test stays unchanged. |
| PC-22 | V-3 | Give `Degraded` an init override backed by a nullable value. Fall back to the current getter when absent. |
| PC-23, PC-24 | V-1, V-2 | In `PhoneHomeLiveConnection.ReceiveLoopCoreAsync` suppress healthy replacement of a breach, or separately suppress replacement on omission. Leave epoch checks and other fields alone. |
| PC-25 | V-3 | Clear the pool on disk breach only inside the `Runners` copy in `AgentTaskPipelineStatusService`. |
| PC-26 | V-3 | Change the eligibility argument to the catalogue DTO in `SessionRunnerCatalogue.Row` only for a disk breach. |
| PC-27, PC-28 | V-4 | In `AttentionService.Alarms.cs` omit the `cause` suffix, or separately admit healthy samples with a floor at the warning guard. |
| PC-29, PC-30 | V-5 | In `client/src/features/orchestrator/PipelineStagesPanel.tsx` replace only the disk cause, or separately keep the blocked suffix whenever a floor exists. |
| PC-31 | V-6 | Restore the count-only hint in `client/src/features/attention/attentionVisuals.ts` for `WorkspaceSlotPoolDegraded`. |
| PC-32 | V-5 | In the panel pass `pool.quarantinedBytes ?? 0` to the estimate formatter. The middle refetch omits the estimate. |

## Review repair controls

Use `/*/*/C2440WorkspacePoolVisibilityTests/<method>` with the exact method in the
table and one result per phase. Bind PC-35 and PC-36 on Windows with a second
fixed volume of different capacity. A Linux pass cannot discharge those variants.

| Variant A | Method | Defect and expected assertion failure |
|---|---|---|
| PC-33 | Held_probe_allows_heartbeat_shutdown_and_reconnect | Make the dispatcher run the volume read inline. Startup enters the probe on the caller thread. |
| PC-34 | Held_probe_allows_heartbeat_shutdown_and_reconnect | On a busy probe return cached counts. The replacement frame includes a pool while the first read remains held. |
| PC-35 | Heartbeat_uses_the_mounted_volume_and_rejects_a_missing_directory | Substitute the drive root's total after a successful Windows query. The distinct-volume junction reports the local total. Preserve missing-directory errors. |
| PC-36 | Heartbeat_uses_the_mounted_volume_and_rejects_a_missing_directory | On Windows directory query failure use the original drive probe. The frame while the junction target is missing already includes a pool, before the separate unlink check. |
| PC-37 | Invalid_volume_readings_leave_the_pool_unknown | Drop the free-above-total check from `HeartbeatVolumeProbe`. The first impossible reading supplies a pool. |
| PC-38 | Invalid_wire_bytes_cannot_invent_a_deficit | Accept a negative free value in the JSON constructor. The first catalogue verdict becomes degraded. |
| PC-39 | Negative_estimate_cannot_cancel_open_bytes | Allow negative entries in the ledger sum. The published sample gains a spurious 16-byte estimate. |
| PC-40 | Enrichment_yields_to_the_legacy_frame_budget | Bypass the pre-send size fallback in `PhoneHomeFraming`. The exact legacy limit throws instead of delivering the heartbeat. |
| PC-41 | Held_second_probe_leaves_time_for_heartbeat_delivery | Drop the delivery margin in `HeartbeatLoopAsync`. The second probe's timer reaches the watchdog deadline. |
| PC-42 | No_deadline_slack_skips_the_optional_volume_read | Replace a nonpositive wait with the full second. The disk records a read. |
| PC-43 | Registration_limits_heartbeat_to_the_smaller_peer_budget | Ignore the smaller advertised limit when creating the writer. The first real receive fails at the legacy boundary. |
| PC-44 | Registration_limits_heartbeat_to_the_smaller_peer_budget | Use the advertised limit alone. When only the local writer is smaller the second payload carries extra fields. |
| PC-45 | Registration_limits_heartbeat_to_the_smaller_peer_budget | Omit the advertised limit from the directory response. At the exact enriched boundary the third payload still lacks the byte fields. |
| PC-46 | Unadvertised_receive_limit_keeps_the_count_only_wire | Treat a missing peer limit as support for enrichment. The first disk-only verdict becomes true on the wire. |
