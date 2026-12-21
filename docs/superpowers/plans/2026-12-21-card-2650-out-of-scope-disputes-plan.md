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

## Verification design

### Inspection

Inspected at `c440330ce488e50dcd6494648f49ddb7f0e2a08d`. The S1 class does
not exist yet. Add eight parameterless Unit tests in that file only. Each
method yields one result even where it runs several small cases. Exercise
`ReviewService.SyncThreadsAsync` end to end within the application layer.
Keep the two checkpoint rows below unchanged.

| Bodies read | Boundary exercised |
|---|---|
| `RefreshFixture` in `ReviewRefreshWorkersTests.cs`, `ReviewTestPort`, linked `InMemoryReviewStore`, `ReviewEndToEndFakes` and `ReviewConversationReplySyncTests.CreateService` | V-1 through R-2 use real routing, policy, tracking callbacks and both import paths. No web host. |
| `GitHubCodeHost.GetDiffAsync` and `CompareAsync`, `ReviewDiffAnchors.Sections`, `ReviewProxyAnchor.RightSideLines`, `ReviewRoundsPolicy.IsBlocking` | V-1–V-3, R-1 distinguish the subject range, a proxy and right-side context. The adapter's file cap is an input here. |
| `ReviewReplyIntentsTests`, `ReviewReplyDeferralTests`, `ReviewConversationRepliesTests`, `PendingReplies`, `FastPath`, `ClassifyAsync`, `Take`, `BindItems`, `ApplyAsync` and `ReviewReplyEffects` | V-1, V-3, V-4, R-2 observe which answers reach each model and which actions they cause. |
| `ReviewDisputesTests`, `DecisionChain`, `SettleDisputesAsync`, `SettleAsync`, `ListFindingsAsync`, `LoadPinnedAsync`, `ReviewWalk.Output` and `ReviewServiceStore.PublishExecutionsAsync` | V-1–V-4, V-6, R-1 cover ordering, facts, eligibility, escalation and provenance. DTO projection stays with rc. |
| `ReviewThreadRulesTests`, `ReviewDisputedGateSettlementTests`, `ReviewThreadSync.Apply` / `FollowState`, `Settler`, `Reconcile` and `ReviewOutboxCapture` | V-5, R-1, R-2 separate the resolver's state event from an imported comment and a bot settlement. |
| `ReviewFindingSyncUnitTests`, `Phase9ReviewFindingSyncStoreTests`, `ReviewPollingApiTests` thread sync and interrupted reply cases, `ReviewFindingSyncStore`, `ReviewFindingSync`, `ReviewPublications.AlreadyRepliedAsync` | V-1, V-2 follow the event to the recipient. V-4, V-5, R-2 check suppression. |

**Common fixture.** Use private state per case, fixed UTC T, a GitHub PR in
`acme/widgets`, author dana, posting login `ReviewWalk.BotLogin`, an
`AwaitingFixes` run in round 2 and a pinned iteration. Seed posted open Majors
before the comments. Give each a distinct creation time, key, ID, root c6,
thread T6 and reply r6 (vary the suffix). The opener is the bot. Use a real
router with host defaults, a `ReviewViewer` and the service registrations
needed from `RefreshFixture`. Disable reaction reads. Keep `run.Nodes` empty.

- Return the same tracked findings with events and the open gate by run ID
  from `ReviewTestPort.For<IReviewServiceStore>`. Supply the overlay getter.
  Capture every add, including gates and signals. Attach each event by finding
  ID if the same object is absent. Thread imports rely on relationship fixup,
  while settlements already attach themselves. Never deduplicate writes by
  content. On replay retain IDs and text, clear transient event fields
  `ImportedCommentId` and `ObservedResolvedThreadId` as a reload would.
