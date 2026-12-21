# CARD-2650 / GitHub #349 — Dismiss findings outside the PR on a scope dispute

Plan against `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`. A Major about
`Processor/Controllers/ControlController.cs:134` landed on a proxy thread in a test file.
The author wrote “Not due to this PR.” The bot held it at 0.85 even though the verifier gave
it worth 0.08. Resolving the thread then counted the finding as accepted.

For an explicit scope dispute, use the finding's actual location in the reviewed PR.
When the location is demonstrably outside, concede once as `out_of_scope` with zero
model calls for that reply. An independent host resolution must also record an
instance dismissal for that location. Keep in-diff disputes on the existing adjudication path.

## Ground truth

Paths below are relative to `server/Application/Review/` unless qualified.

| Card premise | What the checkout does | Consequence |
|---|---|---|
| A category is missing. | `ReviewDisputes.cs` has three categories. `CategoryOf` falls back to false positive or by design and `CategoryText` defaults to by design. `server/Domain/Enums/ReviewEngineEnums.cs` already defines `ReviewReasonCategory.OutOfScope`, `Dismissed` and `Instance`. | Extend the decision and its mapping. Reuse the event, DTO and storage. |
| Adjudication is the first model call. | `ReviewService.SyncThreadsAsync` classifies new thread replies **before** `ReviewThreadSync.Apply`. `ReviewConversationReplies.ApplyAsync` also uses `ReviewReplyIntents.ClassifyAsync` after binding. Neither quoted example hits today's `FastPath`. Even the regex fallback reads them as plain replies. | Fix both classification and settlement. Testing a prebuilt dispute alone misses the first call. |
| PR membership is on the finding. | Collation in `Execution/ReviewReviewSteps.cs` uses `walk.WholeRange` and stores `FindingCandidate.InDiff`. The entity retains the location, optional hunk and proxy metadata, with no authoritative membership bit. `ReviewIntake.Apply` pins the subject SHAs. The intake summary lists at most 200 paths. | Use the subject's whole three-dot change. A delta, missing hunk, rendered summary or proxy line cannot prove absence. |
| Worth and reason are on the row. | Publish copies nullable `VerifierWorth` when it stores facts. The richer `ReviewVerification.WorthReason` is in `PublishOutput.VerificationByFinding`, keyed by F-number. `ReviewService.ListFindingsAsync` reads successful publishes newest first. `SyncRunThreadsAsync` may load only `ReviewRunGraph.Subject`. | Reuse the publish lookup for remaining adjudications. An empty navigation is insufficient evidence. |
| A concession or a resolution can use the same reply. | `ReviewDisputes.SettleAsync` checks holds and chain availability, then asks in eights. Its local `Concede` requires a model answer. `ReviewThreadSync.FollowState` already runs before settlement and sets open non-blockers to `Accepted` with a state event. `ReviewFindingSync` replies once per pending event and resolves a `Dismiss`. | Distinguish a bot concession from observing a resolution. Never enqueue another reply for the latter. |
| A separate counter fix is needed. | `ReviewService.OpenStatuses` and `server/Infrastructure/Data/ReviewServiceStore.OpenFindingCountsAsync` count open, will-fix and disputed rows. `ReviewRoundsPolicy.IsBlocking` checks status before bypass. `Dismissed` is absent from accepted KPIs, `FixCheckStatuses` and open carry-forward. | Change the disposition at its source. Leave the independent conceded-disputes human gate in `ReviewWalkStore.ConcededDisputesAsync` intact. |

## Decisions

**D-1. Use one view of the reviewed PR per sync.** Add a small internal
`ReviewDisputeScope.cs` owned by the application layer. Build it lazily from the resolved
`CodeHostBinding` and `run.Subject.BaseSha` / `HeadSha`. The result per finding is
`inside`, `outside` or `unknown`. The thread follower and adjudicator would otherwise
have to implement the same location rule and issue independent host reads. Keep the
view local to this sync, including failed reads. No new service registration or adapter.

