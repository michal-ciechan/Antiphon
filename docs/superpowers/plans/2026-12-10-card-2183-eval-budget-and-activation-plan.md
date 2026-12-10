# CARD-2183 eval time budget, suite spend, and activation gate

Task: Plan `a42ccec4`. Branch: `feat/card-task-a42ccec4`, fast-forward only from `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`.
Line numbers below are that commit. Investigation: `b231cf57185e804939605098675a8ed9979dc6a3:docs/investigations/2026-12-10-card-2183-regression-eval-suites.md` (points 3, 5, and 6 are met).
GitHub #94 stays open. This plan is the open remainder only: a per-case time budget, suite parallelism with a spend ceiling, and an optional passing-eval switch. Do not rebuild suite format, dry-run start, scoring, the baseline UI, labelled import, variants, or the #68 `MergeEvidence` gate.

Two slices. The minute floor does not force the split (38 minutes, one Code table). The split is required because the workflow-overlay half of the switch edits methods CARD-2164 is adding, and those methods are not on this master. S1 can land without waiting. S2 starts only after `81837bb701` on `origin/feat/card-task-ee908fba` (plan `docs/superpowers/plans/2026-12-10-card-2164-workflow-overlay-remerge-plan.md`) has landed on the merge base.

TestDesign adopts the single `### Checkpoints` table unless a suffix collision appears. There is one `### Checkpoints` heading. Card platform is Any. `GET /api/runner-defaults` and `GET /api/session-runners` from this runner mirror both refused the connection on `127.0.0.1:17202`. Omit `--runner`. Omit `--platform`.

## Decisions

D-1. A case fails on duration only when it sets `maxLatencySeconds`. The field is optional `double?` `ReviewEvalExpectations.MaxLatencySeconds`, YAML `maxLatencySeconds`, scored in `ReviewEvals.Score` beside `maxCostUsd` (`ReviewEvals.cs:1273-1274`). The check is `latency at most {n}s`. It passes when `ReviewEvalRunState.LatencySeconds` is a number and that number is less than or equal to the bound. It fails when the number is greater, or when it is null (`latency not recorded`). Absent or null means no check, which is today's behaviour. A non-finite value, or a value less than or equal to zero, is a suite field error from `Problems` (`ReviewEvals.cs:753-817`) and `Load` refuses the suite. `softExpect` covers it the same way it covers `maxCostUsd` (the whole block is soft). Rejected: a suite-wide stopwatch that aborts a running case. Rejected: failing a case that records no latency when the case states no bound.

D-2. Latency has one writer. `ReviewEvalService` already measures reviewer wall time (`ReviewEvalService.cs:960-962`) and copies it onto the score after `Score` returns (`:1021`). `Score` cannot see that copy. Before `ReviewEvals.Score` (`:1014`), set `state` with `LatencySeconds` from that dictionary. `Score` copies the state field onto `ReviewEvalCaseScore.LatencySeconds` (`:468-469`). Delete the later assignment. The compare page keeps reading the score field. Rejected: a second check applied only in the service, which the pure `Score` tests would not cover.

D-3. `Review:Evals:MaxConcurrent` is an int, default 1, allowed 1 through 8. `Review:Evals:MaxSuiteUsd` is a nullable decimal, default null. Null means no ceiling. Zero or negative is refused at startup. The section is `ReviewEvalBudgetSettings`, registered beside `ReviewExecutorSettings` (`AntiphonComposition.cs:234`). It is not a key under `Review:Executor`. The executor reads it through a new optional trailing parameter after `triggers` (`ReviewWorkflowExecutor.cs:42-46`). Null options mean the defaults, so existing `new ReviewWorkflowExecutor(...)` calls keep compiling. When `MaxConcurrent` is 1 and `MaxSuiteUsd` is null, `RunPendingAsync` (`:109-129`) is the current `foreach` with no extra query. Rejected: raising `Review:Executor` parallelism for every review. Rejected: a per-request ceiling on `ReviewEvalStartRequest`, because the executor pass would need a new column to remember it.