- Use distinct 40-hex B (base), H (reviewed head), S (previous head) and L
  (live head). Supply `Heads[H]` and explicit `PrComparisons[(repo,B,H)]`
  with merge base B, matching file stats and explicit completeness. Record
  `TargetDiffFailure` and `PrComparisonFailure` arguments even on success.
  Require one pinned B...H diff with no SinceSha, one B...H compare for misses
  and none for hits alone. A second poll with no work adds neither read.
  Use real file headers and a modified hunk `@@ -10,2 +10,2 @@` containing
  one context line, one removal and one addition (stats 1/1).
- Enable both decisions on one serving `decisions-default` entry as in
  `ReviewDisputesTests.ChainOf`, with `ScriptedDecisions`. Answer each
  requested index by name, using Choice for picks, false positive for
  intent, standing probability 0, and hold at 0.85 for `defect_present`
  unless specified. Keep threshold 0.80, one hold and security bypass.
  No instruction rewrite is configured. Count **all** requests from before
  import. Inspect questions and per-key sections, normalizing line endings.
  Leave no mapping, intent or verdict call unaccounted for.
- For a surviving batch seed a pinned revision with a distinct Publish node
  ID via `GraphJsonOptions` and `InMemoryReviewStore.Revisions`. Serve only
  matching successful non-item executions, newest iteration/sequence first,
  serializing the whole `PublishOutput` with `ReviewWalk.ToJson`. Put
  assessments in `VerificationByFinding` keyed by F-number.
  Record the requested run and node IDs. Require one publish lookup for
  such a sync and zero for purely deterministic or resolved cases. Keep
  assertion failures in the test, outside failure-handling callbacks.

### Delivery inventory

The changed producer is the concession in `ReviewDisputes`. A rooted dismissal
joins the existing queue of pending finding events at the caller's save.
There is no separate enqueue or session input. `SyncThreadsAsync` itself
does not save. Model the save explicitly. The executor's next finding pass
selects committed pending events on pinned runs. Follow the **actual produced
event** through `ReviewFindingSync.SyncAsync` and `ReplyOnceAsync` to c6 and T6.
Use the unit fixture's store and transaction pattern locally. Select only
saved Pending rows, retain attempt counts by repository and
`thread-reply:{eventId:N}` outside the transaction and commit the claim only
on successful send or reconciliation. Do not seed a replacement event.

- V-2 drains immediately. V-1 defers the worker through a second producer
  poll, then simulates a lost response. Before the first save a drain
  must see zero work. After saving, the replay must leave the same event
  pending. In `AfterReplyAccepted` expose the
  retained body in `Host.Threads` under c6 with the verified bot login,
  preserving the original comments, then throw `IOException` once. Catch
  only that interruption. Require Pending, one attempt, no committed claim
  and no resolution. Clear the hook. A fresh worker sees attempt two and
  reconciles the host marker. A further drain handles zero.
- In each case require exactly one entry in the recipient's `pr.Replies`
  for c6 containing the reason, real location, concession marker and
  `<!-- antiphon-thread-reply:{eventId:N} -->`, one T6 in `pr.Resolved`,
  and the same event and finding Synced. An attempt, receipt row or bus
  notification alone gives no credit. V-4's rootless item and V-5/R-2's
  state events must never enter this queue.
- The Unit store substitutes for PostgreSQL and the scripted recipient for
  GitHub. Delaying the pass represents a busy executor. There is no separate
  enqueue failure window. Database visibility and rollback remain with the
  persistence and polling tests above. No process restart or live host is
  exercised. Existing status, thread and signal outbox routing is unchanged.

### Proves it works now

Run these six methods and the two regression methods below in both CPs.
The last column gives the first expected CP-1 difference. Name and count
the failing observation before indexing a collection that might be empty.

