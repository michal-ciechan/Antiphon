# rc23 activation step 1 — 2026-12-07

**NO-GO for the activation-grade clone rehearsal and the production window.** The live ledger matches the expected 242 IDs exactly and the desktop AppHost server held every observed production connection. The latest verified backup is more than five days old, beyond the backup job's 26-hour freshness threshold. Windmill records failures for the backup and its stale check on all five mornings since that backup. The checkout, queued work, live sessions, and schedule also need a fresh pre-window check.

Desktop and server2 observations were made between 08:38 and 08:43 UTC. Database checks used bounded read-only transactions through the trusted `antiphon-server2` Docker context. No production snapshot, restore, migration, restart, pause, deployment or test run took place.

| Step 1 check | Result | Evidence |
|---|---|---|
| Remote rc ref and stepping stone | PASS | Origin returned the exact rc23 pin and served the full stepping-stone SHA. First parents match the runbook. |
| Canonical checkout | FAIL | `C:\src\Antiphon` is detached at the exact serving SHA. Tracked files are clean. Two untracked patches make the checkout dirty under the window gate. Both remain in place. |
| A2 API topology and AppHost locks | PASS | Direct `17202/health` returned HTTP 200 and `Healthy`. Direct and public `/api/version` reported the old SHA, `land-v2` and `operator-shutdown-v1`. Desktop AppHost and server PIDs were present. Server2 had no Antiphon production API container and its loopback 17400 refused the connection. No desktop AppHost launch or restart lock or phase-2 phone-home file was present. |
| Production PostgreSQL and sole observed writer | PASS | Database `antiphon`, PostgreSQL 16.14, on the expected server2 Compose volume. All 12 client sockets matched the desktop `Antiphon.Server` PID by local address and port in the follow-up census. |
| Live ledger and source inventory | PASS | 242 exact IDs through `20261125151517_AddCallerReportSettlementReceipt`. The warnings migration and baseline are absent. No unexplained missing or extra ID. |
| Table counts and capacity | PASS | Database 7,097,678,871 B. Measured desktop free space was 40,963,104,768 B and server2 Docker-root free space was 457,564,295,168 B. Existing counts and limits are below. |
| Storage quota | UNKNOWN | OneDrive tenant quota was unavailable, and NTFS quota query access was denied. |
| Off-host archive freshness | FAIL | The local OneDrive copy hashes to the same digest as the verified local backup. The archive is older than the 26-hour freshness threshold. |
| Names-only configuration comparison | PASS | Both stores were read by key name. The AppHost tracked key set is unchanged. No new mandatory secret key was identified in the changed tracked settings. |
| Native qualification | PASS for host availability | `qualification-observe` found the run complete, with the run lock missing and supervisor absent. The shared native lock was absent. The qualification itself failed with native exit 1 and earns zero release credit. |
| Tasks, sessions, lands and outbox | FAIL | Both effective host budgets were full, 19 runner slots showed live sessions, five land requests need resolution, and over 2,200 queued messages remained pending. No queued, held or running land was observed. The review outbox table does not exist on the current schema and the channel outbound table was empty. |
| Scheduled work, Hangfire and Windmill | FAIL | An enabled prompt was due at 09:00 UTC. Hangfire had one worker and seven recurring jobs. Windmill backup and stale-check schedules are enabled at 07:50 and 08:00 London, with both failing December 3–7. |
| Messaging gateway host | PASS for host state | Server2 `am-service` was running and its adapter inventory endpoint returned HTTP 200. The desktop bridge was enabled, with a recent wake pass and a different broker endpoint from the local fake gateway. |

## Git and database identity

