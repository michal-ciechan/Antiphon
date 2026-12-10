# CARD-2277 — publish dry runs from the UI (GitHub #145)

Date: 2026-12-10. Read-only compare of the card's four acceptance points against current `origin/master` `991baa5976d8bc9169e0defc89d4a16b00fbb1c9` (fetched this session). The brief's pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` is an ancestor of that tip. The worktree before this note was `fbd349a91d048d8a02abf5b3d95f3f5115b8facb`; the only review-tree delta from there to master is CARD-2226 (`ReviewSelectionSteps.cs`, `ReviewStateTemplate.cs`), which does not touch dry-run publish. Line numbers below are identical on `991baa5976`.

Card: CARD-2277, InProgress, external GitHub #145 (still open, label `status:review`; this task did not comment, label, or close it). No tests or builds were run.

Verdict: every acceptance point is met. The card can close Done.

## Points

### 1. Publish button on a dry run — met

Commit `29b7c7d3158dba45a3f069816efe633f36b35efd` (`feat(review-ui): publish a dry run from its run header`), follow-up `38cd92b1868bb0721f79560ac9eeb7c0c8750dd1` (helpers moved out of the modal). Both are ancestors of `991baa5976`.

- The run header shows **Publish dry run** when the run is a settled dry run of a PR with a review or approval left to post: `client/src/features/review/run/RunHeader.tsx:49-61` and `:288`, gated by `canPublishDryRun` in `client/src/features/review/run/dryRunPublish.ts:30-35`.
- The dialog lists the recorded review (summary and each `path:line` comment) and the recorded approval from `dryRunWrites`: `PublishDryRunModal.tsx:59` and `:86-110`, plan in `dryRunPublish.ts:15-27`.
- **Publish review** posts `POST /api/review-runs/{id}/publish-dry-run`; **Publish and approve** posts `?approve=true`: `PublishDryRunModal.tsx:137-143`. Route: `server/Api/Endpoints/ReviewRunEndpoints.cs:537-544`.
- 409 `review_dry_run_stale` is shown as "PR moved since this dry run: re-run live", with **Start a live review**: `PublishDryRunModal.tsx:16-17` and `:112-128`. The client test expects that sentence (`PublishDryRunModal.test.tsx:134-144`). The server refusal is covered by `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.PublishDryRun.cs:49-51`.

The two named actions sit in the dialog the header button opens. The header control itself is one button labelled "Publish dry run". That is the shape documented at `docs/features/012-review-engine/getting-started.md:2061-2069`.

### 2. Bulk publish of everything unposted — met

Commit `6fcbd0ab596ba801949e8a91c4bfd9c65cbfd8b8` (`feat(review): bulk publish of unposted dry runs, with a preview and a per-run report`), ancestor of `991baa5976`.

- Route `POST /api/review-runs/publish-dry-runs` with `repo`, `maxAgeDays`, `outcome` (`any` / `clean` / `findings`), `approve`, `preview`: `ReviewRunEndpoints.cs:555-568`. Request and report DTOs: `server/Application/Review/ReviewDtos.cs:915-953` (`published`, `skippedStale`, `skippedClosed`, `failed`, plus `wouldPublish` and `skippedOther`).
- Selection is settled dry runs, newest per PR, PR open and still at the recorded head, no open live run, eval runs excluded, at most 100 posted: `ReviewService.PublishDryRunsAsync` `server/Application/Review/ReviewService.cs:1446-1528`. Per-run results `skipped-stale`, `skipped-closed`, `failed` (and `would-publish` when `preview=true` posts nothing): `ReviewService.cs:1567-1590`.
- Review Runs action **Publish dry runs**: `client/src/features/review/ReviewRunsPage.tsx:256-258`. Filters, Preview, and the per-run report: `client/src/features/review/runs/PublishDryRunsModal.tsx:12-20` and `:118-149`.
- API test: `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.BulkPublish.cs:14`. Documented at `docs/features/012-review-engine/api.md` (the `publish-dry-runs` row) and `getting-started.md:2071-2082`.

### 3. Promote a dry run to live — met

Commit `fd014d259e726ddc5ba2ea5c21862b37d0d5cf89` (`feat(review): promote a dry run to a live run that continues from where it stopped`), ancestor of `991baa5976`.

- `POST /api/review-runs/{id}/promote-dry-run`: `ReviewRunEndpoints.cs:546-553`.
- `PromoteDryRunAsync` posts the unpublished recorded review (and approval when `approve=true`) and recorded commit statuses, sets `DryRun = false`, makes the run the PR's open run, clears the stopping step back to Pending, sets the run Queued, records a `promoted` write, and wakes the executor: `ReviewService.cs:1310-1356`.
- The stopping step must be `would-wait` (gate or wait, including await-fixes and the merge gate) or `dry-run-complete` (before branch maintenance). A dry run that merely ended Closed elsewhere is refused `review_dry_run_not_promotable`: `ReviewService.cs:1296-1297` and `:1380-1383`. A moved head is `review_dry_run_stale`; a closed PR is `review_dry_run_pr_closed`.
- Header **Promote to live**: `RunHeader.tsx:34-46` and `:289`, gated by `dryRunPromote.ts:12-15` on the same stop outcomes. The promote dialog uses the same stale sentence: `PromoteDryRunModal.tsx:15`.
- API test: `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.PromoteDryRun.cs:14` and `:103`. Documented at `getting-started.md:2095-2117`.

### 4. Dry-run choice on every trigger, and per-repo ShadowUntil — met

Commit `3ce5ab2a1e83f122d4b18bdbf2145d550f863995` (`feat(review): Review:Policy ShadowUntil keeps a repo's runs dry until a date`), ancestor of `991baa5976`. The per-run `dryRun` flag on manual intake predates the card (GitHub #88) and is still present.

