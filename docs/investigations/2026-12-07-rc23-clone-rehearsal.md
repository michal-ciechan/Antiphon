# rc23 exact-pin clone rehearsal — 2026-12-07

**NO-GO for the production window.** The rc23 clone held a granted PostgreSQL `AccessExclusiveLock` on `AgentTasks` for **at least 6.475 seconds**. This crossed the rehearsal stop threshold of approximately 5 seconds on a large table. The scratch app was stopped. Its ledger retained the baseline marker and ended at **244 of 277** IDs.

| Preflight | Result | Evidence |
|---|---|---|
| Exact target and production identity | PASS | The remote `rc/2026-12-07.23` tip is `45a97f99ef4438523e20cafa1e1e716235cf133a`. Desktop `/health` returned 200 and both version endpoints reported `5c0883bf203d122fdc7d4556e79087af2a683669`. |
| Live ledger and host | PASS | PostgreSQL 16.14 on server2, 7,097,678,871 database bytes. Its 242 IDs match the exact frozen legacy manifest minus `20261128054109_AddReviewNodeExecutionWarnings`. Neither that ID nor the baseline marker is present. The candidate contains 243 frozen IDs and 34 baseline and successor IDs. Server2 had 457,127,030,784 free bytes on the Docker filesystem. |
| Latest verified archive | PASS | `antiphon-20261202T075004Z.dump`, 1,069,525,124 bytes. The configured destination's successful verification receipt reports 153 tables and hash prefix `ca2df39b9b36`, which matches the computed SHA-256 `ca2df39b9b361f300535609d4f764c605c621c9b25d85e5462d6858b00ad3749`. The OneDrive destination lists the same newest file. The archive is roughly five days older than the rehearsal. |
| Qualification observation | PASS | `qualification-observe` returned `completed` for `eec4ac16` at 06:35:23 UTC, native exit 1, `testsPassed=false`, and `coverageComplete=true`. The Impact result earns zero release credit. The runbook records the remote-spill fixture, persistence fixture and PR status regression. |
| Native Windows probe and AppHost restore | REQUIRED | The production-to-candidate diff changes `scripts/lib/Antiphon.Nightly/BuildSlot.cs`, `NativeProcessOwner.cs`, and adds `NativeProcessOwner.BuildSlot.cs`. The three rc-only picks do not change those files. The activation delta still changes the build-slot path. |

