# rc23 clone rehearsal, part 2

**GO for the offline database upgrade and restore path.** rc23 reached HTTP 200 in 82.218 s and returned the exact candidate SHA. The 33 successor migrations committed together in 16.160012 s. `AgentTasks` held a granted `AccessExclusiveLock` for at least 15.357 s and kept its heap filenode. That hold is acceptable only when the production window drains readers and writers before migration. The window itself remains subject to operator approval and the decision on rc23's known PR-status regression.

| Step | Result | Evidence |
|---|---|---|
| Pins and production preflight | PASS | The remote `rc/2026-12-07.23` ref resolved to `45a97f99ef4438523e20cafa1e1e716235cf133a`. Desktop `/health` returned HTTP 200 and `/api/version` returned `5c0883bf203d122fdc7d4556e79087af2a683669`. Production PostgreSQL 16.14 used `antiphon-server2-postgres_pgdata`, with 242 IDs ending at `20261125151517_AddCallerReportSettlementReceipt`. The database client census showed one address, assigned to the desktop. |
| Archive identity and first restore | PASS | `antiphon-20261207T085301Z.dump`, 1,097,157,270 bytes, SHA-256 `abdeb6078ff421c4f59bebc84bc6cc2c2e73accee18743e366be6fab013ae3e1`. Stream and restore took 603.149 s. The clone held the exact 242-ID legacy set and lacked both the warnings migration and baseline marker. |
| Exact Linux images | PASS | Leased server2 builds from verified archives of clean exact-pin trees took 377.913 s for `197eba7d5bb15f356606ef7258ac0006d07842c7`, 317.471 s for rc23, and 305.778 s for the old SHA. All three images carried the expected full `SOURCE_REVISION` label. |
| Stepping stone | PASS | HTTP 200 and exact SHA in 67.775 s. Only `20261128054109_AddReviewNodeExecutionWarnings` was added, giving 243 IDs. Overall EF migration phase 20.401 s, seed 2.570 s. The DDL and ledger commit were in PID 2496, XID 1753, from 10:12:10.058937 to 10:12:10.632036 UTC, or 0.573099 s. |
| rc23 startup | PASS | HTTP 200 and exact SHA in 82.218 s. EF migration phase 22.189 s, seed 1.692 s. The source ledger set matched all 277 IDs after startup. |
| Data and index checks | PASS | Both core table row counts, all ten legacy-column sample digests and all three existing sequence states matched the archive. All 551 public indexes were valid, ready and live after rc23. The archive had 499. |
| Review detail, closure and backfills | PASS | Two isolated fixture details returned HTTP 200. The fixture checked legacy enum normalization, a closed run and gate, an audit node, a demo left open, and both resolved-thread ID fallbacks. The smoke took 6.287 s. |
| Native Windows probe and AppHost restore | REQUIRED, PASS | The old-to-rc23 delta changes `BuildSlot.cs` and `NativeProcessOwner.cs` and adds `NativeProcessOwner.BuildSlot.cs`. Native Windows 10.0.19045 and PowerShell 7.7.0 ran the two fresh processes at the exact pin with the process opt-out absent, the native lock absent, and the desktop broker idle at admission. Both leases were granted and released, with child exit 0. The probe resolved `C:\Program Files\dotnet\dotnet.exe` and reported SDK 10.0.300. The AppHost restore took 7.343 s and emitted NU1904 for `Aspire.Dashboard.Sdk.win-x64` 9.3.0 and NU1903 for `Aspire.Hosting.AppHost` 9.3.0. |
| Qualification observation | COMPLETE, FAILED | Impact run `eec4ac16` completed at 06:35:23 UTC with exit 1, `testsPassed=false` and `coverageComplete=true`. The remote-spill and persistence fixtures failed, and the 140-character PR-status regression remains at this pin. It earns zero release credit. |
| Clean rollback restore and old boot | PASS | Second restore took 486.797 s, with 496.524 s through clone provisioning and ledger checks. The old SHA reached HTTP 200 in 54.852 s. The 242-ID ledger, counts, sampled rows and sequence values still matched the archive after the boot. |
| Old reader on upgraded data | INCOMPATIBLE | The old SHA reached HTTP 200 health in 33.644 s and could read the normalized legacy run. It returned HTTP 500 on the rc23-only `Prompt` node that rc23 read successfully. The upgraded ledger remained at 277 IDs. |
| Cleanup and production comparison | PASS | Both clones, all owned app containers and image tags, both dedicated builders, the source staging and all private env files were removed. Before and after container, volume and network inventories matched exactly. The production PostgreSQL container ID, start time, image and mount matched. Desktop health stayed HTTP 200 at the old SHA, and production stayed on the same 242-ID ledger. |

