# CARD-2667 · Surface landed cards and return idle failures to Backlog

**Scope.** Propose Done in Attention with the publication evidence and a draft reason. Give the orchestrator one read-only command to find Review cards on master. Change one automatic move, from InProgress to Backlog after an unsuccessful last task. Separate TestDesign is needed for the cross-task cases, concurrent admission and Git evidence. No production data repair, automatic close, dispatch or activation.

## Ground truth

On 2026-12-22 the Antiphon card had one revision, the dispatch move to InProgress. The complete project task list with checks included, filtered locally by `cardIdentifier == CARD-2667` and checked against the board and card IDs, contained only Plan `3406d2b6-9d04-47c5-b019-0407424dacf3` (Dispatched). Checked master `3a1e9a0d8c3865e0394073df569719f84321fe68` and fetched `d985d4d30219660dc908c5afbe0f33ef0f1d9609`. The relevant code is unchanged between them. No existing sweep report or publication proposal in Attention. Server paths below start at `server/`.

| Card assumption | Evidence and consequence |
|---|---|
| A successful task reaches Review and a later land leaves it there. | `Application/Services/CardWorkTransitionService.ScanAsync` runs by default every 60 s. Dispatch wins, otherwise the latest settle targets Review only on success. It reads no landing. CARD-2592 entered Review on Dec 17 before Code task `da0094c8` published. Its Done revision is Dec 21. CARD-2634's Docs task `16893e07` published Dec 20 with cleanup refused, then Done followed Dec 21. |
| There is no publication-aware close. | `PublishedCardCompletion.ValidateAsync` and `CardService.CompletePublishedAsync` already protect an explicit Code close with acceptance, Final/Full Review, publication, sibling, workflow and policy gates. `PublishedClose` defaults to Disabled, Shadow is an adjudication path and `MapCardCompletionEndpoints` has no caller. [Section 7](../../orchestration-loop.md#7-close-the-card--orchestrator-writes-the-verdict-haiku-executes-it) leaves the verdict to the orchestrator. |
| Idle Review can hide an unconfirmed land. | CARD-2344 Merge `4a6dbf44` and CARD-2549 Code `e17f38ee` and Merge `a6ef199b` succeeded with no landing on task detail. CARD-2549 also has a later failed Merge. Neither a request, a handoff nor a missing receipt proves current Git membership. |
| Failed or Canceled leaves work active. | `Decide` explicitly returns no move. `CardStalled` is detection only. CARD-1080's Oct 11 failure at 09:10 UTC follows its 09:03 dispatch move. The later content edit is outside the Move/Reopen rule. `CardStateMachine` already permits Backlog. |
| The archived canary leaks into ordinary lists. | CARD-0325 retains InProgress and has `ArchivedAt` on Sep 2. It appeared only with `card list --status InProgress --board Antiphon --all`. `Infrastructure/Data/CardStore.MatchingCards` and `CardWorkTransitionStore` already exclude archives by default. Preserve this behavior. |

### The three disputed publications

`GET /api/agent-tasks/{task}` reports `Landed`, `refs/heads/master`, a confirmation time and `verifiedSha == remoteSha` for each. For each pair, `git merge-base --is-ancestor` returned 1 for the reviewed source C and 0 for verified L against **both** master pins. Stable patch IDs also matched within each pair. These were ordinary rebases. Keep the receipts and cards intact.

| Card and task | Operation O | C (`sourceSha`) | L (`verifiedSha`) |
|---|---|---|---|
| CARD-0667 · `c495f1d8` | `7dd981dd-0046-4aa3-a096-deb672aeab24` | `ca94caa3afb288ebca62fda403979d85d5cf4d84` | `f329f5d0c0641117abf556b6bee0d9e8966ba9ff` |
| CARD-1013 · `2c35a27d` | `215d4377-053c-4d67-a679-36bf774a6adc` | `1ca05321119da6d6d42d78c46cca64bc1d18dbf9` | `10e01d5652f6a2af712f1d2dfad3e4e9467c8a6c` |
| CARD-1017 · `15d5a0c9` | `d559998e-0359-40cc-b428-cf6a300fcf76` | `12cf49668917f5a8fe38fcba281e4e511f143077` | `bb18064ba647e0ddb03cae4da437ab60ed447d98` |

## Decisions

**D-1 · Reuse the delegated sweep.** Only an unowned, unarchived InProgress card with a newest dated Failed or Canceled settle strictly newer than its latest Move/Reopen (fallback `UpdatedAt`) can return. A Queued sibling vetoes return without triggering a dispatch move. Dispatched, Working and Blocked veto even with missing dispatch stamps. Preserve specialist and GitHub pickup exclusions, successful settlement and human precedence. Defer ambiguous ties with success. Use `ApplyAutomatedMoveAsync`, actor `card-transitions`, reason naming task, role and outcome. Standard Backlog clears the active hold, keeps the assignment and never spawns. Existing eligible rows converge on the first enabled pass. No new timer, retry, session check or backfill.

For proposed returns only, open a transaction using `CardService`'s existing unit of work and lock the card. Require the scanned card token and InProgress status. Run the same decision on current bound tasks and require the same winning task, status and time. Skip changed evidence and publish `CardChanged` after commit. A human move and `AgentTaskService`'s concurrent creation of a replacement under its card lock are supported writers. A stale return could otherwise mask the replacement's dispatch with a newer move. Keep scheduled moves unchanged.

**D-2 · Share one read model.** Add a board-required `GET /api/cards/review-publications?boardId=<guid>` under the existing cards group. It returns the Review subset of the same projection used by Attention. Read unarchived Review and InProgress cards joined by card GUID to bound tasks and their own landing operations. Scope the SQL to the requested board for the GET. Reuse the sweep exclusions. Use cancellable, untracked set reads, group once by card/task, no per-card HTTP, runner or Git work. Keep EF in the store. Without this shared projection the CLI and feed would have to resolve siblings, rebases and missing receipts independently.

- Use `Application/Core/AgentTaskLandingState.HasPublication` once per operation for `origin` and `refs/heads/master`. Count Landed and AlreadyPresent independently of cleanup or later task cancellation. Keep distinct confirmed operations with task ID, role, original C, O, verified L, confirmation time, cleanup and nullable Review evidence ID. Return board/card IDs, identifier, status, disposition and reason alongside them. Never infer publication from a commit subject, raw outcome, remote tip, legacy text or a previous task's publication.
- Produce one Warning with `OpenCard` and stable key `card-publication:{cardId:D}` per actionable card. Append `CardPublicationReview` at the next free enum value (71 at this pin). A settled Review card with a confirmed deliverable and no hold gets **Consider Done** and a draft terminal reason naming the owner, full C/O/L, Review evidence if present and outstanding cleanup. The orchestrator checks remaining scope, acceptance, deployment and any companion, adds the actual verification disposition and uses the existing explicit close. Publication alone makes no claim about release or passing Mutation.
- Select the latest settled task by completion time then ID. For a Review handing off to land, match its active finding's subject and reviewed SHA to the publication owner and C (`LandCompletionFacts.LoadReviewAsync` semantics, batched via `StageOutcomeStore.ActiveQuery`). For a direct deliverable such as Docs, use its own operation. Unresolved identity or a published planning artifact alone gives no Done proposal.
- **Hold** and explain any owner, Queued/Dispatched/Working/Blocked work, open blocker (`CardBlockers.IsOpenBlocker`), newer manual move/reopen after publication, latest failed/canceled attempt, handoff to another stage or `Decide`, or unpublished implementation work. A published slice alongside a succeeded unpublished Code sibling stays visible as partial. InProgress publications are advisory holds until Review. Keep actual NeedsDecision questions on the existing revision and `CardNeedsDecision` row.
- Also show **Publication unconfirmed** for idle Review with a succeeded Worktree Code/Merge lacking its publication, or a land handoff without a confirmed subject, even when no operation exists. Distinguish pending requests from missing/refused evidence. Skip routine plan handoffs without a publication. Recompute on read, replace the same row as facts change and remove it on close or archive. No new table, alert sink or write through a GET. Never activate CARD-1281 or route Done through the automatic mover.

**D-3 · One read-only command.** `scripts/antiphon card landed-review --board Antiphon` resolves the supplied name or GUID, reads that board's projection and intersects verified L values with one ancestry walk of `refs/remotes/origin/master` in the caller's checkout via the bounded `NightlyHost.RunGit` seam. Print the observed local tracking tip and one row per matching card with matching operations, hashes and any holds. Include held matches for triage. Report missing L values separately as unverified at this tip. A missing ref, failed walk, malformed result or failed GET exits nonzero with an incomplete-report diagnostic. No fetch, per-card process, patch matching, close or apply option.

## Slices

**S1 · Commit and push behavior tests first.** Server and CLI files below are under `tests/Antiphon.Tests/`. Use unparameterized methods, seeded rows, raw JSON and string kind lookups so old production compiles. Include negative cases in each witness.

| ID | File and method | Decisive outcome |
|---|---|---|
| V-1 | `Application/CardWorkTransitionServiceTests.cs` · replace `a_failed_or_canceled_last_task_moves_the_card_nowhere` with `C2667_Backlog` | Both failures move once. Keep the old Backlog no-op. Verify revision, queue, event, no spawn, repeat, newer success, open and queued peers, newer manual move, archive, ownership and Review exclusion. |
| V-2 | new `Application/C2667ReviewPublicationTests.cs` · `C2667_Publications` | Real board GET returns only scoped Review facts, preserving C ≠ L, AlreadyPresent and cleanup debt. Reject wrong owner, destination, malformed confirmation and archive. |
| V-3 | same class · `C2667_Attention` | Observe unconfirmed → hold → proposal → cleared on fresh reads. Cover split work, decision, published Docs, Review pointing to Code, InProgress and idempotence. No card or receipt writes. |
| V-4 | `Scripts/CardCommandTests.cs` · `C2667_LandedReview` | Use `CardCommandRun` with fake HTTP and Git. Check board scope, only L reachable, mixed hits, deduplication, unknown history, error exits and read-only behavior. |
| V-5 | `client/src/features/attention/attentionVisuals.test.ts` · `C2667_publication` | Verify warning label, review bucket, stable key and card navigation. Use a test-only kind cast before the type exists. |

**S2 · Commit and push the repair.** D-1 changes `Application/Services/{CardWorkTransitionService,CardService}.cs`, `Application/Interfaces/{ICardWorkTransitionStore,ICardStore}.cs` and `Infrastructure/Data/{CardWorkTransitionStore,CardStore}.cs`. Add the token as an init property on the candidate. Share the bound-task query for the writer's single-card read. D-2 changes `Application/Interfaces/IAttentionStore.cs`, `Infrastructure/Data/AttentionStore.Feed.cs`, `Application/Services/AttentionService.cs` and its new `AttentionService.CardPublications.cs` partial, `Application/Dtos/AttentionDtos.cs` and `Api/Endpoints/CardEndpoints.cs`. Mirror the kind in `client/src/api/attention.ts`, add the visual in `client/src/features/attention/attentionVisuals.ts` and update the typed test roster. D-3 extends the ASCII verb table, help and dispatch in `scripts/lib/Antiphon.Nightly/CardCli.cs`. Update `docs/agent-card-lifecycle.md` including its preserved gotcha, `docs/orchestration-loop.md` §7 and `docs/antiphon-api.md`. TestDesign should include a deterministic replacement between scan and save in V-1 and pin the projection's mixed-subject cases.

## Existing tests affected

[Impact lookup](../../testing-and-build.md#impacted-classes-card-1782) against [the table](../../../tests/impacted-classes.json) for S1/S2 returned 145 classes. The new public kind and GET select `contracts` (`ContractSnapshotTests`), `attention-action-contract` and feed coverage. Preserve `UnmarkedWaitingContractTests`, `AttentionKindWireTests`, `AttentionApiTests`, `AttentionServiceTests`, `Phase9CardWorkTransitionStoreTests` and `PublishedCardCompletionTests`. Leave wider coverage including the Windows `AgentSessionServiceIntegrationTests` obligation to rc. No migration, operation label, remote script function or statement-budget change. Keep the feed's additional reads constant in card count. Only V-1 replaces a contrary assertion.

## Known issues

A card has no structured field for an open slice mentioned only in prose. Require the orchestrator to read the card before adopting any draft. The report observes local origin/master, which may lag or have shallow history. Absence cannot establish drift. A confirmed historical publication can coexist with a later failed task. Backlog makes that task eligible for normal pickup, without erasing its history. Outside writes to owned paths are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Repeated Git walks or path checks would add cost without establishing a newer board snapshot.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One Integration build per red/green SHA covers Server over Core and Persistence plus the Nightly CLI library. The client has one separate Vitest command per SHA. No dependency changes. Broader downstream tests stay with rc.

- [Measured proxies](2026-12-18-card-2601-plan.md#performance-budget) on Debian 12, 24 cores, load 4.3–61.8, gave build/test/paired p95 of 804/140/924 s over 21 small integration runs (paired SHA `2a4ae92ec28e5759b9a22cfb2edb71e83a8ad24c`) and 193 s over 24 client commands (`0cc1296c5b20cd9cb5f18d6a4a28b0fcfeb54963`). Target about 2× p95. Use 27 min row/build, 5 min driver target, 30 min total execution and 38 min hard wall including admission for server. Client uses 7 min row/total and 20 min hard wall. Admission p95 was 60/180 s for build/row and 390 s for client.
- Expect 12 min per server row including 9 min build. Share `TestDbFixture` startup/readiness (25 s), migrations/template and isolated clones (20 s), one per-session `CardReadApiFixture` host with refusing runner and fresh board seeds (25 s). Use the existing serial sweep harness on its own schema. Allow 12 s first case, 4 s warm DB case, <1 s CLI, 10 s teardown and 60 s driver overhead. Client 3 min including 40 s dependencies, 110 s typecheck/lint, 25 s transform/start, <1 s body and 3 s cleanup. Four separate runs total about 30 min before admission.
- Zero children per case in setup/product/teardown on either OS. Count launcher, build, discovery and host once per row, client tools and workers about 6–8 starts (up to 5 s on slow Windows). Drive `ScanAsync` directly with fixed evidence times. Use fake clock, transport and Git, no sleeps or live services. Add no test timeout. Exact row, case and Windows estimates are provisional under CARD-2667. Refine on red, green and the next three comparable rc samples per OS. Retain run/SHA, platform/load, membership, slot, build, TRX, client output, phases and bounded DB/HTTP/file/process timings under ignored `.antiphon/checkpoints/<run-id>/`. Mark unavailable phases unknown. Any selection, batch or run over 30 min requires Debug with timings.

## Verification design

### Inspection

Read at `c8c08753f66bc5108fb3bc35081b4c656a1a8625`. The five S1 names are new. Keep the old canceled Backlog assertion inside V-1.

| Bodies and nearest fixtures read | Boundary |
|---|---|
| `CardWorkTransitionServiceTests` including the nested harness, `CardWorkTransitionServiceUnitTests`, `Phase9CardWorkTransitionStoreTests`, `ScanAsync`, `Decide`, `CardWorkTransitionStore`, `ApplyAutomatedMoveAsync`, `ApplyColumnMove`, `DequeueFinishedCardAsync`, `EfRowLocks`, `AgentTaskService` admission, `AgentTaskStore`, `MockEventBus` and `EventBus` | V-1/R-1. The store's tracked card load alone takes no admission lock. The sweep catches per-card exceptions. Count committed effects and capture errors outside the callback. |
| `CardListPaginationApiTests`, `CardReadApiFixture`, `AntiphonWebAppFactory`, `TestDbFixture`, `CardEndpoints`, `AttentionApiTests`, decision and feed tests in `AttentionServiceTests`, `C2441UnboundReviewAttentionTests`, `AttentionService.GetAsync`, `AttentionStore.Feed` and `CardBlockers` | V-2/R-2 and V-3/R-3. The old route can match `/{id}`. Full Attention is global. Its summary is cached. |
| `AgentTaskLandingStateTests.C448_V31_VerificationEvidenceMustDescribeTheExactCommit`, `HasPublication`, landing/request keys in `AppDbContext`, `LandCompletionFacts.LoadReviewAsync`, `FindLatestActiveReviewAsync`, `StageOutcomeStore.ActiveQuery` and `PublishedCardCompletionTests` setup | V-2/R-2 and V-3/R-3. Use structured evidence. The explicit completion policy stays separate. |
| `CardCommandTests` including `CardApiFake`, `CardCommandRun`, `RecordingOperatorHttp`, `FakeGit`, `CardCliOptions.Parse`, `CardRun.Execute`, `NightlyHost.RunGit` and `NightlyNativeGit` | V-4/R-4. Exercise the parser and dispatch. Native Git merges output streams and its timed overload can throw. |
| `attentionVisuals.test.ts` including `item` and `ALL_KINDS`, `visualOf`, `homeBucketOf`, `keyOf`, `targetOf`, `useSignalRInvalidation` and its mounted card test | V-5/R-5. The unknown-kind fallback already draws a row. V-1 covers the new invalidation point. |

### Delivery inventory

- **D-1, durable move.** Settlement writes task ID, card ID, status and completion time. The existing enabled sweep consumes those rows on its next pass, including after restart. Its transaction commits card, token, queue fields and Move revision together. Test an already eligible pair, a busy card then release, and a skipped stale proposal followed by a fresh pass. A new scope must read the expected revision and column by card ID. An interrupted pre-commit write must leave the old state available to the next pass.
- **D-1, broadcast.** `CardService` awaits `CardChanged` after commit. SignalR subscribers invalidate the board and card detail. In V-1 wrap the harness bus with a test recipient that uses the delivered board/card IDs immediately in an independent scope to call `CardService.GetByIdAsync` and read the revision. Record the observed status, token and revision before returning. Also drop one notification using `ThrowOnceOnEvent` on a separate eligible card. A new reader still sees Backlog and the next sweep appends nothing. No guaranteed push replay. PC-11 and PC-12 below exercise recovery and visibility.
- **D-2/D-3** use fresh reads of committed facts. Verify the HTTP bodies, rendered destination and command output. The test recipient substitutes for SignalR and the browser. CLI doubles replace HTTP and Git only in V-4. No changed queue, enqueue boundary, land notification or session input exists. Busy/eligible queue cuts and transcript UserPrompt receipts do not apply. No event count alone proves a move.

### Proves it works now

S1 commits all five witnesses before S2. Each row below names one unparameterized test. Use the assertion labels in the tables. Read status/count before parsing, indexing or using `Single`. Run the first failing assertion before supplementary cases. Old code must compile with the current public types, raw JSON and kind strings.

| ID | Layer and exact test | First red on S1 → required S2 observation | Controls |
|---|---|---|---|
| V-1 | PostgreSQL · `CardWorkTransitionServiceTests.C2667_Backlog` | `return-pair` reads [InProgress, InProgress] → [Backlog, Backlog] for Failed and Canceled on the first enabled pass. | PC-1 through PC-12 |
| V-2 | TestServer · `C2667ReviewPublicationTests.C2667_Publications` | `board-route` gets 422 `validation_failed` from the old card resolver → 200 with only the requested board's Review projection. | PC-13 through PC-17 |
| V-3 | TestServer · `C2667ReviewPublicationTests.C2667_Attention` | `missing-warning` finds 0 → 1 publication warning on idle Worktree Code with no operation. Follow it through Hold, Consider Done and removal. | PC-18 through PC-29 |
| V-4 | In-process operator CLI · `CardCommandTests.C2667_LandedReview` | `verb-exit` gets usage exit 2 → 0, observed tip and only verified matches on the valid named-board invocation. | PC-30 through PC-33 |
| V-5 | Vitest node · `attentionVisuals.test.ts` · `C2667_publication` | `publication-visual` expects `ATTENTION_VISUALS[kind]` defined, initially undefined. Require the registered warning and correct navigation. | Presentation only |

### Guards the regression

**R-1 · `C2667_Backlog`.** Use one serial `CardWorkTransitionServiceTestsHarness` and distinct card IDs. Batch seeds, use whole-second UTC stamps before `world.Now` and compare per card before aggregate counts. Record exceptions from the sweep logger. Outside the two intentional failure cuts, none are acceptable.

1. Start one failed Code and one canceled Merge in InProgress with a real active hold, one assigned at queue position 1. Check exactly one `card-transitions` Move each with correct columns, task reference, role and outcome. Require a new token, cleared hold, unchanged assignment and position, no session or terminal reason and one post-commit broadcast per card. Keep the harness launch tripwires. Compare the reader’s version with the saved one. Repeat unchanged in a new scope, expecting zero additional writes or broadcasts.
2. Independently vary the newest dated settle. Newer success reaches Review and dequeues. Newer failure beats older success. A success/failure tie, missing completion, equal or newer Move/Reopen and equal or newer fallback `UpdatedAt` all defer. Include a later content edit with an older Move that still permits return. Leave Review, canceled-on-Backlog, owner-session, archived, decision and terminal cards unchanged. Specialist and GitHub pickup rows alone cannot drive a move or veto a real eligible failure. Verify both exclusions with a busy ignored peer. Queued alone on Backlog does nothing. Dispatched with a stamp still moves Backlog to InProgress. Each of Queued, Dispatched, Working and Blocked beside a failure prevents return even without a dispatch stamp. Settle the queued peer Canceled and verify one return on the next pass.
3. **Replacement wins.** Decorate the real `ICardWorkTransitionStore` in the test harness only. After the last scan read (`ListMoveRevisionsAsync`) materializes, before returning its rows, await one independent committed write per race card. In a second context/transaction use `AgentTaskStore.LockCardForNoKeyUpdateAsync` and insert a Queued replacement without changing the card token. Capture the scanned winner, committed replacement ID and unchanged token. After the scan require InProgress, original token, no automated Move and no invalidation. Set the replacement to Dispatched with a stamp between the original failure and the attempted write. The next pass must still see it in progress. This models the admission writer at its real database boundary without invoking workspace preparation.
4. In that same cut use separate cards for a human move, token-only rotation while still InProgress, and changes to one winning field at a time. For ID, move the first completion earlier and supply another with its original status and time. For status use Failed → Canceled. For time change only completion by one second. All three still suggest Backlog. Require zero stale moves. On the fresh pass check the new winner’s reason and the token-only return. Verify the human's actual revision and destination survive.
5. **Sweep wins.** On one ordinary eligible return observe the writer's one-card task read before execution via a scoped EF interceptor. From a distinct backend try the admission lock with `FOR NO KEY UPDATE NOWAIT` on that ID, roll back the probe and record `55P03`. Require the same non-null writer transaction through save. Capture one hit and different backend IDs. Assert observations after the sweep. A lock obtained only by the UPDATE is too late. For the pre-commit cut inject a single `InvalidOperationException` after save before commit (transaction interceptor), verify no persisted change or event, disarm and rescan in a fresh scope. For the post-commit cut use the bus failure above. Never wait for a timer or race a delay.

**R-2 · `C2667_Publications` and shared setup for R-3.** Use one serial, per-test-session `CardReadApiFixture` host with the refusing runner. Keep hosted dispatch, land and transition workers off for these seeds. For example, configure one `WithWebHostBuilder` child with `ConfigureTestServices` as in `DbRateEndpointTests` and remove hosted workers as in `PipelineSpeedIntegrationTests.WiringFactory`. Boot only the child. Use the fixture's `Writer()` and the configured host's scopes for cache reset, project and board setup. Use actual status columns. Each method owns fresh GUIDs. Clear task pointers before removing its requests, operations, findings, pickups, tasks, relationships and card data in dependency order. The fixture's card-only cleanup cannot clear these rows.

- Seed cards with the same identifier on two boards. Query `GET /api/cards/review-publications?boardId=<guid>` for each. Check exact board/card IDs, identifier, status, disposition, reason and operation tuples. Snapshot before and after as in R-3. Missing and invalid board IDs give a client error. On board A include archived Review, InProgress, closed and NeedsDecision controls. Unrelated tasks, an unbound task named after a card, Check/Distill/Diagnose and a GitHub pickup cannot contribute evidence. Also give a second card on A a task whose `ActiveLandingId` points at the first card’s valid operation. It must not inherit that operation.
- Use the schema-1 valid verified rebase from C448, with nonempty paths and refs, pins, verification and confirmation stamps, fingerprint, confirmation method and `refs/antiphon/land/{taskId:N}/{operationId:N}`. Make original C, rebased/verified L and observed R distinct full OIDs. Add an AlreadyPresent exact-containment operation and cleanup Refused on a valid publication. Give one task two confirmed operations, only one active. Verify distinct O values survive, including historical evidence after cancellation. Check task ID, role, C, O, L, confirmation time, cleanup and present/null Review evidence, once per O. Use seeded values as the oracle.
- Independently change only remote name, both target and destination to an rc ref, destination alone, confirmation method or confirmation time. The first two can pass `HasPublication` and still miss D-2. Require zero confirmed operations from each. A successful task, request, legacy result or raw Landed enum cannot supply one. Check the scoped read with one then two equivalent subjects, retaining the SQL command counts for the projection. Require the same number, with the board predicate applied in the store. Avoid a budget on unrelated feed reads.

**R-3 · `C2667_Attention`.** Read `GET /api/attention` anew after each committed change. Scope by kind and seeded card GUID, then check the key. Assert the initial warning before invoking the new route. Compare the corresponding Review facts with the board GET. Capture fresh database snapshots around each pair of reads, excluding only the deliberate seed transitions. Require unchanged card status, token, revision history, tasks, operations, requests, findings and completion receipts. Keep PublishedClose disabled.

- Start with succeeded Worktree Code A and no operation. Distinguish missing, pending request and refused operation by reason, all **Publication unconfirmed**. Include Merge without a receipt and a land handoff without a subject. End the refused attempt, mark its operation inactive and publish A on a fresh attempt. Seed an older succeeded unpublished Worktree Code B. Require **Hold** with B identified. Publish B and give the latest successful Review T `NextStage=Land` and an active Clean finding E for A at C. Expect **Consider Done**. Require the draft to identify A with full C/O/L, E and cleanup debt. It must not claim activation or Mutation success. Repeat, then close the card and require absence. Archive an independent proposal with the same result.
- At every actionable step require exactly one `CardPublicationReview`, severity Warning, actions exactly [OpenCard], correct board/card IDs and unchanged `card-publication:{cardId:D}`. Check the unique appended enum slot (71 at this base) after the first row assertion. Include a direct published Docs proposal with no Review ID. A published Plan alone gives no proposal. An unpublished routine Plan handoff gives no warning. NeedsDecision retains its own critical `CardNeedsDecision` question from the revision and no publication row.
- **Mixed subjects.** Give A and B different C and L values, both confirmed, with no other veto. Leave optional landing Review IDs null for these cases so only T’s finding can resolve the match. A Clean finding pairing B with A's C must match neither. Also try A with L in place of C, missing subject or SHA, another Review task's Clean, a superseded Clean and a newer active Found. Select the newest active finding for T by recorded time then ID before interpreting Clean. Include a successor outside T's filtered set. Never borrow an old approval or propose Done here. Keep real published operations visible. Restore the matching pair as a positive control.
- Starting from an otherwise eligible proposal, isolate each hold on its own card. Exercise owner session, each live status including Queued, one open `BlockedBy`, a later human Move or Reopen, newest Failed or Canceled, handoff to Code or Decide and InProgress. Require a visible Hold naming the cause and no draft. Include equal completion times with ordered IDs and opposite handoffs. Assume descending ID for equal timestamps, consistent with the Review reader. Resolving the blocker via Done, Canceled or archive releases just that veto. Leave open test tasks without a workspace progress probe (no dispatch time). Never infer an owner from the test's agent assignment.

**R-4 · `C2667_LandedReview`.** Use `CardCommandRun.Run`, recorded transport, mock filesystem, fake clock and explicit Git replies. Check the minimal CLI JSON shape against the V-2 response so the fake cannot invent a second wire contract. Override the default card response and default successful fake SHA. Run by board name and GUID. Only name resolution may need a boards GET. Require the selected GUID on the projection GET. Missing board, unknown/ambiguous name, extra card argument and write flags including `--apply` must refuse without a mutation.

- Use a tip H distinct from every candidate. In one walk return H, a verified L without its C, a second hit on a held card, and only C and R for a separate card whose L is absent. Also add a missing L on the held card. Include a duplicate O and another distinct O sharing a hit. Check exact matched card and operation sets, single row per card, full matching hashes, hold text and tip. Missing L belongs only in the unverified section. A valid no-hit walk succeeds. Check caller checkout, one local origin/master history request irrespective of cardinality, no fetch, updates or per-card Git. Assert intent and output without pinning argv spelling.
- Independently return a failed walk with valid output, a missing ref, a timeout exception, a malformed suffix after a valid hit, an empty walk, a malformed success body and a failed GET. Require nonzero exit, incomplete-report diagnostic and no successful report. Use `RecordingOperatorHttp` for HTTP failure since `CardApiFake.Answers` always returns 200.

**R-5 · `C2667_publication`.** Cast only the test kind on S1. Use `item` with Warning, board, card, task and server condition key. Check the typed roster in S2, registered publication label, warning color, review bucket, same key across headline changes, distinct key for another card and `/boards/<boardId>?card=<cardId>` even with a task. No card/board and no task yields no target.

### Guard inventory

Each row owns one decision at the indicated boundary. Existing specialist, ownership, archive and workflow policies stay intact. Their use in the new paths is exercised below. The unchanged visual helpers, text style, enum ordering and command-count checks have ordinary regression coverage.

| Guard | Safety property | Control |
|---|---|---|
| G-1 | D-1 only eligible InProgress cards can return | PC-1 |
| G-2 | D-1 only bound non-specialist, non-pickup work counts | PC-2 |
| G-3 | D-1 newest dated unsuccessful settle with no success tie | PC-3 |
| G-4 | D-1 evidence strictly after the card's last word | PC-4 |
| G-5 | D-1 no pending or live sibling | PC-5 |
| G-6 | D-1 serialize the decision and save against admission | PC-6 |
| G-7 | D-1 current card matches scanned token and status | PC-7 |
| G-8 | D-1 fresh decision with identical winning evidence | PC-8 |
| G-9 | D-1 Backlog preserves the assignment and clears the hold | PC-9 |
| G-10 | D-1 return starts no session | PC-10 |
| G-11 | D-1 interrupted write rolls back for the next sweep | PC-11 |
| G-12 | D-1 commit precedes invalidation, including a lost signal | PC-12 |
| G-13 | D-2 board-scoped unarchived Review membership | PC-13 |
| G-14 | D-2 operation belongs to the bound task on this card | PC-14 |
| G-15 | D-2 structured publication required | PC-15 |
| G-16 | D-2 origin and master required | PC-16 |
| G-17 | D-2 preserve the actual C/O/L evidence including distinct historical operations | PC-17 |
| G-18 | D-2 missing confirmation stays visible and unconfirmed | PC-18 |
| G-19 | D-2 latest active Review finding must be Clean | PC-19 |
| G-20 | D-2 subject and reviewed C must match the same publication | PC-20 |
| G-21 | D-2 a planning artifact alone cannot justify a proposal | PC-21 |
| G-22 | D-2 only Review can receive a draft | PC-22 |
| G-23 | D-2 ownership or live work holds | PC-23 |
| G-24 | D-2 unresolved dependency holds | PC-24 |
| G-25 | D-2 respect newer manual placement | PC-25 |
| G-26 | D-2 latest unsuccessful attempt holds despite historical publication | PC-26 |
| G-27 | D-2 outstanding stage or decision holds | PC-27 |
| G-28 | D-2 one published slice cannot cover a sibling | PC-28 |
| G-29 | D-2 read-only advice with only OpenCard | PC-29 |
| G-30 | D-3 query the selected board | PC-30 |
| G-31 | D-3 operator command cannot write | PC-31 |
| G-32 | D-3 claim membership only for reachable verified L | PC-32 |
| G-33 | D-3 incomplete evidence cannot yield success | PC-33 |

### Positive controls

**33 guards, 33 mapped, 0 missing, 0 duplicate PC maps.** Each PC breaks its same-numbered guard. Each row is one variant `a` unless letters specify separate cycles. All recipes are `higher-tier-required` (`binding-missing`), **binding required after Code**. PC-6 through PC-8 also require real backend identities, isolation and acknowledged schedule before removing `backend-race-unproven`. At confirmed O and landed L bind the actual symbol, allowed file, unique context, preimage, compiling replacement and hashes, case, order, assertion site and phase commands per the [mechanical PC contract](../../mechanical-pc-contract.md). Keep tests unchanged.

Each selector names the **only** case for its controls in `tests/Antiphon.Tests`. Use the [method-scoped driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with Min 1. No companions or arguments.

| Case | Exact `--treenode-filter` |
|---|---|
| A | `/*/*/CardWorkTransitionServiceTests/C2667_Backlog` |
| B | `/*/*/C2667ReviewPublicationTests/C2667_Publications` |
| C | `/*/*/C2667ReviewPublicationTests/C2667_Attention` |
| D | `/*/*/CardCommandTests/C2667_LandedReview` |

Use one changed fact per negative seed with all other gates open. Scope each defect to the named branch. For PC-2 through PC-5 change the shared decision or query so the same predicate cannot mask it at save. Assert the indicated observation before aggregate counts, reasons or later reads can mask it. For a Hold mutant use a published deliverable with exactly that veto. Run the hold and mismatch checks before comparing surfaces. `draft` means a **Consider Done** proposal for the indicated card. Values run from fixed to mutant.

| PC | Case | Compiling defect and reachability | First failing assertion |
|---|---|---|---|
| PC-1 | A | Admit Review alongside InProgress at the return decision and writer gate. Use an idle failed Review card. | `review-return` automated moves 0 → 1 |
| PC-2 | A | Include (a) Check or (b) pickup rows in the shared task read. Give an otherwise eligible failure just that ignored busy sibling. | `ignored-check` or `ignored-pickup` Backlog → InProgress |
| PC-3 | A | (a) Use dispatch time for a lone failure with a recent dispatch and null completion. (b) Resolve an equal-time success/failure pair in favor of failure. | `undated` or `tie` InProgress → Backlog |
| PC-4 | A | Allow equality on the failure edge. Human Move exactly at completion, earlier card timestamp. | `equal-move` moves 0 → 1 |
| PC-5 | A | Omit (a) Queued or (b) unstamped Working from the busy veto. Each is the only peer. | `queued` or `unstamped-working` InProgress → Backlog |
| PC-6 | A | Skip the writer's card lock but retain its transaction and re-evaluation. Use the uncontested eligible card at the task read. | `admission-fence` 55P03 → lock acquired |
| PC-7 | A | Ignore token mismatch. The racing writer rotates only the token after the snapshot. | `stale-token` automated moves 0 → 1 |
| PC-8 | A | (a) Fall back to the scanned winner when the newly committed replacement vetoes it. Separately omit just (b) task ID, (c) status or (d) completion time from the equality check on the three still-eligible changes. | `replacement`, `winner-id`, `winner-status` or `winner-time` stale moves 0 → 1 |
| PC-9 | A | (a) Clear both assignment fields at Backlog. (b) Retain the seeded active hold. | `assignment` (agent,1) → (null,null) or `hold-cleared` null → original stamp |
| PC-10 | A | Stage a Created session for the returning card in the same save using a valid synthetic session row. Add through the tracked `AgentSessions` collection with a generated key left unset. No launcher call. | `no-session` fresh session count 0 → 1 |
| PC-11 | A | On the one-shot pre-commit InvalidOperationException call commit again before rethrowing. The interceptor is disarmed on its first hit. | `interrupted-move` durable moves before recovery 0 → 1 |
| PC-12 | A | Move the broadcast just before commit. Independent readers see the prior version. | `visible-at-notify` Backlog → InProgress |
| PC-13 | B | Omit (a) the board restriction with two matching identifiers or (b) the archive predicate on a published Review twin. | `other-board` or `archived-review` foreign rows 0 → 1 |
| PC-14 | B | Accept pointer equality as an alternative to owner ID in the operation association. Both tasks are in scope on different cards. | `borrowed-operation` occurrences of foreign O on the pointer card 0 → 1 |
| PC-15 | B | Replace the projection's `HasPublication` call with raw Landed or AlreadyPresent. Use wrong confirmation method with all stamps present. | `bad-confirmation` confirmed operations 0 → 1 |
| PC-16 | B | Drop only (a) origin or (b) master selection for otherwise valid evidence. Keep both refs equal. | `foreign-remote` or `other-target` confirmed operations 0 → 1 |
| PC-17 | B | Project observed remote SHA as verified on a rebase with R distinct from L. | `verified-source` L → R |
| PC-18 | C | Drop idle Code when no operation exists. No request, peers or other evidence. | `missing-warning` 1 → 0 |
| PC-19 | C | (a) Retain a superseded Clean with its successor outside T. (b) Filter to Clean before choosing the newest active finding with a later Found. | `superseded` or `newer-found` draft false → true |
| PC-20 | C | Match (a) by C alone or (b) by subject alone. Use the crossed pair with two published tasks. | `crossed-pair` draft false → true |
| PC-21 | C | Include Plan as a direct deliverable for a published plan with no follow-on stage. | `plan-only` draft false → true |
| PC-22 | C | Allow InProgress proposals for settled published Docs. | `active-column` Hold → draft |
| PC-23 | C | Ignore (a) owner session or (b) Queued in the work hold. | `owner` or `pending-work` Hold → draft |
| PC-24 | C | Ignore the open BlockedBy result with one live blocker. | `blocked-by` Hold → draft |
| PC-25 | C | Ignore a human Reopen to Review strictly after confirmation. | `manual-reopen` Hold → draft |
| PC-26 | C | Select the latest success only, skipping a later failed Test task after published Docs. | `later-failure` Hold → draft |
| PC-27 | C | Treat (a) Decide or (b) Code as None on the newest otherwise eligible deliverable. | `decision` or `next-code` Hold → draft |
| PC-28 | C | Treat any publication on the card as satisfying B. Keep B older than A, no other hold. | `partial` Hold → draft |
| PC-29 | C | (a) Rotate a proposed card's token with a store update during the read. (b) Append Cancel to the publication actions. | `read-only` changed tokens 0 → 1 or `advisory-actions` [OpenCard] → [OpenCard, Cancel] |
| PC-30 | D | Substitute the empty GUID for the resolved board on the projection GET. Return the valid fixture independently of query. | `board-query` selected GUID → empty GUID |
| PC-31 | D | Send the projection request as POST. The recording fake answers both methods with the valid body. | `read-verbs` writes 0 → 1 |
| PC-32 | D | Accept a match on C in addition to L. The card with no hits has reachable C and absent L. | `source-only` matched operations for the miss-only card 0 → 1 |
| PC-33 | D | (a) Ignore nonzero walk exit with valid output. (b) Skip a malformed suffix after a hit. (c) Return success on projection HTTP failure. | `walk-failed`, `bad-history` or `get-failed` exit nonzero → 0 |

Code runs ordinary V/R only. Review assesses design and receipts before land. Post-land SourceLanding Mutation runs **every variant**. For each, force a fresh baseline build and green, apply the bound defect, rebuild for the named red, restore even on failure and rebuild to green. Expect driver exits 0/1/0, executed 1 each, passed 1/0/1, failed 0/1/0, skipped 0. Preserve separate reports, fresh TRX, loaded build identities, schedule and restoration evidence under the assigned external root. No credit for an earlier failure, fixture error, timeout, unexpected case or stale build.

### Out of scope

No live card changes, real land or Git process, historical reconciliation writes, operator decision, automatic close, activation, deployment or qualification. Explicit acceptance, scheduled moves and session delivery are unchanged. Human writers and replacement admission justify D-1's transaction. Rechecking owned files or repeating the same history walk is complexity under CARD-2590. External writes to owned paths remain unsupported.

### Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the proposed paths still returns 145 classes. In addition to the plan's named classes preserve `CardWorkTransitionServiceUnitTests` and `AttentionServiceStoreUnitTests` store fakes, `PostLandMutationWorkflowTests` harness callers, `ScheduleCardActionTests`, `Phase9AttentionStoreTests`, `AttentionFeedNoiseTests` and `C2441UnboundReviewAttentionTests`. The DTO/route reaches `ContractSnapshotTests` and `UnmarkedWaitingContractTests`. Preserve `AttentionKindWireTests` and the client roster. No migration, operation label, remote script function or statement budget changes. Keep the extra classes and Windows obligation with rc.

### Cost

- **Ordinary V/R floor (Code) 74 minutes** = 30 + 7 + 30 + 7. The plan's 12 and 3 minutes remain typical wall estimates per invocation, 30 total before admission. Reserve about twice the [paired server and client proxy p95s](2026-12-18-card-2601-plan.md#performance-budget) of 924 and 193 seconds. The 30-minute server reservation also agrees with [91 same-project pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds) at 877.47 seconds p95. Derived total is 158 minutes for all rows, 70 or 30 for a single server or client row. Use the single-row overrides below. Budget 8 and 13 minutes of admission headroom respectively, separate from execution. The explicit command limits replace the importer’s default 90-minute server and 21-minute client timeouts.
- **Mutation floor 1,813 minutes.** 49 variants (A 19, B 7, C 17, D 6) × (12 baseline + 12 mutant + 1 restoration + 12 restored). Allow 9 minutes forced build plus 3 minutes setup and exact-filter driver per phase. The [43 single-result pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost) had median 700.29 s and p95 936.44 s. Use separate invocations with the server bounds above, no assumed batching or cross-edit build reuse. **Combined floors 1,887 minutes**, plus 15 minutes for discovery and reporting, excluding authoring, binding, admission and reruns. Each execution is independent. Route any forecast or actual selection, batch or run above 30 minutes to Debug with timings and source identity.

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)**

- **R11.1** All five methods, including their internal cases, start **0/0/0** child processes in setup/product/teardown on Linux and Windows. Per-case launch cost 0 s. Count launcher, build, run and test host once per server invocation (about 4 direct starts, 2.4 s at 0.6 s/start on slow Windows). Client tools and worker about 6–8 starts or 3.6–4.8 s. Log actual descendants, cold install, compiler and container work separately. The production walk costs one Git launch, up to three Windows processes, independent of card count.
- **R11.2** Share PostgreSQL readiness (25 s), migration/template and two isolated clones (20 s), single test host and seeds (25 s) per server row. One clone for the global sweep and one for the hosted reads. No per-card host or repeated migration. Keep 60 s driver overhead and 10 s teardown. Allow 12 s for A, 4 s for B, 8 s for C, under 1 s for D. Client dependency, gate, transform and cleanup allowances remain 40/110/25/3 s with a sub-second case.
- **R11.3–4** Seed final rows directly and change only facts that drive the next result. Keep one card per independent veto, two boards for scope, two published subjects for crossed identities and a short hash stream for mixed membership. No Git history fixture, runner, broker, browser or CLI replay.
- **R11.5–6** Use fixed evidence times, awaited commits and the immediate lock result for the sweep. Use `CardCommandRun`'s `FakeTimeProvider` and throw the timeout at the Git seam. No pass/fail depends on elapsed time. Use test cancellation and bounded Npgsql, TestServer and driver calls. No new per-test timeout. Keep the suite's Vitest guard. The CLI contract here covers parsing, intent, result and refusal. Inspect the timed `RunGit` overload in Review since the test host delegates to fake Git for either overload.
- **R11.7–8** Group by card and task once, evaluate each O once, index reachable hashes from one walk. Nested sibling scans and repeated walks could turn doubled input into four times the work. Share the scan inputs across candidates. Read current evidence only for proposed returns because admission or a human move can intervene.
- **R11.9–10** Run the sweep serially with the harness's unkeyed `NotInParallel`. Serialize B/C resets on the shared host. D owns its fakes, Vitest owns its row. No process-spawn limiter or new lane needed.
- **R11.11–12** CP-1 and CP-3 each build `Antiphon.Tests` once over Server (Core, Persistence, GitOperations) and Nightly. At most one cold build with native incremental reuse, two SHA-bound builds. Three Integration classes grouped per SHA save four builds versus per-class runs, about 36 minutes at 9 minutes per build. No Unit shards. CP-2/4 each select only V-5 in the client with scoped gates. No other changed caller needs a row. Capture the project graph and downstream consumers for rc.

The existing seams suffice. Method timings, Windows costs and the phase split are provisional under CARD-2667. Use the plan's red/green plus next three comparable rc observations per OS. Record per-test timings, build, admission, phases, membership, platform/load and bounded DB, filesystem, HTTP, process and other spans by run and SHA. Keep wall time separate from nested spans, unknown phases and unattributed remainder. No timing-only rerun.

### Checkpoints

**Any lane** using default placement after checking `GET /api/runner-defaults` and `GET /api/session-runners`. Server requires PostgreSQL. No existing `C2667_` method or client test prefix matches. Keep the four rows below as the closed list. The method operands avoid naming an undeclared class or selecting the nested harness. Min sets `--min-executed`. Require the four exact methods and owning classes above, no extra matches and zero TUnit skips. For Vitest require exactly the named case to execute.

Run one row at a time in the assigned worktree on pushed, frozen HEAD. Run both S1 rows even though the first expects red. After S2 run the same commands with CP-3 and CP-4 respectively. Use the explicit `--total-timeout-override-reason` on each invocation because each run covers only one row and the limits track twice proxy p95.

```sh
plan=docs/superpowers/plans/2026-12-22-card-2667-landed-cards-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 27m --total-timeout 30m --hard-wall-timeout 38m --total-timeout-override-reason "CARD-2667 single row near twice measured proxy p95"
scripts/antiphon checkpoints run --plan "$plan" --rows CP-2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 7m --total-timeout 7m --hard-wall-timeout 20m --total-timeout-override-reason "CARD-2667 single row near twice measured proxy p95"
```

Rows acquire their own slots. On 75 continue `scripts/antiphon checkpoints wait --run <run-id>` until settled. Exit 4 is unrun. Keep the unedited CHECKPOINT lines, build provenance and each fresh `.antiphon/checkpoints/<run-id>/rows/<CP-n>/run.trx` for server rows. Preserve each command row's verbose Vitest log and `CLIENT TESTS EXIT CODE` in its run evidence. Client rows produce no TRX. Require all four named assertion failures on CP-1 and the missing registration on CP-2. Build, setup, gate, empty selection and unrelated failures never establish red. Green requires the same selected tests on S2.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2667-red/ | server-red | `/*/*/*/(C2667_Backlog*)\|(C2667_Publications*)\|(C2667_Attention*)\|(C2667_LandedReview*)` | V-1, V-2, V-3, V-4 | 4 executed, fail on no return, absent GET, missing warning and unsupported verb | 4 | 30 |
| CP-2 | S1 | n/a | visual-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/attention src/features/attention/attentionVisuals.test.ts -t C2667_publication --reporter=verbose` | V-5 | 1 selected, missing visual assertion fails | n/a | 7 |
| CP-3 | S2 | tests/Antiphon.Tests -> bin-c2667-green/ | server-green | `/*/*/*/(C2667_Backlog*)\|(C2667_Publications*)\|(C2667_Attention*)\|(C2667_LandedReview*)` | V-1, V-2, V-3, V-4, R-1, R-2, R-3, R-4 | 4 passed, 0 failed or skipped | 4 | 30 |
| CP-4 | S2 | n/a | visual-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/attention src/features/attention/attentionVisuals.test.ts -t C2667_publication --reporter=verbose` | V-5, R-5 | 1 selected and passed | n/a | 7 |
