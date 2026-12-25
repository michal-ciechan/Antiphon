# Oldest 50 Backlog cards: triage (2026-12-25)

Read-only. No card, code or setting was changed. Board Antiphon. Master read: `origin/master` =
`6287169c437c428333581fe201fb4e68c45889c9`. Every card was read in full with
`scripts/antiphon card get <id> --board Antiphon` (no timeouts). The 2026-10-08 triage
(`docs/investigations/2026-10-08-backlog-triage.md`) was used only as a lead. Every verdict below
was checked again against current master.

Checks run: `git grep`/`git log -S`/`git log --grep` on `origin/master`; one ESLint run on the four
CARD-0473 files (build-slot lease, exit 0); one offline `grok inspect --json` probe for CARD-0596
(grok 1.0.41, throwaway scratch directory). No test suite or build was run.

Verdicts: FIXED 10, OBSOLETE 9, REAL 24, UNCLEAR 3, SKIPPED (waits for the operator) 4. Total 50.

## Skipped: wait for the operator

| Card | Why skipped | Fact worth knowing |
|---|---|---|
| CARD-0081 | Parked by a user decision: "do not plan or dispatch without asking". | Still only an `ideas.md` entry (2ba4781009). |
| CARD-0365 | The operator must choose between auto-close, digest only, or a mix of both. | Nothing built (no commits, no digest code). |
| CARD-0583 | Whether to adopt this is up to the operator (Hindsight skill, legitimacy check first). | Nothing built. |
| CARD-0597 | Operator HOLD: "do not dispatch Mutation again without explicit operator confirmation". | The hold condition is met: CARD-0590 (server2 Docker stack) and CARD-0594 are Done. The operator can resume the 42 PCs or close the card. |

## Per-card findings

### FIXED

- **CARD-0167** (provider endpoint per kind): slices S1-S6 landed. UI is in `99c28404b2` (S5), the runner-types descriptor in `bf67b09d37` (S4). Docs are at `docs/agent-credentials.md:19,32,79`, pinned by `tests/Antiphon.Tests/Invariants/ProviderEndpointDocumentationTests.cs`.
- **CARD-0269** (Check "delivered" log): the red test is `6ceeb20ddf` and the fix `9c0baaccf7`. `30f709b525` and `35834c9172` added the transcript-confirmed receipt. The log now says `queued` or `publication recorded` (`server/Application/Services/AgentTaskCheckService.cs:269-276`). Part 2 of the card was conditional ("only if NoComposerEvidence recurs"), and no recurrence is recorded.
- **CARD-0405** ("Unbound" general chain): `git log -S'Unbound' -- client/src/features/settings` finds nothing. Settings now explain an empty cell as "Unset — default dispatch falls back to RolePolicy" (`client/src/features/settings/routingSettingsModel.ts:88-91`), from CARD-0097. The test commit is `eefc1b9df0`.
- **CARD-0445** (exact-model dispatch): `delegate create --model` exists (`scripts/lib/Antiphon.Nightly/DelegateCli.cs:164,999`) and is documented at `docs/agent-kinds.md:228-232` (`09037a5152`). One gap: the docs do not say *why* tiers are preferred (fallback and load balancing). That is a one-sentence edit if wanted.
- **CARD-0456** (stale boot-prompt failure after success): CARD-2145 fenced the watchdog's never-started write on status, token, session and attempt (`db4359f271`). The red witness is `e74fbf4f12`, `DeliveryWatchdogConditionalFailTests.Arm1_lost_ownership_does_not_overwrite_a_newer_attempt`.
- **CARD-0473** (client lint debt): fixed by `e11e4b9ce2` (CARD-0610, "clear the three client lint errors without suppressions"). ESLint on the four named files at master exits 0 today.
- **CARD-0522** (ChannelOutboundIsolatedTests infra): `tests/Antiphon.E2E/ChannelOutboundIsolatedTests.Composed.cs:36,113,120` runs a Redpanda broker and `FakeSlackServer`. `Antiphon.E2E.csproj:21` references `Testcontainers.Redpanda` (`e28d079bc7`).
- **CARD-0564** (C448_V19 red solo): all 18 cases (C09-C17 × source/destination) passed in the 2026-10-22 per-class run at `ffa98a8f` (`docs/investigations/2026-10-22-card-1514-per-test-observations.md:86-98`). The fixing commit was not identified. The green run is the proof.
- **CARD-0565** (Herdr backoff `A_launch_still_owned...`): the fixture race was fixed by `d9081c8711` ("rendezvous with owned Herdr launch before injecting terminal state"). Group 32 Debug recorded 175/175 green (`docs/investigations/2026-10-24-group-32-debug.md:3,61`).
- **CARD-0572** (prune-test-data.ps1 untested): the script was deleted in `f3d1f83387`. Its replacement, `scripts/lib/Antiphon.Nightly/TestDataPrune.cs`, is covered by `tests/Antiphon.Tests.Scripts/Scripts/TestDataPruneCommandTests.cs`, which asserts `skip=non-terminal task attached` and the failed-read path.