| ID | Unit method | CP-2 observation | CP-1 difference |
|---|---|---|---|
| V-1 | `ReviewOutOfScopeDisputeTests.C2650_ProxyClaim` | Author claim on a proxied security Major costs zero calls and yields one resolving dismissal across replay. | One intent request instead of zero, followed by a hold. |
| V-2 | `ReviewOutOfScopeDisputeTests.C2650_PinnedLine` | The unchanged line of a changed file is outside B...H and the thread receives the explanation. | Open after hold instead of Dismissed. |
| V-3 | `ReviewOutOfScopeDisputeTests.C2650_ContextHold` | An overlapping range goes to adjudication alone with the matching assessment. | Two calls instead of one. |
| V-4 | `ReviewOutOfScopeDisputeTests.C2650_BoundBatch` | Only F9 reaches either model. F6 and F9 have distinct concession sources. | The intent batch also contains F6. |
| V-5 | `ReviewOutOfScopeDisputeTests.C2650_Resolver` | Independent resolution dismisses each eligible row and credits the actual settler once. | Accepted instead of Dismissed. |
| V-6 | `ReviewOutOfScopeDisputeTests.C2650_LatestClaim` | A stored pending assertion wins before the hold limit and chain checks. | F6 stays Disputed and escalates. |

**V-1.** Seed F6 at `Processor/Controllers/ControlController.cs:134`,
`Flags=["security"]`, `BypassesRoundBar=true`, worth 0.08, with no advice
flag. Only `tests/Proxy.cs` changed. Its line 11 is both the thread location
and the stored `ReviewProxyAnchor.Write` host. Set author risk mode to accept.
Import “not from this PR” from dana at T+1s during the read begun at T.
Require one reply, Dispute / Other / regex-scope, then Dismissed and **zero**
requests. Count Majors via `OpenStatuses` (1 → 0) and exercise `IsBlocking`
(true → false at round 2, still false at 3).

Require one bot Dismiss / OutOfScope / Instance at T+1s, explaining that the
real location is outside the change without claiming the defect is false.
Require `Marker(Conceded)`, `Resolves(evt,false)`, event and parent Pending,
no gate. Distinguish the one reply-intent signal from the one
`dispute-conceded` signal. Both link to the dispute ID, run, finding and r6.
The concession is Other / pr-diff with confidence, chain, provider and model
all null. Repeat the listing at T+2s. Require zero new replies and unchanged
event and signal IDs, reads and calls, then perform the delayed delivery.

**V-2 and V-3.** Use the same “Not due to this PR.” and a real path
`src/A.cs` with the common hunk. For V-2 use line 134 and repeat the anchor
text at line 11. Seed S as the prior iteration and set the live PR's
HeadSha to L. Put 134 inside both the live Files/Diff and `Ranges[(S,H)]`
but outside `Heads[H]`. Require Dismissed before checking the captured pin,
no calls and immediate delivery. For V-3 use lines 9..10. Only the
inclusive end hits context. Require one request
with exactly the first verdict, category and hold questions, inside membership,
the original path and start, and invariant 0.08 with F6's own worth reason.
Set row worth to 0.61, older F6 to 0.91 and a different key to 0.72 with
distinct reasons. Use a 300-character reason prefix and an excluded tail.
Exclude stale and foreign reasons. A confident hold leaves Open, one Held
reply naming the defect, no dismissal, concession signal or gate.

**V-4.** Use two MEMBER comments after creation, “F6: not from this PR”
and “F9: This was already present upstream.” Give F6 the earlier creation
time and no root or thread. Both real paths are absent. For comment 61
require `pr-comment:61:F6` and `(pr comment 61 F6)`, neutral dispute, instance
dismissal and pr-diff signal with no pending event or parent. Only F9 appears
in one classifier triple and one adjudicator triple, each numbered 1.
Inspect F9's location, outside membership and own worth/reason (0.72,
“F9-only”), with no F6 text. Require the existing three verdicts and
`out_of_scope` among categories.
Script concede / out_of_scope at 0.95. Require OutOfScope / Instance, explicit
scope wording and an Other concession linked to F9's dispute with classifier
adjudicator and the scripted confidence, chain, provider and resolved model.