D-4. Concurrency is per eval, and one pass never walks more than `MaxConcurrent` eval cases at once. Candidates stay oldest-`UpdatedAt` first (`ReviewWorkflowExecutorStore.cs:22-28`, cap `MaxRunsPerPass` of 20). A run with a null `EvalId` is walked alone, as today. Runs that share an `EvalId` may share a window of at most `MaxConcurrent`, and the window stops before a non-eval run. The next window, which may be another eval, starts after that window finishes, so two suites do not stack. Default 1 never enters this loop. Two servers still claim with the conditional update (`ClaimAsync`). Rejected: `MaxConcurrent` per suite with no process cap, which would let two suites walk `2N` cases. Rejected: parallelising non-eval runs.

D-5. Spend is the sum of `ReviewRun.CostUsd` (`ReviewEngine.cs:82-86`) over rows with that `EvalId` whose `Status` is neither `Queued` nor `Running`. Failed, Closed, Approved, and every other terminal status count, including a `SkippedBudget` row, whose writer leaves `CostUsd` at 0. The check is one query immediately before `ClaimAsync`, not the score projection and not `maxCostUsd`. `maxCostUsd` still scores after the case finishes and does not stop the suite. In-flight rows are not in the sum, so a window of N can finish above the ceiling by the cost of those N cases. Nothing already claimed is killed. Comparison is decimal `>=`, with no rounding. Rejected: a reservation equal to `maxCostUsd`, because most cases do not set it and a reservation would skip work that has not spent. Rejected: one pot shared by every in-flight suite. Each `EvalId` has its own sum. Concurrent suites each get the full ceiling value.

D-6. A case at or over the ceiling is not claimed. One conditional update sets `Status` to the new enum member `SkippedBudget`, `Stage` to `Done`, and `UpdatedAt` to now, only while the row is still `Queued`. Zero rows means another server claimed it; leave it. `Score` returns state `skipped-budget` before the expectation loop (`ReviewEvals.cs:1128-1137`), with no checks, recall null, and cost 0. `Passed` stays false because the state is not `scored`. `Summarise` (`:1337-1340`) does not count it as passed, failed, or pending. A new init-only `Skipped` on `ReviewEvalScore` counts it. The status column is already `character varying(32)` (`ReviewEngineModel.cs:395`). `SkippedBudget` is 13 characters. No new column, no new table, no migration, no `Down`. Rejected: reusing `Closed`, which `Score` treats as a finished run and would fail the case's expectations. Rejected: an empty EF migration.

D-7. There is no suite-level cancel. `POST /api/review-runs/{id}/close` (`ReviewService.CloseAsync`, `:1030`) remains the cancel of one case. A Closed case counts its `CostUsd` toward spend and is scored as a finished run, not as `skipped-budget`. Remaining queued siblings still start unless D-5 says otherwise. Restart mid-suite reads the same rows: queued cases are claimed next pass, a fresh Running lease is left, a lapsed lease is reclaimed, and spend is recomputed from terminal `CostUsd`. There is no in-memory counter. Rejected: killing in-flight cases when the ceiling is crossed.

D-8. The activation switch is `Review:ActivationEval:Enabled`, default false, and `Review:ActivationEval:Suite`, default null. Null uses `ReviewLayerSettings.EffectiveEvidenceSuite` (`golden`, `ReviewLayerSettings.cs:120-130`). A set suite must pass the same folder-name check as `EvidenceSuite` (`:248-249`). When the switch is off, no eval starts and the three writes below behave as they do today. This is the same shape as `MergeEvidence` (`:132-138`): off means no eval. Rejected: a clock freshness bound. A comparison of the same bytes stays valid. Rejected: gating `MergeEvidence`, learn A/B, `ReviewWorkflowEditorService.SaveAsync`, or a hand edit of `Review:InstanceChecksPath`.

D-9. Passing means `ReviewLayerCandidateEvals.NoRegression` from the existing `Result` (`ReviewLayerCandidateEvals.cs:99-138`), with `Pending == 0`, no case in state `skipped-budget`, `missing`, or `pending`, the hold's live hash equal to the hash of the bytes that are live at apply time, and the hold's candidate hash equal to the bytes about to go live. A regression, an unscored case, or a live hash that moved rejects the hold and does not write. The candidate is a normal suite start (`ReviewEvalService.StartAsync`, `:123-224`): baseline with no variant, candidate with a variant that carries the pending policy as `policyOverrides`, the drafted checks as `checksFolder`, or the proposed overlay graph as `workflowRevisionId`. Do not call `POST /api/review-evals/layer-candidates`. That route compares a layer bundle SHA. Rejected: editing `ReviewLayerCandidateEvals.Result`. A non-scored case already adds a reason (`:118-119`).

