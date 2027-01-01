# CARD-2934 · Archive stopped task workers in place

**Keep each Agent and its ID.** Filtering before enrichment saves reads while preserving history. It frees no disk. Of 3,148 agents, the card counts 3,115 stopped workers. Eligibility is unknown.

## Ground truth

`AppDbContextModelSnapshot` at `ef6641006d` shows 17 incoming foreign keys. The other links are plain values. Both archive stamps preserve these lookups.

| Assumption or reader | Current behavior and cost of removal |
|---|---|
| Stopped means safe | `AgentTaskDispatcher` keeps incident owners and marks even **unconfirmed kills** Stopped. `TerminalRunnerSeatReleaseStore` also stops parked owners. |
| 14 cascades | Erase AgentIncidents from attention, AgentSupervisionStates from restart decisions, KeepSixOrchestrators, Schedules and fires. Launch loses AgentBundleAttachments and pin data (AgentPinnedInstructions, AgentPinnedInstructionStates, AgentPinOperations, AgentPinProjections, AgentPinReconciliations). File review loses AgentReviewCheckpoints, FileReviewStates, FileSectionReviews and ReviewThreads with comments. |
| Other foreign keys | Cards.AssignedAgentId and ChatChannels.AgentId clear, losing assignment and delivery. CheckCompactionRecoveries.PhysicalAgentId blocks deletion. `AgentService.DeleteAsync` can also stop a session and release queue positions. |
| AgentTasks.AgentId | Home and board keep the AgentName snapshot. Without an owner `AgentTaskService` takes the inherited context or frozen tip path for `--on-agent`. `ChangeStore` falls back to repo/task paths. Dispatch can launch fresh. |
| Sessions, transcripts, memory | AgentSessions.StandingAgentId persists. `SessionOwnerLookupStore` tries Agents.PersistentSessionId then the newest execution with a surviving owner. Home loses owner links. Agent detail and incidents return 404. Transcripts and queues use session IDs. Native ranges and [MEMORY.md](../../agent-workspaces.md) stay on disk. |
| Attention and capacity | Attention falls back to session/task labels. Alerts and SubscriptionUsageSamples retain IDs. AgentTaskParks and RunnerSeatReleases keep evidence but lose the owner. SeatDesktopJoin still sees seats but loses warm classification. CapacityRecoveryWaits (AgentId or `agent:{id:N}`) lose the restart target. CapacityRecoveryProviderStates.ExpectedOwnerId survives. |
| Pins and channels | AgentPinCleanupRecords.OriginalAgentId and Schedules.CreatorAgentId survive for audit. RoutingPins keep dangling IDs. New routing and instruction pins reject pool targets. ChannelInbounds cannot wake a missing worker. ChannelOutboundDeliveries retain InboundAgentId, ConverterAgentId and profile JSON. Conversion needs its target. |
| Standing references | Agents.StandingSpecialistOwnerId, StandingSpecialistRoutings, StandingSpecialistCandidateStates (both IDs), StandingSpecialistHealths, SpecialistRequests, SpecialistAttempts and LegacyCheckNotePublications keep IDs but routing and recovery lose the seat. Runner, watchdog and converter settings lose their target. |

## Decisions

**D-1 · Archive in place.** Add nullable UTC `WorkerArchiveMarkedAt` and `WorkerArchivedAt` on Agents. Moving rows causes the losses above. Restore needs no copy. Preserve status, slug uniqueness, session pointers and existing deletion rules.

**D-2 · List contract for approval.** Filter `AgentStore.ListSummariesAsync` before includes on the five-second poll. Avoid global EF filters so detail and internal joins stay intact. Bare `GET /api/agents` keeps order and fields, omitting archived workers only after execution. `?includeArchived=true` returns the complete roster with `workerArchivedAt` on archived summaries. `AntiphonLogs` reads live sessions and `TestDataPrune` uses board links. TUI smoke and name searches can miss archived names. Scope CARD-2932 counts and projections identically when it lands. **Show stopped task workers** adds unarchived stopped workers only.

**D-3 · Eligibility.** Independent `Retention` switches `WorkerArchiveMode=Off` and `WorkerArchiveDays=0` each disable the pass. Propose **60 quiet days** to cover September and October, plus **7 days** (`WorkerArchiveGraceDays`) for inspection. Latest agent update, task completion and session end/last seen must precede the UTC cutoff (`TimeProvider`).