- `git ls-remote origin refs/heads/rc/2026-12-07.23` returned `45a97f99ef4438523e20cafa1e1e716235cf133a`. The oldest-to-newest first-parent chain is `ad7dcaf2ccb2e5a94c22d0102e26429b71d74219` → `6e8655de71cc8cc3cbfd7bc5c6620ae83ef6c482` → `cb252b851eac02869f0ce353514b3ce34a373003` → `45a97f99ef4438523e20cafa1e1e716235cf133a`.
- A fetch by exact SHA from origin returned `197eba7d5bb15f356606ef7258ac0006d07842c7`. Both fetches ran in the assigned worktree. Canonical HEAD stayed at `5c0883bf203d122fdc7d4556e79087af2a683669`. The untracked paths were `docs/investigations/2026-09-30-card-0859-codex-startup.patch` and `docs/investigations/2026-09-30-card-0860-codex-c4.patch`.
- The production container is `antiphon-server2-postgres-postgres-1`, project `antiphon-server2-postgres`, volume `antiphon-server2-postgres_pgdata` mounted at `/var/lib/postgresql/data`. The PostgreSQL image is `postgres:16@sha256:95206741a5b214807675e14165369d05b93a9cf692223b616d07cca227e74b0b`. Docker Engine on server2 reported 24.0.2.

| Census | Client address | Application name | State | Count | Desktop attribution |
|---|---|---|---|---:|---|
| Initial | `100.79.51.37` | empty | active | 3 | PID 111332 owned all 12 established desktop sockets |
| Initial | `100.79.51.37` | empty | idle | 9 | PID 111332 |
| Follow-up | `100.79.51.37` | empty | active | 1 | Exact client-port match to PID 111332 |
| Follow-up | `100.79.51.37` | empty | idle | 11 | Exact client-port matches to PID 111332 |

The executable was `C:\src\Antiphon\server\bin\Debug\net9.0\Antiphon.Server.exe`. The in-container observer was excluded. No other client, server2 runner, external Hangfire worker, Windmill job, tool or drill clone held a production connection at either census. Hangfire's dashboard showed a single registered server. This is a point-in-time finding.

## Migration ledger

| Production ledger field | Observed |
|---|---|
| Count | 242 |
| Minimum | `20260316224333_InitialCreate` |
| Maximum | `20261125151517_AddCallerReportSettlementReceipt` |
| `20261128054109_AddReviewNodeExecutionWarnings` | Absent |
| `20261128220532_Baseline` | Absent |
| Difference from historical 242-ID set | Missing **none**, extra **none** |
| Difference from full 243-ID embedded set | Missing **`20261128054109_AddReviewNodeExecutionWarnings`**, extra **none** |

The pinned persistence project embeds `server/Migrations/legacy-chain.txt` as `Antiphon.Server.LegacyMigrationChain.txt`. All 243 unique resource IDs matched the stepping-stone migration class filenames. Removing the tip identified in `LegacyMigrationChain.cs` produced the 242-ID comparison set, which also matches the serving SHA's migration class list. The rc23 tree has 34 migration designer IDs including the baseline. The measured starting point therefore calls for the stepping-stone start on the clone, then rc23, with expected ledger counts of 243 and 277. The live ledger was saved to `C:\Users\lndco\AppData\Local\Antiphon\rc23-step1-e26abaa4-ledger.txt`.

## Relation measurements

The estimate column is `pg_class.reltuples`, and bytes are from `pg_total_relation_size`. A dash marks an unanalyzed relation (`reltuples = -1`). Each such relation below had a zero-byte heap, so its exact zero count was independently confirmed. The largest relation counted was `TranscriptEntries`, estimated at 5,250,592 rows. All counts were below the 50 million estimated-row limit.

