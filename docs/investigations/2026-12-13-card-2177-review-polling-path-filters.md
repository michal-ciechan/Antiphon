# CARD-2177 investigation: path filters on polling repos (GitHub #85)

Date: 2026-12-13. Base examined: `origin/master` 47439255391ba1f32c64b4197d264f67b2dc4f56 (fetched today; the brief named
8682a5129, and master has moved on since). Read-only: nothing was built or run.

## Verdict

**Already done.** Every acceptance point is on master. Commit 4bc2315a94ffe13deb1f249e05701296181756ef
(2026-11-30, "feat(review): path filters on polled repos (IncludePaths, ExcludePaths, PathMatch)") delivered it.
Follow-up tests followed in 45275cdb74b4e0ab0061d30ab66cdf05d6dd99e5 (2026-11-30), 0865dec1b303380001a2692bd6432fff6a5384b7
(2026-12-01) and 5d8dc30536 (the "#85 comment-bypass pin", merged through 841a4fbd2e).
The card can close Done.

## Per-point evidence

| # | Acceptance point | State | Evidence (origin/master) |
|---|---|---|---|
| 1 | `IncludePaths` / `ExcludePaths` / `PathMatch` on each `Review:Polling:Repos` entry | met | `server/Application/Settings/ReviewPollingSettings.cs:80-100` (lists, `PathMatch` defaulting to `any`, `HasPathFilter`, `MatchAllPaths`); the DTO echo is at `server/Application/Review/ReviewDtos.cs:915-925` and `ReviewPoller.cs:971` |
| 2 | `any`: at least one file matches; `all`: every file matches | met | `server/Application/Review/ReviewPoller.cs:759-778` (`MatchesPaths`). Unit pin: `tests/Antiphon.Tests/Review/ReviewPollingApiTests.PathFilter.cs:188-205` (`ReviewPollingPathMatchTests`) |
| 3 | `ExcludePaths` applies before `IncludePaths` | met | `ReviewPoller.cs:770-773` drops the excluded files first, and a PR with no files left does not match. Pinned at `PathFilter.cs:196` and in the API case `PathFilter.cs:30-43` (the excluded team-a README does not admit PR 802) |
| 4 | Empty `IncludePaths` keeps today's behaviour | met | `ReviewPoller.cs:766-767` and `:787-788` return true with no filter. `HasPathFilter` ignores blank entries (`ReviewPollingSettings.cs:97`). Pinned at `PathFilter.cs:203` |
| 5 | `GET /api/review-polling` reports the per-repo count skipped by the path filter | met | `ReviewDtos.cs:935-944` (`ReviewPollingRepoPassDto.PathSkipped`). The tally is at `ReviewPoller.cs:292-293`, `:912` and `:925`. The route is `server/Api/Endpoints/ReviewRunEndpoints.cs:682-688`. API pin: `PathFilter.cs:50-55` reads `lastPass.repos[0].pathSkipped == 1`. The client type is at `client/src/api/reviewEngine.ts:1401` |
| 6 | Same glob syntax as check `triggers.globs` | met | Both use `Microsoft.Extensions.FileSystemGlobbing.Matcher(StringComparison.OrdinalIgnoreCase)`: the polling filter at `ReviewPoller.cs:768-772` and check `triggers.globs` at `server/Application/Review/Execution/ReviewSelectionSteps.cs:872-876` |
| 7 | A manual `POST /api/review-runs` still starts a run whatever the filter says | met (by construction) | The filter is evaluated only inside `ReviewPoller` (`:289`, `ReviewPoller.PolicyCommands.cs:106`, `ReviewPoller.TriggerEvents.cs:124`) and `ReviewTriggerResolver.cs:272-281`. `ReviewRunEndpoints.cs` calls neither. No dedicated API test pins this |
| 8 | A `/antiphon review` comment still starts a run | met | API pin: `PathFilter.cs:146-185` (`A_review_comment_starts_a_run_on_a_pr_the_path_filter_skipped`) |

## Beyond the card

- Verdicts are cached per PR, head and filter, so a skipped PR is not re-listed on every pass (`ReviewPoller.cs:780-802`). A new head
  or a changed filter judges the PR again, and a failed file listing is not counted as a skip. Pinned in `PathFilter.cs:62-135`
  (0865dec1b).
- The filter is also part of the per-repo trigger policy (`ReviewTriggerResolver.cs:13`, `:164-166`, `:272-281`;
  `ReviewTriggerRepoFile.cs:103-105`), and the client trigger editor exposes it (`client/src/features/review/triggers/TriggerRuleEditor.tsx:35-37`).
- Docs: `docs/features/012-review-engine/getting-started.md:181-184` and `:445`, and `design.md:1429`.

## Remaining uncertainties

- Point 7 rests on a code reading, not a test. No test sends `POST /api/review-runs` against a filtered repo.
- The tests were not run in this investigation, which only read the code.
- The state of GitHub issue #85 was not checked.

## Not done, noted

- Optional: add an API pin that sends a manual `POST /api/review-runs` to a path-filtered repo. It is not needed to close the card.