In a second batch use three ordinary stored outside objections with distinct
creation times. Give the first ordinary Major 0.79, the second a Blocker at
0.95, the third a security Major at 0.95. Return the same model concession
for each. All three stay Disputed on the gate with their respective reasons,
without concession signals. No standalone claim can preempt those decisions.

**V-5.** Disable adjudication. Resolve three proxied outside roots with no new
comments. Seed a held and reopened Major, a WillFix and a Disputed F6 already
escalated on a one-key gate, with older events non-pending. Include one
absent path without line numbers. Resolve F6 as lee, leave one resolver
unspecified. Require three resolved, zero imported replies, one diff and
comparison total. Each becomes Dismissed with one new non-pending Dismiss /
OutOfScope / Instance at T. Require the observed ID on event and parent,
resolved state marker, event navigation, resolver or bot fallback, and no
acceptance text, settlement marker, model, concession signal or pending send.
Read the gate detail for F6. Require dismissed / lee / T, Done and exactly
one superseded reason. Replay resolved threads with the same IDs. Require
zero new resolutions and unchanged event IDs, gate detail and read counts.

**V-6.** Supply stored Disputes on the same absent path at different
lines, with no new comments or decision chain.
F6 has a prior Held marker and a newer “not introduced by this pull request!”
with a thread import suffix and no fast classification. F7 has the scope
phrase only in an older event, followed by an ordinary dispute. F8 has a
scope dispute followed by Escalated and remains Disputed. F9 has a fresh
scope assertion with a PR review suffix and no holds. Use distinct times,
a complete inventory excluding these paths and a gate already listing F8.
Require only F6 and F9 dismissed, F7 escalated for no chain, F8 untouched,
only F7 and F8 awaiting a person. No publish read. In a fresh disabled case
keep F6 pending as a dispute with zero scope reads and no new event.

### Guards the regression

| ID | Unit method | Decisive observation and CP-1 difference |
|---|---|---|
| R-1 | `ReviewOutOfScopeDisputeTests.C2650_UncertainScope` | A real adjudicator request identifies unknown membership for the key. The old state omits membership. An unsupported scope answer must escalate. |
| R-2 | `ReviewOutOfScopeDisputeTests.C2650_ConcurrentResolution` | Same-pass reply and resolution yield a resolver dismissal. The old status is Accepted. Blockers, external threads and uncertain wording stay protected. |

**R-1.** Start each case with one ordinary Major and a pending stored
scope dispute. Give it known worth and reason in the first case so “unknown”
elsewhere cannot satisfy the membership assertion. Use a fresh case per
evidence failure, changing one input at a time.

- Start with one unrelated file and `FilesComplete=false`. For listed
  misses use line 134 outside the common hunk. Omit the section, truncate
  the hunk, report two additions for one, or reverse the finding's range.
  Also test a deletion, a rename's old path, blank FilePath, missing base
  or head pin and Unavailable separately from each scope read. Require no
  scope reads without pins and no retries. Pair the failed comparison with
  a resolved miss in the same sync to expose a repeated read.
- Require one adjudication for the key and explicit unknown membership
  before checking the decision. Return concede / out_of_scope at 0.95. Require
  Disputed, Escalated, its key waiting on the gate, no dismissal or concession
  signal. Repeat with an inside line and require inside plus the same refusal.
  A resolved unknown or inside counterpart instead follows normal Accepted /
  Reply behavior. Reopen the accepted thread and require Open.
- Use the missing-patch case for an older publish without assessments and
  row worth 0.08. Expect 0.08 and an unknown reason. With neither value and
  malformed optional output expect both unknowns. In separate fault controls
  cancel the caller from the diff hook or throw from the publish store.
  Require cancellation or the same store failure to escape before any
  adjudicator request or settlement.