| Relation | Estimated rows | Exact rows | Total bytes |
|---|---:|---:|---:|
| `TranscriptEntries` | 5,250,592 | 5,515,589 | 4,619,485,184 |
| `SessionTranscriptSummaries` | — | 0 | 16,384 |
| `SessionTranscriptSummaryMaintenance` | 1 | 1 | 24,576 |
| `AgentTasks` | 37,639 | 36,638 | 201,039,872 |
| `AgentTaskEvents` | 964,673 | 1,016,248 | 356,098,048 |
| `AgentTaskDecisionQuestions` | — | 0 | 40,960 |
| `AgentTaskDispatchWarningIntents` | 1,929 | 1,961 | 2,580,480 |
| `AgentTaskLandNotifications` | 12,103 | 12,103 | 112,623,616 |
| `AgentTaskLandRequests` | 2,011 | 2,011 | 4,186,112 |
| `AgentTaskLandings` | 1,770 | 1,770 | 3,235,840 |
| `AgentTaskLoadWindows` | — | 0 | 40,960 |
| `AgentTaskParks` | — | 0 | 65,536 |
| `AgentTaskSyncDebts` | 558 | 559 | 450,560 |
| `SessionQueuedMessages` | 75,248 | 75,283 | 185,524,224 |
| `ChannelInbounds` | 283 | 294 | 1,368,064 |
| `ChannelIngressIncidents` | 28 | 28 | 65,536 |
| `ChannelOutboundDeliveries` | — | 0 | 81,920 |
| `ChatChannels` | 8 | 8 | 65,536 |
| `AgentReviewCheckpoints` | 2 | 2 | 49,152 |
| `ArtifactSectionReviews` | — | 0 | 32,768 |
| `FileReviewStates` | 1 | 1 | 49,152 |
| `FileSectionReviews` | 1 | 1 | 49,152 |
| `ReviewComments` | 2 | 2 | 49,152 |
| `ReviewContextPacks` | — | 0 | 24,576 |
| `ReviewEvidenceCorrections` | — | 0 | 24,576 |
| `ReviewFindingEvents` | — | 0 | 24,576 |
| `ReviewFindings` | — | 0 | 32,768 |
| `ReviewGatePasses` | — | 0 | 24,576 |
| `ReviewGates` | — | 0 | 32,768 |
| `ReviewIterations` | — | 0 | 16,384 |
| `ReviewNodeExecutions` | — | 0 | 24,576 |
| `ReviewPackLedgerEntries` | — | 0 | 24,576 |
| `ReviewRuns` | — | 0 | 40,960 |
| `ReviewSubjects` | — | 0 | 24,576 |
| `ReviewThreads` | 1 | 1 | 65,536 |
| `ReviewWorkflowRevisions` | — | 0 | 24,576 |
| `ScheduleFires` | 12 | 14 | 49,152 |
| `Schedules` | 2 | 3 | 81,920 |

The following migration-owned relations were absent. `AgentTaskAdmissionAlerts`, `AgentTaskAdmissionRetries`, `ByoaKeyRequests`, `ByoaKeys`, `ReviewArtifactBlobs`, `ReviewConfigObservations`, `ReviewModelCacheEntries`, `ReviewOutboxEvents`, `ReviewPollingCommandClaims`, `ReviewSourcePinEvents`, `SubscriptionQuotaObservations`, `review_repository`, `review_repository_event_bucket`, `review_trigger_budget`, `review_trigger_coverage_note`, `review_trigger_decision`, `review_trigger_override`, `review_trigger_override_decision`, `review_trigger_rule` and `review_trigger_rule_revision`.

## Capacity and backup

| Location | Free bytes | Observation |
|---|---:|---|
| `C:\Users\lndco\antiphon-snapshot-staging` | 40,963,104,768 | Existing directory on Windows C: |
| `C:\Users\lndco\antiphon-backups` | 40,963,104,768 | Same C: capacity |
| `C:\Users\lndco\OneDrive\Backups\antiphon-postgres` | 40,963,104,768 | Same local C: capacity. Cloud quota unknown. |
| server2 `/var/lib/docker` | 457,564,295,168 | Docker root confirmed by `docker info`, measured with host `df -B1` |
| Production PostgreSQL `/tmp` | 457,564,299,264 | Container overlay |
| Production PostgreSQL `/var/lib/postgresql/data` | 457,564,299,264 | Host-mounted data volume |

The newest archive in both destinations is `antiphon-20261202T075004Z.dump`, size **1,069,525,124 bytes**, receipt timestamp **2026-12-02 07:50:04 UTC**, file modification time **07:55:22 UTC**. At 08:42 UTC on December 7 it was approximately **120 hours 52 minutes old**. Both copies independently hashed to `ca2df39b9b361f300535609d4f764c605c621c9b25d85e5462d6858b00ad3749`. The status receipt records exit 0, server2, PostgreSQL 16.14, 153 tables and OneDrive OK, with the matching bytes and digest prefix. This is archive receipt and integrity evidence. Step 2 still needs a restore and exact-pin application rehearsal against a fresh representative copy.

## Configuration names

