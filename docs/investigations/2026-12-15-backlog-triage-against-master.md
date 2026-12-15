# Backlog triage against master (2026-12-15)

Investigate task 51d9cebf. Read-only: no card was edited or closed and no code was changed.

- Master: `origin/master` 86cd723521f6828a17b581c9bf209f8d7b9b01d6 (fetched 2026-12-15).
- Served instance: `GET /api/version` returned 4468872feabb63ae8d788108e3eec4e89580c5de, which contains #255 (f54b255e9a) and #257 (84015dc30b).
- Scope: `scripts/antiphon card list --board Antiphon --status Backlog` lists 468 cards. The 65 with rank 0 to 7 were triaged: the 8 named cards plus 57 others. Five are HELD and were skipped: 2437, 2132, 2134, 2135, 2136.
- Method: for each card, `card get`, `git log origin/master --grep` on the card id and its GitHub number, then each acceptance criterion checked in code and tests on origin/master (`git grep origin/master`). Every commit cited is an ancestor of origin/master (`git merge-base --is-ancestor`).

## Summary

| Class | Cards |
|---|---|
| ALREADY-FIXED (close or verify) | 2481, 2479, 2477, 2426, 2482, 2483, 2485, 2486, 2487, 2480, 2417, 2429, 2430, 2434, 2462, 2468, 2418, 2448, 2505, 2506, 2329, 2097, 2098, 2099, 2100, 2149, 1975 |
| PARTIAL | 2478, 2456, 2161, 2422, 2441, 2440, 2295, 2150, 2151, 2153 |
| NOT-STARTED | 2510, 2511, 2512, 2513, 2514, 2515, 2516, 2517, 2518, 2519, 2520, 2522, 2523, 2524, 2525, 2431, 2451, 2141 |
| NOT-STARTED (fix parked, not landed) | 2293, 2294, 2301 |
| BLOCKED / OPERATOR-STEP | 2461 (operator), 2290 (blocked: the code it fixes is not on master) |
| HELD (skipped) | 2437, 2132, 2134, 2135, 2136 |

## The eight named cards

