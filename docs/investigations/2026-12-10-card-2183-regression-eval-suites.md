# CARD-2183 regression eval suites against master

Task 74df0b68, 2026-12-10. Read-only comparison of CARD-2183 (GitHub #94, still open, label `status:review`) with fetched `origin/master` `991baa5976d8bc9169e0defc89d4a16b00fbb1c9`. The brief named `8682a5129e4af9c3f72847bf07b6458f398c0d34`; that commit is an ancestor, 26 commits behind the fetched tip. The only change to an eval file in those 26 commits is `a92b13c5123c4fccd650858173366d0094cbdf84`, which adds `GET`/`PUT /api/me/identities` in `server/Api/Endpoints/ReviewRunEndpoints.cs` and leaves the eval routes as they were. No tests were run. No product code was edited.

The card has no separate acceptance list. The six Proposed items are the points. GitHub #94's 2026-12-01 comment, and `docs/features/012-review-engine/getting-started.md:3997-3998`, still say a start/import UI, activation gates, and labelled-outcome import are absent. Import, named variants, and the score UI landed after that comment. The sentence is stale for import and for the score UI, and it is still accurate for check-set, policy, and workflow-overlay activation.

## Verdict

The card stays open. Points 3, 5, and 6 are met. Points 1, 2, and 4 are open on a named remainder. Do not close Done.

## Point 1 — case format — open

Met, on `origin/master`:

- Suites are YAML files under `Review:EvalSuitesPath/<suite>/<case>.yaml`. Each eval stores the case text and its hash (`server/Application/Review/ReviewEvals.cs:13-15`, `:43-51`, `:379-380`). First slice `f9ffe189c007a91bc2edc49e09c39688551eb35d`. Snapshots `ff1a25236d41453f40c986ba5738f8b93ecadf2d`.
- Source is host, repo, PR number, `baseSha`, and `headSha` (`ReviewEvals.cs:19-23`). A GitHub case can pin that range (`#212`).
- The pull-request description is not a field on the case. The pack reads it from the code host (`server/Application/Review/Execution/ReviewWalk.cs:270-272`, `a55a1efa7f8a563464e56a55c12d99fb71d90e79`, GitHub #71). That is point 6's dependency, and it is on master.
- The candidate profile is a named variant plus the start body, not a field named `profile`. The case itself carries `workflowRevisionId` and `cliProfile` (`ReviewEvals.cs:26-32`, `e2ad22e51db088a59979da85942b0f6ec418f0c0`, `04247d40f0d47645c9b7ee95098a69e35a7e2890`). Check set, policy overrides, models, chains, and reviewer routing are the variant applied at start (`server/Application/Review/ReviewEvalService.cs:146-221`, `c88e1e22ef2329f308fa34ed2331a294390ff83a`).
- `mustFind` matches file, line window, extra locations, phrases, any-of phrases, a regular expression, minimum severity, and whether it must be posted (`ReviewEvals.cs:149-185`). Placement is `inline`, `summary`, `posted`, or `below-bar` (`:181-185`). There is no separate embedding matcher. Phrases and the pattern cover "key phrases or a semantic description".
- `mustNotPost` is `ReviewEvals.cs:59-60`.
- Stage expectations: categories and exclusions, change kind, blast-radius bounds, select includes and excludes, candidates, placement, and a verifier outcome (`ReviewEvals.cs:68-101`, scored `:1210-1246`, `471cf8a3da7196552618880fb913384a41e4ad56`). "Verifier must not drop" is `verify` with outcome `kept`. Outcomes are `kept`, `dropped`, `summary-only`, and `unverified` (`server/Application/Review/Execution/ReviewReviewSteps.cs:1433-1443`).
- Budgets that fail the case: `maxPosted` and `maxCostUsd` (`ReviewEvals.cs:78-79`, scored `:1270-1274`).

Open: there is no time budget. Reviewer wall time is recorded as `LatencySeconds` (`ReviewEvals.cs:468-469`, `c19fad89c85a3c4668b7159b6dd52ad04245f511`) and shown on the compare page. A case cannot fail for duration, and a suite start does not stop on time.

## Point 2 — eval runs — open

Met:

- `POST /api/review-evals/runs` (`server/Api/Endpoints/ReviewRunEndpoints.cs:140-141`) starts one dry run per case (`ReviewEvalService.cs:207-221`, `DryRun: true`). The body takes `suite`, and optionally `variant`, `policyOverrides`, `modelCache`, `credentialProfile`, `repeats`, and a template candidate. That is the profile the proposal called `profile`.
- Hosts are `GitHub` and `Local` (`server/Domain/Enums/ReviewEngineEnums.cs:7-11`). A GitHub review uses the server mirror (`docs/features/012-review-engine/getting-started.md` `MirrorRoot`). A dry run records writes and does not send them (`server/Domain/Entities/ReviewEngine.cs:51-54`, `4d24434cc236346e556fa04f1befc3ea2fb6eeb8`).

Open: "in parallel within a budget". `ReviewWorkflowExecutor.RunPendingAsync` claims every runnable review and walks them one after another (`server/Application/Review/ReviewWorkflowExecutor.cs:98-129`). `Review:Executor` has lease and poll settings and no parallelism cap (`server/Application/Settings/ReviewCodeHostSettings.cs:144-158`). `POST /runs` has no suite spend or time ceiling. `maxCostUsd` is scored after the case finishes. The learn A/B path has its own cost caps (`server/Application/Review/Learn/ReviewLearnEvalService.cs:81-88`) and does not apply to an ordinary suite start.

## Point 3 — scoring — met

`ReviewEvals.Score` records pass or fail per expectation, recall on `mustFind`, noise (posted findings that match no `mustFind`), and cost (`ReviewEvals.cs:415-422`, `:596-607`, `:1296-1298`). The eval is the case runs, keyed by the trigger `eval:<id>:<suite>/<case>`, plus the case snapshot (`ff1a25236d41453f40c986ba5738f8b93ecadf2d`). `GET /api/review-evals/runs/{evalId}?baseline=` returns regressions and improvements (`ReviewEvalCaseDiff`, `ReviewEvals.cs:594`). The page `/reviews/evals/:evalId` shows that score and, with `baseline`, the regressions, improvements, and the node trace diff (`client/src/features/review/evals/ReviewEvalPage.tsx:100-109`, `:205-214`; trace diff introduced in `916d93f9b3676edadd64ebd3ddf031672899120e`). Reviewer latency is on the compare page (`client/src/features/review/evals/ReviewEvalComparePage.tsx`). The list page does not start a run or import a case. Point 3 asked for the score and the diff in the UI, which are there.

## Point 4 — gates — open

Met for an upstream layer re-merge (GitHub #68):

- `Review:Layers:MergeEvidence` defaults to false (`server/Application/Settings/ReviewLayerSettings.cs:132-138`, `2e2ccd3304869a5fd46189238f7d335dcd6bccce`).
- When it is on, an auto-approved re-merge waits for the golden-suite comparison and merges only when the decision is `no-regression`. A regression, or evidence that cannot be read, goes to a person (`server/Application/Review/ReviewSourceWatcher.cs:433-483`, `:548-570`).

Met for a learned layer change, which is a later card (GitHub #192, `259367e3bdaff430024a4d00f3c987052c7ea43a`): `ReviewLearnEvalService` replays the golden set plus the proposal's cases and merges or gates on that result (`ReviewLearnEvalService.cs:81-88`). That does not run when an operator edits a check set or a policy by hand.

Open for the activations the proposal named beside that re-merge:

- An instance workflow overlay (GitHub #81) is applied to the next run from `Review:WorkflowOverlayPath`. `server/Application/Review/Workflows/ReviewWorkflowOverlay.cs` has no eval call. `getting-started.md:4365-4396` describes conflict handling and no suite.
- Promoting a check to `active`, or saving a policy, has no switch that requires a passing eval. `getting-started.md:3997-3998` still says those activation gates are not built.

## Point 5 — ground truth import — met

`POST /api/review-evals/suites/{suite}/import` (`ReviewRunEndpoints.cs:142-143`) writes a case from a past run (`ReviewEvalService.ImportRunAsync`, `ReviewEvalService.cs:705-730`, `e2ad22e51db088a59979da85942b0f6ec418f0c0`). Fixed, will-fix, accepted, and other reviewers' findings become `mustFind`. Dismissed findings become `mustNotPost` (`ReviewEvals.FromRun`, `ReviewEvals.cs:1091-1108`). The import reads `ReviewThreadSync.ExternalFlag` (`ReviewEvalService.cs:720`). The getting-started sentence that says this import is not built is stale.

## Point 6 — prerequisite APIs — met

- Dropped and below-bar findings (GitHub #79): `ReviewService.ListDroppedFindingsAsync` (`server/Application/Review/ReviewService.cs:2268-2273`, `14da37a992888956636a7e84512e05e8c5af0cb9`). Placement `below-bar` is an expectation (`ReviewEvals.cs:181-185`).
- Pull-request description in the pack (GitHub #71): `ReviewWalk.PullRequestDescriptionAsync` (`ReviewWalk.cs:270-272`).
- Dry run (GitHub #88): `ReviewRun.DryRun` (`ReviewEngine.cs:51-54`). Every eval case sets `DryRun: true`.

## Overlap and slice

The open remainder lives in `ReviewEvals.cs` (a time budget scored like `maxCostUsd`), `ReviewEvalService.cs` and `ReviewWorkflowExecutor.cs` (suite parallelism and a spend ceiling), workflow-overlay / check / policy activation (an optional passing-eval switch, default off, the same shape as `MergeEvidence`), `ReviewEvalPage.tsx` (show the time budget), and the stale sentence in `getting-started.md:3997-3998`.

That slice does not edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. The import already reads `ReviewThreadSync.ExternalFlag` and does not need a change for this gap. A new route would be added in `ReviewRunEndpoints.cs`, which also holds the CARD-2187 identity routes from `a92b13c5123c4fccd650858173366d0094cbdf84`.

Recommended size: one Plan, then one Code task. The plan decides whether the time budget, the suite ceiling, and the three activation switches ship together, and what "passing" means for the switch. Do not rebuild suites, dry-run start, scoring, the baseline UI, labelled import, variants, or the #68 `MergeEvidence` gate.

## Not done, noted

No product change. The three open clauses above are the remainder.