The production AppHost served `5c0883bf203d122fdc7d4556e79087af2a683669` throughout the preflight and cleanup checks. The clone had the same starting ledger as production. It contained 35,315 `AgentTasks` rows (178,642,944 bytes including indexes) and 5,314,562 `TranscriptEntries` rows (4,051,542,016 bytes including indexes). The corresponding live catalog estimates were 37,771 and 5,513,316 rows, with 201,105,408 and 4,619,747,328 bytes respectively. The clone had 153 public tables and 5,963,807,767 database bytes. Both environments had empty `ReviewRuns`, `ReviewNodeExecutions`, and `ReviewFindings` at the preflight checks. [rc23 activation runbook, step 2](2026-12-07-rc23-activation-runbook.md#2-human-only--approve-the-window-and-bind-the-exact-pin-clone-rehearsal)

## Step results

| Step | Result | Observed evidence |
|---|---|---|
| Sanctioned restore verification | PASS | `postgres-snapshot --plain --execute --restore-drill --target server2` exited 0 after **580 s**. It found 153 public tables in the network-none restore and removed that scratch container and volume. |
| Application clone restore and fencing | PASS | **560.623 s** to stream and restore the same archive, **576.037 s** through ledger and isolation checks. PostgreSQL 16.14 used `antiphon-server2-postgres-drill-postgres-1` and `antiphon-server2-postgres-drill_pgdata`. The Compose override removed the loopback port and made its network internal. The app shared only the separate internal network `rc23-activation-drill` with that PostgreSQL container. Apps had zero mounts and no published ports. |
| Exact Linux images | PASS | Builds from clean detached trees used the full `SOURCE_REVISION` and separate server2 broker leases, with exit 0 and matching image labels. `197eba7d5bb15f356606ef7258ac0006d07842c7` took **553.543 s** (549 s leased). `45a97f99ef4438523e20cafa1e1e716235cf133a` took **334.436 s** (332 s leased). The dedicated BuildKit builder isolated the cache. |
| Stepping-stone startup | PASS | One start, **47.969 s** to `/health` HTTP 200. `/api/version` returned the full stepping-stone SHA. EF migration phase **12.849 s**, seed **1.474 s**. The exact ledger advanced 242 → 243 with just `20261128054109_AddReviewNodeExecutionWarnings`. Example existing table filenodes were unchanged. |
| rc23 startup | **FAIL — stop gate** | The scratch app ran **17.354 s** from Docker start to exit 143 after the stop. A sampled granted `AccessExclusiveLock` on `AgentTasks` crossed the threshold. No successful rc23 health or version observation. The stopped clone retained only the new `20261128220532_Baseline` row, leaving **244** IDs with **33** expected IDs absent. The clone had zero granted exclusive locks after the app exited. |
| Rollback restore and old build against second clone | NOT RUN | Stop condition ended execution before provisioning a second clone or building the old image. Old-build boot and rollback restore duration are unmeasured. |
| Old build on upgraded clone | NOT RUN | The rc23 long transaction rolled back. The clone never reached the fully upgraded schema. There is no old-build failure text from this run. The November 30 review-detail failure in the runbook is earlier evidence and concerned an enum value rc23 normalizes. |
| Review smoke | NOT RUN | No healthy rc23 app. The review-detail cast and bounded PR-status check remain open. SQL backfill observations are below. |
| Native Windows probe and AppHost restore | REQUIRED, NOT RUN | The production-to-candidate activation delta changes the Windows build-slot path. The clone stop gate ended execution before the two exact-pin Windows commands. |
| Rehearsal cleanup and production comparison | PASS | Removed both app containers and image tags, the clone PostgreSQL container and volume, both internal networks, the dedicated builder and its state, the two private env files and all three exact-source worktrees. The before/after running-container and volume inventories matched exactly. PostgreSQL's production container ID, `StartedAt` and named volume matched, and the live ledger still had 242 IDs. Desktop `/health` returned 200 and `/api/version` returned the old SHA. |

Both app containers used random, clone-only DB authentication and private NTFS access rules restricted to the current account, the Windows equivalent of a private `0600` scratch file. SessionRunner, PhoneHomeRunner, Hangfire worker, Schedules, ChannelBridge and review polling were configured off. The apps had local state paths and no production secret or keyring mounts. Ancillary stepping-stone services still attempted their container's `localhost:17204`, which refused the connections. The stepping-stone Docker client initially timed out during `create`. Container inspection showed the expected image, owner and network, state `created`, and a zero start timestamp. The 242-ID ledger was intact. The harness reused that exact container for its only start.

Cleanup accounted for **17,057,706,741 bytes** of scratch storage removed from server2, comprising 7,062,364,160 allocated PostgreSQL volume bytes, 9,989,685,248 allocated BuildKit state bytes, and 5,657,333 app writable-layer bytes. The desktop worktrees and private env files accounted for **776,758,701 file bytes** removed. Shared image-layer reclamation and the verifier's already-removed network-none volume were unmeasured.

## Migration timing and durability

EF command values below are milliseconds ordered as emitted, with rounded zero values as logged. The wall interval goes from the first EF `Applying migration` event to the next migration event, or the migration-phase completion event for the stepping stone. It includes application overhead between those events. A command completing inside a transaction provides timing evidence. The stopped ledger determines durability.

| Migration ID | EF DDL or backfill command times (ms) | Wall interval (ms) | Stopped ledger |
|---|---:|---:|---|
| `20261128054109_AddReviewNodeExecutionWarnings` | 1 | 288 | Present from stepping-stone start |
| `20261128220532_Baseline` | 1 for ledger INSERT | Only completion timestamp | Present |
| `20261128222819_AddReviewPackTaskBinding` | 1, 9, 1, 127, 23 | 412 | Rolled back |
| `20261129075621_BindReviewRepositoryIdentity` | 1, 2 | 258 | Rolled back |
| `20261129092214_AddDispatcherAdmissionReceipts` | 57, 4 | 284 | Rolled back |
| `20261130042222_ClaimReviewPollingCommands` | 4, 2 | 227 | Rolled back |
| `20261130111006_AcknowledgeReviewPollingCommands` | 17, 0, 0, 0, 0 | 236 | Rolled back |
| `20261130123310_EnforceOneOpenReviewRunPerPullRequest` | 1, 1, 14, 2 | 258 | Rolled back |
| `20261130133901_ScopeReviewWorkflowRevisions` | 1, 0, 0, 0, 76, 2, 1 | 358 | Rolled back |
| `20261130195809_AddScheduleDelegateKind` | 1, 1, 0 | 257 | Rolled back |
| `20261201064722_AddReviewRunDryRun` | 1, 1 | 428 | Rolled back |
| `20261201091017_AddScheduleReviewRunKind` | 1, 1 | 593 | Rolled back |
| `20261201155910_AddReviewSourcePinEvents` | 43, 3 | 658 | Rolled back |
| `20261201182010_AddReviewRunPendingWorkflowRevision` | 6 | 657 | Rolled back |
| `20261203013701_AddReviewCliProfiles` | 1, 1, 1 | 649 | Rolled back |
| `20261203024246_AddReviewSourcePinEventDrafts` | 1, 1, 1 | 520 | Rolled back |
| `20261203035617_AddReviewModelCache` | 1, 1, 1, 1, 11, 2, 1 | 476 | Rolled back |
| `20261203083551_AddReviewOutboxEvents` | 18, 5, 7 | 277 | Rolled back |
| `20261203115511_AddByoaKeys` | 7, 22, 3, 5, 8, 8, 8 | 296 | Rolled back |
| `20261203115823_AddCheckFactsSnapshot` | No completed DDL command logged | Interrupted | Absent |
| `20261203155725_AddReviewArtifactBlobs` through `20261206200000_AddReviewCredentialFingerprints` | No events observed for the remaining 15 IDs | Unmeasured | Absent |

The 2 ms EF node-status normalization affected zero rows. The 14 ms EF closure batch included repository-identity backfill, duplicate/unbound selection, closures and audit-node insertion. `pg_stat_statements` recorded zero affected rows and server execution times of 0.007 ms for node normalization, 0.008 ms for repository identity, 0.009 ms for run closure, 0.004 ms for gate closure, 0.005 ms for node closure and 0.005 ms for audit insertion. The archive contained no eligible runs or node executions to exercise these effects. The resolved-thread backfill (`20261203214057`) and later finding changes were beyond the stop.

## Granted exclusive locks

The sampler joined `pg_locks` to `pg_stat_activity` and `pg_class` inside the isolated clone. The stepping-stone had 1,972 observation ticks, median spacing 25.002 ms and maximum gap 180.069 ms. Its only observed granted exclusive hold was `__EFMigrationsHistory`, **0.275 s** over 12 samples. The warnings-column DDL itself logged 1 ms. A short hold between ticks can escape the sample.

The rc23 attempt had 762 ticks, median spacing 25.000 ms and maximum gap 40.062 ms. The harness applied the 5-second stop to monitored existing relations of at least 64 MiB including indexes. The table lists all 45 sampled granted exclusive relation holds, grouped where names were unavailable and bounds matched. The sampler observed existing catalog names and relation OIDs for transactional objects invisible to its own session. Those OIDs could not be resolved to names after rollback. Durations are lower bounds from first to last sample. The sampler stopped before app exit, leaving the exact release timestamp unmeasured.

| Relation or relation OID | Observed hold (s) | Samples per relation |
|---|---:|---:|
| `__EFMigrationsHistory` | 6.725 | 270 |
| `AgentTasks` | **6.475** | 260 |
| `445572` | 6.450 | 259 |
| `ReviewSubjects`, `445578` | 6.050 | 243 |
| `445579` | 5.800 | 233 |
| `445582`, `445584`, `445587`, `445588`, `445589` | 5.775 | 232 |
| `445591`, `445594`, `445595`, `445596` | 5.548 | 223 |
| `ReviewRuns` | 5.075 | 204 |
| `445601`, `445604`, `445605`, `445606` | 5.050 | 203 |
| `ReviewWorkflowRevisions`, `IX_ReviewWorkflowRevisions_Hash` | 4.775 | 192 |
| `445607`, `445608` | 4.698 | 189 |
| `ScheduleFires`, `Schedules` | 4.425 | 178 |
| `445612`, `445615`, `445616` | 2.799 | 113 |
| `445617`, `445619` | 2.749 | 111 |
| `ReviewNodeExecutions` | 1.448 | 59 |
| `445621`, `445624`, `445625` | 0.472 | 20 |
| `445626`, `445628`, `445629` | 0.450 | 19 |
| `445630` | 0.200 | 9 |
| `445631`, `445634`, `445635`, `445636`, `445638`, `445639` | 0.175 | 8 |

The `AgentTasks` hold first appeared at **09:26:46.114744 UTC** during `AddReviewPackTaskBinding` and was still granted at **09:26:52.589645 UTC**. The same backend and transaction, PID 2817 with `xact_start` **09:26:45.843941 UTC**, held it across later migrations. EF recorded 127 ms for the index and 23 ms for the FK, within 161 ms of logged DDL for that migration. The 5 s `lock_timeout` in the migration bounds acquisition. The observed stop condition was the duration of a granted lock across the transaction. The sample identified no transcript, message or review-finding relation locks before the stop. Evidence covers only the attempted prefix.

## Window estimate

Use **about 13 minutes forward plus 15 minutes for rollback** as a planning placeholder, with the window decision still **NO-GO**. The last verified production archive receipt measured **6.72 min** for snapshot and verification. The stepping-stone measured **0.80 min**. The placeholder carries **2 min** for rc23 and **3 min** for smoke. For rollback it carries **10 min** for restore, based on the first isolated application restore at **9.60 min**, plus **2 min** for the old startup and **3 min** for verification. The rehearsal did not measure a successful rc23 start, smoke, second restore or old startup, so these figures supply no validated activation or rollback budget. The repeated rehearsal must cover the full 277-ID path, the old-build restore, the native gate and a fresh verified archive for the production window.

--- next stage ---

next: none
handoff: Keep the production window closed. The transaction retained the exclusive `AgentTasks` lock across later migrations and triggered the required stop.
artifact: `docs/investigations/2026-12-07-rc23-clone-rehearsal.md`