1. Use `FilePath` (ordinal repository path) and the inclusive head-side range
   `LineStart..(LineEnd ?? LineStart)`. Ignore `HostAnchorJson` and the host thread's
   path and line. Never use a previous head as `SinceSha`. Pass `PinnedRange = true`
   on a copy of the target to `GetDiffAsync` with `new CodeHostRange(baseSha, headSha)`.
   Otherwise `server/Infrastructure/Review/GitHubCodeHost.cs` reads the live PR, which
   may have moved since intake.
2. Reuse `ReviewProxyAnchor.RightSideLines` over that unified diff once. Any overlap
   with a right-side hunk, including context, is inside, consistent with
   `ReviewDiffAnchors`. Matching the anchor text elsewhere or checking only added
   lines can misclassify a location. Index by path and line, without expanding a
   caller-supplied range.
3. For misses only, obtain the host's file inventory with
   `CompareAsync(target, baseSha, headSha, ct)` once. The diff supplies line positions,
   the comparison supplies `CodeHostComparison.FilesComplete`, false at GitHub's
   300-file cap. With complete evidence, an absent path is outside. A present path with a complete text patch and
   a valid range wholly beyond its hunks is also outside. Treat previous rename paths
   and deletions conservatively. A path covered only by those entries is unknown.
4. Missing pins or path, failed reads, incomplete comparisons, inconsistent evidence,
   or an unreadable, partial or missing patch for a listed file give **unknown**.
   For a listed file require valid line coordinates and complete hunks consistent with
   the file's change counts before concluding outside. An absent path in a complete
   inventory needs no line. Keep caller cancellation. Do not retry, fetch a mirror,
   compare per finding or infer scope from verifier worth. Unknown keeps ordinary
   adjudication or host-resolution behavior.

In `ReviewService.SyncThreadsAsync`, prepare evidence before synchronous `Apply` only
for resolved threads mapped to Antiphon's open non-blockers. Reuse the same first-comment
mapping as `ReviewThreadSync.ByComment`. After conversation import supply the same
view to settlement for pending claims and actual model candidates. No extra reads
for idle polls, unrelated replies, external threads or already settled rows. Keep
the pure entry points usable with absent evidence meaning unknown. Preserve the
existing skip paths for dry runs, in-flight walks and finished-run adjudication.

**D-2. Recognize the assertion before intent inference.** Give `ReviewReplyIntents`
one narrow, anchored, case-insensitive matcher for a short standalone assertion,
including “not from this PR”, “Not due to this PR.” and “not introduced by this
pull request”. Allow whitespace, end punctuation and a bound `F6:` prefix. Use the
author's answer, removing existing thread or PR import suffixes and quoted lines
as in `FixClaimWithSha` and `ReviewConversationReplies.AnswerOf`. Quoted-only text,
commands, questions, “not fixed”, “not in this PR yet” and mixed or negated
claims do not qualify. A substring search could dismiss a deferral.

Use `FastPath` before either classifier batch. Record a `Dispute` through
`ReviewReplyEffects`. Use a specific regex classifier source (`regex-scope`), with
neutral `ReviewReplyIntent.Other` and `ReviewReplyClassification.Action` returning
`Dispute` for that source. This keeps it out of the by-design author-acceptance
policy and avoids inventing a new public intent or claiming the defect is false.
Keep current reply eligibility, author checks, command exclusion and conversation
binding. No change to mapping ambiguous statements to findings. Only a reply
already bound to a finding qualifies for this shortcut.

**D-3. Settle the latest pending dispute before forming the model batch.** Keep
`Enabled`, `IsPending` and existing gate reconciliation. Recognize the fast reading
or apply the same matcher to the latest stored dispute text for older events or
direct responses. Ignore older claims, model confidence and low worth alone.
For an outside non-blocker with that claim, call the shared concession path before
`MaxHolds`, missing-chain escalation or adding to `ask`. This includes a security
Major. The bypass restriction governs a **model's** concession. A blocker still
requires a person under [design 11.6](../../features/012-review-engine/design.md).
Escalate a proven scope dispute on a blocker without calling the model or clearing it.
Keep the original guards for every model-mediated concession.