| Card | GH | Class | Evidence |
|---|---|---|---|
| 2481 per-group prefetch | #275 | ALREADY-FIXED | bd94c945f0. `server/Application/Review/Execution/ReviewContextPrefetch.cs` (new, 620 lines): rule and model modes, per-group budget, auto/group/shared placement (:290-335). Used and ignored feedback divides the map score (`ReviewContextMap.cs:151`). Packs ledger `context-prefetch` rows (`ReviewSelectionSteps.cs:1160-1180`) carry the reason, `By` (rule or model) and the outcome. Eval variant fields are in `ReviewEvalVariants.cs`. Tests: `ReviewContextPlanTests.cs:505-549`. The first acceptance item, "an A/B shows fewer turns", is a measurement and needs an eval run with the prefetch on (it is off by default). |
| 2479 "review is behind" notice | #277 | ALREADY-FIXED | Wanted 1: 0dbfe61395 (no notice while a decided round is pending) and 864a22a569 (a failed debounced round announces). Wanted 2 and 3: fe43e023c8 (the notice names the refusing rule; `BehindNoticeCommentId` is edited when the round starts: `ReviewBehindNotice.cs:22`, `ReviewIntakeSteps.cs:52-54`, `ReviewService.cs:886,1190`). Tests: `ReviewRoundComingBehindTests.cs:37-101` (5 cases), `ReviewBehindNoticeTests.cs`, `ReviewPollingApiTests.Triggers.cs`. Optional Wanted 4 (ignore the bot's own events) is not built, as stated in fe43e023c8. |
| 2477 fix check on a deleted block | #266 | ALREADY-FIXED | Proposal 1-4: e15bf0fd2b. `RemovedCode` gives a deterministic Outdated (`ReviewFixVerifier.cs:177-191,325`). `Excerpt` keeps the part of a long hunk around the finding and sets Truncated (`:590-612`). The suggested fix is shown separately (`:505-506`). Gone-line wording is fixed (`:1109`). Proposal 5: 33c86decc7 (opt-in `OutdatedLeanAdvice`, non-blocking) and 843b4c260c (needs a policy administrator). Tests: `ReviewFixVerifierTests.cs:473-517` (C266 x5). |
| 2510 review chasers | #284 | NOT-STARTED | No `chasers`, `review.digest` or `quietWhenEmpty` anywhere in server, client or docs, and no commits. Depends on #282 (2512) and #280 (2514). Area: review engine, schedules, outbound messaging (Kafka), client queue filters. Size L. |
| 2511 queue row indicator | #283 | NOT-STARTED | `ReviewQueuePage.tsx` rows have no severity or check badge. The runs list has only `openFindings` and `openBlockers`. Required-check state does not exist (see 2512). Area: review queue API DTO and `client/src/features/review/ReviewQueuePage.tsx`. Size M, after 2512. |
| 2426 team home phase 5 | #239 | ALREADY-FIXED | 2530b10bdd: Environments, Deployments, Promotions, TestRuns, HealthWatches and ShippedChanges (`server/Application/AfterMerge/*`, migration TeamHomeAfterMerge). Rollback and Promote are Needs me items; nightly, deploy and promote post TestRuns and Deployments (`scripts/lib/Antiphon.Nightly/AfterMergeReport.cs`). Tests: `AfterMergeApiTests` (a dev/beta/prod strip with promotion approval and person-confirmed rollback; a signed `deployment_status` webhook records a Deployment), `AfterMergeUnitTests`, `AfterMergeReportTests`, `AfterMergeSchemaTests`. Not checked live: whether the served instance shows an rc TestRun (depends on the nightly posting with the operator token). |
| 2461 create the herdr upstream schedule | #256 | OPERATOR-STEP, not done | The prerequisites are on master and on the served build 4468872f: #255 (f54b255e9a; `.antiphon/commands.yaml:8-12` declares `herdr-upstream-check`, `os: windows`, `needs: [herdr]`) and #257 (84015dc30b). `GET /api/schedules` lists 3 schedules (Prompt, Card, Prompt) and no Command schedule. The operator still has to enable `SessionRunner:ScheduledCommands` on a Windows herdr runner and then preview, create and fire-now. |
| 2522 Session=shared never resumes | #292 | NOT-STARTED | Unchanged since the card was written: `ClaudeCliProcess.cs:235-239` still passes `--session-id`/`--resume` with no private `CLAUDE_CONFIG_DIR`, and `ReviewReviewSteps.cs:468-475` still falls back once per group. No `sessionFallbacks` metric. Area: review reviewer CLI transport (`server/Infrastructure/Review/ClaudeCliProcess.cs`, `ReviewReviewSteps.cs`, `ReviewReviewerSessions.cs`). Size M. |

## Other cards at rank 7 or better

