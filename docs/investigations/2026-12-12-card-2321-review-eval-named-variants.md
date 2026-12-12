# CARD-2321 — Review eval named variants are already on master

Date: 2026-12-12. Card `b8209612-a5f5-494e-8e8e-627487d48d11`, board Antiphon, column InProgress, external GitHub #165 (still open, label `status:review`; read-only, not changed).

Compared against `origin/master` `fa527c2af06bac90b9d38c15cfe745795b4baf49` after `git fetch origin master`. The brief pin `d631c8e103b5b9c31aa138574d496ec3f7d2dc52` is the parent of that tip. The four commits in between are CARD-2225 only (`0497585878`, `f3744b2874`, `21779a7b91`, `fa527c2af0`) and do not touch the eval files cited below (`git diff --stat` of those paths between the pin and the tip is empty).

Landing commit for the five wanted points: `c88e1e22ef2329f308fa34ed2331a294390ff83a` (`feat(review): named eval variants, eval labels on runs, an eval list, N-way comparison and imported runs (#165)`), ancestor of `origin/master`. Later commits on master extend the same surface (layer-candidate variants `2e2ccd3304869a5fd46189238f7d335dcd6bccce`, case snapshots, CLI-vs-API measures) and leave the five points in place.

No code was edited. No build or test was run. Evidence is the tree at that tip.

## Verdict

All five acceptance points are met. The card can close Done. This is not an open bug.

## Point 1 — Named variants — met

`POST /api/review-evals/runs` accepts `{ suite, variant }` (`ReviewEvalStartRequest.Variant`, `server/Application/Review/ReviewEvalService.cs:19-26` and `:147-148`). A missing name is 404.

A variant is a stored row (`server/Domain/Entities/ReviewEvalRecords.cs:9-28`, table `ReviewEvalVariants`). Its definition (`server/Application/Review/ReviewEvalVariants.cs:14-59`) holds every field the card names:

| Wanted field | Stored member | Lines |
|---|---|---|
| Instance checks folder or check overrides | `ChecksFolder`, `CheckIds` | 16-20 |
| Policy overrides (#160 per-run layer) | `PolicyOverrides` | 22-23 |
| Decision, completion and reviewer chains and tiers (#143) | `DecisionChain`, `CompletionChain`, `Reviewers` (`ReviewRunReviewerOverrides` categories/paths/chain fallback of `ReviewModelRouteSettings.Tier` / `Chain` / `Profile`) | 25-32; `ReviewRunOverrides.cs:13-21`; `ReviewReviewerSettings.cs:217-233` |
| Workflow revision | `WorkflowRevisionId` | 34 |
| CLI profile (#120) | `CliProfile` | 36-37 |
| Credential profile (#157) | `CredentialProfile` | 39-40 |
| Model-cache directive | `ModelCache` (`use` / `refresh` / `bypass`) | 42-43 |

Create/replace is `POST /api/review-evals/variants` and `PUT /api/review-evals/variants/{name}` (`server/Api/Endpoints/ReviewRunEndpoints.cs:185-197`), revision-checked.

Each case is its own dry run. `StartAsync` loops cases and repeats and calls `CreateRunAsync` with `DryRun: true`, that case's workflow revision, CLI profile, cache directive, credential profile and policy overrides, plus the variant's run overrides on the eval label (`ReviewEvalService.cs:207-219`). `CreateRunAsync` stamps those onto that run only (`ReviewService.cs:428-431` policy layer, `:480-488` eval columns and `RunOverrides`). The walk reads `Run.RunOverrides` (`ReviewWalk.cs:562-568`, check-set `Apply` at `:444`), chain selection uses the run's chain (`ReviewWorkflowSteps.cs:111-119`, `ReviewRunOverrides.cs:103-105`), and the check catalogue loads that run's checks folder (`ReviewEffectiveConfigService.cs:190` and `Apply` at `:212`). Another run with a null `RunOverrides` does not see them (`ReviewEngine.cs:170-174`). No second engine and no process restart.

## Point 2 — Labels everywhere — met

Suite, case, variant and repeat are columns on the run (`ReviewEngine.cs:144-159`) and on the run API DTO `ReviewRunEvalDto` (`ReviewDtos.cs:103-112`).

Run list filters: `GET /api/review-runs?eval=&suite=&case=&variant=` (`ReviewRunEndpoints.cs:250-258`; store filters `ReviewStore.cs:83-87`). The runs table adds an Eval column when any loaded run is an eval case: `suite/case`, variant, and `#repeat` (`client/src/features/review/runs/RunsTable.tsx:54-91`). Suite and variant filters are on the runs page (`ReviewRunsPage.tsx:149-314`).

Trace attributes on an eval run: `antiphon.eval.suite`, `.case`, `.variant`, `.repeat` (and `.id`) at `server/Application/Review/ReviewTraceExport.cs:375-382`.

Events (#106 outbox): when `EvalId` is set, `review.run.created`, `review.run.status_changed` and `review.run.finished` carry `eval: { id, suite, case, variant, repeat }` (`server/Infrastructure/Data/ReviewOutboxCapture.cs:43-65`). Finding and gate events stay keyed by `runId` and do not repeat that object.

## Point 3 — Eval list — met

`GET /api/review-evals/runs?suite=&variant=` (`ReviewRunEndpoints.cs:164-169`) returns `ReviewEvalSummaryDto`: eval id, suite, variant, started, status (`running` / `done` / `imported`), runs done, cost, passed/failed/recall (`ReviewEvalVariants.cs:167-182`; assembly `ReviewEvalService.cs:463-464`).

`/reviews/evals` renders that table (`client/src/App.tsx:297-306`, `ReviewEvalsPage.tsx:16-46` and `:141-149`). The old empty page is the list.

## Point 4 — N-way comparison — met

`GET /api/review-evals/compare?evals=a,b,c` takes 2 to 12 evals of one suite (`ReviewEvalService.cs:69`, `:491-533`, `:573-578`). Each cell is recall, must-not-post failures, noise and cost as mean and min/max over repeats (`ReviewEvalComparisons.cs:3-11` and `:62-64`, column rollup `:81-85` and `:231-232`).

The page table is variants by case (`ReviewEvalComparePage.tsx:128-132`). Opening a case lists each expectation, the finding key (`/reviews/{runId}?finding=`), and a transcript link (`?tab=trace`) (`ReviewEvalComparePage.tsx:99-125`). The page test `ReviewEvalComparePage.test.tsx` asserts those hrefs. An imported column has no local run, so those links are omitted.

Trace diff beyond two runs: `GET /api/review-evals/compare/trace-diff?evals=a,b,c` (`ReviewRunEndpoints.cs:179-183`, `ReviewEvalService.cs:536-570`, client `reviewEvals.ts:565-567`). The two-run route `#130` remains at `runs/{evalId}/trace-diff`.

## Point 5 — Import an external run — met

`POST /api/review-evals/imports` takes an artifact bundle plus optional variant and source (`ReviewRunEndpoints.cs:198-200`, `ReviewEvalImportBundleRequest` at `ReviewEvalVariants.cs:191-197`). `ImportBundleAsync` requires a suite this instance has and at least one of its cases, grades the bundle, stores `ReviewEvalImport`, and returns the new eval id and score (`ReviewEvalService.cs:589-627`, entity `ReviewEvalRecords.cs:30-66`). The import is listed (`Imported`, source text on the list row) and included in `CompareAsync` (`ReviewEvalService.cs:506-516`). It has no stored node trace, so its side of the N-way trace diff is empty (`ReviewEvalService.cs:536-551`). Scoring and the comparison table still include it.

## Not done, noted

None. No remaining product gap against the five wanted points, so no slice and no overlap with the in-flight files named in the brief.

## Uncertainties

- Static reading of `origin/master` only. The brief forbids a build or a test run, so this pass did not replay an eval.
- GitHub #165 is still open. That is tracker state. The code the issue asked for is on master.
- The runs list shows the four labels in one Eval column, which is the landed UI, not four separate headers. Filters cover eval, suite, case and variant.