Add `out_of_scope` to the concede vocabulary, `CategoryOf` and `CategoryText`.
Keep the three verdicts and question names. Explain that the flagged code is
outside this PR's change and the defect may still exist. For the remaining batch
include the actual location, membership, invariant-format worth and worth reason
per key (use `Clip` at 300 characters), with explicit unknowns. Factor the publish read used by
`ListFindingsAsync` around `workflows.LoadPinnedAsync`, the workflow's Publish node
IDs, `work.PublishExecutionsAsync` and `ReviewWalk.Output<PublishOutput>`. Preserve
newest-first first-match semantics and the list's proxy and missing-diff projections.
Read once only if a batch remains, with row worth as fallback. Older outputs may
lack both facts. Skip unusable optional evidence without hiding cancellation or
store failures. Never load the whole findings DTO graph for a prompt.

Keep indexes dense after removing deterministic cases. Permit an adjudicator's
`out_of_scope` concession for less explicit objections only with outside evidence
and the usual confidence, blocker and bypass checks. Escalate an unsupported scope
answer instead of silently recoding it as by design. In-diff and unknown cases
still reach the adjudicator under normal policy.

**D-4. Record the reason on the dismissal.** Let `Concede` take a nullable
decision answer and distinguish rule provenance from the adjudicator. Use
`SettlementTime` for the new settlement. Write one bot `Dismiss` with
`ReasonCategory = OutOfScope`, `Scope = Instance`, status `Dismissed`, the existing
`Marker(Conceded)`, an explanation naming the real location, and the usual
`ReviewDisputeOutcome`. The event and parent are pending only with a root comment.
Reuse `ReviewFindingSync.ReplyOnceAsync` and `Resolves`. A second sender or a
separate explanatory reply would duplicate the message.

Keep one `dispute-conceded` signal linked to the dispute event. Map this category
explicitly to `Other` so the current catch-all cannot teach the learn loop that
the defect is by design. For a deterministic outcome identify the PR diff as the
classifier (`pr-diff`) and leave confidence, provider, model and chain null. Preserve real model
provenance for model decisions. No synthetic probability or accepted-risk signal.

**D-5. Handle resolution where the state changes.** In `ReviewThreadSync.FollowState`
keep the blocker guard first. When an open, will-fix or disputed own finding is
outside and resolved, set `Dismissed` and extend the existing `StateEvent` to write
one `Dismiss / OutOfScope / Instance`. Keep the resolver or bot fallback, timestamp,
observed thread id, resolved state marker, event navigation and resolved count.
This applies even without a reply, after a previous hold, or with adjudication off.
For a reply and resolution in one observation the host resolution wins. Record the
reply, then the non-pending state event, with no bot follow-up or fabricated
adjudication. `Reconcile` sees a dismissal and the actual settler. Replays cannot
add another dismissal. Preserve external imports, verified/manual dispositions,
existing reopen behavior for accepted findings and all other resolution paths.
Do not rewrite historical accepted rows or change explicit accept commands.

## Slices

1. **S1-red** adds only `tests/Antiphon.Server.Review.Tests/Review/ReviewOutOfScopeDisputeTests.cs`
   in `Antiphon.Tests.Review`, category Unit. Drive the existing
   `ReviewService.SyncThreadsAsync` surface with `ScriptedCodeHost`,
   `ScriptedDecisions`, `InMemoryReviewStore` and the `ReviewTestPort.For<IReviewServiceStore>`
   pattern in `ReviewRefreshWorkersTests.cs`. Model tracked event attachment as the
   production store does. Supply explicit `PrComparisons`, pinned `Heads` and publish
   output. The scripted host's default empty comparison is unsuitable as proof.
   Script the old classifier to return false positive and the old adjudicator to
   hold for `defect_present` so calls are observable. Use existing types and strings,
   including `ReviewReasonCategory.OutOfScope`, so red compiles. Commit and push, then CP-1.
