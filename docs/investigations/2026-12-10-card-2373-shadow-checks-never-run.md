# CARD-2373 shadow checks on current master

Compared CARD-2373 (InProgress, external GitHub #210) with fetched `origin/master`
`fbd349a91d048d8a02abf5b3d95f3f5115b8facb` (2026-12-10 18:46:17 +0000). The brief's pin
`8682a5129e4af9c3f72847bf07b6458f398c0d34` (2026-12-10 16:28:53 +0000) is an ancestor of that tip.
Both contain `7954bfb8268c9ffd1d85cce30c0d969c93296b62` (2026-12-08,
`feat(review): shadow checks run but never post, and dry-run enableChecks (#210)`).

The public issue page is still open, labelled `enhancement` and `status:review`, and its body
still describes the pre-fix behaviour at `68d58beeb5`. One commit is linked: `7954bfb`. No
comments. This pass did not comment, label, or close it, and did not move the card.

Requests 1 and 2 are met on the fetched tip. Request 3 is open. The card stays open.

## Request 1 — shadow checks run and never post or count: met

`7954bfb` is the introducing commit. The behaviour below is the source at `fbd349a91`, after
later edits to the same files (`7ede5be6a3`, `4ad8481ffb`, and the review commits between them).

- A check with `status: shadow` is `ReviewCheck.IsShadow`
  (`server/Application/Review/Checks/ReviewCheck.cs:94-95`).
- Select takes active checks and, when `Review:Policy:ShadowChecks` is on (default `true`,
  `server/Application/Settings/ReviewPolicySettings.cs:115-122`), shadow checks. The same round
  bar and triggers apply. Shadow `applies` questions run in a second call. A failed shadow call
  drops the shadow checks and leaves the real selection alone
  (`server/Application/Review/Execution/ReviewSelectionSteps.cs:128-204`).
- A shadow record is never `Selected`. `ShadowSelected` is the shadow-review bit
  (`ReviewSelectionSteps.cs:21-29`, `830-833`). Real grouping, pack prefix, and the needs-human
  rule read `Selected` / non-shadow groups only (`ReviewSelectionSteps.cs:393-409`,
  `723-727`; `server/Application/Review/Execution/ReviewDecideSteps.cs:175-178`).
- Shadow checks get their own groups, keyed `shadow-<group>`, and a failed shadow reviewer is a
  warning (`ReviewSelectionSteps.cs:271-320`; `server/Application/Review/Execution/ReviewReviewSteps.cs:503-507`).
- Collate removes those groups from the candidate list before verify, store, and publish.
  Shadow findings and check rows are kept on `CollateOutput.Shadow` / `ShadowChecks`
  (`ReviewReviewSteps.cs:561-566`, `743-755`, `812-855`, `230-248`). Stored `ReviewFinding`
  rows are built only from verified candidates (`ReviewReviewSteps.cs:1161-1213`). Verify reads
  `Candidates` only (`ReviewReviewSteps.cs:866`).
- The run page and `GET /api/review-runs/{id}` return them apart from the run's findings
  (`server/Application/Review/Execution/ReviewShadowReview.cs:6-31`,
  `server/Application/Review/ReviewService.cs:3128-3130`,
  `client/src/features/review/run/findings/ShadowFindings.tsx:6-27`). Trace reviewer spans of
  shadow groups carry `antiphon.review.shadow`
  (`server/Application/Review/ReviewTraceExport.cs:462-464`).
- The committed end-to-end contract, unread at runtime in this pass, says a shadow major finding
  is recorded, the run has no findings, no review is posted, and bot approval still happens
  (`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ShadowChecks.cs:18-66`).

The landed design does not verify shadow findings. That is the mechanism that keeps them out of
posting and gates. Verifier facts and worth are request 3.

## Request 2 — dry-run `enableChecks`: met

`POST /api/review-runs` takes `enableChecks`
(`server/Application/Review/ReviewDtos.cs:624-642`). A non-empty list on a live run is 422
`enableChecks needs dryRun: true`, and the list is capped at 50
(`server/Application/Review/ReviewService.cs:232`, `307-315`). On a dry run each named catalogue
id is rewritten to `status: active` for that run
(`server/Application/Review/ReviewRunOverrides.cs:73-78`, `131-154`). Unknown ids become a select
problem. The same end-to-end file encodes the 422 and the dry-run promotion
(`ReviewEndToEndApiTests.ShadowChecks.cs:105-146`). The import guide points operators at this
field (`docs/features/012-review-engine/getting-started.md:3601-3604`, `3638-3641`).

## Request 3 — per-check shadow statistics: open

The check page (`client/src/features/review/checks/ReviewCheckPage.tsx:147-175`) shows runs
selected, runs with findings, finding rate, findings, dismissed, and dismissal rate over a
window. Those numbers come from `ReviewCheckDetails.History`
(`server/Application/Review/ReviewCheckDetailService.cs:279-308`).

`RunsSelected` counts candidates whose `Selected` flag is true (line 286). A shadow record forces
`Selected` false and sets `ShadowSelected` instead, and `History` never reads `ShadowSelected`.
Finding and dismissal counts come from stored `ReviewFinding` rows. Shadow findings are not
stored, and `ShadowFinding` has no facts or worth fields (`ReviewReviewSteps.cs:244-248`).

Per-run surfaces that already exist, and are not the requested statistics:

- The run page lists that run's shadow findings and per-iteration status badges
  (`ShadowFindings.tsx`).
- `GET /api/review-checks/{id}?run=` can show one reviewer status for the check on that run,
  because `RunContext` scans every succeeded agent node (`ReviewCheckDetailService.cs:321-340`).
  It does not aggregate candidate rate, shadow-selected rate, or pass / finding / unverified
  counts, and it still reports `Selected` from the flag shadow records leave false.
- `client/src/stories/review-engine/Checks.stories.tsx` draws a shadow-evaluation prototype
  (`selected30d`, precision, promote). It is not the check page.

So an operator still cannot see, for each shadow check, how often it was a candidate, how often
it was shadow-selected, its pass / finding / unverified counts, or verifier facts and worth.

## Overlap with the named in-flight files

The open slice does not need `RunnerTerminalSession.cs`, `AgentSessionService.cs`,
`AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`,
`CurrentUserMiddleware.cs`, `ReviewService.RefreshAsync` / `RequestRoundAsync` / `DecideAsync` /
`SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheckParser`,
`FileConventions`, or a `ReviewCatalogue` type (no such type is in this tree).

`ReviewService.cs` already copies per-run `ShadowFindings` and `ShadowChecks` onto the run DTO
(lines 3128-3130). That mapping is outside the four named methods. The counts belong on
`ReviewCheckDetailService` and `ReviewCheckPage.tsx`. A later shadow verify belongs beside
`ReviewReviewSteps.VerifyAsync` and must stay off stored findings, posting, fix verification,
and gates.

## Recommended slice

One small slice: extend `ReviewCheckStats` / `History` and the check-page tiles to count, from
select output already stored on the run, shadow candidacy and `ShadowSelected`, and to count
pass / finding / unverified from collate `ShadowChecks`. Tests already cover `History`
(`tests/Antiphon.Tests/Review/ReviewCheckLinksTests.cs:105-133`).

Verifier facts and worth need a second slice: a shadow verify that records scores on the shadow
finding and does not create a `ReviewFinding`, post, or enter a gate. `7954bfb`'s message left
that work undone because shadow findings are not verified.

## Not done, noted

Count shadow candidacy, shadow selection, and pass / finding / unverified from the select and
collate JSON already stored on each run, and keep any worth score off the posting path.

## Uncertainties

This pass did not build or run tests. The request-1 and request-2 behaviour is the current
source plus the committed test text, not a fresh execution. Later commits touched
`ReviewSelectionSteps.cs`, `ReviewReviewSteps.cs`, and `ReviewService.cs` after `7954bfb`; the
line citations above were read at `fbd349a91`.