D-10. The hold is one existing `ReviewSourcePinEvent` (`ReviewEngine.cs:712-757`). `SourceName` is `activation-policy`, `activation-checks`, or `activation-overlay` (the column allows 200). `ConfigSha` is the SHA-256 hex of the candidate bytes. `FromSha` is the SHA-256 hex of the live bytes. `ToSha` is `baselineEvalId + ":" + candidateEvalId` (12 + 1 + 12, under 64). `Action` is `Pending`, `Accepted`, or `Rejected`. `Draft` is the candidate payload. `DraftOrigin` is `proposed`. No new column and no migration. The source watcher looks up configured source names only (`ReviewSourcePinStore` filters by name). These three names are not configured sources, and they are not CARD-2164's `workflow-overlay`. Rejected: an in-memory draft like `MergeEvidence`. A restart would lose the payload. Rejected: writing the live policy before the comparison finishes.

D-11. The switch gates three writes, and no others.

- Policy that runs read immediately: `ReviewPolicyService.WriteLayerAsync` only on the branch that calls `store.WriteAsync` when there is no bundle (`ReviewPolicyService.cs:126-129`), and `DeleteLayerAsync` (`:257-263`) when `BundleOf` is null. `ProposeAsync` (`:138-244`) opens a bundle pull request and does not change what runs read. It is not gated.
- Check set: `ReviewSourcePinService.DecideAsync` (`ReviewSourcePins.cs:172-205`) when the action is Accepted, the source mode is not layer, and a flagged output starts with `check:`. The hold is inserted before `pins.AddAsync` and before `watcher.CheckAsync`. Layer re-merge stays on `MergeEvidence`. A file dropped into `Review:InstanceChecksPath` has no write method (`ReviewCheckCatalogue.LoadAsync` only reads) and stays ungated. Do not edit the catalogue, `ReviewCheck`, or `ReviewCheckParser`.
- Workflow overlay: only after CARD-2164. The hook is the moment that plan's `ReviewWorkflowOverlayReMerge.IntakeAsync` or `AcceptAsync` would persist a new effective graph, and the non-rebase clean apply inside `EnsureEffectiveRevisionAsync` after that plan's edit of `:2162-2185` (this master: the method starts at `:2210`). S2 rebases onto that land first. It does not edit `Apply`, `ApplyOverride`, `ApplySet`, `ApplyStack`, `ResolveEffective`, or `SelectIntakeRevisionAsync`.

Each writer gains an optional trailing parameter, null meaning the switch is not consulted. Existing positional constructors keep compiling (`ReviewPolicyService.cs:60-70`, `ReviewSourcePinService.cs:109-117`).

D-12. Advance is `ReviewActivationEvalGate.AdvanceAsync`, called once at the end of `RunPendingAsync` after finding sync (`ReviewWorkflowExecutor.cs:131-140`), on both the default loop and the budget loop. Pending holds whose evals are still running stay pending. No-regression plus matching hashes performs the write and sets `Accepted`. Anything else terminal sets `Rejected` and does not write. Closing a case mid-comparison makes `Result` refuse, so the hold is rejected. The operator starts again. S1 does not add this call.

## Ground truth