Partly fixed but still open, so counted REAL: CARD-0114 (S0-S1 and step 1 landed), CARD-0271 (reader landed), CARD-0435 (S3 landed).

### OBSOLETE

- **CARD-0380** (per-land RELEASE_NOTES + nightly release): replaced by the release-gates decision. Tags are `vMAJOR.YYYYMMDD.PATCH-rc.K` (`96c6251947`), and notes are generated from commits since the prior tag (`docs/release-gates.md:1174,1222`). Per-land appending was not adopted.
- **CARD-0404** (complexity as default routing): replaced by CARD-0097. A create with no complexity takes `Delegation:DefaultComplexity` (Medium) through the matrix (`server/Application/Services/AgentTaskService.cs:1094-1097`, `MatrixDefaultApplies` at `:4290`, `server/Application/Settings/DelegationSettings.cs:441`). An empty cell falls back to RolePolicy. Low-tier auto-classification was not adopted.
- **CARD-0423** (mockup-then-pick pipeline): the operator ran this by hand. `301aad4301` put 42 UI suggestions behind switches with before/after Storybook views, and `1b9928c0ea` shipped the 11 the operator approved. If a pipeline role is still wanted, the operator should say so. Otherwise close.
- **CARD-0438** (UI approval queue): replaced by the "Needs you" list (GitHub #235, `NeedsMeKind` Decision/Promote/Rollback with inline actions, `server/Application/Dtos/NeedsMeDtos.cs:7-27`) and Asks (GitHub #183, `client/src/features/asks/AsksPage.tsx`). The CARD-0419 `approval.json` gate no longer exists under `server/` or `scripts/`.
- **CARD-0439** (agents→liveSession→transcript chain in the bundle): `delegate.ps1 -Status` is gone. `scripts/antiphon delegate status` prints the session id, working/idle and last transcript time (`DelegateCli.cs:698-700`), and AGENTS.md's front door points at `delegate watch`/`status`. The orchestrator bundle is at its size cap (11,522 bytes).
- **CARD-0455** (bin-* cleanup "blocked by policy"): the refusal came from the agent CLI's own approval layer, not Antiphon (2026-10-08 triage). It was replaced by the AGENTS.md Housekeeping rule (operator, 2026-11-20): deletes go through a Custom delegate with `Remove-Item -LiteralPath`.
- **CARD-0483** (prefer-fakes convention doc): replaced by "External tools: fakes and contract suites (owner direction 2026-12-04)" at `docs/testing-and-build.md:249-265`. That section covers fake-first tests, real-versus-fake contract rows and fixing the fake first.
- **CARD-0525** (high CPU reading): explained by the 2026-11-07 five-minute traces (`docs/investigations/2026-11-07-desktop-server-runner-cpu-trace.md`, `0e7aef0379`). That work found the CARD-0525 artifact and filed CARD-1754..1760. Production has since moved to server2.
- **CARD-0601** (git boundary + fake): done under other cards. CARD-1729 built the Git layer (`Antiphon.GitApi` contracts, `IGitRepository` intents `d2602e5967`, `1896b81b30`). Land tests now run setup-only cases on the controlled git (`af27d23016`, 2026-12-24) and the land protocol tests are split out (`46bf6927da`).

### REAL

| Card | Where (master) | Harm today | Size (one Code task) |
|---|---|---|---|
| CARD-0114 | Step 1 landed (`3209549318`, 2026-12-01). `ManagedEnvironment` is still advertised (`server/Application/Services/AgentTuiRunnerCatalog.cs:68,100`), the secret endpoints remain (`server/Api/Endpoints/AgentTuiEndpoints.cs:89,132`) and so does the migrator. The name-length refusal test is still missing; the decrypt refusal test exists (`AgentTuiSecretMigratorTests.cs:301`). | Maintenance only: two secret stores. | 6-10 h (deletion) |
| CARD-0271 | The reader landed (`6d1e71e646`, merge `abd0c1857c`; `server/Application/Interfaces/IMasterCiRunReader.cs`, `server/Infrastructure/GitHub/GhMasterCiRunReader.cs`). Nothing consumes `IMasterCiRunReader`, so there is no sweep and no attention row. Plan: `d5f3817779`. | Red CI on master goes unnoticed. | 3-4 h |
| CARD-0363 | `ExternalTrackerSyncService.SyncAsync` parses the config and fetches with no token (`server/Application/Services/ExternalTrackerSyncService.cs:78-99`). `_tokens` is used only by the review-pickup partial (`ExternalTrackerSyncService.ReviewPickup.cs:51`). Failures are only logged as a warning (`:103`). | Wrong answer: once the anonymous limit is hit, sync imports nothing and still reports success. Applies to any board using `token_key`. | 2 h |
| CARD-0364 | `UnannouncedStateChange` is absent. `docs/workflow-tracker-block.md` does not describe the close/reopen push. | Noise: a close or reopen pushed at card time is never named in the scheduled digest. | 2-3 h |
| CARD-0368 | No `[[attach-pdf:]]`, no directory zip and no `DeliverableUndelivered` in `server/`. | A Done with an undelivered bundle still reaches chat silently (S1-S3 cover the common case). | 8-12 h (S4-S6) |
| CARD-0369 | `AutoContinueOnWait` is set from the request (`AgentTaskService.cs:1693`) but `AutoContinuedAt` is never assigned anywhere in `server/`. No bound-chat SLA sweep and no zero-progress Block. | Wrong answer: an auto-continue request is accepted and silently does nothing. | S3 3-4 h; S3-S6 ~10 h |
| CARD-0371 | No `ProviderFallback` settings (S4). S5 and S6 were not re-checked. | Feature gap: no declared per-agent fallback. | S4 8-10 h |
| CARD-0373 | Transient API-error deaths retry hourly forever (`server/Application/Services/ApiErrorRetrySchedule.cs:17,44-46`). Only Unknown has a cap (`ApiErrorRecoveryService.cs:373`). No `TransientDeathCap`. | Cost/noise: an hourly resume loop on a broken session. | 4-6 h |
| CARD-0376 | `retry_state` is still not emitted (`src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs:46-50`). | Diagnostic: a Grok retry storm is invisible until the turn dies. | 3-4 h plus the stall-probe design question |
| CARD-0414 | The script became a C# command, but readiness is still one curl (`scripts/lib/Antiphon.Nightly/AmServiceDeploy.cs:567,1122-1130`). | Work stuck: an am-service deploy fails while the monitor validates, and the operator must verify by hand. | 1-2 h |
| CARD-0428 | `WallRecoveryFixture` still predicts via `ModelLevelAliases.For` with no `agent.ModelId`/newest-task assertion, and the `priorHold` restore branch is never seeded (`tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs:5212-5300`). | Test only. | 1-2 h |
| CARD-0434 | No daily thread starter. | Feature request, large. | 15 h+ |
| CARD-0435 | S3 fixed by CARD-1259 (`548bf9853c`): durable `ReviewThreadId` plus the `ReviewReplyConsumedAt` consume marker in one transaction (`server/Application/Services/ReviewReplyDispatcher.cs:58-75`). S4 eventual-cost accounting is absent. The distiller defaults to Shadow (`DelegationSettings.cs:1055`). | Wrong numbers in distillation stats only. | 4-6 h |
| CARD-0440 | `DelegationWorkspaceResolver` roots are `AllowedRoots` plus the caller's own tree only (`server/Application/Services/DelegationWorkspaceResolver.cs:75-91`). A project's `LocalRepositoryPath` is never consulted. | Work stuck: a 422 for a registered project until appsettings is edited. | 3-4 h fast path; approval routing is extra |
| CARD-0447 | Notes 1-2 still hold: `CompareGrantOrder` is test-only (`server/Application/Services/CapacityRecoveryPolicy.cs:64`), and the magic strings appear at `CapacityRecoveryPolicy.cs:74`, `CapacityRecoveryService.cs:882,1180` and `server/Infrastructure/Data/CapacityRecoveryStore.cs:158`. Note 4's premise changed: `LaunchSessionId` is now stamped (`CapacityRecoveryService.cs:424,669`, since `e639451b2b`/`9524068f40`). | Cosmetic, except note 4, which needs a re-look (see the uncertainties). | 2 h |
| CARD-0453 | `ClaudeEffortPrompt` matches only "Use {model} at {effort} effort by default?", "Keep {effort}" and "Switch ..." (`src/Antiphon.Agents.Pty/ClaudeEffortPrompt.cs:75,86,97,114`). The built-in fallback copy is not recognised. | Work stuck for an account served that copy: start fails closed (ProbeFailed). | 2-3 h |
| CARD-0463 | `RequireCurrentCheckLaunchAsync` still uses the slug form `IsCheck(agent, settings)` (`server/Application/Services/AgentSessionService.cs:1005`). The slug path is now documented as compatibility (`StandingSpecialistSeatPolicy.cs:40-43`). | Edge case: only a slug lookalike agent can be refused. | 1-2 h |
| CARD-0526 | `C461_G111_Explicit_disposal_only` asserts `h.Runner.Backend.Closes == 0` on a fixture whose stack is never started; its own comment says so (`tests/Antiphon.Tests/Application/HerdrPaneDisposalApplicationTests.cs:166-174`). | Test only: cannot go red. | 1 h |
| CARD-0530 | The distiller bundle demands `next:`/`handoff:` "copied verbatim" (`server/Bundles/output-distiller.md:13,40`). The parser truncates the handoff to 400 (`server/Application/Core/PipelineHandoff.cs:13,176`), but settlement does not refuse an oversize producer line. | Noise: a poor distillation ratio (Shadow by default). The bundle edit is human-merge only (CARD-0330). | 1-2 h |
| CARD-0532 | No same-company author/reviewer check anywhere in `server/Application/Services`. | Review quality only. | 3-5 h |
| CARD-0536 | CARD-0443 merged on 2026-09-15 (`e4191c39cb`) with 103 targets unwritten (`93d5af9c17`). The code is still present (`IWorktreeCleanupJournal`, `WorktreeCleanupAttempt`). | Test debt, mostly Windows-lock qualification; production now runs on Linux server2. | 8-16 h; re-scope or archive |
| CARD-0570 | `ExceptionMiddleware.Classify` maps everything else to 500 (`server/Api/Middleware/ExceptionMiddleware.cs:106-111`). There is no Npgsql/EF transient arm, though the 503 + `Retry-After` plumbing exists (`:45,93-94`). The WSL bootstrap note is desktop-only and now low value. | Wrong answer: a DB outage looks like a code defect. | 2-3 h |
| CARD-0576 | `DispatchBaseWarningDeliveryE2ETests` has only one-claim cases (`tests/Antiphon.E2E/DispatchBaseWarningDeliveryE2ETests.cs:18-95`). There is no two-claim, four-receipt row. CARD-1155 (Done) added checkpoint rows only. | Test only. | 3-4 h |
| CARD-0596 | Probe: `grok inspect --json` (1.0.41) in a fresh nested git checkout returns `projectTrusted:false`, `projectInstructions:[]`. The oracle's `projectPaths.ShouldNotBeEmpty` (`tests/Antiphon.Agents.Pty.Tests/OrchestratorWorkspaceLayoutCanaryTests.cs:162`) therefore stays red. This is the CLI's trust gate. Real sessions answer the trust dialog (`src/Antiphon.Agents.Pty/GrokDetectors.cs:6-37`). | Noise: a required offline oracle row is red by construction. | 1-2 h |

24 REAL cards. Partly fixed: 0114, 0271, 0435 (S4 only). Feature requests rather than defects: 0371 (S4), 0434, 0532. Test-only: 0428, 0526, 0576, 0536.

### UNCLEAR

- **CARD-0421** (home page: projects ordered by most-active first). The home page was rebuilt on 2026-12-24 around the cockpit and "Needs you" (`1b9928c0ea`). It does not lead with a projects-by-activity list (`client/src/features/home/projectGrouping.ts` has no activity order). **Check:** ask the operator whether the 2026-12-24 home replaces this ask.
- **CARD-0422** (project screen: dense per-stage view). `PipelineStagesPanel` (CARD-0301, `9ab66a51b5`) is a phone-width per-stage list, but there is no 24h/7d/backlog strip or row cap. **Check:** the same operator question, plus a phone-viewport look at the pipeline tab.
- **CARD-0591** (server poller 404s forever). Stranded rows may now be settled by runner absence certificates (CARD-1153 D-4, `server/Application/Core/RunnerAbsenceEvidenceValidator.cs`). No poller backoff was found. **Check:** count `Session '<guid>' was not found` lines per session id in the last 24 h of the server2 runner log. A steady repeating id means REAL.

## All 50

| Card | Verdict | One-line proof |
|---|---|---|
| CARD-0081 | SKIP | Parked by user decision; ask first |
| CARD-0114 | REAL | Step 1 `3209549318`; ManagedEnvironment still at `AgentTuiRunnerCatalog.cs:68`, secret routes `AgentTuiEndpoints.cs:89` |
| CARD-0167 | FIXED | S1-S6 landed (`99c28404b2` UI); `ProviderEndpointDocumentationTests` |
| CARD-0269 | FIXED | Red `6ceeb20ddf`, fix `9c0baaccf7`; log says queued/publication recorded |
| CARD-0271 | REAL | Reader landed `6d1e71e646`; no consumer of `IMasterCiRunReader`, no sweep |
| CARD-0363 | REAL | `ExternalTrackerSyncService.cs:78-99` fetches with an unresolved token |
| CARD-0364 | REAL | No `UnannouncedStateChange`; docs lack the close/reopen trigger |
| CARD-0365 | SKIP | Operator must pick auto-close vs digest |
| CARD-0368 | REAL | No attach-pdf, dir-zip or `DeliverableUndelivered` |
| CARD-0369 | REAL | `AutoContinuedAt` never assigned; flag accepted at `AgentTaskService.cs:1693` |
| CARD-0371 | REAL | No `ProviderFallback` (S4) |
| CARD-0373 | REAL | Transient retries hourly forever, `ApiErrorRetrySchedule.cs:44-46` |
| CARD-0376 | REAL | `retry_state` still dropped, `GrokTranscriptNormalizer.cs:46` |
| CARD-0380 | OBSOLETE | Release tags with generated notes, `docs/release-gates.md:1174,1222` |
| CARD-0404 | OBSOLETE | CARD-0097 DefaultComplexity matrix default, `AgentTaskService.cs:1094` |
| CARD-0405 | FIXED | Unset cell explained, `routingSettingsModel.ts:88-91` (CARD-0097) |
| CARD-0414 | REAL | Single curl readiness, `AmServiceDeploy.cs:567,1122` |
| CARD-0421 | UNCLEAR | 2026-12-24 home (`1b9928c0ea`) may replace it; ask operator |
| CARD-0422 | UNCLEAR | `PipelineStagesPanel` exists, no strip or cap; ask operator |
| CARD-0423 | OBSOLETE | Operator ran mockup-pick by hand: `301aad4301` → `1b9928c0ea` |
| CARD-0428 | REAL | Fixture still predicts alias; Manual-hold branch unexercised |
| CARD-0434 | REAL | No daily thread starter (feature) |
| CARD-0435 | REAL | S3 fixed `548bf9853c`; S4 eventual-cost accounting absent |
| CARD-0438 | OBSOLETE | "Needs you" list (#235) and Asks (#183) |
| CARD-0439 | OBSOLETE | `delegate status` prints session + last transcript, `DelegateCli.cs:698` |
| CARD-0440 | REAL | Resolver ignores project `LocalRepositoryPath`, `DelegationWorkspaceResolver.cs:75-91` |
| CARD-0445 | FIXED | `--model` (`09037a5152`), `docs/agent-kinds.md:228` |
| CARD-0447 | REAL | Dead `CompareGrantOrder`, magic strings; note-4 premise changed |
| CARD-0453 | REAL | Parser knows one cohort copy, `ClaudeEffortPrompt.cs:75-114` |
| CARD-0455 | OBSOLETE | Agent CLI's refusal; Housekeeping rule 2026-11-20 |
| CARD-0456 | FIXED | CARD-2145 fence `db4359f271`, test `e74fbf4f12` |
| CARD-0463 | REAL | Slug gate at `AgentSessionService.cs:1005` |
| CARD-0473 | FIXED | `e11e4b9ce2`; ESLint on the four files exits 0 |
| CARD-0483 | OBSOLETE | Owner direction 2026-12-04, `docs/testing-and-build.md:249` |
| CARD-0522 | FIXED | Redpanda + FakeSlack in `ChannelOutboundIsolatedTests.Composed.cs` |
| CARD-0525 | OBSOLETE | Explained by the 2026-11-07 trace (`0e7aef0379`) |
| CARD-0526 | REAL | G111 asserts on an unstarted fixture, `HerdrPaneDisposalApplicationTests.cs:166` |
| CARD-0530 | REAL | Bundle demands verbatim copy; producer not refused |
| CARD-0532 | REAL | No same-company review check |
| CARD-0536 | REAL | 103 targets unwritten since `93d5af9c17`; re-scope or archive |
| CARD-0564 | FIXED | 18/18 green at `ffa98a8f` (2026-10-22 observations) |
| CARD-0565 | FIXED | Rendezvous `d9081c8711`; group 32 175/175 |
| CARD-0570 | REAL | DB transient → 500, `ExceptionMiddleware.cs:106-111` |
| CARD-0572 | FIXED | Replaced by `TestDataPrune.cs` + `TestDataPruneCommandTests` |
| CARD-0576 | REAL | No two-claim E2E row |
| CARD-0583 | SKIP | Operator interest call |
| CARD-0591 | UNCLEAR | Count 404 lines per session id in the server2 runner log |
| CARD-0596 | REAL | grok 1.0.41 untrusted sandbox → `projectInstructions:[]` |
| CARD-0597 | SKIP | Operator hold; CARD-0590 now Done |
| CARD-0601 | OBSOLETE | CARD-1729 Git layer + controlled git `af27d23016` |

Counts: **FIXED 10, OBSOLETE 9, REAL 24, UNCLEAR 3, SKIP 4** (total 50).

## Ten REAL cards worth doing first (best value first)

1. **CARD-0363**: tracker read half unauthenticated. Silent "imported nothing, reported success". 2 h.
2. **CARD-0440**: registered project root auto-allowed. Removes a hard 422 dead end per new project. 3-4 h (fast path only).
3. **CARD-0369 S3**: auto-continue is accepted but never fires. A silent no-op flag. 3-4 h.
4. **CARD-0453**: effort dialog fallback copy. Start fails closed for any cohort served that copy. 2-3 h.
5. **CARD-0271**: wire the master-CI attention sweep; the reader already landed. 3-4 h.
6. **CARD-0570**: transient DB failure → 503 + `Retry-After`. Callers can tell "retry" from "bug". 2-3 h.
7. **CARD-0596**: fix the Grok inspect oracle (trusted sandbox or untrusted-shape assertion). Removes a permanently red required row. 1-2 h.
8. **CARD-0373 S4**: cap the transient resume loop. Stops hourly resumes forever. 4-6 h.
9. **CARD-0414**: poll the am-service monitor readiness. 1-2 h.
10. **CARD-0526**: make G111 discriminate. 1 h.

## Remaining uncertainties

- CARD-0564 is FIXED on a recorded green run (2026-10-22). It was not re-run at today's master.
- CARD-0596: whether `projectInstructions` fills once the directory is trusted was not verified. The shared `/state/grok` config was deliberately left untouched.
- CARD-0447 note 4: whether a *standing start* wait now reaches `StartAccepted` with `LaunchSessionId` set (and so loses exhaustion) was not traced.
- CARD-0363 depends on the board's tracker block using `token_key` rather than `api_key_env`. The live board config was not read.
- CARD-0371 S5/S6 and CARD-0369 S4 (bound-chat SLA) may be partly covered by the completion header model alias, the Schedules page and Needs-you push. Not traced.

## Not done, noted

- Fix ideas are in the REAL table's "Size" column only. Nothing was designed or built.