2. **S2-green** implements D-1 through D-5 in `ReviewDisputeScope.cs` (new),
   `ReviewService.cs`, `ReviewReplyIntents.cs`, `ReviewDisputes.cs` and
   `ReviewThreadSync.cs`. Document the exception and the normal resolution rule in
   [getting-started §7.7](../../features/012-review-engine/getting-started.md)
   and align the dispute row in [design §6](../../features/012-review-engine/design.md).
   Commit and push, then CP-2 against exactly the red roster.

### Direct test roster

Plan eight single-result methods. TestDesign will specify the fixtures and assertions.
Each row has a behavior missing on the base. Combine controls with the corresponding
positive case, keeping fixture and discovery failures distinct from expected red.

| ID | Case and decisive observation |
|---|---|
| V-1 | “not from this PR” on a security Major with an absent real path and an in-diff proxy. Zero model requests, one pending dismissal that `ReviewFindingSync.Resolves` recognizes and one neutral concession signal. Replay leaves one. Check the open Major count falls from one to zero using `ReviewRoundsPolicy.OpenStatuses`, and check `IsBlocking` before and after, including next round. |
| V-2 | “Not due to this PR.” on an unchanged line outside the hunks of a changed file. Concede even when the incremental range or a later live head contains the line. |
| V-3 | Identical reply inside the PR, including context overlap. Only the adjudicator runs. Capture the finding's correct location, worth 0.08 and matching publish reason in its request. A confident hold reopens it. |
| V-4 | Explicitly bound conversation answer `F6: not from this PR` and another ordinary dispute in one sync. Exclude F6 from both model batches. The other key uses index one with its own facts and can receive a guarded model scope concession. |
| V-5 | Resolve a proxied outside finding without a new reply, including a previously held finding and a listed dispute. Verify dismissal reason, resolver, reconciled gate, no pending reply, no accepted status and idempotent replay. |
| V-6 | A stored latest scope dispute with an import marker, exhausted holds and no chain still concedes. An older scope phrase followed by a different dispute does not. Preserve disabled policy. |
| R-1 | Incomplete comparison, missing changed-file patch, failed host read and missing pins must appear as unknown in adjudicator state. An unsupported model scope answer cannot dismiss. A normal in-diff resolution still accepts. |
| R-2 | Simultaneous outside reply and resolution produce one state dismissal. Preserve blockers and external threads. Quoted or uncertain wording alone cannot trigger the rule. |

### Existing tests affected

[CARD-1782 impacted classes](../../../tests/impacted-classes.json) has no matching
special row. No migration, public DTO or route, operation label, remote script or
statement budget changes. The [derived index](../../../tests/derived-impact-index.json)
and direct callers identify adjacent contracts in `ReviewDisputesTests`,
`ReviewDisputedGateSettlementTests`, `ReviewThreadRulesTests`, `ReviewReplyDeferralTests`,
`ReviewConversationRepliesTests`, `ReviewReplyIntentsTests`, `ReviewFindingSyncUnitTests`,
`ReviewPollingApiTests` and `ReviewEndToEndApiTests`. Preserve their ordinary holds,
acceptance text, gate attribution, classifications and reply delivery.
`ReviewConversationReplySyncTests` asserts exact host paths for by-design
author-policy and zero-hold escalations. Avoid scope reads for these non-claims
when no adjudication will run. No existing class needs an edit or a Code checkpoint.

### Sequencing

CARD-2652 owns `Execution/ReviewWalk.cs` delta scope and host comparison completeness.
CARD-2651 owns `Execution/ReviewReviewSteps.cs` verification, placement and proxy
eligibility. Both share whole-diff semantics with this card. Keep the host contract,
`PublishOutput`, common diff parsers, round policy and `ReviewEndToEndFakes.cs`
read-only here. Align on any landed location helper before adding one. Sequence
overlapping Review edits, especially the shared guide and fixtures. Suggested order
is 2652, 2651, 2650, then 2649. CARD-2649 owns the two-round regression and golden
case. Seed a legacy posted finding for its dispute assertion because the placement
fix can prevent a new thread from existing.

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards).
The server Review Unit batch is the single exact class below. Its project references
Server.Review, Tests.Support.Core, TreeSitter and Messaging.Teams. Server.Review
links the application sources over Core and Persistence. Server, API, persistence
integration and other downstream consumers remain with rc. No full walk or live
provider is needed for these transitions.