Both PostgreSQL clones use the verified digest for 16.14, distinct task-owned volumes and internal networks, and no published ports. Every app had zero mounts and shared only its scratch PostgreSQL network. The scratch connection credential was generated per clone. SessionRunner, PhoneHomeRunner, the Hangfire worker, Schedules, ChannelBridge, and review polling were off. The only added business data was the explicitly synthetic review fixture. [Activation runbook](2026-12-07-rc23-activation-runbook.md#2-human-only--approve-the-window-and-bind-the-exact-pin-clone-rehearsal)

Two harness corrections preceded the accepted runs. An image-build wrapper fell back to an unleased desktop build after HTTP 404 and was stopped. The corrected desktop request reached its memory floor, so the builds moved to the server2 broker. The initial server2 source unpack gave tracked files owner-only permissions inside the staged tree. That image's nonroot startup exited 134 with `System.UnauthorizedAccessException: Access to the path '/app/appsettings.json' is denied.` The database ledger stayed at 242. Preserving the archived modes fixed the image and allowed the stepping stone to apply its migration once.

## Ledger, transaction and DDL

The final five IDs, in order, were `20261206013000_AddReviewTriggerRepositoryPolicy`, `20261206140000_AddReviewNodeCostSource`, `20261206170000_AddReviewFindingPlacement`, `20261206190000_AddReviewCredentialProfiles`, and `20261206200000_AddReviewCredentialFingerprints`.

| Transaction | PostgreSQL PID / XID | `xact_start` UTC | PostgreSQL commit UTC | Duration |
|---|---|---|---|---:|
| Baseline ledger marker only | 3043 / 2029 | 10:17:19.706552 | 10:17:20.208812 | 0.502260 s |
| All 33 post-baseline migrations | 3047 / 2030 | 10:17:25.395488 | 10:17:41.555500 | 16.160012 s |

The commit timestamp came from `pg_xact_commit_timestamp(xmin)` on the applied ledger rows. The 33 successor IDs had the same `xmin`. All 34 rc23 ledger entries recorded EF `ProductVersion` 9.0.21. The `AgentTasks` index build logged 128 ms and FK creation 7 ms in `AddReviewPackTaskBinding`. PID 3047 held the exclusive lock from that migration across the last successor. It was first sampled at 10:17:26.190863 UTC, last sampled at 10:17:41.548285, and absent at the next tick at 10:17:41.565978, just after the commit. The baseline marker used a separate transaction. Total time in the two transactions was 16.662272 s. The broader 22.189 s EF phase also includes the interval between the transactions and migration setup.

| Relation | Archive rows | rc23 rows | Archive → rc23 filenode | Archive → rc23 total bytes | `n_tup_ins` archive → rc23 | `n_tup_upd` archive → rc23 |
|---|---:|---:|---|---|---|---|
| `AgentTasks` | 36,645 | 36,645 | 16554 → 16554 | 189,366,272 → 189,374,464 | 36,645 → 36,645 | 0 → 73–74 |
| `TranscriptEntries` | 5,515,707 | 5,515,707 | 17215 → 17215 | 4,198,064,128 → 4,198,154,240 | 5,515,707 → 5,515,707 | 0 → 0 |

Both relations kept their heap sizes and filenodes. The filenode comparison found zero rewrites across pre-existing tables over 64 MiB including indexes. `AgentTasks` already had 60 ordinary tuple updates after stepping-stone startup. The first rc23 census captured 73 and a second captured 74. Neither table reported tuple deletions. The original sample query included the new nullable `CheckFactsSnapshotJson` field by mistake. Projecting onto the original columns restored all five `AgentTasks` digest matches without another app start, migration, or write.

## Review fixture

Two scratch review runs were inserted after the stepping stone stopped. One represented a walked GitHub review with no captured repository identity and one was a demo without a pinned head. The walker's persisted `Superseded` node normalized to `Skipped` and outcome `superseded`. The closure marked the other node the same way, completed the gate, moved the run to `Closed/Done`, and wrote a `review-run-close` audit node with actor `system:migration` and previous status `AwaitingFixes`. The demo remained `AtGate`. rc23's API returned the normalized nodes as `Superseded` with null outcome, matching its DTO mapping. An accepted finding resolved from the thread ID and a second accepted finding fell back to the comment ID. Repository-identity and duplicate-selection statements had zero matching rows on this legacy path. The later `Prompt` fixture exercised a new rc23 enum value on the upgraded clone without changing the migration run.

| Backfill statement | Rows | PostgreSQL execution (ms) |
|---|---:|---:|
| Normalize superseded node status | 1 | 0.079 |
| Backfill repository identity | 0 | 0.012 |
| Select duplicate closures | 0 | 53.782 |
| Select walked unbound closures | 1 | 0.200 |
| Close runs | 1 | 0.255 |
| Complete gates | 1 | 0.115 |
| Retire nodes | 1 | 0.060 |
| Insert closure audit | 1 | 0.392 |
| Backfill resolved-thread IDs | 2 | 0.111 |

The local review-detail smoke exercised no PR-status delivery. The exact-pin qualification witness already reproduced the separate truncation defect, with two passes and one failure in `ReviewCliFailureWorkflowTests`. The result concerns the live PR summary and remains open at rc23. [Qualification evidence and fixes](2026-12-07-rc23-activation-runbook.md#qualification-and-activation-authority)

## Rollback proof

The second clone restored the same archive into a fresh volume and network. The archive still matched the specified digest and size after both reads. The old build booted on this clean clone. Its post-boot checks matched the original ledger, core rows, review counts, ten sample digests, and the three sequence states. The existing sequences preserved `ChannelInbounds_AcceptanceSequence_seq` at 294, `HostLoadHourlyRollups_Id_seq` at 1 with `is_called=false`, and `HostLoadSamples_Id_seq` at 718339.

The old binary also booted on the upgraded schema and read the normalized legacy review with HTTP 200. Its read of a valid rc23 `Prompt` node returned HTTP 500 and `An unexpected error occurred.` The server logged `Cannot convert string value 'Prompt' from the database to any value in the mapped 'ReviewNodeKind' enum.` Health therefore passes on a schema where an old reader can fail on valid rc23 data. The restore path recovered the previously supported database, including the 242-ID ledger. [Schema rollback procedure](2026-12-07-rc23-activation-runbook.md#9-human-only--restore-the-rollback-point-if-the-schema-upgrade-must-be-reversed)

## EF migration commands

Command times are EF log durations in execution order, including each ledger insert. The wall interval ends at the next application event or completion of the migration phase. The baseline was a ledger insert in its separate transaction. The stepping-stone application-to-completion interval was 552.1 ms. Its configured logging level did not emit an individual EF command duration.

| Migration | EF commands (ms) | Interval (ms) |
|---|---|---:|
| `20261128222819_AddReviewPackTaskBinding` | 1, 2, 1, 1, 128, 7, 1 | 871.4 |
| `20261129075621_BindReviewRepositoryIdentity` | 1, 1, 28, 1 | 687.9 |
| `20261129092214_AddDispatcherAdmissionReceipts` | 315, 8, 1 | 787.9 |
| `20261130042222_ClaimReviewPollingCommands` | 0, 5, 2, 0 | 559.3 |
| `20261130111006_AcknowledgeReviewPollingCommands` | 0, 24, 1, 1, 0, 0, 0 | 422.9 |
| `20261130123310_EnforceOneOpenReviewRunPerPullRequest` | 7, 1, 1, 79, 23, 1 | 506.4 |
| `20261130133901_ScopeReviewWorkflowRevisions` | 0, 1, 0, 0, 0, 348, 116, 112, 1 | 981.0 |
| `20261130195809_AddScheduleDelegateKind` | 1, 1, 1, 0 | 425.2 |
| `20261201064722_AddReviewRunDryRun` | 6, 1, 0 | 417.5 |
| `20261201091017_AddScheduleReviewRunKind` | 1, 0, 1 | 421.9 |
| `20261201155910_AddReviewSourcePinEvents` | 48, 2, 0 | 442.7 |
| `20261201182010_AddReviewRunPendingWorkflowRevision` | 5, 1 | 386.4 |
| `20261203013701_AddReviewCliProfiles` | 5, 5, 1, 0 | 335.5 |
| `20261203024246_AddReviewSourcePinEventDrafts` | 1, 1, 1, 1 | 413.2 |
| `20261203035617_AddReviewModelCache` | 1, 1, 1, 1, 117, 11, 2, 0 | 543.4 |
| `20261203083551_AddReviewOutboxEvents` | 37, 4, 2, 0 | 539.8 |
| `20261203115511_AddByoaKeys` | 5, 20, 2, 9, 23, 6, 7, 3 | 534.7 |
| `20261203115823_AddCheckFactsSnapshot` | 1, 1 | 462.6 |
| `20261203155725_AddReviewArtifactBlobs` | 7, 2, 1 | 424.7 |
| `20261203162654_AddSubscriptionQuotaObservations` | 4, 2, 1 | 413.8 |
| `20261203181457_AddByoaViaKeyIds` | 1, 1, 0, 1 | 629.3 |
| `20261203200639_MaintainReviewOutbox` | 1, 1, 0, 0, 0, 0, 0, 0, 4, 2, 2, 8, 1 | 399.3 |
| `20261203211612_AddReviewRunTemplateSnapshot` | 3, 1 | 427.7 |
| `20261203214057_TrackReviewHostThreadResolution` | 3, 7, 1 | 409.5 |
| `20261205210601_AddReviewTriggerCoverageNotes` | 6, 4, 5, 2 | 413.3 |
| `20261205215855_AddReviewTriggerPolicy` | 5, 4, 16, 17, 11, 3, 8, 8, 1 | 471.9 |
| `20261205223500_AddReviewBehindAndSeenRepositories` | 1, 0, 11, 1 | 368.5 |
| `20261206005022_AddReviewTriggerOverrides` | 1, 5, 4, 8, 8, 8, 15, 2, 2, 1 | 422.4 |
| `20261206013000_AddReviewTriggerRepositoryPolicy` | 1, 0, 4, 1 | 402.8 |
| `20261206140000_AddReviewNodeCostSource` | 2, 3 | 420.0 |
| `20261206170000_AddReviewFindingPlacement` | 1, 1, 1, 0 | 376.4 |
| `20261206190000_AddReviewCredentialProfiles` | 1, 1, 4, 1 | 359.8 |
| `20261206200000_AddReviewCredentialFingerprints` | 1, 2 | 445.3 |

## Granted exclusive relation locks

The stepping stone produced 2,897 observation ticks at a 24.998 ms median and 114.299 ms maximum gap. Its sampled migration hold was the history table AccessExclusiveLock on PID 2496, at least 0.551 s across 23 ticks.

rc23 produced 3,350 ticks at a 25.002 ms median and 152.078 ms maximum gap. Each duration is a lower bound from the first to the last sample. A zero duration means a single observation. Rows group relations that share all displayed bounds and holder attributes. Bold durations exceed five seconds. Large-table markers use the archive total relation size, including indexes. Relation OIDs identify objects whose names were unavailable to the sampler and the post-commit catalog. The migration label identifies what was running at the sample time. The AgentTasks and ReviewRuns ShareRowExclusiveLock group first appeared around the boundary with BindReviewRepositoryIdentity. The AgentTasks FK in AddReviewPackTaskBinding is the source DDL for that pair. TranscriptEntries had no sampled granted exclusive relation lock during the migration transaction.

| Relation | PID | Mode | Lower bound (s) | Samples | Migration at first sample | Last migration sampled |
|---|---:|---|---:|---:|---|---|
| `__EFMigrationsHistory` | 3047 | AccessExclusiveLock | **16.132** | 646 | startup outside EF loop | 20261206200000_AddReviewCredentialFingerprints |
| `AgentTasks` (>64 MiB) | 3047 | AccessExclusiveLock | **15.357** | 615 | 20261128222819_AddReviewPackTaskBinding | 20261206200000_AddReviewCredentialFingerprints |
| `IX_AgentTasks_ReviewerAttempt` | 3047 | AccessExclusiveLock | **15.331** | 614 | 20261128222819_AddReviewPackTaskBinding | 20261206200000_AddReviewCredentialFingerprints |
| `AgentTasks` (>64 MiB), `ReviewRuns` | 3047 | ShareRowExclusiveLock | **15.207** | 609 | 20261129075621_BindReviewRepositoryIdentity | 20261206200000_AddReviewCredentialFingerprints |
| `__EFMigrationsHistory` | 3047 | RowExclusiveLock | **15.207** | 609 | 20261129075621_BindReviewRepositoryIdentity | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewSubjects`, `IX_ReviewSubjects_ProviderRepositoryKey` | 3047 | AccessExclusiveLock | **14.557** | 583 | 20261129075621_BindReviewRepositoryIdentity | 20261206200000_AddReviewCredentialFingerprints |
| `AgentTaskAdmissionAlerts` | 3047 | AccessExclusiveLock | **14.007** | 561 | 20261129092214_AddDispatcherAdmissionReceipts | 20261206200000_AddReviewCredentialFingerprints |
| `PK_AgentTaskAdmissionAlerts` | 3047 | AccessExclusiveLock | **13.807** | 553 | 20261129092214_AddDispatcherAdmissionReceipts | 20261206200000_AddReviewCredentialFingerprints |
| `AgentTaskAdmissionRetries`, `OID 423905`, `OID 423906`, `PK_AgentTaskAdmissionRetries` | 3047 | AccessExclusiveLock | **13.731** | 550 | 20261130042222_ClaimReviewPollingCommands | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewNodeExecutions`, `PK_ReviewNodeExecutions`, `IX_ReviewNodeExecutions_RunId_Iteration` | 3047 | RowExclusiveLock | **13.181** | 528 | 20261130111006_AcknowledgeReviewPollingCommands | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewPollingCommandClaims`, `OID 423912`, `OID 423913`, `PK_ReviewPollingCommandClaims` | 3047 | AccessExclusiveLock | **13.181** | 528 | 20261130111006_AcknowledgeReviewPollingCommands | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewRuns` | 3047 | AccessExclusiveLock | **12.357** | 495 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewRuns`, `PK_ReviewRuns`, `IX_ReviewRuns_Status_UpdatedAt`, `IX_ReviewRuns_SubjectId`, `IX_ReviewRuns_WorkflowRevisionId` | 3047 | RowExclusiveLock | **12.332** | 494 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewGates`, `PK_ReviewGates`, `IX_ReviewGates_RunId`, `IX_ReviewGates_Status_OpenedAt`, `OID 423919` | 3047 | RowExclusiveLock | **12.276** | 492 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | 20261206200000_AddReviewCredentialFingerprints |
| `OID 423919`, `OID 423922`, `OID 423923` | 3047 | AccessExclusiveLock | **12.276** | 492 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ReviewRuns_OpenPullRequest` | 3047 | AccessExclusiveLock | **12.257** | 491 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewWorkflowRevisions`, `IX_ReviewWorkflowRevisions_Hash` | 3047 | AccessExclusiveLock | **11.832** | 474 | 20261130133901_ScopeReviewWorkflowRevisions | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ReviewWorkflowRevisions_Hash` | 3047 | AccessExclusiveLock | **11.482** | 460 | 20261130133901_ScopeReviewWorkflowRevisions | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ReviewWorkflowRevisions_Scope_RepositoryKey_CreatedAt` | 3047 | AccessExclusiveLock | **11.382** | 456 | 20261130133901_ScopeReviewWorkflowRevisions | 20261206200000_AddReviewCredentialFingerprints |
| `ScheduleFires`, `Schedules` | 3047 | AccessExclusiveLock | **10.832** | 434 | 20261201064722_AddReviewRunDryRun | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewSourcePinEvents`, `OID 423933`, `OID 423934` | 3047 | AccessExclusiveLock | **9.607** | 385 | 20261201155910_AddReviewSourcePinEvents | 20261206200000_AddReviewCredentialFingerprints |
| `PK_ReviewSourcePinEvents`, `IX_ReviewSourcePinEvents_SourceName_At` | 3047 | AccessExclusiveLock | **9.557** | 383 | 20261201182010_AddReviewRunPendingWorkflowRevision | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewNodeExecutions` | 3047 | AccessExclusiveLock | **8.832** | 354 | 20261203024246_AddReviewSourcePinEventDrafts | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewModelCacheEntries`, `OID 423942`, `OID 423943` | 3047 | AccessExclusiveLock | **8.007** | 321 | 20261203035617_AddReviewModelCache | 20261206200000_AddReviewCredentialFingerprints |
| `PK_ReviewModelCacheEntries` | 3047 | AccessExclusiveLock | **7.907** | 317 | 20261203035617_AddReviewModelCache | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ReviewModelCacheEntries_Key`, `IX_ReviewModelCacheEntries_LastUsedAt` | 3047 | AccessExclusiveLock | **7.882** | 316 | 20261203083551_AddReviewOutboxEvents | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewOutboxEvents_Sequence_seq` | 3047 | AccessExclusiveLock | **7.381** | 296 | 20261203083551_AddReviewOutboxEvents | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewOutboxEvents_Sequence_seq` | 3047 | RowExclusiveLock | **7.352** | 295 | 20261203083551_AddReviewOutboxEvents | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewOutboxEvents_Sequence_seq` | 3047 | ShareRowExclusiveLock | **7.352** | 295 | 20261203083551_AddReviewOutboxEvents | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewOutboxEvents`, `OID 423952`, `OID 423953`, `PK_ReviewOutboxEvents`, `IX_ReviewOutboxEvents_Id` | 3047 | AccessExclusiveLock | **7.352** | 295 | 20261203083551_AddReviewOutboxEvents | 20261206200000_AddReviewCredentialFingerprints |
| `OID 423957` | 3047 | AccessExclusiveLock | **7.332** | 294 | 20261203115511_AddByoaKeys | 20261206200000_AddReviewCredentialFingerprints |
| `ByoaKeys`, `OID 423961`, `OID 423962`, `PK_ByoaKeys`, `ByoaKeyRequests` | 3047 | AccessExclusiveLock | **6.881** | 276 | 20261203115511_AddByoaKeys | 20261206200000_AddReviewCredentialFingerprints |
| `ByoaKeys`, `ByoaKeyRequests` | 3047 | ShareRowExclusiveLock | **6.853** | 275 | 20261203115511_AddByoaKeys | 20261206200000_AddReviewCredentialFingerprints |
| `OID 423968`, `OID 423969`, `PK_ByoaKeyRequests`, `IX_ByoaKeyRequests_KeyId_At`, `IX_ByoaKeyRequests_ReviewRunId_At`, `IX_ByoaKeys_KeyHash` | 3047 | AccessExclusiveLock | **6.853** | 275 | 20261203115511_AddByoaKeys | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ByoaKeys_OwnerLogin_CreatedAt` | 3047 | AccessExclusiveLock | **6.824** | 274 | 20261203115511_AddByoaKeys | 20261206200000_AddReviewCredentialFingerprints |
| `IX_ByoaKeys_Prefix` | 3047 | AccessExclusiveLock | **6.802** | 273 | 20261203115823_AddCheckFactsSnapshot | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewArtifactBlobs`, `OID 423985`, `OID 423986`, `PK_ReviewArtifactBlobs`, `IX_ReviewArtifactBlobs_LastWrittenAt` | 3047 | AccessExclusiveLock | **5.927** | 238 | 20261203155725_AddReviewArtifactBlobs | 20261206200000_AddReviewCredentialFingerprints |
| `SubscriptionQuotaObservations`, `PK_SubscriptionQuotaObservations`, `IX_SubscriptionQuotaObservations_SlotAt` | 3047 | AccessExclusiveLock | **5.507** | 221 | 20261203181457_AddByoaViaKeyIds | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewFindingEvents`, `ReviewGates` | 3047 | AccessExclusiveLock | 4.882 | 196 | 20261203181457_AddByoaViaKeyIds | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewConfigObservations`, `OID 424000`, `OID 424001`, `PK_ReviewConfigObservations`, `IX_ReviewOutboxEvents_DeadLetters`, `IX_ReviewOutboxEvents_Pending`, `IX_ReviewOutboxEvents_PublishedAt` | 3047 | AccessExclusiveLock | 4.483 | 180 | 20261203200639_MaintainReviewOutbox | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewFindings` | 3047 | AccessExclusiveLock | 3.657 | 147 | 20261203214057_TrackReviewHostThreadResolution | 20261206200000_AddReviewCredentialFingerprints |
| `ReviewFindings`, `PK_ReviewFindings`, `IX_ReviewFindings_RunId_Key`, `IX_ReviewFindings_RunId_Status` | 3047 | RowExclusiveLock | 3.632 | 146 | 20261205210601_AddReviewTriggerCoverageNotes | 20261206200000_AddReviewCredentialFingerprints |
| `review_trigger_coverage_note`, `OID 424010`, `OID 424011`, `PK_review_trigger_coverage_note`, `IX_review_trigger_coverage_note_created_at`, `IX_review_trigger_coverage_note_kind_event_type_action` | 3047 | AccessExclusiveLock | 3.231 | 130 | 20261205210601_AddReviewTriggerCoverageNotes | 20261206200000_AddReviewCredentialFingerprints |
| `review_repository`, `OID 424019`, `OID 424020` | 3047 | AccessExclusiveLock | 2.832 | 114 | 20261205215855_AddReviewTriggerPolicy | 20261206200000_AddReviewCredentialFingerprints |
| `PK_review_repository`, `review_trigger_decision`, `OID 424026`, `OID 424027`, `PK_review_trigger_decision`, `review_trigger_rule`, `OID 424033`, `OID 424034`, `PK_review_trigger_rule` | 3047 | AccessExclusiveLock | 2.807 | 113 | 20261205215855_AddReviewTriggerPolicy | 20261206200000_AddReviewCredentialFingerprints |
| `review_trigger_rule`, `review_trigger_rule_revision` | 3047 | ShareRowExclusiveLock | 2.782 | 112 | 20261205215855_AddReviewTriggerPolicy | 20261206200000_AddReviewCredentialFingerprints |
| `review_trigger_rule_revision`, `OID 424040`, `OID 424041`, `PK_review_trigger_rule_revision`, `IX_review_trigger_decision_created_at` | 3047 | AccessExclusiveLock | 2.782 | 112 | 20261205215855_AddReviewTriggerPolicy | 20261206200000_AddReviewCredentialFingerprints |
| `IX_review_trigger_decision_repository_id_pr_created_at`, `IX_review_trigger_decision_repository_id_pr_head_sha_result`, `IX_review_trigger_rule_scope_kind_scope_key` | 3047 | AccessExclusiveLock | 2.757 | 111 | 20261205223500_AddReviewBehindAndSeenRepositories | 20261206200000_AddReviewCredentialFingerprints |
| `review_repository`, `review_repository_event_bucket` | 3047 | ShareRowExclusiveLock | 2.382 | 96 | 20261206005022_AddReviewTriggerOverrides | 20261206200000_AddReviewCredentialFingerprints |
| `review_repository_event_bucket`, `OID 424056`, `OID 424057`, `review_repository_event_bucket_pkey`, `ix_review_repository_event_bucket_bucket` | 3047 | AccessExclusiveLock | 2.382 | 96 | 20261206005022_AddReviewTriggerOverrides | 20261206200000_AddReviewCredentialFingerprints |
| `review_trigger_override`, `OID 424069`, `OID 424070`, `PK_review_trigger_override`, `review_trigger_override_decision`, `OID 424076`, `OID 424077`, `PK_review_trigger_override_decision`, `IX_review_trigger_override_repository_id_pr_removed_at` | 3047 | AccessExclusiveLock | 2.008 | 81 | 20261206005022_AddReviewTriggerOverrides | 20261206200000_AddReviewCredentialFingerprints |
| `IX_review_trigger_override_rule_scope_rule_key_created_at`, `IX_review_trigger_override_user_login`, `IX_review_trigger_override_decision_created_at` | 3047 | AccessExclusiveLock | 1.983 | 80 | 20261206005022_AddReviewTriggerOverrides | 20261206200000_AddReviewCredentialFingerprints |
| `IX_review_trigger_override_decision_repository_id_pr_created_at`, `IX_review_trigger_override_decision_repository_id_pr_head_sha_~` | 3047 | AccessExclusiveLock | 1.957 | 79 | 20261206013000_AddReviewTriggerRepositoryPolicy | 20261206200000_AddReviewCredentialFingerprints |
| `review_trigger_budget`, `OID 424089`, `OID 424090`, `PK_review_trigger_budget` | 3047 | AccessExclusiveLock | 1.557 | 63 | 20261206140000_AddReviewNodeCostSource | 20261206200000_AddReviewCredentialFingerprints |
| `__EFMigrationsHistory` | 3043 | ShareRowExclusiveLock | 0.676 | 28 | 20261128220532_Baseline | same |
| `__EFMigrationsHistory` | 3043 | RowExclusiveLock | 0.626 | 26 | 20261128220532_Baseline | same |
| `pg_attribute` | 3159 | ShareUpdateExclusiveLock | 0.560 | 18 | other scratch backend | same |
| `IX_ReviewNodeExecutions_CredentialProfile_CompletedAt` | 3047 | AccessExclusiveLock | 0.407 | 17 | 20261206200000_AddReviewCredentialFingerprints | same |
| `pg_depend` | 3047 | RowExclusiveLock | 0.325 | 14 | 20261130133901_ScopeReviewWorkflowRevisions | same |
| `pg_class` | 3047 | RowExclusiveLock | 0.225 | 10 | 20261129092214_AddDispatcherAdmissionReceipts | same |
| `pg_description` | 3047 | RowExclusiveLock | 0.200 | 9 | 20261130133901_ScopeReviewWorkflowRevisions | same |
| `pg_class` | 3159 | ShareUpdateExclusiveLock | 0.192 | 8 | other scratch backend | same |
| `pg_inherits` | 3047 | RowExclusiveLock | 0.075 | 4 | 20261130133901_ScopeReviewWorkflowRevisions | same |
| `IX_AgentTasks_ReviewerAttempt` | 3056 | AccessExclusiveLock | 0.074 | 4 | 20261128222819_AddReviewPackTaskBinding | same |
| `HostLoadSamples` (>64 MiB), `pg_toast_16899`, `pg_toast_16899_index`, `PK_HostLoadSamples`, `IX_HostLoadSamples_DerivedAge`, `IX_HostLoadSamples_PendingDerived`, `IX_HostLoadSamples_PhysicalHostKey_SampledAt_Id`, `IX_HostLoadSamples_RunnerStoreId_BootId_Sequence` | 3097 | RowExclusiveLock | 0.058 | 3 | startup outside EF loop | same |
| `HostOccupancySamples`, `PK_HostOccupancySamples`, `IX_HostOccupancySamples_HostId_SampledAt` | 3150 | RowExclusiveLock | 0.032 | 2 | startup outside EF loop | same |
| `pg_namespace`, `pg_namespace_nspname_index`, `pg_namespace_oid_index` | 3047 | RowExclusiveLock | 0.028 | 2 | 20261130123310_EnforceOneOpenReviewRunPerPullRequest | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3098 | RowExclusiveLock | 0.028 | 2 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3098 | RowExclusiveLock | 0.012 | 2 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3097 | RowExclusiveLock | 0.005 | 2 | startup outside EF loop | same |
| `AgentIncidents` | 3147 | RowExclusiveLock | 0.005 | 2 | startup outside EF loop | same |
| `pg_type`, `pg_depend`, `pg_depend_depender_index`, `pg_depend_reference_index` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261129092214_AddDispatcherAdmissionReceipts | same |
| `pg_type`, `pg_class`, `pg_type_oid_index`, `pg_type_typname_nsp_index` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261203115511_AddByoaKeys | same |
| `pg_attribute` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261128222819_AddReviewPackTaskBinding | same |
| `pg_class` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261129075621_BindReviewRepositoryIdentity | same |
| `pg_sequence`, `pg_sequence_seqrelid_index` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261203083551_AddReviewOutboxEvents | same |
| `pg_attrdef` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261130111006_AcknowledgeReviewPollingCommands | same |
| `pg_init_privs` | 3047 | RowExclusiveLock | 0.000 | 1 | 20261130133901_ScopeReviewWorkflowRevisions | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3097 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications` | 3097 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `review_repository`, `PK_review_repository` | 3097 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3098 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3098 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandRequests`, `PK_AgentTaskLandRequests`, `IX_AgentTaskLandRequests_IsPending_LastProgressAt`, `IX_AgentTaskLandRequests_TaskId` | 3098 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `LegacyCheckNotePublications`, `PK_LegacyCheckNotePublications`, `IX_LegacyCheckNotePublications_Check`, `IX_LegacyCheckNotePublications_Event`, `IX_LegacyCheckNotePublications_Notification`, `IX_LegacyCheckNotePublications_RecoveryId`, `IX_LegacyCheckNotePublications_Run` | 3145 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `review_trigger_budget` | 3145 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3146 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3147 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3147 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandRequests`, `PK_AgentTaskLandRequests`, `IX_AgentTaskLandRequests_IsPending_LastProgressAt`, `IX_AgentTaskLandRequests_TaskId` | 3147 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `PK_AgentIncidents`, `IX_AgentIncidents_AgentId_CreatedAt` | 3147 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTaskLandNotifications` (>64 MiB), `PK_AgentTaskLandNotifications`, `IX_AgentTaskLandNotifications_RequestId`, `IX_AgentTaskLandNotifications_SourceEventId`, `IX_AgentTaskLandNotifications_State_NextAttemptAt_Id` | 3148 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `AgentTasks` (>64 MiB) | 3149 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `TaskSupervisionNotices`, `PK_TaskSupervisionNotices`, `IX_TaskSupervisionNotices_NextAttemptAt_Id`, `IX_TaskSupervisionNotices_NextReportScanAt_Id`, `IX_TaskSupervisionNotices_PurposeIdentity`, `IX_TaskSupervisionNotices_RecipientSessionId`, `IX_TaskSupervisionNotices_SessionId` | 3149 | RowExclusiveLock | 0.000 | 1 | startup outside EF loop | same |
| `pg_class` | 3159 | RowExclusiveLock | 0.000 | 1 | other scratch backend | same |
| `pg_statistic`, `pg_statistic_relid_att_inh_index` | 3159 | RowExclusiveLock | 0.000 | 1 | other scratch backend | same |
| `pg_statistic`, `pg_statistic_relid_att_inh_index` | 3159 | RowExclusiveLock | 0.000 | 1 | other scratch backend | same |

## Window estimate

The forward clone estimate is **9 min 36 s** from a 7-minute snapshot allowance, the 67.775 s and 82.218 s container starts, and the 6.287 s review smoke. Stage the builds before the window. For the actual Windows window, use **16–20 minutes** for the snapshot, two historical 3–5 minute AppHost starts and a 3-minute smoke allowance. The runbook's separate in-window restore drill adds about **10 minutes**, for **26–30 minutes** before rollback. The native run measured the AppHost restore substep. The Linux startup timings are evidence for the database path.

The measured clean rollback restore plus old boot was **9 min 2 s**, before acceptance checks. Reserve **19 additional minutes** for a rollback that needs the slower observed restore, a Windows AppHost start and recovery checks. Keep the production database and ingress offline through the successor transaction. The operator's window approval and the decision about the known PR-status regression are separate from the passing database and rollback evidence.

## Cleanup and storage

Storage accounting covered **15,985,688,576 bytes** of server2 BuildKit and source staging, **828,608,512 bytes** of desktop BuildKit state and **1,065,499,086 desktop file bytes** from the scratch source trees, archives and private env files. The two PostgreSQL volumes and all three app images were removed. A BusyBox storage measurement error interrupted the first cleanup after both databases were removed and before the transient byte counters were saved. The resumed cleanup used the supported unit and preserved its measurements. The volume allocation and shared image-layer reclamation remain unquantified. The last logical public-relation totals were 6,153,625,600 bytes on the upgraded clone and 6,152,110,080 bytes on the archive baseline.

The server2 container, volume and network comparisons and the desktop health/version comparison each had zero differences. The production PostgreSQL container ID, start time, image and mounted volume also matched. Its database size moved from 7,099,112,471 to 7,100,005,399 bytes while it continued serving. The production ledger count and latest ID matched before and after. No production restart, snapshot or write was performed.

--- next stage ---

next: none
handoff: Use the offline upgrade and proven restore path after the operator approves the window and records the decision on the known rc23 PR-status regression.
artifact: `docs/investigations/2026-12-07-rc23-clone-rehearsal-2.md`