- Manual: New review **Dry run** checkbox, `client/src/features/review/runs/NewReviewModal.tsx:806-818`.
- API / BYOA: `CreateReviewRunRequest.DryRun` (`ReviewDtos.cs:95`). Intake is dry when the request says so or the repo policy says so: `ReviewService.cs:330-331` (`request.DryRun || policy.ForRepo(repo).Policy.IsDryRunAt(Now())`). A layer can force a run dry the same way and cannot force it live: `ReviewService.cs:418-424`. Getting-started states a layer's `dryRun` / `shadowUntil` at `getting-started.md:1984`.
- Schedule: ReviewRun schedules pass `DryRun` into that same intake (`ScheduledReviewRuns.cs:28-31`). The schedules page has the checkbox (`SchedulesPage.tsx:387-394`). `scripts/antiphon schedule` accepts `--dry-run` (`scripts/lib/Antiphon.Nightly/ScheduleCli.cs:47`, `:298`, `:516`).
- Polling, Kafka, and PR comment commands call `CreateRunAsync` without forcing `DryRun`, so `DryRun` and `ShadowUntil` apply: `ReviewPoller.cs:313-315` (polling), `ReviewPoller.TriggerEvents.cs:145-147` (kafka), `ReviewPoller.cs:611-613` (comment).
- Per-repo date: `ReviewPolicySettings.ShadowUntil` and `IsDryRunAt` (`server/Application/Settings/ReviewPolicySettings.cs:240-248`). Repo overlay wins over the instance: `:409-410` and the repo property `:522-525`. A bare date is midnight UTC; `DryRun` true stays dry after the date. Tests: `tests/Antiphon.Tests/Review/ReviewRepoPolicyTests.cs:69-91` and `ReviewEndToEndApiTests.ShadowUntil.cs:10-35`. Documented at `getting-started.md:1787` and `:2084-2093`.

`ShadowUntil` is the same configuration surface as the pre-existing per-repo `DryRun` key (`Review:Policy:Repos:<repo>:ShadowUntil`). There is no separate settings-page widget, and the card did not ask for one.

## Overlap with in-flight work

No remaining slice. Closing the card does not edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`, or `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`. The landed dry-run methods sit elsewhere in `ReviewService.cs` (`CreateRunAsync` intake, `PublishDryRunsAsync`, `PromoteDryRunAsync`) and are already on master.

## Not done, noted

None. Tracker state lags the code: the card is still InProgress and GitHub #145 is still open.

## Uncertainties

- The four points were reconstructed from source, docs, and the tests named above. This task did not build or run those tests.
- `origin/master` moved during the read from `fbd349a91d048d8a02abf5b3d95f3f5115b8facb` to `991baa5976d8bc9169e0defc89d4a16b00fbb1c9`. The dry-run files did not change in that range.