- [CARD-2604 measurements](2026-12-17-card-2604-plan.md#performance-budget),
  Dec 16–18, Debian 12, 24 cores, analyzers off. Across 114 builds at load
  4.97–64.74, median 161.4 s, nearest-rank p95 273.5 s
  (`0e822d1cc7693ca3da8391df2605c0646da6c760`, load 36.39). Seventeen small
  green rows gave driver p95 25.7 s and paired p95 312.5 s
  (`6f8bccf92e95e57b421070b1557f7b0efcbf80d8`, load 39.52). These are project
  proxies. Exact-class and Windows costs are provisional under CARD-2650/CARD-1404.
  Compare red and green receipts and the next three matching rc samples per OS.
- Each row is one build, batch and run. Expect up to 5.5 min build and 30 s driver,
  roughly 6 min per run and 12 min for both before queueing. Allow 8 s assembly
  startup/discovery once, 0.1 s preparation, 1 s body and 0.1 s cleanup per test,
  with the rest driver overhead. Independent in-memory fixtures share no mutable
  state. Fixed UTC inputs, no sleeps or product deadlines. Setup, product and
  teardown each launch zero children on either OS, including launchers. No limiter,
  Docker/readiness, web host, migrations, snapshot/clone, real DB, HTTP or CLI.
- Reserve 11 min execution per row (22 min Code floor). Shared build/row timeout
  10 min, driver target 52 s and total execution timeout 11 min round up about
  twice the corresponding p95s. No individual test timeouts. Build/test slot
  wait p95s 225/120 s give separate admission allowances of 8/4 min within a
  23 min hard wall per run. No cross-commit reuse.
- Retain ignored `.antiphon/checkpoints/<run-id>/` report, fresh TRX, logs and
  `ANTIPHON_TEST_TIMING_ROOT` phase JSONL by SHA, platform, load, case and group.
  Separate slot waits, build, discovery, setup, body, teardown, wall and remainder.
  Record missing spans as unknown. Record any external calls by kind and duration.
  Production reads use existing cancellable host and store boundaries, no new
  retry or timeout policy. Any selection, row, batch or run expected or seen
  above 30 minutes goes to Debug with timing and run identity.

### Checkpoints

Portable **Any** lane, unpinned. `GET /api/runner-defaults` and
`GET /api/session-runners` confirmed a resolved default and eligible Linux and
Windows capacity. The exact new class name has no existing match or prefix
collision. Require all eight names in the fresh TRX. No other Code test class.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.Review.Tests -> bin-c2650-red/` | scope-red | `/*/Antiphon.Tests.Review/ReviewOutOfScopeDisputeTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2 | 8 executed, 8 expected assertion failures, 0 skipped | 8 | 11 |
| CP-2 | S2-green | `tests/Antiphon.Server.Review.Tests -> bin-c2650-green/` | scope-green | `/*/Antiphon.Tests.Review/ReviewOutOfScopeDisputeTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2 | 8 passed, 0 failed, 0 skipped | 8 | 11 |

Run once per committed slice in the assigned worktree. Use `S1-red` for the first
commit and change `after` to `S2-green` for the fix. Override the importer's
33-minute row default as shown. Wait through exit 75. Exit 4 is unrun.
Keep unedited CHECKPOINT lines, provenance and failure details for each SHA.

```sh
after=S1-red
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-21-card-2650-out-of-scope-disputes-plan.md \
  --after "$after" --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 10m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2650 one row at twice 312.5s paired p95" \
  --hard-wall-timeout 23m
```

## Known issues

The rule evaluates the recorded location against the subject's reviewed snapshot.
A concurrent push is reflected at the next intake. No live-head recheck or anchor
relocation is planned. A legitimate indirect finding such as stale documentation
can be outside. Location alone never concedes an unresolved thread. Incomplete
host evidence can still leave a real scope objection to the adjudicator. Previously
accepted findings lack reliable evidence of the resolver's intent and stay unchanged.
