# CARD-2679 pool heartbeat mutation candidate

Code owner `b48d0c53-3047-42e2-a13c-f889aa2bc05a`. All 32 guards have one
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
| PC-6, PC-7 | R-1a | Independently remove the degraded or empty operand from the early return in `WithVolume`. The probe records even a throwing call. |
| PC-8, PC-9 | R-1a | In `WorkspaceSlotLedgerState.PoolSummary` move only byte accumulation before the open guard, or separately saturate the positive out-of-range `Int128` result. |
| PC-10, PC-11 | R-1a | In `RunnerWorkspaceSlotLedger.Write` move publication before the temporary write, or separately retain the previous estimate in the published copy. Keep `ObservePool` intact. |
| PC-12, PC-13 | R-1a | In `PhoneHomeConnectionWriter.SendAsync` remember a busy heartbeat before waiting and discard it inside the acquired gate, or separately swallow only heartbeat write I/O. Always release the gate. |
| PC-14, PC-15 | V-2 | In `PhoneHomeCommandDispatcher.WorkspaceSlotPool` return the local summary on probe failure, or separately remove the cancellation exclusion. |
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