**R-2.** Observe dana's standalone claim on F6 and a resolution by lee in
one listing. Require Dismissed, one imported neutral Dispute followed by
one state dismissal by lee, one resolved count for F6 and no bot settlement,
pending send or concession signal. Also include an open resolved Blocker
(one note, still Open), an unresolved Blocker with a fresh scope claim
(Disputed, escalated to a person), and an already imported external thread
(resolved normally to Accepted). All real paths are outside. Require zero
model requests and one diff/compare pair shared across Apply and settlement.
Repeat the observation. No duplicate note, gate entry, import or dismissal.

On fresh unresolved outside roots try “> not from this PR”, “not from this
PR?”, “not fixed”, “not in this PR yet”, “not from this PR, but I will fix
it” and “I never said not from this PR”. None may take regex-scope. Let the
ordinary classifier return false positive and the adjudicator hold. Require
all six in the respective batches and no dismissal even with low worth.
A separate PR listing containing only a command, a quote-only statement,
an unbound assertion and a stranger's keyed assertion must produce no
events, decisions or scope reads. Use distinct host IDs and the real live
author so the trust check can reject the stranger.

### Guard inventory

Each row names one safety boundary and its detecting control. No known
safety guard is left untested. Read counts, prompt clipping, format and
unchanged paths are ordinary compatibility and cost checks.

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-2 intercepts a bound assertion before either intent batch. | PC-1 |
| G-2 | D-2 records a neutral dispute outside author risk acceptance. | PC-2 |
| G-3 | D-2 requires the author's standalone assertion. | PC-3 |
| G-4 | D-1 evaluates the original location, ignoring the proxy. | PC-4 |
| G-5 | D-1 uses the pinned whole PR even after a push. | PC-5 |
| G-6 | D-1 protects every overlapping right-side line including context. | PC-6 |
| G-7 | D-1 needs a complete inventory to prove absence. | PC-7 |
| G-8 | D-1 needs a complete and consistent patch for a listed miss. | PC-8 |
| G-9 | D-1 preserves uncertainty for previous or deleted paths. | PC-9 |
| G-10 | D-1 fails conservatively without pins or on read failure. | PC-10 |
| G-11 | D-3 respects disabled settlement. | PC-11 |
| G-12 | D-3 processes only pending disputes, once. | PC-12 |
| G-13 | D-3 uses only the latest dispute to establish a claim. | PC-13 |
| G-14 | D-3 decides proven non-blocker claims before holds, chain and bypass. | PC-14 |
| G-15 | D-3 sends a proven blocker claim to a person. | PC-15 |
| G-16 | D-3 uses the newest assessment for that key. | PC-16 |
| G-17 | D-3 reindexes model decisions after deterministic removals. | PC-17 |
| G-18 | D-3 allows a model scope concession only with outside evidence. | PC-18 |
| G-19 | D-3 retains the model confidence threshold. | PC-19 |
| G-20 | D-3 forbids a model clearing a blocker. | PC-20 |
| G-21 | D-3 forbids a model conceding a bypass category alone. | PC-21 |
| G-22 | D-4 records the scope reason only on this instance. | PC-22 |
| G-23 | D-4 credits the dispute once with neutral, truthful provenance. | PC-23 |
| G-24 | D-4 queues the resolving bot event only with a root. | PC-24 |
| G-25 | D-4 delivery reconciles an interrupted send by event ID. | PC-25 |
| G-26 | D-5 gives an outside resolution to the resolver, including on the gate. | PC-26 |
| G-27 | D-5 keeps a simultaneous host dismissal out of bot delivery. | PC-27 |
| G-28 | D-5 keeps a resolved blocker open. | PC-28 |
| G-29 | D-5 changes only eligible open findings, once per resolution. | PC-29 |
| G-30 | D-5 requires proof of outside membership for a host dismissal. | PC-30 |

### Positive controls

**30 guards, 30 mapped, 0 missing, 0 duplicate PC maps.** Each recipe has
one variant. All are `higher-tier-required` (`binding-missing`),
**binding required after Code**. Use the labels below in the indicated methods. For
each case test the named difference before dependent counts or details.
For V-1 check intent count, reading and disposition before total calls.
For V-3 and R-1 check request counts before extracting state or checking
resolved peers. For V-4 check verdict indexes before other question fields,
and status per key before aggregate gate counts. In V-5
read the gate actor before the event actor. In R-2 check each protected row
before totals and the mixed reply's source before batch sizes.