The AppHost store has two keys. `ConnectionStrings:DefaultConnection` is in pinned AppHost appsettings. `AntiphonMessaging:BootstrapServers` is an AppHost overlay read explicitly by the pinned AppHost source. The server store has 73 keys. Its pinned tracked appsettings has 291 leaf keys versus 282 at the serving SHA. These are the key-name differences for the activation.

| New server appsettings keys with no matching user-secret overlay | Keys |
|---|---|
| `DataProtection` alias replacements | `KeyRingPath`, `KeyProtection:CertificatePath`, `KeyProtection:CertificatePrivateKeyPath`, `KeyProtection:CertificateStoreLocation`, `KeyProtection:CertificateStoreName`, `KeyProtection:CertificateThumbprint`, `KeyProtection:Mode` |
| `Postgres` | `IdleInTransactionTimeoutSeconds`, `LockTimeoutSeconds` |
| `RunnerWorktreeRetention:TempSweep` | `EvidenceEnabled`, `Families:review-clone`, `ReceiptAgeHours` |
| `WorkspaceDiskAlarm` | `HoldFreeGiB`, `IncludeRootAndTemp`, `Runners:server2-temp`, `WarnFreeGiB` |

The seven corresponding `AgentTui:KeyRingPath` and `AgentTui:KeyProtection:*` names were removed from tracked appsettings and had no server user-secret overlay. The pinned code retains the old aliases. The tracked PostgreSQL, disk and cleanup keys supply defaults. Review profile and trigger settings are optional and their configured rows require validation during the rehearsal.

The three server overlay keys also in pinned appsettings are `Agents:CodexReadyMaxWaitMs`, `PhoneHomeRunner:Enabled` and `RunnerWorktreeRetention:MinTerminalHours`. The remaining server overlay names are listed with shared prefixes. Each suffix denotes a separate exact key.

| Server overlay prefix | Suffixes absent from tracked rc23 appsettings |
|---|---|
| `Delegation:` | `MaxConcurrentTasks`, `MaxOpenTasks`, `OrchestratorInstructions:StandingInstructions:0`, `OrchestratorInstructions:StandingInstructions:1`, `RolePolicy:Code:RecommendedInFlight`, `RolePolicy:Investigate:RecommendedInFlight`, `RolePolicy:Plan:RecommendedInFlight`, `RolePolicy:Review:RecommendedInFlight` |
| `Landing:` | `BuildSlotMemoryFloorFallbackMinutes` |
| `PhoneHomeRunner:` | `AllowDelegatedTasks`, `AllowedRunnerId`, `CallbackOrigin`, `ChildGrokHome`, `HostWorkspaceRoot`, `MaxCapacity`, `RunnerRepository`, `RunnerWorkspace`, `SharedSecret` |
| `PhoneHomeRunner:Runners:server2:` and `PhoneHomeRunner:Runners:server2-temp:` | `AllowDelegatedTasks`, `CallbackOrigin`, `ChildClaudeHome`, `ChildCodexHome`, `ChildGrokHome`, `ClaudeAuthProbeEnabled`, `CodexAuthProbeEnabled`, `DisplayName`, `Enabled`, `HostWorkspaceRoot`, `MaxCapacity`, `RawExeAllowList:0`, `RawExeAllowList:1`, `RawExeAllowList:2`, `RunnerRepository`, `RunnerWorkspace`, `SharedSecret` |
| `PhoneHomeRunner:Runners:server2:` only | `StandingAgentId` |
| `Review:` | `Agents:Repos:0:Project`, `Agents:Repos:0:Repo`, `Agents:Runner`, `CodeHosts:Hosts:github:App:AppId`, `CodeHosts:Hosts:github:App:InstallationId`, `CodeHosts:Hosts:github:App:PrivateKeyConfigKey`, `CodeHosts:Hosts:github:Kind`, `Completions:Chains:completions-cheap:0:Provider`, `Completions:Chains:completions-cheap:0:Transport`, `DefaultViewerLogin`, `Policy:AuthorMayDecideRepos:0`, `Policy:GatesOff:merge-gate:0`, `Polling:Enabled`, `Polling:IntervalSeconds`, `Polling:Repos:0:Repo`, `PublicBaseUrl`, `Secrets:GitHubAppPrivateKey` |