| Card | GH | Class | Evidence or what remains | Area | Size |
|---|---|---|---|---|---|
| 2482 context-miss record and map | #274 | ALREADY-FIXED | f1987bcac2 (per-run lookups with pattern, turn and repeats; `GET context-reads`; Lookups tab), 28c9658605 (per-repo map with half-life decay, distinct PRs, pins and excludes), 1065060b31. Tests: `ReviewTranscriptLookupsTests`, `ReviewContextMapTests`, `ReviewEndToEndApiTests.ContextReads`, `LookupsTab.test.tsx`, `ReviewContextMapPage.test.tsx`. | - | - |
| 2483 start-time size and spend guards | #273 | ALREADY-FIXED | d7b9bfd7b5 (size guard; `ReviewTriggerSizeGuardTests`), 2f206089db (daily spend and round budgets; `ReviewTriggerSpendBudgetTests`, `ReviewPollingApiTests.Budgets`). | - | - |
| 2485 layer-team enrollment, owner position | #271 | ALREADY-FIXED | 4199f1e2c2 (`{ layerTeam: org/team }` selector, `ownerPosition: first or any`, explain names the selector). Tests: `ReviewTriggerOwnerPositionTests`, `ReviewTriggerPolicyApiTests.LayerTeam`. | - | - |
| 2486 groups as follow-ups in one session | #270 | ALREADY-FIXED | 25b323a069 (shared session; eval field `ReviewerSession` at `ReviewEvalVariants.cs:80`; `FreshSessionForOwn` at `ReviewReviewerSettings.cs:47`). Tests: `ReviewReviewerSessionTests`, `ReviewEndToEndApiTests.SharedSession`. Its real-world defect is 2522. | - | - |
| 2487 compact summary | #278 | ALREADY-FIXED | 29beae23b0 (`Review:Policy:SummaryShape compact` for review, approval and gate), 12a78ba197 (template slots), 7b1872c98e, 238096006b, e52aeddba8 (CARD-2501: coverage slot and `human.reasons`). The later operator ask for `summaryLayout` is outside this card. | - | - |
| 2480 cost and rounds per author | #276 | ALREADY-FIXED | bab3d07f04 (author, team and repo views, per-PR rounds, CSV export). Tests: `ReviewCostReportTests`, `ReviewCostReportStoreTests`, `ReviewCostsPage.test.tsx`. Optional nudges (Wanted 6) are not built, as the commit says. | - | - |
| 2417 cost footer headline plus details | #233 | ALREADY-FIXED | d088951a17 (one headline, collapsed per-round bullets, 12,000-character trim). | - | - |
| 2429 team home phase 2 | #236 | ALREADY-FIXED | 292ccab54c (ChangeLinks, `?author=`, `/api/my-changes`, `POST /fix` from run page, row, Needs me and `/fix` on the ask, `AutoFix` rule). | - | - |
| 2430 team home phase 1 | #235 | ALREADY-FIXED | 25addb277c (identity, owners, team sync, Needs me, push, `/cockpit`) and 32c8cd50ab (four layout defects). 2518 reports a "no teams" header in one queue view; treat it there. | - | - |
| 2434 own repos in the guides repo box | #243 | ALREADY-FIXED | 1fb7a0f0fb (`yourRepos`, and the prompt reads flows and screens for a repo you may push to). | - | - |
| 2462 daily herdr upstream check | #255 | ALREADY-FIXED | f54b255e9a and `.antiphon/commands.yaml:8-12`. Running it on our instance is 2461. | - | - |
| 2468 herdr protocols 20-22 | #263 | ALREADY-FIXED | 97bf64e39d (verified range, `AllowUnverifiedProtocol` read through the options monitor at `HerdrClient.cs:36-92`, pane census, docs, steering log), d13585d0d2 (real rows pass on 0.9.5), 7b35d840fd. | - | - |
| 2418 shipped-range resolvers | #95 | ALREADY-FIXED | Plan `docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md` slices S1-S7 and S9 are on master: 842244157e commits, 662ebc5847 delta, c97b7a4b96 release notes, f88e0cf68d gitlink, e1ef020c5a Chart.yaml and kustomize, 100ef5403b CI lookup, 04c9b10125 OCI label, 3cabf17a21 deployment notes, plus Review fix 036900e0f8. S8 (csproj and lock files) is held by plan decision D-8 for #222 and #232. | - | - |
| 2448 land spawns the resolver | - | ALREADY-FIXED | Plan `2026-12-14-card-2448-land-resolver-plan.md` S1-S4 and R1 are on master: 5a1fc51469, 5a4ac81d2a, d353815abe, 5042b68097, c5ee2e55bb. D-7 (lease slice) is recorded and not built, by design. | - | - |
| 2505 slot clean: nested custody | - | ALREADY-FIXED (needs activation) | 8c4f24fed7 and 6c6651aa14 (D-1), c2bce2f1fd. The standalone store is deleted per operator decision F5 (plan D-9). Activation needs the server2 runner image to be rolled out. | - | - |
| 2506 `*.Git` project name | - | ALREADY-FIXED (needs activation) | 7db1faa529 (rename to `Antiphon.Checkpoints.GitOperations`), 832d0fff25 (invariant: no project name ends in `.git`). | - | - |
| 2329 verify scorer batch over the limit | #170 | ALREADY-FIXED | 31138558a5 (under #168: halve and retry on TooLarge, `MaxInputTokens`, unscored units recorded, trace attributes) at `ReviewVerifyUnits.cs:136-240`. Left: no provider has a default `MaxInputTokens` configured (operator config). | - | - |
| 2097 one review run per PR | #56 | ALREADY-FIXED | c0c8fde023 (S2 one open run, migration `EnforceOneOpenReviewRunPerPullRequest`), b650bb3124 (S1 close route), ee899fa04f (client close), 68796a9373 (CLI close). `review_open_run_exists` at `ReviewService.cs:1496,1581`. | - | - |
| 2098 System One body | #58 | ALREADY-FIXED | 6f9d7192b4 and 8a213f25f3. `JevSystemOneClient.cs:16,137-152` sends `criteria`. | - | - |
| 2099 claude-cli start or auth failure | #57 | ALREADY-FIXED | `ClaudeCliModels.cs:341`: Start, Authentication and Refused map to `Rejected`, not `Unavailable`. Not traced to a single commit. | - | - |
| 2100 Workflow tab step output | #61 | ALREADY-FIXED | GH-61 merges 553558ec3d (structured decision fields), efca6bc724 and 2c5d144485 (raw artifacts), 41296aa1af, cf7a7ab658 (copy). `NodeSidePanel.tsx:22` pre-wrap, `:621-622` separate warnings, `WorkflowNodes.tsx:136-196` outcome on the card. The executions-table fit was not checked visually. | - | - |
| 2149 Review short mode 60 min | - | ALREADY-FIXED | 5d1ef8c39a, dd312c44ce, dbecad2a19 (shortReview resolves at 60 for rounds 2 and 3; AGENTS.md states it). | - | - |
| 1975 cutover rollback check by count | - | ALREADY-FIXED | 87d0b7b672, 5adc19a7f8, a7dbb080a8. `scripts/cutover-postgres-server2.ps1:759-784`: an order-independent md5 content fingerprint per table. | - | - |
| 2478 view state in the URL | #265 | PARTIAL | 43f38c1986 and 64d76b844e (`docs/client-url-state.md`). Its "Not yet" section: section collapse (board, runs list, workflow) and trace span selection stay in the page, and unlisted pages keep their old parameters. | client routes (`shared/useUrlState.ts`, runs/RunSections) | S; fold into 2513 or 2515 |
| 2456 herdr 0.9.x | #250 | PARTIAL | Slice 1 is on master (5f73373b5e, 9d16eb9d9d). Later slices are open: a per-connection feature profile, herdr version in phone-home, and real rows per supported version with schema fixtures. | `src/Antiphon.SessionRunner.Herdr`, phone-home | M |
| 2161 generic AI workflows | #69 | PARTIAL | Items 1 and 3-5 are on master (`docs/investigations/2026-12-13-card-2161-generic-ai-workflows.md`). Item 2 (non-PR subjects) is open; no `ReviewSubjectKind` on master. That doc recommends a decision first. | ReviewRun/ReviewSubject entity, intake, workflow executor | L, decide |
| 2422 layering guard before land | - | PARTIAL | d0a44ff8b9 and f117d94c7b: impacted-classes selects `C1729LayeringGuardTests` for every `server/**/*.cs`. Not done: the Plan/TestDesign allowlist sentence and the AGENTS.md and orchestration-loop rule text (no C1729 in either). The card asks for the operator's OK before the rule text changes. | docs/AGENTS.md | S, operator OK |
| 2441 Review evidence under lease contention | - | PARTIAL | 8d06023b3a and 26e509484a: rebind accepts the Ready sync debt. Not done: showing unbound Clean reviews on the card or attention feed (no such code in server). | review evidence recovery, attention | S |
| 2440 cold reset quarantines slots | - | PARTIAL | (a) the clean can remove Git-looking build output: CARD-2505 8c4f24fed7. Open: (b) a cold reset releasing its own quarantines, and (c) the open-quarantine count and degraded warning in `/api/session-runners`, the pipeline and attention. Today it is only a runner log warning at `RunnerWorkspaceSlotPool.cs:126-130`. Overlaps 2503 and 2504 (rank 10). | `src/Antiphon.SessionRunner` slot pool, session-runner DTO | M |
| 2295 child-written test files | - | PARTIAL | S1 22747fb69a and the rc20 group-70 repair d4fdb3fd are on master. S3 (fake pty-host PID publication, C1653 readers) is parked; tip 4110b2d3 is not on master and no subject matches. The file-level guard was found infeasible (card update 2026-12-06). | Pty/SessionRunner test fixtures | L |
| 2150 Codex cyber_policy loop | - | PARTIAL | 7591059b13: per-task cap `CyberPolicyResumeCap` and failure `cyber_policy_loop` (`AgentTaskReplyService.cs:1921-1937`). Not done: automatic re-dispatch on Claude; the message only tells a person to re-dispatch. | AgentTaskReplyService, dispatcher | S-M |
| 2151 sealed-build reuse across stages | - | PARTIAL | CARD-2378 230356d57b and 8da5008e41: one bin per project, After group and repeat within a run, plus the intermediate cache. Not done: reuse at the same SHA across rows of different runs and across Code, Review and Merge. | `tools/Antiphon.Checkpoints` | M |
| 2153 split Antiphon.Tests, analyzers off | - | PARTIAL | Step 1 is on master (`tools/Antiphon.Checkpoints/Execution/AnalyzerPolicy.cs`, red test c8e4acb29f). Step 2 is not started: `tests/Antiphon.Tests` has 2,855 .cs files (it was 2,477), including Scripts/ 328 and Checkpoints/ 105, which the card says to split first. | test projects, derived impact index | L |
| 2512 wait for required checks | #282 | NOT-STARTED | No `await-checks`, `waitForChecks`, `requiredChecks` or `check_run` trigger. Only display counts from `CodeHostPullRequestSignals.CheckRuns` (`ReviewDeckBuilder.cs:825`). | ICodeHost (branch protection), workflow node, webhook trigger, approval | L |
| 2513 configurable queue sections | #281 | NOT-STARTED | Fixed sections only (`runs/RunSections.tsx:14-42`); no `queueSections`. | review queue/runs list client plus list API | M-L |
| 2514 filter chips and query syntax | #280 | NOT-STARTED | No `queueFilters` and no `q=` qualifier parser. | list endpoints plus client | L |
| 2515 default sections by team and state | #285 | NOT-STARTED | "Everything else" and "Waiting for anyone" are unchanged (`RunSections.tsx`). | runs list client | M |
| 2518 "My PRs" tab | #288 | NOT-STARTED | `ReviewQueuePage.tsx:26-29` has only the Mine, My teams and All tabs. | queue API plus client | M |
| 2519 queue row duplicate team | #287 | NOT-STARTED | The defect is still present: `ReviewQueuePage.tsx:87` renders `{gate.teamKey ?? '—'}` and `:89` renders `<OwnerChips owners={run.subject.owners} max={3} />`. | `ReviewQueuePage.tsx`, OwnerChips | S |
| 2520 PR reference as a link | #286 | NOT-STARTED | `reviewFormat.ts:64-67` `prRef` returns plain text; no shared PR link or hover-card component. | client shared component | M |
| 2516 default avatar icons | #290 | NOT-STARTED | No avatar or icon set code. Do it after 2517. | client plus Users entity | M |
| 2517 UserAvatar and profile page | #289 | NOT-STARTED | No `UserAvatar`, short alias or `/people/:id` page in client. | client plus people API | L |
| 2523 head moves while round 1 is queued | #291 | NOT-STARTED (bug confirmed in code) | `ReviewWalk.cs:801-802` `PreviousReviewedIteration()` takes any earlier iteration that has a HeadSha, meaning intaken rather than reviewed, so delta (:876-904) reviews only the change since an unreviewed head. No approval guard for "no non-shadow reviewer saw the diff". | `server/Application/Review/Execution/ReviewWalk.cs`, decide/bot-approve | M |
| 2524 evals share reviewer slots | #293 | NOT-STARTED | No `Review:Evals:MaxParallel`, no priority and no `kind=` filter. | ReviewWorkflowExecutor queue, runs list API | M |
| 2525 eval repeats share a cache key | #294 | NOT-STARTED | No repeat index in the model-call cache key. | review model cache, ReviewEvalService | S-M |
| 2431 activation eval vs editor save | - | NOT-STARTED | `ReviewWorkflowEditorService.cs` has no activation reference; getting-started names no editor path. Closing it needs a code gate or an owner decision recorded in the docs. | ReviewWorkflowEditorService, ReviewActivationEvalGate | M, or decide |
| 2451 Held sync debt leaks slots | - | NOT-STARTED | No route or verb to abandon a Held `settlement_sync_episode_changed` debt (`RemoteSettlementSyncDtos.cs:117` is only the reason constant), no auto-abandon and no alert. | dispatcher settlement sync, workspace slots | M |
| 2141 pty-host vanished with no trace | - | NOT-STARTED | No commits. A debug and instrumentation card (checkpoint tree-kill audit, pty-host signal logging). | SessionRunner pty-host, checkpoint tool | M |
| 2293 Herdr custody of a live child (Windows) | - | NOT-STARTED (fix parked) | Debug 2d6d49a9 tip 071a0b93 is not on master. `HerdrRunnerBackend.cs` was changed since only by caeeeea119 (CARD-2465). | `src/Antiphon.SessionRunner.Herdr/HerdrRunnerBackend.cs` | L (4 open blockers) |
| 2294 approval publication service | - | NOT-STARTED (fix parked) | CARD-2268 park slice tip 59ada34d is not on master; no approval publication service. | ReviewService approval status, admission | L |
| 2301 restart planner stale pass | - | NOT-STARTED (fix parked) | S1 tip 41524b7a and F1 tip 08e5c1b5 are not on master; no `ChunkEvidenceResolver.cs` or `RestartEvidence.cs`. The reader is unchanged (`StoppedSeedFiles.cs:519` reads root `<stem>.trx`). The writer the card names (`ProjectTrx`) no longer exists under that name, so re-confirm the mechanism before coding. | `scripts/lib/Antiphon.Nightly` | L |
| 2290 soft disk floor defects | - | BLOCKED | The soft-floor machinery it fixes (CARD-2269 S1, tip effb3285, 26 commits) is not on master: no subject matches, and master has only the CARD-2269 disk census (62a5e1ca0e) and `WorkspaceDiskAlarmSettings.MinFreeGiB`. Defect 3 (warm-worker `TaskOwnerGuard` reading the launch-time `ANTIPHON_TASK_ID`, `TaskOwnerGuard.cs:60-67`) is on master and may be live; it is not verified here. | checkpoints TaskOwnerGuard (defect 3) | S for defect 3; rest waits for S1 |