| PC | Variant, compiling defect and reachability | Detecting filter | Named red assertion, correct → mutant |
|---|---|---|---|
| PC-1 | Late classifier · In ClassifyAsync send regex-scope through the ordinary ask branch. The chain serves intent even if stored text later concedes. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ProxyClaim` | `intent-calls` 0 → 1 intent request. |
| PC-2 | Plain Other · Remove the scope exception from ReviewReplyClassification.Action. No fallback runs on a classified reply. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ProxyClaim` | `reading` Dispute / Other → Reply / Other. |
| PC-3 | Substring · In the scope matcher also accept text containing “not from this PR”. The mixed statement has no question mark and reaches the matcher. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ConcurrentResolution` | `mixed-reading` regex-scope false → true for the mixed statement. |
| PC-4 | Proxy · In ReviewDisputeScope take path and line from the stored host when present. Its line 11 is an addition and a hold is scripted. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ProxyClaim` | `proxy-verdict` Dismissed → Open. |
| PC-5 | Live · Send an unpinned diff target for the whole range. L contains line 134 so the unchanged claim reaches the hold. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_PinnedLine` | `pinned-verdict` Dismissed → Open. |
| PC-6 | Start only · Use LineStart for both ends. Line 9 misses a complete listed patch, line 10 is its first context line. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ContextHold` | `context-batch` 1 decision request → 0. |
| PC-7 | Cut list · Treat FilesComplete as true for a nonempty file list. The missing path has valid coordinates and one unrelated file is listed. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `cut-batch` 1 adjudication → 0. |
| PC-8 | Partial · Accept a structurally valid hunk without checking its addition count. Only the inventory reports two additions. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `stats-batch` 1 adjudication → 0 for the mismatched stats. |
| PC-9 | Old name · Ignore PreviousPath when deciding absence. The complete list has the new name only, with its complete new-path patch. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `rename-batch` 1 adjudication → 0 for the old path. |
| PC-10 | Failed read · Return outside on compare Unavailable. Both the resolved and disputed miss have valid pins and a readable diff. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `failed-batch` 1 adjudication → 0. |
| PC-11 | Enabled · Force Disputes.Enabled true when SyncThreadsAsync resolves the repo policy. The disabled case has a fresh pending claim. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_LatestClaim` | `disabled-status` Disputed → Dismissed. |
| PC-12 | Reprocess · Make IsPending depend on Disputed status alone. F8's escalation is newer than its assertion and F6 shares the proven absent path. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_LatestClaim` | `settled-status` F8 Disputed → Dismissed. |
| PC-13 | History · Accept any matching Dispute text in the deterministic branch. F7's earlier text qualifies and its latest does not. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_LatestClaim` | `latest-status` F7 Disputed → Dismissed. |
| PC-14 | Hold first · Require remaining holds for deterministic settlement. F6 has already spent its only hold. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_LatestClaim` | `held-status` F6 Dismissed → Disputed. |
| PC-15 | Rule clears blocker · Route the explicit blocker claim through the non-blocker concession branch. Its thread is unresolved and the proof is complete. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ConcurrentResolution` | `claim-blocker` Disputed → Dismissed. |
| PC-16 | Old worth · Overwrite the first assessment with each older one in the publish lookup. Both executions contain F6. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ContextHold` | `newest-worth` 0.08 → 0.91. |
| PC-17 | Sparse questions · Build adjudication questions from all pending findings captured before filtering. F6 precedes F9, both fit one call. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `dense-verdicts` verdict indexes [1] → [1,2]. |
| PC-18 | Unsupported answer · Allow unknown as well as outside at the model category check. The first case returns a high-confidence scope answer on an ordinary Major. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `unknown-status` Disputed → Dismissed. |
| PC-19 | Low verdict · Skip the confidence check on concede in SettleAsync. The 0.79 case is outside and has no protected category. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `low-status` Disputed → Dismissed. |
| PC-20 | Model clears blocker · Skip the severity guard in the model concede branch. The 0.95 Blocker has no bypass flag. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `model-blocker` Disputed → Dismissed. |
| PC-21 | Bypass · Ignore security in the model bypass check. The 0.95 security Major is outside and has no explicit claim. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `model-security` Disputed → Dismissed. |
| PC-22 | Wide scope · In Concede assign Repo on a model OutOfScope dismissal. F9 alone has a non-null verdict. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `model-scope` F9 Instance → Repo. |
| PC-23 | False attribution · In Concede key the signal to the dismissal instead of the latest dispute. Both events have distinct nonempty IDs. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ProxyClaim` | `signal-link` dispute ID → dismissal ID. |
| PC-24 | Rootless send · In ReviewDisputes.Add base Pending on reply alone. The deterministic F6 has no root while F9 has one. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_BoundBatch` | `rootless-state` F6 event NotApplicable → Pending. |
| PC-25 | Lost response · In ReviewFindingSync.ReplyOnceAsync pass false for reconcile. The first claim rolled back, the posted marker is visible and the hook is disarmed. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ProxyClaim` | `received-count` 1 → 2 replies to c6 after recovery. |
| PC-26 | Wrong settler · Pass null for the resolver of the outside state event. F6's older dispute predates T so the new event is decisive. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_Resolver` | `gate-actor` SettledBy lee → antiphon[bot]. |
| PC-27 | Second sender · Set SyncState Pending on the outside state event. The resolved F6 has a root and imported events remain non-pending. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ConcurrentResolution` | `state-pending` 0 → 1 pending events on F6. |
| PC-28 | Resolved blocker · Remove the blocker return path in FollowState so a resolved blocker falls through to ordinary resolution. Give it no reply. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_ConcurrentResolution` | `resolved-blocker` membership in OpenStatuses true → false. |
| PC-29 | Repeat · Admit Dismissed alongside open rows at the resolved branch in FollowState. The same three thread roots are resolved again. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_Resolver` | `repeat-resolved` 0 → 3 resolved on replay. |
| PC-30 | Unproven resolution · In FollowState allow unknown membership on the outside branch for own non-blockers. The failed comparison leaves the resolved counterpart unknown. | `/*/*/ReviewOutOfScopeDisputeTests/C2650_UncertainScope` | `unknown-resolution` Accepted → Dismissed. |

Use the [mechanical contract](../../mechanical-pc-contract.md) to bind each
edit at confirmed landing to a unique preimage, allowed file, hashes, exact
assertion and command. Code runs ordinary V/R only. Review judges those
receipts and the pending recipes before land. SourceLanding Mutation runs
**all 30** [method-scoped cycles](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451)
on `tests/Antiphon.Server.Review.Tests`. Force each build, baseline green,
apply the single defect, observe the specified red, restore the original
bytes even on failure, then rebuild and require green. Each phase runs one
method with zero skips, exits 0/1/0 and fails 0/1/0. Use distinct outputs
and retain fresh TRX, logs, build identities, failure site and restoration
evidence per attempt in the external root. A wrong failure, setup error,
missing case or stale output earns no credit.

### Out of scope

- [CARD-2652](2026-12-21-card-2652-review-delta-base-merge-plan.md) owns
  the shared host extensions and delta cases. Its landed design preserves
  explicit comparisons, comparison failure hooks, whole Heads and incremental
  Ranges. Use these overrides locally so the fake's changing default answers
  cannot prove absence. Never depend on Push to update the whole PR.
- [CARD-2651](2026-12-21-card-2651-out-of-diff-verifier-plan.md) owns the
  merged endpoint, placement flags, counters and picker tests. Seed a legacy
  posted proxy without its new advice flag, independent of those producers.
  No shared fake, parser, API partial, policy or output contract edits here.
  Sequence the shared guide per the plan. CARD-2649 retains the integrated
  walk and golden case.
- No new tests of the unchanged adapter, session delivery, explicit commands,
  historical rows, learn proposals or downstream human-approval thresholds.
  Preserve dry-run, mid-walk and finished-run exclusions. Rechecking owned
  paths for unsupported outside writes would add complexity.

### Existing tests affected (CARD-1782)

The eight proposed test, product and guide paths resolve to 42 distinct
classes at the inspected base, including `C1729LayeringGuardTests` and
`TestFixtureCleanupGuardTests`, no Windows-only filter. Keep the
[adjacent contracts](#existing-tests-affected) with rc, particularly
`ReviewConversationReplySyncTests`' exact listing sequences for non-claims,
`ReviewDisputedGateSettlementTests`' absent-evidence acceptance and
`ReviewPollingApiTests`' in-diff acceptance and interrupted reply recovery.
No existing test edits. No migration, public DTO or route, operation label,
remote script function or statement budget changes.

### Cost

- **Code floor 22 min** = 11 + 11. Expect two 6 min executions (5.5 build
  + 0.5 driver including setup), 12 min before admission. The performance
  budget above gives the measured project proxy and separate queue bounds.
  Twice paired p95 is 625 s, rounded up to 11 min. Derived total
  `max(30, 2 × sum + 10)` is 54 min for both rows or 32 per After. Each
  single-row invocation below gives its `totalTimeoutOverrideReason`.
  Keep 10 min shared row override, 52 s driver target and 23 min hard wall.
- **Mutation floor 540 min** = 30 × (6 baseline + 6 red + 6 restored).
  [CARD-2579's Review sample](2026-12-17-card-2579-plan.md#cost) includes
  11 one-result pairs, median 161.68 s, max 315.37 s. Allow 6 min per
  exact filter and forced build including setup. Baselines cost 180 min,
  red and restored phases 360. **Combined floor 562 min**, plus 10 min
  inventory/reporting = 572 min excluding authoring, binding, queues and
  reruns. These are separate foreground runs. Refer any selection, row,
  batch or run expected or seen above 30 min to Debug with timing evidence.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams), 1–6.**
  Each of the eight methods including internal cases starts **0/0/0**
  children in setup/product/teardown on either OS, zero added Windows
  launch cost. One discovery and assembly setup per row. Seed one PR,
  a small hunk, one actual location and only the peers needed for ordering,
  controls or comparison. Use direct event history, two publishes for
  precedence and a single interrupted send. Fixed UTC and FakeTimeProvider
  drive timestamps. The chain returns immediately inside its real deadline.
  Await each call and use the acceptance hook, with no sleeps, CLI contract,
  infrastructure setup or host-speed assertion.
- **7–12.** Share the parsed diff and comparison, including failures, across
  both paths per sync. Index assessment keys once. Scanning all hunks or
  publish rows per finding can quadruple work when both inputs double.
  Methods can overlap with private stores, clocks, hosts and request logs.
  No shared child resource or limiter. Two distinct commits require two
  isolated builds. The exact class covers all eight results and nothing
  else. Grouping by SHA instead of building per method saves 14 builds,
  about 37.7 min at the 161.4 s median. No missing seam or blocking budget
  gap. Track provisional platform and method costs as above.
- Retain the checkpoint timing journal and opt-in per-test phase records
  (`ANTIPHON_TEST_PHASE_ROOT` for the test host), including unknown spans
  and remainder. Require the eight names once each in fresh
  `.antiphon/checkpoints/<run-id>/rows/<id>/run.trx` per row. Min is the
  `--min-executed` floor. Only the eight stated assertion failures count
  for CP-1. Build, fixture, discovery or unexpected assertion failures need
  repair on the red tree before S2.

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
