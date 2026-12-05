# CARD-2240 · Hide finished review runs by default

2026-12-05 · Investigate · Already implemented on master `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5` by `ecf09a9914ccee72fc63534923b82d734cb847ed` (GitHub #116). `git merge-base --is-ancestor ecf09a9914 HEAD` returned 0. The Antiphon board still listed CARD-2240 in Backlog. Complete board searches for `hide finished runs` and `review runs list` each returned CARD-2240 alone.

## What changed

The card's “Today” section describes the code before GitHub #116. At its parent `4b91279067fec09fcadc5b69338ac7018cf8f04d`, the page requested the unfiltered and searched lists with no activity flag. The endpoint accepted a single optional status and the store loaded all matching rows, including finished history, ordered by last update. Historical evidence in `client/src/features/review/ReviewRunsPage.tsx:138–139`, `server/Api/Endpoints/ReviewRunEndpoints.cs:67`, `server/Application/Review/ReviewService.cs:75–80` and `server/Infrastructure/Data/ReviewStore.cs:53–78`.

- **Default and toggle.** `/reviews` sends `active=true` on both list queries with the switch off. Turning on **Show finished** omits `active`. The switch sits beside the status chips and displays the matching finished count. Explicit `?finished=show` or `?finished=hide` wins over local storage. Clicking the switch writes both. A remembered show choice is written into a bare URL. Storage is scoped to the browser origin. `client/src/features/review/ReviewRunsPage.tsx:144–172,276–289,333–359`, `client/src/features/review/runs/showFinished.ts:18–66`, `client/src/api/reviewEngine.ts:984–995`.
- **Finished means status and age.** `Merged` and `Closed` are always finished, including closed dry runs. `Failed` is finished when its last update is strictly older than the configured cutoff, seven days by default. At the cutoff it remains visible. `Queued`, `Running`, `AwaitingFixes`, `AtGate`, `Approved` and `AwaitingMerge` are active. `Done` is a stage rather than a run status. Negative `Review:RunsList:FailedActiveDays` fails startup validation. `server/Domain/Enums/ReviewEngineEnums.cs:13–39`, `server/Application/Interfaces/IReviewStore.cs:52–69`, `server/Application/Review/ReviewService.cs:88–101`, `server/Application/Review/ReviewWorkflowExecutor.cs:517–521`, `server/Application/Settings/ReviewDecisionSettings.cs:515–527`, `server/Composition/AntiphonComposition.cs:130–135`.
- **Query and counts.** `GET /api/review-runs` accepts comma-separated or repeated `status` values alongside `active`. With `active` absent or false, it returns all statuses allowed by the other filters. The store applies the activity predicate before materializing items or loading their summary data. There is no page or cursor in this endpoint. `total` is the returned item count, newest update first. `finished` is a separate, scoped count matching the other API filters. `finishedHidden` equals `finished` in active mode and is 0 in all-runs mode. Both queries use the same age cutoff. A concurrent status update can make the two reads reflect different snapshots. The count beside the switch follows the search, repo and gate, while the status, human, round and model chips further narrow the returned rows in the client. `server/Api/Endpoints/ReviewRunEndpoints.cs:136–144,478–492`, `server/Application/Review/ReviewService.cs:88–101,1933–1942`, `server/Infrastructure/Data/ReviewStore.cs:54–91`, `client/src/features/review/ReviewRunsPage.tsx:147–158,279–288`, `client/src/features/review/runs/runFilters.ts:41–47`.
- **KPIs.** The separate KPI endpoint retains its own scope. Average rounds, cost today, cost per accepted finding and model usage include finished runs, as their captions indicate. `server/Application/Review/ReviewService.cs:1888–1902`, `server/Infrastructure/Data/ReviewStore.cs:153–174`, `client/src/features/review/runs/RunsKpiStrip.tsx:47–78`.

## Verification on Linux

The focused client run on `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5` exercised the default view, toggle, URL and storage precedence, blocked storage, HTTP query serialization and the failure-age split in fixtures. It passed seven tests in one file. The client HTTP test uses a mock response. `client/src/features/review/runs/ShowFinished.test.tsx:28–137`.

```sh
scripts/antiphon build-slot --label card-2240-show-finished -- scripts/antiphon test-client ShowFinished.test
```

```text
CLIENT TYPECHECK EXIT CODE: 0  (PASS)
CLIENT LINT EXIT CODE: 0  (PASS)
Test Files  1 passed (1)
Tests  7 passed (7)
CLIENT TESTS EXIT CODE: 0  (PASS)
```

The historical red witness is `ReviewRunsListApiTests.Active_view_hides_finished_runs_and_counts_them`. Its first row assertion expects four IDs from seven stored runs. The pre-feature query would return all seven for `?repo=…&active=true`, including the merged run, closed dry run and eight-day-old failure. The response would also lack the finished count fields. This failure is reconstructed from the parent source. The API witness and status-list assertions are at `tests/Antiphon.Tests/Review/ReviewRunsListApiTests.cs:25–79`.

The same witness passed on the assigned master with the isolated PostgreSQL fixture. It verified four returned rows and three finished rows hidden with `active=true`, then seven returned rows and zero hidden without the flag. The class also verified comma-separated and repeated status filters, invalid input and the window settings validator. The build exited 0 with 2,491 warnings and zero errors. The test host logged connection refusals from its localhost Kafka and runner clients while all five cases passed.

```sh
scripts/antiphon build-slot --label card-2240-api-witness-build -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false --nologo --verbosity quiet
scripts/antiphon build-slot --label card-2240-api-witness -- dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -- --treenode-filter '/*/Antiphon.Tests.Review/ReviewRunsListApiTests/*'
```

```text
total: 5
failed: 0
succeeded: 5
skipped: 0
duration: 59s 460ms
```

## Scope and remaining questions

The list reads status and update time. Code-host refresh, explicit close and workflow execution write them, and a failed run can be retried. Artifact pruning also uses the same finish rule and configured window to decide which data is eligible for removal. List and count reads have no state-changing action. The original implementation used the existing `(Status, UpdatedAt)` index and included no migration. `server/Application/Review/ReviewService.cs:325–339,394–399,656–661`, `server/Application/Review/ReviewWorkflowExecutor.cs:452–465,658–665`, `server/Application/Review/ReviewArtifactPruner.cs:174–188,282–291`, `server/Infrastructure/Data/ReviewEngineModel.cs:124`.

The Backlog description accurately describes the old behavior. On the assigned master, the requested default, explicit shareable toggle, count, failure window and KPI captions are present. “Page through” refers to the clutter in the list, which has no pagination contract. The live deployment and its configured failure window were outside this source investigation. Zero implementation slices, no migration, restart designation **none**, and no operator decision required for CARD-2240.

## Not done, noted

- A bare `/reviews` link can open a different view on a browser that has saved `show`, even if the sender was seeing the default hidden view. Both explicit URL forms are portable. `client/src/features/review/runs/showFinished.ts:34–57`, `client/src/features/review/runs/ShowFinished.test.tsx:29–42,59–79`.
- The pre-existing **In review** KPI caption and click filter name only queued/running, while the KPI value also counts `AwaitingFixes` and `AtGate`. This mismatch predates GitHub #116. `server/Application/Review/ReviewService.cs:64–65`, `server/Infrastructure/Data/ReviewStore.cs:159–163`, `client/src/features/review/runs/RunsKpiStrip.tsx:22–30` and `client/src/features/review/runs/runFilters.ts:5`.