- Require Stopped and `PoolDelegateRelease.CanRelease` (IsPoolDelegate, no AlwaysOn, board or specialist role/owner). Exclude warm/reserved workers, current or assigned cards, standing links, channels, schedules, active pins and recovery obligations.
- Match all tasks by AgentId and linked sessions, including parks and open children via ParentSessionId. Require Succeeded/Failed/Canceled with CompletedAt. Blocked always vetoes, even parked. `AgentTaskDecisionQuestions` holds answer history. Hold pending questions/input, resumes, capacity waits and release debt.
- Require a task matching PersistentSessionId. Every linked session needs clear ownership, Stopped/Failed and exit code, signal or `SessionEndProof.Runner`. Hold missing, standing or card-bound sessions, outstanding stops and DelegateReleaseUnresolved. StandingSessionOwnership rejects pool resume. Direct `AgentSessionService.ResumeAsync` requires a card.
- Require ReadOnly, completed TaskWorktreeRetirement or Landed/AlreadyPresent with complete cleanup for each current attempt. Hold unproved Shared work, pending lands, dirty/unknown mirrors, remote paths/residue, unreleased slots, unsettled AgentTaskSyncDebts and unpublished-work incidents. Never probe Git or runners.

**D-4 · One sweep.** Run `WorkerArchive` before TaskMarks in `DataRetentionService.RunOnceAsync` at startup and every six hours by default. DryRun logs counts only (eligible, held by reason, marked, due). Mark starts the clock and clears invalid marks. Archive also hides due workers. Share one eligibility query. Atomically update up to 200 changes per sweep in ID order, skipping locked rows. Apply current grace and eligibility at expiry because dispatch, answers and restores can intervene. Live Off stops subsequent passes. Marks age and archives remain.

[CARD-2896](../../task-retention.md) deletes terminal trees independently. AgentTasks.AgentId has no FK and `TaskReferenceInventory` tolerates stale PoolReservedForRootTaskId. If deletion removes required evidence, leave the candidate visible. Never unpack task archives. Task restore preserves IDs without restoring worker visibility. Session and transcript retention still protect persistent pointers.

Operator-only `POST /api/operator/worker-archive/{id}/restore` previews unless `?execute=true`. Clear both stamps atomically and advance UpdatedAt for a fresh window. Repeats do nothing. No session starts.

## Known issues

New pins can commit after the sweep snapshot. Hide only unchanged stopped pool rows (`UpdatedAt < WorkerArchivedAt`) without open tasks or live sessions. Select open owners by status once (AgentId index covers requested aliases only). Reactivation wins on the next read even while Off. Clear stale stamps next writing pass.

## Slices in landing order

1. **S1 · V-1** Extend `server/Domain/Entities/Agent.cs`. Scaffold additive EF migration, designers and snapshot in `server/Migrations`. Check predecessor upgrade, IDs and null defaults.
2. **S2 · V-2** Wire D-2 and restore through `AgentEndpoints.cs`, `AgentDtos.cs`, `AgentService.cs`, `IAgentStore.cs`, `AgentStore.cs` and `TaskRetentionEndpoints.cs` using `OperatorCredential.Require` for restore. Update `docs/ops-http.md`. Test default, history, detail, authorization, preview, restore and reactivation with seeded rows.
3. **S3 · V-3** Add D-3/4 in `RetentionSettings.cs`, `appsettings.json`, `DataRetentionService.cs`, `IDataRetentionStore.cs` and `DataRetentionStore.Workers.cs`. Document rollout in `docs/task-retention.md`. Test each hold, cutoffs, modes, rollback, batch progress and task delete/restore during grace. **R-1** Update the exact pass order in DataRetentionServiceTests.

**Existing tests affected.** AgentServiceIntegrationTests and SmokeTests cover list callers. See [CARD-1782](../../../tests/impacted-classes.json) rows `migrations`, `persistence-model-checks`, `contracts` and `layering-guard`. No existing operation labels, remote scripts or statement budgets change.

### Checkpoints

Any OS, Integration. Commit red then green. No skips. Test files match classes (retention under `Application/`).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.Migrations.Tests | schema | `/*/*/WorkerArchiveMigrationTests/*` | V-1 | all pass | 1 | 2 | 4 | true |
| CP-2 | S2 | tests/Antiphon.Server.DataRetention.Tests | lists | `/*/*/WorkerArchiveApiTests/*` | V-2 | all pass | 4 | 3 | 6 | true |
| CP-3 | S3 | tests/Antiphon.Server.DataRetention.Tests | sweep | `/*/*/WorkerArchiveSweepTests/*` | V-3 | all pass | 7 | 3 | 6 | true |
| CP-4 | S3 | CP-3 | order | `/*/*/DataRetentionServiceTests/C1654_FailingPassLeavesLaterPassesRunning` | R-1 | all pass | 1 | 1 | 2 | true |

## Performance budget

CARD-2934 estimates are provisional, nine minutes per green run including builds. No Plan build or measured p95. Share PostgreSQL (15 s start, 10 ready), migrations (15), seed (5) and isolated web host (10) once per assembly as needed. Allow 2 s per clone, 5 per test body and 1 for teardown. Only CP-1 upgrades a predecessor. Fake time and zero child starts per test on either OS. Compare list SQL count, bytes and latency before/after on 3,148 seeded rows. Keep TRX and phase spans with checkpoint receipts, separating DB/HTTP, wall, build and slot wait (5 min cap). Record SHA, host, OS and load over first five ordinary runs. Set row and test timeouts near 2× measured p95. Debug any row, batch or run over 30 minutes.