## Recommended order (NOT-STARTED and PARTIAL)

Source-area collisions decide the lanes. Run one card per lane at a time.

1. Review engine correctness: 2523 (could approve an unreviewed change), then 2522, then 2525, then 2524. All touch `server/Application/Review/Execution`, so run them one after another.
2. Slots and dispatch: 2451, then the 2440 remainder (with 2503 and 2504), then 2290 defect 3 after a reproduction. 2505 and 2506 need the server2 runner image rolled out first.
3. Required checks chain: 2512, then 2511, then 2510 (2510 also needs 2514).
4. Queue UI: 2519 (small, quick), then 2514, then 2513 with the 2478 remainder, then 2515, then 2518. They all touch `ReviewQueuePage.tsx` and `runs/RunSections.tsx`.
5. People and references: 2517, then 2516; 2520 can run in parallel with 2517.
6. Small infra: the 2150 remainder, the 2441 remainder, and the 2422 docs (after the operator's OK).
7. Dev loop: 2151, then 2153 step 2 (both touch checkpoints and test projects).
8. Decide first: 2161 item 2 and 2431.
9. Parked redesigns, Large, each needs a fresh Plan: 2293, 2294, 2301, 2295 S3, and the 2141 debug.
10. Operator steps: 2461 (create the Command schedule), the 2481 A/B eval, and `MaxInputTokens` for 2329.

## Remaining uncertainties

- Live activation of the landed cards was not checked, except that the served SHA 4468872f contains #255 and #257.
- 2099: the code is fixed (`ClaudeCliModels.cs:341`), but the fix was not traced to a single commit.
- 2100: the executions-table fit and 2426's served rc TestRun were not checked in a browser.
- 2301: the stale-pass writer was renamed or moved, so the mechanism needs re-confirming on master before coding.
- 2290 defect 3 was not reproduced.

## Not done, noted

- Fix idea: the 27 ALREADY-FIXED cards (2505 and 2506 after activation) could be moved to Done with these SHAs. Cards were not edited here, as instructed.