## Window census

- The Antiphon project pipeline reported 7 occupancy-counted tasks, with 6 parallel and 1 queued. A separate scoped list returned 11 open task records, with 6 Dispatched, 1 Queued and 4 Blocked. Two of the blocked records were Merge tasks. Fleet host admission was full at desktop 2/2 and server2 6/6. Runner capacity advertised desktop 2/2 and server2 6/10. The raw slot inventory showed 13 live desktop sessions (7 regular and 6 orphan-marked) and 6 live server2 sessions. `server2-temp` was stale, draining and unavailable. The pipeline observed stale host load samples.
- Production land requests had zero Queued, Held or Running, five NeedsResolution, 1,971 Completed, 19 Superseded and 16 Canceled. The unresolved requests were created September 17–22. The queued-message table had 2,204 Pending, 48,319 Sent and 24,760 Canceled in one read. A later read showed 2,203 Pending, with 33 created in the prior four hours and zero with submission already started. The review outbox relation is absent and the channel outbound delivery queue is empty.
- `schedule list --json` and the direct schedules endpoint confirmed three enabled schedules. Only prompt schedule `d687a6bf-e286-4592-92a7-799386235a68` was due in the next four hours, at 09:00 UTC December 7 (Monday, Europe/London). Card schedule `a878038b-40f2-478b-ac37-d178569ddcf3` was due February 7, 2027 at 09:00 UTC. One-time prompt schedule `40423f8f-69b4-483c-80eb-242c015de26f` had already fired and had no next occurrence.
- Hangfire dashboard returned HTTP 200 for both Servers and Recurring Jobs with one registered server. The live recurring jobs were `antiphon:keep-six` and `antiphon:runner-retire` every minute, `antiphon:runner-slot-reconcile` every two minutes, `antiphon:runner-worktree-retention` every 30 minutes and `antiphon:desktop-legacy-release` at :15 hourly, all UTC. `antiphon:zombie-census` runs at 09:30 and `antiphon:worktree-residue` at 10:00 Europe/London. No Hangfire schema was observed in the production database.
- Windmill workspace `mc` has enabled `u/lndcobra/antiphon_postgres_snapshot` (07:50 daily Europe/London) and `u/lndcobra/antiphon_postgres_snapshot_stale` (08:00 daily Europe/London). Both last succeeded on December 2 and have failed daily December 3–7. December 7's backup completed with failure at 07:50:00.459 UTC, and the stale check failed at 08:00:01.104 UTC. The next scheduled times are December 8 at 07:50 and 08:00 UTC.
- The desktop bridge was enabled and last completed a wake pass at 08:40:58 UTC with zero rows queued. Server2 `am-service` is the running `antiphon-messaging` project's `messaging-service`, up since November 9, with no Docker healthcheck and a successful adapter-list response. The local desktop fake gateway also returned healthy. No delivery smoke was run.
- Native observer exit 0 described the completed rc23 Impact run `eec4ac16`, exact pin, completion **06:35:23.954 UTC**, native exit **1**, coverage complete, tests failed and report delivered. The pin retains the PR-status text regression, and the runbook records two other failed chunks (remote spill courier fixture and persistence fixture). The Impact run provides zero release-gate credit.

## Decision

**Clone rehearsal — NO-GO on the available archive for activation evidence.** Obtain a fresh verified representative archive under the owner procedure before the isolated two-start and rollback rehearsal. The live ledger establishes the exact two-start path.

**Production window — NO-GO.** The backup is stale, the canonical checkout is dirty, and the current work census shows active sessions, unresolved lands, pending session deliveries and scheduled work. Require the fresh archive, exact-pin clone and rollback proofs, and a fresh admission and quiet-window census before opening the window. Account for the failed native qualification and the known rc23 product regression in the operator's activation record.

--- next stage ---
next: none
handoff: Keep production at the current SHA. Obtain a fresh verified server2 backup and complete the isolated exact-pin rehearsal before reconsidering the window.
artifact: docs/investigations/2026-12-07-rc23-step1-verification.md