| What the card assumes | What the code does | What this plan does |
|---|---|---|
| A case can fail a time budget | `LatencySeconds` is recorded (`ReviewEvals.cs:468-469`, copied at `ReviewEvalService.cs:1021`) and shown on the compare page. `Score` fails `maxPosted` and `maxCostUsd` (`:1270-1274`) and has no latency check | D-1, D-2. The case header shows the recorded seconds |
| Suite cases run in parallel within a budget | `StartAsync` creates every case run immediately (`ReviewEvalService.cs:207-221`). `RunPendingAsync` walks every claimable run one after another (`ReviewWorkflowExecutor.cs:109-129`). `maxCostUsd` is scored after the case finishes | D-3 through D-7. Default 1 and a null ceiling keep the current loop |
| A passing eval can be required before activation | `MergeEvidence` defaults false and gates an upstream layer re-merge (`ReviewLayerSettings.cs:132-138`, `ReviewSourceWatcher.AdvanceEvidenceAsync` `:433-489`). A policy write, a check-source accept, and an overlay apply do not consult an eval. `getting-started.md:3997-3998` still says import and the gates are absent. Import exists (`ReviewRunEndpoints.cs:142-143`) | D-8 through D-12. The switch defaults off. Overlay waits for CARD-2164. The stale import clause is corrected in S1. The gate sentence is corrected in S2 |
| Upstream merge (#68) still needs a gate | `MergeEvidence` is that gate | Left alone |

## Architecture

S1's new seam is the pure `ReviewEvalBudget.Admit(spent, ceiling, concurrent)` in `server/Application/Review/ReviewEvalBudget.cs`. Deletion test: without it, `RunPendingAsync` would inline the decimal comparison and the window size, and the unit test could not fail the comparison without walking a run. The contract that keeps the seam is one admission decision for every eval case. The only caller is `RunPendingAsync`. The default branch does not call it.

S2's new seam is `ReviewActivationEval.Allows` plus `ReviewActivationEvalGate` in `server/Application/Review/ReviewActivationEval.cs`. Deletion test: without it, the policy writer, the source accept, and the overlay intake would each reimplement `NoRegression` and the hash check. The contract that keeps the seam is one admission decision and one advance pass. Callers are `WriteLayerAsync`, `DeleteLayerAsync`, `DecideAsync`, the post-2164 overlay persist, and the one call at the end of `RunPendingAsync`. `ReviewLayerCandidateEvals.Result` stays the comparison.

## Exact behaviour

### S1 — time budget and suite spend

1. A suite file may set `expect.maxLatencySeconds` (and the same key under `softExpect`). `Validate` reports a non-positive or non-finite value as a field error. A case with only that bound is not "no expectations".
2. A scored run whose reviewer fan-out has start and end timestamps fails the check when the seconds are over the bound, and passes when they are under or equal. A scored run with no timestamps fails a stated bound. A run that states no bound is unchanged.
3. With the default settings, one executor pass claims and walks runs exactly as `:109-129` does today.
4. With `MaxConcurrent` above 1 or a ceiling set, the pass still takes the same candidate list. Non-eval runs are walked one at a time. Eval runs of one id are walked in a window of at most `MaxConcurrent`. Before each claim, spend is queried. At or over the ceiling, a still-queued case becomes `SkippedBudget` and is not walked.
5. `GET /api/review-evals/runs/{evalId}` returns `skipped` and each case's existing `latencySeconds`. The eval page badge already prints a non-scored state, so `skipped-budget` shows with no new badge component. The case line gains the seconds. The header gains the skipped tally when it is greater than zero.
6. `getting-started.md:3997-3998` stops saying labelled import is absent. It keeps saying the list page does not start or import, and that a passing eval is not required before activation.

### S2 — activation switch, after CARD-2164

1. Switch off: the three writers do what they do today, and `AdvanceAsync` returns without reading holds.
2. Switch on, at a gated write: do not perform the live write. Insert the `Pending` pin row (D-10), start the baseline and candidate evals (D-9), and return 202 with the hold (`source`, `suite`, `baselineEvalId`, `candidateEvalId`, `state: running`). A second write of the same candidate hash while a hold is `Pending` returns that hold and does not start another pair.
3. The next executor pass advances holds. Matching no-regression applies the stored draft and sets `Accepted`. A regression, a skipped or missing case, an unreadable eval, or a live hash that no longer matches sets `Rejected` and leaves the live bytes in place.
4. `GET /api/review-evals/activation` lists holds newest first. It is on the eval group, immediately after `POST /runs` (`ReviewRunEndpoints.cs:140-141`). It does not touch `GET`/`PUT /api/me/identities` (`:619-628`).
5. The overlay hook is written against the landed `ReviewWorkflowOverlayReMerge` methods, not against this master's `EnsureEffectiveRevisionAsync` body. If that type is absent, S2 stops and reports blocked rather than editing `SelectIntakeRevisionAsync` or `ResolveEffective`.
6. `getting-started.md` then says what the switch gates, and that a hand edit of the instance checks folder and a bundle policy pull request are not gated. `MergeEvidence` stays the upstream-merge gate.

### Failure modes

| Event | Result |
|---|---|
| Cancel one case (`POST .../close`) | That run is Closed. Its cost counts. It is not `skipped-budget`. Siblings continue. An activation comparison that includes it is rejected when it finishes |
| Ceiling crossed by a case already running | That case finishes. Later queued siblings of that eval become `skipped-budget`. Other evals keep their own sums |
| Two suites at once | Each has its own spend sum and the full ceiling. One pass walks at most `MaxConcurrent` eval cases, one eval id per window |
| Process restart mid-suite | Rows remain. The next pass claims queued work, reclaims a lapsed lease, and recomputes spend. Holds remain `Pending` until `AdvanceAsync` |
| Restart mid-comparison | The pin row and the two eval ids remain. Advance applies only on no-regression with hashes that still match |
| Two servers | The claim update and the skip update are conditional. One winner walks or skips |

## What CARD-2164 is reused for

Read `81837bb701:docs/superpowers/plans/2026-12-10-card-2164-workflow-overlay-remerge-plan.md`. S2 reuses these outcomes and does not re-decide them:

- A non-rebased overlay stays on today's `Apply` path (their D-2). S2's hook on that path is only the clean apply that stores a new effective revision.
- A rebased overlay activates only from `IntakeAsync` (mechanical) or `AcceptAsync` (a person). S2 inserts the hold immediately before that persist, after their classifier has already accepted the graph.
- Their audit row uses `SourceName` `workflow-overlay`. S2 uses `activation-overlay` and does not read or write their row.
- Their routes `GET/POST /api/review-workflow-overlay/remerge` stay theirs. S2's route is the eval GET above.
- Do not edit the methods their plan forbids: `Apply`, `ApplyOverride`, `ApplySet`, `ApplyStack`, `ReviewLayerReMerge.DraftAsync`, `ReviewSourceWatcher`, `ReviewSourcePinService.DecideAsync` is edited only for the non-layer check-output branch in D-11, not for layer re-merge. `RefreshAsync`, `RequestRoundAsync`, `DecideAsync` (`ReviewService`), and `SyncThreadsAsync` stay untouched.

The two plans meet at one call: after 2164 has a graph it would pin, S2 asks `ReviewActivationEval.Allows`. Off, 2164 pins as planned. On, S2 holds and 2164's persist runs later from `AdvanceAsync` only when `Allows` is true.

## Slices

### S1 files

New:

- `server/Application/Review/ReviewEvalBudget.cs`. `Admit` returns `Walk` or `Skip`.
- `server/Application/Settings/ReviewEvalBudgetSettings.cs`.
- `tests/Antiphon.Tests/Review/ReviewEvalBudgetTests.cs`.
- `client/src/features/review/evals/ReviewEvalPage.test.tsx`.

Edit:

- `ReviewEvals.cs`: `MaxLatencySeconds` next to `MaxCostUsd` (`:78-79`); `LatencySeconds` on `ReviewEvalRunState` (`:268-275`); the check next to the cost check (`:1273-1274`); the `SkippedBudget` return next to the pending return (`:1132-1133`); `Problems` for a non-positive bound (`:753-817`); `Skipped` on the summary (`:1333-1354`).
- `ReviewEvalService.cs:1014-1024`: copy latency onto the state before `Score`, and stop assigning it after.
- `ReviewEngineEnums.cs:13-24`: `SkippedBudget`.
- `ReviewWorkflowExecutor.cs:98-143`: the default `foreach` stays. The other branch queries spend, admits, skips, and windows. Optional constructor parameter after `triggers`.
- `IReviewWorkflowExecutorStore` and `ReviewWorkflowExecutorStore`: `EvalIdAsync` and `TerminalSpendAsync`. The unit-test fake returns null and 0 so its existing assertions stay valid. `SkipQueuedAsync` is the conditional status update.
- `AntiphonComposition.cs` beside `:234`: bind and `ValidateOnStart` the new section.
- `client/src/api/reviewEvals.ts:35-39`: `latencySeconds` on the case score, and `skipped` on the eval score. The server record already has `latencySeconds`; the page type omitted it.
- `client/src/features/review/evals/ReviewEvalPage.tsx`: export `CaseScore`; at the case line (`:33-35`) add `data-testid="eval-case-latency"` when `latencySeconds` is a number; at the header (`:205-207`) add the skipped tally when `skipped > 0`.
- `docs/features/012-review-engine/getting-started.md`: add `maxLatencySeconds` under the sample at `:3918`, a short paragraph for `Review:Evals:MaxConcurrent` (default 1) and `Review:Evals:MaxSuiteUsd` (default none), and replace `:3997-3998` so labelled import is described as built (`POST /api/review-evals/suites/{suite}/import`) while the list page and the activation gate stay absent.

Do not edit in S1: `ReviewSourceWatcher`, `ReviewPolicyService`, `ReviewSourcePinService`, `ReviewService` intake, `ReviewWorkflowOverlay`, `ReviewLayerCandidateEvals`, `ReviewRunEndpoints.cs` (no new route), the identity routes, or any file in the avoid list below.

Commits: (1) the red tests plus `Admit` forwarding to `Walk` and `Score` still ignoring latency. (2) the production behaviour, client, and the getting-started sentences.

### S2 files

Starts after CARD-2164 is on the merge base. Rebase onto that land before the green commit. On a conflict in `EnsureEffectiveRevisionAsync`, keep 2164's re-merge lines and add only the `Allows` call before the persist.

New:

- `server/Application/Review/ReviewActivationEval.cs`.
- `server/Application/Settings/ReviewActivationEvalSettings.cs`.
- `tests/Antiphon.Tests/Review/ReviewActivationEvalTests.cs`.

Edit:

- `ReviewPolicyService.WriteLayerAsync` (`:126-129`) and `DeleteLayerAsync` (`:257-263`) only, plus an optional trailing constructor parameter.
- `ReviewSourcePins.DecideAsync` (`:172-205`) only for the non-layer `check:` branch, plus an optional trailing parameter after `router`.
- The landed `ReviewWorkflowOverlayReMerge.IntakeAsync` and `AcceptAsync`, at the persist only.
- `ReviewWorkflowExecutor.RunPendingAsync`, one `AdvanceAsync` call after `:140`.
- `AntiphonComposition.cs`: bind the new section.
- `ReviewRunEndpoints.cs` after `:141`: `GET /api/review-evals/activation`, `AllowRepositoryReview`, `no-store`. Do not edit `:619-628`.
- `docs/features/012-review-engine/getting-started.md` gate sentence, `docs/features/012-review-engine/api.md`, and `docs/antiphon-api.md` for that GET.

Commits: (1) red tests plus `Allows` forwarding to true. (2) the gate, the route, and the gate sentence.

### Do not edit (either slice)

`ReviewService.RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`. `ReviewFixVerifier`. `ReviewThreadSync`. `ICodeHost`. `ReviewIdentity*`. `ReviewViewer.cs`. `ReviewStateTemplate.cs`. The `ReviewSelectionSteps` select loop. `RunnerTerminalSession.cs`. `AgentSessionService.cs`. `AgentTaskDispatcher*.cs`. `PhoneHome*`. `HostStats*`. `ReviewCheck`, `ReviewCheckParser`, `ReviewCheckCatalogue`. CARD-2164's forbidden methods, except the persist hook named above and the non-layer branch of `DecideAsync`.

### Red witness

Unlisted. A checkpoint `Expect` cannot record an expected failure. Reason: the production behaviour is not in the red commit. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`. Each witness is `scripts/antiphon build-slot --label <what> --` around the build, then again around the run. `TEMP=/tmp` and `ANTIPHON_LINUX_COMPILER_POLICY=0`. Exit 4 means that witness did not run. Do not retry it unleased or with `--no-slot`.

S1, first failing assertion in `ReviewEvalsTests.C2183_MaxLatencySeconds_fails_when_the_run_is_slower`:

```csharp
score.Checks.ShouldContain(c => c.Expectation == "latency at most 30s" && !c.Passed && c.Detail == "45s");
```

Setup: `ReviewEvals.Parse` of a case whose `expect.maxLatencySeconds` is 30, scored against a `ReviewEvalRunState` with `Status` `Closed` and `LatencySeconds` 45. Today `Score` adds no latency check, so `ShouldContain` fails. The same commit's faster method expects the check passed for 10 seconds; that assertion can pass vacuously until the green commit adds the check, and it is not the red witness. `C2183_Spend_at_the_ceiling_skips_the_next_case` calls `ReviewEvalBudget.Admit(1.5m, 1.0m)` and expects `Skip`. The red forwarder returns `Walk`, so `ShouldBe(ReviewEvalBudget.Skip)` fails.

Client red, `ReviewEvalPage.test.tsx`, renders the exported `CaseScore` with `latencySeconds: 45` and a failing latency check:

```tsx
expect(screen.getByTestId('eval-case-latency')).toHaveTextContent('latency 45s')
```

The node is absent today, so the query throws.

S2, first failing assertion in `ReviewActivationEvalTests.C2183_A_regression_does_not_admit`:

```csharp
ReviewActivationEval.Allows(enabled: true, decision: ReviewLayerCandidateEvals.Regressed, pending: 0, skipped: 0, liveHash: "aa", candidateHash: "bb", holdLiveHash: "aa", holdCandidateHash: "bb").ShouldBeFalse();
```

The red forwarder returns true whenever `enabled` is true. The switch-off method expects `Allows(enabled: false, ...)` to be true and can pass on that forwarder. It is not the red witness.

### Later work this plan does not do

A UI to start a suite or import a case. A gate on `Review:InstanceChecksPath` file drops, on `ProposeAsync`, on GH-62 `SaveAsync`, or on learn proposals. Killing a case that exceeds `maxLatencySeconds` while it is running. A per-start ceiling override. Editing `MergeEvidence`.

## Performance budget

Standards: `docs/test-performance-standards.md` (R1 through R5) and `docs/testing-and-build.md` (checkpoint manifest, CARD-0585 / CARD-0617 / CARD-1720).

No p95 was measured. The figures are provisional until the first green checkpoint receipt (per-test duration, row wall, slot wait, SHA, lane). R5's 2× p95 is not available. Do not set `totalTimeoutMinutes` or `totalTimeoutOverrideReason`. A row over 30 minutes is a Debug task with the receipt, not a raised estimate. The importer floor `max(15, 3 × EstimatedMinutes)` is not this budget.

R3: the three server rows are in-memory. No Postgres clone, no AppHost, no child process in the test body. The client row pays typecheck, lint, and vitest once through `scripts/antiphon test-client`. R4: build and slot wait stay off the test-body clock. Record them from the checkpoint TRX and the `BUILD SLOT` line. Unavailable phases stay unknown.

Ordinary Code floor is the table sum, 38 minutes, if one dispatch ran every row. S1's floor is 26 (CP-1 + CP-2 + CP-3). S2's floor is 12 (CP-4). Derived total for a dispatch that runs all four is `max(30, 2×38+10) = 86` minutes. S1 alone is `max(30, 2×26+10) = 62`. S2 alone is `max(30, 2×12+10) = 34`. Dispatch S1 and S2 as separate Code tasks. `--expect-about` is that floor plus authoring time.

`checkpoints: docs/superpowers/plans/2026-12-10-card-2183-eval-budget-and-activation-plan.md@<full plan commit sha> section "### Checkpoints"`.

Red witnesses are outside the table. Each server witness is provisional 12 minutes (build-dominated), the client witness 6. Three S1 witnesses are 30 together. One S2 witness is 12. They use `build-slot`, native output, and are not checkpoint rows.

Lane: this Linux runner mirror. No `--runner` and no `--platform`. CP-2 reuses CP-1's build (`Build` `CP-1`). CP-4 has its own directory because it runs in a later checkout. `Serial` true. Direct builds use native `bin/` and `obj/` and `scripts/antiphon build-slot`.

```
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2183-eval-budget-and-activation-plan.md --expected-source-sha <full HEAD> --rows CP-1,CP-2,CP-3
```

S2 uses `--rows CP-4` after its green commit. Head mode. The checkpoint tool takes its own slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2183-s1/` | eval-latency | `/*/*/ReviewEvalsTests/(C2183_MaxLatencySeconds_fails_when_the_run_is_slower*)\|(C2183_MaxLatencySeconds_passes_when_the_run_is_faster*)\|(C2183_SkippedBudget_is_not_a_pass_or_a_failure*)` | D-1, D-2, D-6 | all listed, 0 failed | 3 | 12 | true |
| CP-2 | S1 | `CP-1` | eval-budget | `/*/*/ReviewEvalBudgetTests/(C2183_Spend_at_the_ceiling_skips_the_next_case*)\|(C2183_Spend_under_the_ceiling_walks*)\|(C2183_Default_budget_walks_one_run_at_a_time*)` | D-3, D-4, D-5, D-7 | all listed, 0 failed | 3 | 8 | true |
| CP-3 | S1 | n/a | eval-page | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/evals src/features/review/evals/ReviewEvalPage.test.tsx` | D-1 page | `CLIENT TESTS EXIT CODE: 0`; the latency line and the skipped tally | n/a | 6 | true |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2183-s2/` | activation-eval | `/*/*/ReviewActivationEvalTests/(C2183_A_regression_does_not_admit*)\|(C2183_The_switch_off_admits_without_an_eval*)\|(C2183_A_stale_live_hash_does_not_admit*)` | D-8, D-9, D-10, D-11 | all listed, 0 failed | 3 | 12 | true |

## Mutation pack

SourceLanding runs each variant method-scoped with `--treenode-filter "/*/*/ClassName/ExactTestMethod"`. A zero-test result or a build error is not red. Restore every mutation before the next variant.

| PC | Method | Mutation | Fails |
|---|---|---|---|
| PC-1 | `C2183_MaxLatencySeconds_fails_when_the_run_is_slower` | Delete the latency `Add` in `Score` | `ShouldContain` finds no `latency at most 30s` check |
| PC-2 | `C2183_MaxLatencySeconds_passes_when_the_run_is_faster` | Invert the comparison to `>` | The 10s run's check is not passed |
| PC-3 | `C2183_Spend_at_the_ceiling_skips_the_next_case` | `Admit` returns `Walk` when `spent >= ceiling` | `ShouldBe(Skip)` fails |
| PC-4 | `C2183_Spend_under_the_ceiling_walks` | `Admit` returns `Skip` when `spent < ceiling` | `ShouldBe(Walk)` fails |
| PC-5 | `C2183_Default_budget_walks_one_run_at_a_time` | The default branch uses the window of 2 | The second claim is not after the first walk returns |
| PC-6 | `C2183_SkippedBudget_is_not_a_pass_or_a_failure` | `Summarise` counts `skipped-budget` as failed | `Failed` is not 0, or `Skipped` is not 1 |
| PC-7 | `C2183_A_regression_does_not_admit` | `Allows` returns true for `regressed` | `ShouldBeFalse` fails |
| PC-8 | `C2183_The_switch_off_admits_without_an_eval` | `Allows` returns false when `enabled` is false | Today's write would be held |
| PC-9 | `ReviewEvalPage.test.tsx` latency case | Remove `data-testid="eval-case-latency"` | `getByTestId` throws |

## Existing tests and CARD-1782

S1 adds methods to `ReviewEvalsTests` and the new classes `ReviewEvalBudgetTests` and `ReviewEvalPage.test.tsx`. The fake in `ReviewWorkflowExecutorUnitTests` gains the new interface methods returning null and 0. Its existing methods are not checkpoint rows and stay green because the default branch does not call them.

S2 adds `ReviewActivationEvalTests`. No existing MergeEvidence or learn-eval test changes expectation.

No migration. No new route in S1. S2's GET is new. `Skipped` and `latencySeconds` on the eval JSON are additive; `latencySeconds` is already on the server score record. `tests/impacted-classes.json` has no row for `ReviewEvals`, `ReviewEvalService`, `ReviewWorkflowExecutor`, `ReviewPolicyService`, `ReviewRunEndpoints`, or `ReviewEvalPage`. CARD-1782 for this plan: none.

`ReviewEvalsTests` methods that already score `maxCostUsd` behaviour stay green. They are not extra rows.

## Platform, restart, migration

Card platform is Any. This plan does not pin a host and does not name a fleet machine. Checkpoint lane is the Linux runner mirror this task is assigned to.

No migration. No `Down`. Proof: spend and the hold use columns that already exist (`ReviewRuns.CostUsd`, `ReviewRuns.Status` as `character varying(32)`, `ReviewRuns.EvalId`, `ReviewSourcePinEvents` with `SourceName` 200, `ConfigSha`/`FromSha`/`ToSha` 64, `Action` 32, `Draft` unbounded, `DraftOrigin` 16). `SkippedBudget` fits the status column. The settings are configuration, not schema. Do not add an EF migration. If `dotnet ef migrations add` produces an empty migration, delete it and do not commit it. Recipe owner: `docs/database-migrations.md`.

No runner restart. A master land is not activation. With the defaults (concurrency 1, no ceiling, switch off) a replaced process walks and writes as it does today. Setting the keys is an operator configuration change. This plan does not restart that process.

This plan does not add or change a session that waits for input. The activation hold is a database row and an HTTP GET. Nothing here releases a session, and CARD-1083's disabled parking does not gain a deadline.

## Coverage names

The closed behaviour is D-1 through D-12 and the checkpoint `Covers` column. TestDesign may add cases inside these methods. It does not add a second `### Checkpoints` table.
