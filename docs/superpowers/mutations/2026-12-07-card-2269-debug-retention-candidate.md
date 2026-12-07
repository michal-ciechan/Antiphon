# CARD-2269 Debug evidence retention mutation candidate

All 43 controls remain pending SourceLanding Mutation. Bind them to the landed source and run each red, restore and green on its exact method. The plan has the safety invariant and fixture recipe for each row. [Plan](../plans/2026-12-06-card-2269-guarded-debug-evidence-retention-plan.md)

- Native filter `/*/Antiphon.SessionRunner.Tests/C2126EvidenceRetentionTests/Debug_evidence_sweep_removes_only_the_old_registered_unheld_task`
- Server filter `/*/Antiphon.Tests.Application/C1677TempSweepServerTests/Debug_evidence_authority_rechecks_task_card_and_dependency_holds`

The runner symbols are in `src/Antiphon.SessionRunner/`, except the native partials in `src/Antiphon.SessionRunner.Abstractions/`. Server symbols are in `server/Application/Services/`, except `RunnerWorktreeRetentionStore` in `server/Infrastructure/Data/`. Test assertions use the two methods above. Native fixtures and the server's physical unlink witness use private roots.

| ID | Filter | Source decision | Detecting assertion |
|---|---|---|---|
| PC-1 | Native | `DebugEvidenceCustody.Production` and `RunnerEvidenceRetention.SweepDebugAsync` select the exact parent. Admit the adjacent parent. | Only the registered leaf under the fixture Debug root is planned. |
| PC-2 | Native | `SweepDebugAsync.EvaluateAsync` and `DebugEvidenceCustody.RegisteredName` reject names outside the short format. Widen the shared name guard. | The unparseable leaf has the explicit name refusal and its report survives. |
| PC-3 | Native | `EvaluateAsync` refuses the link before acquiring custody. Bypass the type refusal. | The top-level link has the symlink verdict and its target survives. |
| PC-4 | Native | `RunnerWorkspaceNoFollowDelete.WalkLinuxAsync` applies `CheckMount` to each descendant. Bypass the comparison for an otherwise ordinary child. | The injected mount mismatch retains the tree. |
| PC-5 | Native | `EvaluateAsync` verifies descendant owners. Omit the descendant UID gate. | Foreign UID produces the kept verdict. |
| PC-6 | Native | `RequireNoLinuxGitMetadata` checks the candidate for the Git marker. Admit the protected marker. | The candidate is explicitly kept and the Git pointer is intact. |
| PC-7 | Native | `EvaluateAsync` compares the post-lease leaf with the selected leaf. Bypass that comparison. | Replacement reports changed inventory at the selection boundary. |
| PC-8 | Native | `RunnerEvidenceRetention.IsExempt` checks from child exemption to candidate ancestor. Omit that direction. | A `report.log` exemption holds its entire Debug directory. |
| PC-9 | Native | `DebugEvidenceCustody.ReadOwner` requires the original registration. Treat missing marker as registered. | The legacy fixture with a valid lease remains marker-unproven. |
| PC-10 | Native | `RunnerWorkspaceNoFollowDelete.ReadDebugMarker` requires a singly linked regular file. Drop the link-count check. | The hard-linked marker keeps the candidate. |
| PC-11 | Native | `DebugEvidenceCustody.ReadOwner` compares the marker's inode identity. Bypass that comparison. | A copied marker cannot bind a replacement directory. |
| PC-12 | Server | `RunnerWorktreeRetentionStore.EligibleDebugEvidenceOwners` checks collisions against every task. Use the eligible subset for collision lookup. | Census omits the GUID whose short ID also belongs to a live row. |
| PC-13 | Server | `EligibleDebugEvidenceOwners` composes `EligibleEvidenceOwners`. Bypass the pre-existing eligibility predicate. | Exact census excludes live, wrong-runner and unsettled owners. |
| PC-14 | Server | `RunnerWorktreeRetentionService.DebugEvidenceCutoff` includes the Debug floor. Use the generic floor alone. | The two-day completion is absent from the default three-day census. |
| PC-15 | Native | `EvaluateAsync` includes the owner marker in the newest write. Omit that file from age calculation. | A young marker keeps otherwise aged evidence. |
| PC-16 | Server | `EligibleDebugEvidenceOwners` applies the durable armed-failure hold. Omit it. | The unacknowledged failed owner is absent. |
| PC-17 | Server | `EligibleDebugEvidenceOwners` searches dependents across runners. Restrict the query to the target runner. | Open cross-runner repair and review references remove their owners from the census. |
| PC-18 | Server | `CheckTempExecutionAsync` calls `FindDebugEvidenceOwnerTokenAsync` for each unlink. Trust the original grant after a new hold. | The second check for the same generation is active with owner-current false. |
| PC-19 | Native | `AcquireDebugEvidenceLease` refuses contention. Treat an exclusive lock conflict as success. | A real managed reader keeps the selected directory before any unlink. |
| PC-20 | Native | `DebugEvidenceCustody.UseAsync` enters the command only after shared acquisition. Bypass a shared-lock refusal. | The writer callback is never reached during final authority. |
| PC-21 | Native | `EvaluateAsync` holds the lease through `RunnerTempSweepDispositionJournal.RemoveAsync`. Dispose it before completion is persisted. | The second custody instance cannot enter during journal completion. |
| PC-22 | Native | `EvaluateAsync.ConfirmBeforeUnlink` performs the last holder scan. Omit it. | A holder visible only after the second authority call keeps the entry. |
| PC-23 | Server | `RunnerTempSweepSettings.Execute` and `SweepTempAsync` default to DryRun and force explicit preview. Set the default to Execute or ignore preview. | The default and explicit preview both produce preview rows and zero unlinks. |
| PC-24 | Server | `SweepTempAsync` requires the Debug capability. Drop the capability check. | A connected legacy peer receives no Debug member. |
| PC-25 | Native | `EvaluateAsync` requires the Debug authority probe and journal for execution. Remove either execution dependency check. | The otherwise eligible directory stays intact with the explicit authority reason. |
| PC-26 | Server | `RunnerWorktreeRetentionTicks.TempPolicy.Matches` includes the Debug floor. Omit it. | Changing the floor during a batch returns inactive authority. |
| PC-27 | Native | `EvaluateAsync` ends the candidate attempt on native unlink failure. Immediately retry the failed unlink. | The native failure port is called exactly once in the pass and remains at one through replay. |
| PC-28 | Native | `RunnerTempSweepDispositionJournal.RemoveAsync` persists intent before unlink. Move intent behind unlink. | The first native fault observes the durable zero-byte intent. |
| PC-29 | Server | `RecordDebugDispositionAsync` keys the receipt by the runner disposition ID. Allocate a new ID for the normal reply. | Normal response and replay resolve to a single receipt with the original ID. |
| PC-30 | Server | `RunnerTempSweepDispositionJournal.ReconcileAsync` retains unacknowledged records. Remove the record after a delivery exception. | The restarted journal can replay after both a rejection and a lost acknowledgement. |
| PC-31 | Native | `OpenLinuxPath` does not follow a Debug root ancestor. Follow the ancestor symlink. | The aliased ancestor returns an unproven root and zero removals. |
| PC-32 | Native | `EvaluateAsync` calls inventory with links disallowed. Admit links during Debug inventory. | A nested link keeps the whole directory. |
| PC-33 | Native | `ReadOwner` requires v1, a nonempty GUID, bounded marker data and matching short name. Bypass one validation at a time. | Every malformed registration keeps the directory. |
| PC-34 | Server | `EligibleDebugEvidenceOwners` requires Debug role. Drop only the role check. | A Code task that otherwise qualifies is absent. |
| PC-35 | Server | `EligibleDebugEvidenceOwners` requires a persisted Done card when bound. Admit the NeedsDecision card. | The NeedsDecision owner is absent, and the Done control is included. |
| PC-36 | Native | `AcquireDebugEvidenceLease` refuses a vanished lock inode. Fall back to unlocked execution. | Missing lease produces the lease refusal and the path survives. |
| PC-37 | Native | `UseAsync` verifies registration after acquisition on every entry. Reuse proof for the prior inode. | Re-entry with the old marker on a distinct directory refuses the callback. |
| PC-38 | Native | `RunnerTempSweep.SweepUnderTurnAsync` requires the additive Debug policy. Infer the policy from ordinary evidence settings. | A generic request produces no Debug dispositions. |
| PC-39 | Native | `EvaluateAsync` consults fresh preview authority in addition to roster membership. Trust the incoming membership. | The held owner remains kept when it still appears in the request. |
| PC-40 | Native | `SweepDebugAsync` enforces the remaining entry count, byte budget and deadline. Bypass each limit independently. | Over-budget bytes, at most one planned entry and the expired pass have independent assertions. |
| PC-41 | Server | `RecordDebugDispositionAsync` credits completed removal only. Treat interrupted bytes as a successful disposition. | The interrupted journal record projects to a deferred row with zero bytes. |
| PC-42 | Native | `SweepDebugAsync` bounds the kept metadata budget. Bypass that bound. | The one-row refusal fixture sets truncation and keeps the row count at one. |
| PC-43 | Server | `SweepTempAsync` records a transport refusal as deferred. Count it as a synthetic removal. | Saturating the connection admits no sweep frame, emits zero removals, and leaves native files intact. |
