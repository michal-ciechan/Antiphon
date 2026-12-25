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

Setup: `ReviewEvals.Parse` of a case whose `expect.maxLatencySeconds` is 30, scored against a `ReviewEvalRunState` with `Status` `Closed` and `LatencySeconds` 45. Today `Score` adds no latency check, so `ShouldContain` fails. The same commit's faster method expects the passed check for 10 seconds and for an equal 30 seconds. Those assertions fail on the red commit because the check is absent, and they are not the red witness. A faster assertion that passes while the check is absent is a stub. `C2183_Spend_at_the_ceiling_skips_the_next_case` calls `ReviewEvalBudget.Admit(1.5m, 1.0m)` and expects `Skip`. The red forwarder returns `Walk`, so `ShouldBe(ReviewEvalBudget.Skip)` fails.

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

Ordinary Code floor is the table sum in Verification design: 42 minutes if one dispatch ran every row. S1's floor is 28 (CP-1 14 + CP-2 8 + CP-3 6). S2's floor is 14 (CP-4). Derived total for a dispatch that runs all four is `max(30, 2×42+10) = 94` minutes. S1 alone is `max(30, 2×28+10) = 66`. S2 alone is `max(30, 2×14+10) = 38`. Dispatch S1 and S2 as separate Code tasks. `--expect-about` is that floor plus authoring time. S1 also runs the unlisted model method below (14 minutes), so its dispatch budget is 42 plus authoring.

`checkpoints: docs/superpowers/plans/2026-12-10-card-2183-eval-budget-and-activation-plan.md@<full plan commit sha> section "### Checkpoints"`.

Red witnesses are outside the table. Each server witness is provisional 14 minutes (build-dominated: the census p90 for an `Antiphon.Tests` checkpoint build is 784 seconds), the client witness 6. Three S1 witnesses are 34 together. One S2 witness is 14. They use `build-slot`, native output, and are not checkpoint rows.

Lane: this Linux runner mirror. No `--runner` and no `--platform`. CP-2 reuses CP-1's build (`Build` `CP-1`). CP-4 has its own directory because it runs in a later checkout. `Serial` true. Direct builds use native `bin/` and `obj/` and `scripts/antiphon build-slot`.

```
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2183-eval-budget-and-activation-plan.md --expected-source-sha <full HEAD> --rows CP-1,CP-2,CP-3
```

S2 uses `--rows CP-4` after its green commit. Head mode. The checkpoint tool takes its own slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run.

## Verification design

This section is the verification for the decisions above. It does not replace them. The original cases stay in the methods named for V-1 through V-10. The finished-status repair adds one method to `ReviewEvalsTests` and one to `ReviewEvalBudgetTests`, so CP-1 and CP-2 execute four results. CP-4 still executes three. The client file still contains two tests. There is one `### Checkpoints` heading. Red witnesses stay outside the table. CP-4 is run only after CARD-2164's Code is on the merge base. If `ReviewWorkflowOverlayReMerge` is absent, S2 stops blocked rather than editing a forbidden method.

### Inspection

| Bodies read | Boundary |
|---|---|
| `ReviewEvals.Score` cost check (`ReviewEvals.cs:1273-1274`, `<=`, detail `${run.CostUsd:0.####}`), `SoftPrefix` (`:664`, applied `:1153`), empty-expectation warning (`:879`), `ReviewEvalCaseScore.LatencySeconds` (`:469`). `ReviewEvalRunState` has no `LatencySeconds` yet | D-1, D-2, D-6. V-1, V-2, V-3, R-1, R-2, R-3 |
| `ReviewEvalService.ScoreRunsAsync` measures fan-out wall time (`:960-962`) and assigns `LatencySeconds` on the score after `Score` returns (`:1014` then `:1021`) | D-2. The closed score tests set the state field themselves. G-9 / PC-9 is unbound |
| `ReviewWorkflowExecutor.RunPendingAsync` (`:109-129`) claims then walks one id at a time. The catch still increments `walked`. `IReviewWorkflowExecutorStore` has no spend or skip method yet. `ReviewWorkflowExecutorUnitTests` builds the executor without a budget | D-3 through D-7. V-4, V-5, V-6, R-4, R-5, R-6 |
| `ReviewRunStatus` (`ReviewEngineEnums.cs:13-24`) has no `SkippedBudget`. `ReviewRuns.Status` is `HasConversion<string>().HasMaxLength(32)` (`ReviewEngineModel.cs:395`). `CostUsd` is precision `(18,6)` (`:398`) | D-6. V-3, V-11, R-3, R-11 |
| `ReviewLayerCandidateEvals.Result` (`:104-138`). Pending above 0 returns a null decision. A case whose state is not `scored` adds a reason and yields `Regressed`. `NoRegression` and `Regressed` are the existing constants | D-8, D-9. V-8, V-9, V-10, R-8, R-9, R-10. `Result` stays unedited |
| `ReviewEvalPage.tsx` `CaseScore` is a private function (`:25`). The header (`:205-207`) prints passed, failed, and pending. `reviewEvals.ts` case and score DTOs omit `latencySeconds` and `skipped` | D-1 page, D-6 page. V-7, R-7 |
| `getting-started.md:3918` sample has `maxCostUsd: 0.50` and no `maxLatencySeconds`. `:3961` already documents `POST /api/review-evals/suites/{suite}/import`. `:3996-3998` still says labelled import and the activation gate are absent | S1 sentence V-6 / R-6. S2 sentence V-9 / R-9 |
| `tests/impacted-classes.json` `persistence-model-checks` globs `server/Domain/**`. `contracts` globs `client/src/api/**` and `server/**/*Endpoints*.cs`. `AppDbContextModelTests.Current_model_matches_migration_snapshot` is the model oracle | V-11, R-11, and the named callers below |
| `docs/investigations/2026-11-30-dev-loop-speed.md` checkpoint-build census; `docs/test-performance-standards.md` R5 and R10; `docs/testing-and-build.md` checkpoint schema | The `### Cost` figures |

`ReviewEvalsTests` has no `maxCostUsd` method. The nearest load fixture is `A_misspelt_minSeverity_is_refused_at_load_naming_the_field`. The nearest executor fixture is `ReviewWorkflowExecutorUnitTests`.

### Delivery inventory

S1 adds no queue, no session input, and no UserPrompt. The producer of case runs stays `ReviewEvalService.StartAsync`, which this plan does not change. The executor is the consumer. The persistence boundary is the `ReviewRun` row (`Status`, `CostUsd`, `EvalId`). Recovery is the next pass, which reads those rows again. The receipt is the durable status, `Running` or `SkippedBudget`, observed on the fake as the claim or skip return and the log line that preceded it. A `Sent` frame, a queue insert, and an in-memory counter are not receipts. Busy, already-eligible, and enqueue-failure cases are the fake's scripted candidate list, a row another pass already moved, and a claim or skip that returns 0.

The substitute is one in-memory fake per scenario. It is not Postgres. `TrackedWalkRunAsync` logs `walk <id>` and then throws, so the executor's catch returns before the next iteration. `Claim` logs `claim <id>` and returns 1. `SkipQueued` logs `skip <id>` and returns 1 only while the row is `Queued`. `TerminalSpendAsync` logs `spend <evalId>` and sums `CostUsd` where `ReviewEvalBudget.CountsTowardSpend` is true. `EvalIdAsync` returns the scripted id, or null. Two servers are that fake returning 0. The test then expects no walk. There is no second process.

S2's producer is the gated writer. The destination is one existing `ReviewSourcePinEvent` (`SourceName` `activation-policy`, `activation-checks`, or `activation-overlay`). The closed tests substitute an in-memory hold and a write counter. The real insert is the same binding gap as PC-9: binding required after Code. A rejected hold writes 0 times and stays `Rejected`. An accepted hold writes once and becomes `Accepted`. A disabled `AdvanceAsync` reads no holds, writes nothing, and leaves the hold `Pending`.

| Delivery | Producer and destination | Receipt |
|---|---|---|
| Claim one queued eval run | Executor to the conditional claim update | V-6: null options log `claim`, then `walk`, then the next `claim` |
| Skip a still-queued run at the ceiling | Executor to the conditional skip update | V-4: log `spend`, then `skip`, and no `claim` or `walk` for that id |
| Lost claim or skip | The update returns 0 | V-4: that id has no `walk` |
| Spend before the next claim | `TerminalSpendAsync` for that eval id | V-5: a second `spend` precedes the second `claim` |
| Restart | The next pass reads terminal `CostUsd` | V-4: the second pass skips the sibling after the first pass stored `Closed` cost 1.0 |
| Activation hold | Gated writer, then `AdvanceAsync` | V-8: rejected write count 0; accepted write count 1. V-9: disabled advance leaves the hold `Pending` |

### Proves it works now

Shared recipes. Classification is Unit unless a row says otherwise. Every server test starts zero child processes. No test passes or fails on a wall clock.

Score. `ReviewEvals.Parse` of a case, then `ReviewEvals.Score` with `Run()` overridden to the status and `LatencySeconds`. `Load` and `Validate` use a temp directory, the same shape as `A_misspelt_minSeverity_is_refused_at_load_naming_the_field`. Witness strings are exact: expectation `latency at most 30s` (the integer 30), details `45s`, `10s`, `30s`, or `latency not recorded`, soft expectation `soft: latency at most 30s`.

Executor. Construct `ReviewWorkflowExecutor` the way `ReviewWorkflowExecutorUnitTests` does. Null budget options, or a `ReviewEvalBudgetSettings`. The new fake implements the new store methods. Each scenario uses a fresh fake. `Admit(decimal spent, decimal? ceiling, int concurrent = 1)` so `Admit(1.5m, 1.0m)` compiles.

Document. `File.ReadAllText` after the in-process walk in `SessionRunnerAbsenceEvidenceDocumentationTests.FindRepoRoot` (`AppContext.BaseDirectory` up to `Antiphon.sln`). The test does not start git.

Client. Vitest and jsdom, through `renderWithProviders` (`client/src/test/utils`). `CaseScore` and a sibling `EvalSummary` are exported. Classification is client unit. The file contains two tests.

Model. The existing `AppDbContextModelTests` method. Unit, dummy Npgsql, no connection.

The red commit adds the `SkippedBudget` enum member so the skipped method compiles, leaves `Score` ignoring latency, forwards `Admit` to `Walk`, stubs `Problems()` as empty, and forwards `Allows` to true. The named red witnesses stay the first lines of the slower method, the ceiling method, the latency page test, and the regression method. A faster assertion that passes while the latency check is absent is a stub. The switch-off call can pass on that forwarder and is not the witness.

- V-1: A bound of 30 fails a `Closed` run at 45 seconds. The check expectation is `latency at most 30s`, `Passed` is false, and the detail is `45s`. The returned score's `LatencySeconds` is 45. A null latency fails with detail `latency not recorded`. A `softExpect` of 30 keeps the case `Passed` true, with check `soft: latency at most 30s` not passed. `Problems` and `Load` refuse 0, -1, NaN, and +Infinity on `{name}.expect.maxLatencySeconds` and `{name}.softExpect.maxLatencySeconds` (`ArgumentException.ParamName` is that path). `Validate` of a latency-only case has no warning containing `states no expectations`. Method `C2183_MaxLatencySeconds_fails_when_the_run_is_slower`. CP-1.
- V-2: A run at 10 seconds and a run at 30 seconds each pass, details `10s` and `30s`. A case with no latency bound adds no latency check. Method `C2183_MaxLatencySeconds_passes_when_the_run_is_faster`. CP-1.
- V-3: A `SkippedBudget` row scores state `skipped-budget`, checks empty, recall null, cost 0 when the row's `CostUsd` is 0.25, and `Passed` false. `Summarise` reports passed 0, failed 0, pending 0, and `Skipped` 1. A `Closed` run is scored as a finished run and its state is not `skipped-budget`. `nameof(ReviewRunStatus.SkippedBudget)` has length 13, which is within 32. Method `C2183_SkippedBudget_is_not_a_pass_or_a_failure`. CP-1.
- V-4: `Admit(1.5m, 1.0m)` and `Admit(1.0m, 1.0m)` are `Skip`. The queued sibling is skipped and not claimed. A lapsed `Running` candidate is claimed. The spend sum counts `Closed` and every other status except `Queued` and `Running`, and it excludes the in-flight rows. A second pass, after the first stored `Closed` cost 1.0 against ceiling 1.0, skips the sibling. A `Closed` row is absent from the claim and skip logs, and its cost is inside the sum. A skip or claim that returns 0 leaves that id unwalked. Method `C2183_Spend_at_the_ceiling_skips_the_next_case`. CP-2.
- V-5: `Admit(0.4m, 1.0m)` and `Admit(100m, null)` are `Walk`. Two queued runs under the ceiling, `MaxConcurrent` 2, log `spend`, `claim`, `spend`, `claim`, then the two walks. `new ReviewEvalBudgetSettings()` has `MaxConcurrent` 1 and a null ceiling. `Problems()` names `Review:Evals:MaxConcurrent` for 0 and 9, and `Review:Evals:MaxSuiteUsd` for 0 and -1. It is empty for concurrent 1 and 8 and a null ceiling. Method `C2183_Spend_under_the_ceiling_walks`. CP-2.
- V-6: Null options claim the second run only after the first walk, and they log no `spend`. Three same-eval runs at `MaxConcurrent` 2 claim only two before the first walk. The next eval id is claimed only after that window's walks. A null `EvalId` is walked alone, between the two windows, and it is not spend-queried. The getting-started file contains `POST /api/review-evals/suites/{suite}/import`, says the list page does not start or import, says a passing eval is not required before activation, and does not contain `importing labelled outcomes from past runs`. Method `C2183_Default_budget_walks_one_run_at_a_time`. CP-2.
- V-7: Exported `CaseScore` with `latencySeconds` 45 renders `data-testid="eval-case-latency"` and text `latency 45s`. The node is absent when `latencySeconds` is not a number. Exported `EvalSummary` renders `data-testid="eval-skipped-tally"` and text `2 skipped` when `skipped` is 2, and renders no tally when `skipped` is 0. The badge already prints a non-scored state, so `skipped-budget` adds no badge component. File `client/src/features/review/evals/ReviewEvalPage.test.tsx`. CP-3.
- V-8: `Allows` is false for `Regressed`, for pending 1, and for skipped 1. It is true for `NoRegression`, pending 0, skipped 0, and matching hashes. A rejected in-memory hold writes 0 times and stays `Rejected`. An accepted hold writes once and becomes `Accepted`. `ToSha` is `baselineEvalId + ":" + candidateEvalId` and its length is under 64. Method `C2183_A_regression_does_not_admit`. CP-4.
- V-9: `Allows(enabled: false, ...)` is true. `new ReviewActivationEvalSettings()` has `Enabled` false and `Suite` null. Disabled `AdvanceAsync` reads zero holds, writes zero times, and leaves the hold `Pending`. The getting-started file names `Review:ActivationEval:Enabled` and the three gated writes (a no-bundle policy write, a non-layer `check:` accept, and an overlay persist), says a hand edit of the instance checks folder is not gated, says a bundle policy pull request is not gated, and says `MergeEvidence` stays the upstream-merge gate. Method `C2183_The_switch_off_admits_without_an_eval`. CP-4.
- V-10: Live hash `zz` against hold `aa` is false while the candidate hashes match and the decision is `NoRegression`. A candidate hash mismatch is false while the live hashes match. Method `C2183_A_stale_live_hash_does_not_admit`. CP-4.
- V-11: `AppDbContextModelTests.Current_model_matches_migration_snapshot` reports `HasPendingModelChanges()` false after the enum member is added and no migration is added. Unlisted. Command, after the S1 green commit, native output, no `OutputPath`: `scripts/antiphon build-slot --label c2183-model -- dotnet run --project tests/Antiphon.Server.Persistence.Tests -- --treenode-filter "/*/*/AppDbContextModelTests/Current_model_matches_migration_snapshot"`. Reason: `ReviewEngineEnums.cs` matches the `persistence-model-checks` glob, the closed table has four rows, and this is a different project.

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | V-1's 45-second check failed, and its detail is `45s`. |
| R-2 | V-2's 10-second and 30-second checks passed, and the unbound case has no latency check. |
| R-3 | V-3's summary has failed 0 and `Skipped` 1, and the `Closed` state is not `skipped-budget`. |
| R-4 | V-4's equal spend is `Skip`, the queued sibling is skipped, and the lapsed `Running` row is claimed. |
| R-5 | V-5's null ceiling is `Walk`, and `Problems()` is non-empty for concurrent 0 and 9. |
| R-6 | V-6's null options claim the second run only after the first walk, and the second eval's claim follows the first eval's walks. |
| R-7 | V-7's latency node reads `latency 45s`, and the tally reads `2 skipped`. |
| R-8 | V-8's `Regressed`, pending 1, and skipped 1 are false, and the rejected hold's write count is 0. |
| R-9 | V-9's disabled `Allows` is true, and `Enabled` defaults to false. |
| R-10 | V-10's live mismatch and candidate mismatch are false. |
| R-11 | V-11's model has no pending change. Unlisted, same reason as V-11. |

### Guard inventory

Each guard has one PC. A variant is a second defect of that same PC, not a second map. 42 guards, 42 PCs, no guard mapped twice. PC-9 is mapped and unbound until Code binds it. PC-42 is pending for post-land Mutation and is not executed by this repair. The other 40 of G-1 through G-41 run.

| Guard | Plan boundary | PC |
|---|---|---|
| G-1 | D-1. Over the bound fails, detail `{seconds}s`. | PC-1 |
| G-2 | D-1. Under the bound passes. | PC-2 |
| G-3 | D-1. Equal to the bound passes. | PC-3 |
| G-4 | D-1. A null latency fails, detail `latency not recorded`. | PC-4 |
| G-5 | D-1. An absent bound adds no check. | PC-5 |
| G-6 | D-1. A non-positive or non-finite bound is refused by `Problems` and `Load`. | PC-6 |
| G-7 | D-1. `softExpect` does not fail the case. | PC-7 |
| G-8 | D-1. A latency-only case has no empty-expectation warning. | PC-8 |
| G-9 | D-2. `ScoreRunsAsync` sets `LatencySeconds` on the state before `Score` and does not assign it after. | PC-9 |
| G-10 | D-2. `Score` copies `state.LatencySeconds` onto the case score. | PC-10 |
| G-11 | D-5. `Admit` returns `Skip` when spent is above the ceiling. | PC-11 |
| G-12 | D-5. `Admit` returns `Skip` when spent equals the ceiling. | PC-12 |
| G-13 | D-5. `Admit` returns `Walk` when spent is under the ceiling. | PC-13 |
| G-14 | D-3, D-5. A null ceiling returns `Walk`. | PC-14 |
| G-15 | D-3, D-4. Null options keep today's foreach: the second claim follows the first walk, and there is no spend query. | PC-15 |
| G-16 | D-4. `MaxConcurrent` caps one eval window. | PC-16 |
| G-17 | D-4. The next eval's claim waits until that window's walks return. | PC-17 |
| G-18 | D-4. A null `EvalId` is walked alone, is not spend-queried, and splits the windows. | PC-18 |
| G-19 | D-5. Spend for that eval id is queried immediately before each claim. | PC-19 |
| G-20 | D-6. An over-ceiling queued row is skipped and not claimed. A 0 return is left unwalked. | PC-20 |
| G-21 | D-5. `Queued` and `Running` contribute 0. Every other status contributes `CostUsd`. | PC-21 |
| G-22 | D-5, D-7. A lapsed `Running` row is claimed, not skipped. | PC-22 |
| G-23 | D-7. The next pass reads terminal `CostUsd` from the rows. | PC-23 |
| G-24 | D-6, D-7. `Closed` is scored as a finished run, and its cost is in the sum. | PC-24 |
| G-25 | D-6. `skipped-budget` is not a pass and not a failure, and the summary counts `Skipped`. | PC-25 |
| G-26 | D-3. Defaults are concurrent 1 and a null ceiling. | PC-26 |
| G-27 | D-3. Startup refuses concurrent outside 1..8 and a non-positive ceiling. | PC-27 |
| G-28 | S1 doc. The stale import clause is gone, and the import route stays. | PC-28 |
| G-29 | D-1 page. The case line shows `latency 45s`. | PC-29 |
| G-30 | D-6 page. The header shows the skipped tally when `skipped` is 2. | PC-30 |
| G-31 | D-9. `Regressed` does not admit. | PC-31 |
| G-32 | D-8. The switch off admits, and disabled advance does not touch holds. | PC-32 |
| G-33 | D-9. A live hash mismatch does not admit. | PC-33 |
| G-34 | D-9. A candidate hash mismatch does not admit. | PC-34 |
| G-35 | D-9. Pending above 0 does not admit. | PC-35 |
| G-36 | D-9. Skipped above 0 does not admit. | PC-36 |
| G-37 | D-9. A clean `NoRegression` with clear gates and matching hashes admits. | PC-37 |
| G-38 | D-12. A rejected hold writes nothing. An accepted hold writes once. | PC-38 |
| G-39 | D-8. `Enabled` defaults false and `Suite` defaults null. | PC-39 |
| G-40 | S2 doc. The gate sentence names the three writes and the two ungated paths. | PC-40 |
| G-41 | No migration. The enum member does not of itself pend the model. | PC-41 |
| G-42 | Finished status. `SkippedBudget` stays finished: a head move does not requeue it, a merged or closed PR does not overwrite it, a round is refused, the pruner rule treats it as finished, and the trace feed lists it as finished. | PC-42 |

Binding gaps, mapped above, not extra PCs. PC-9 is unbound: the closed score tests set `LatencySeconds` on the state and stay green if the service copies it only after `Score`. Binding required after Code, per `docs/mechanical-pc-contract.md`: file `ReviewEvalService.cs`, context the fan-out dictionary at `:960-962`, preimage the post-`Score` assignment at `:1021`, assertion that a score from `ScoreRunsAsync` carries those seconds. Do not add a host or Postgres test.

`TerminalSpendAsync` inlines `status != Queued && status != Running` so EF can translate it. It does not call `CountsTowardSpend` inside `Where`. PC-21 is the unit oracle on the fake's sum. A drift between the method and the LINQ stays green on CP-2. Binding required after Code on that LINQ. Same class of gap as PC-9, and not a second PC.

`ValidateOnStart` registration is a reachability limit on G-27. The tests call `Problems()` in process. `AdvanceAsync`'s real pin insert is binding-missing. V-8 executes the pure write counter. A missing case is not a new `Allows` parameter: `Result` already yields `Regressed`, and V-8 covers that decision.

### Positive controls

Code runs the V/R rows only. Review judges this design before land. SourceLanding Mutation runs after land, one variant at a time, method-scoped:

`--treenode-filter "/*/*/ClassName/ExactTestMethod"`

Each cycle is baseline, one compiling defect, the named red, restore, fresh green. Zero tests, a compile error, or an extra failed method is not red. Restore every mutation before the next. Same-file cycles stay serial. One cycle at a time on a busy host: two warm server cycles are 32 minutes and are a Debug task until a receipt shows a phase under 7 minutes. Client mutation uses `scripts/antiphon test-client` with `-t '<name>'`. The old nine-row sketch is not a second pack. Those rows are PC-1, PC-2, PC-11, PC-13, PC-15, PC-25, PC-31, PC-32, and PC-29. The old sketch's PC-9 was the page test. This plan's PC-9 is the unbound service copy.

Assertion order is what makes each variant fail at its own line while the earlier lines still pass. The first lines that stay the red witnesses are PC-1, PC-11, PC-29, and PC-31.

Slower method: PC-1, PC-10, PC-4, PC-7, PC-6 (0, then -1, then NaN, then +Infinity), PC-8. Faster method: PC-5, PC-2, PC-3. Skipped method: PC-24, the skipped-budget shape including cost 0, the enum length, PC-25. Ceiling method: PC-11, PC-12, PC-21 (`Queued`, then `Running`, then `Closed`), PC-20's skip, PC-20's 0 return, PC-22, PC-23, then the `Closed` log reachability for G-24. Under method: PC-13, PC-14, PC-19, PC-26, PC-27 (concurrent 0, concurrent 9, ceiling 0, then empty for 1, 8, and null). Default method: PC-15, PC-16, PC-17, PC-18, PC-28. Latency test: PC-29, then the absent node. Tally test: PC-30, then the absent tally. Regression method: PC-31, PC-35, PC-36, PC-37, PC-38 reject, PC-38 accept. Switch method: PC-32, the disabled-advance idle lines, PC-39, PC-40. Stale method: PC-33, PC-34.

| PC | Variant | Case | Defect | Reachability | Oracle |
|---|---|---|---|---|---|
| PC-1 | delete-add | V-1 | Delete the latency `Add` in `Score`. | `Closed`, bound 30, latency 45. | Slower method: no check with expectation `latency at most 30s`, `Passed` false, and detail `45s`. |
| PC-2 | invert-gt | V-2 | Pass only when latency is greater than the bound. | Latency 10, bound 30. | Faster method: the 10-second check is not passed. |
| PC-3 | invert-lt | V-2 | Pass only when latency is less than the bound. | Latency 30, bound 30. The 10-second check still passes. | Faster method: the 30-second check is not passed. |
| PC-4 | null-passes | V-1 | Treat a null latency as a pass. | Bound 30, `LatencySeconds` null. The 45-second check still fails. | Slower method: the detail is not `latency not recorded`. |
| PC-5 | absent-adds | R-2 | Add the latency check when the bound is absent. | A case with no `maxLatencySeconds`. | Faster method, first assertion: a latency check is present. |
| PC-6 | drop-bound | V-1 | Delete the `Problems` bound check. | Value 0, then -1, NaN, and +Infinity. | Slower method: `Problems` is empty for 0. |
| PC-7 | ignore-soft | V-1 | Ignore `allSoft`. | `softExpect.maxLatencySeconds` 30, latency 45. | Slower method: the case `Passed` is false, or the check is not `soft: latency at most 30s`. |
| PC-8 | keep-warning | V-1 | Keep the empty-expectation warning for a latency-only case. | `Validate` of that case. | Slower method: a warning contains `states no expectations`. |
| PC-9 | assign-after | D-2 | Move the latency assignment back to after `Score`. | Unbound. Closed score tests set the state field and stay green. | Binding required after Code. No closed-row execution. |
| PC-10 | drop-copy | V-1 | Leave the score's `LatencySeconds` null while the check is still added. | The 45-second check still fails. | Slower method: `score.LatencySeconds` is not 45. |
| PC-11 | walk-over | V-4 | `Admit` returns `Walk` when spent is above the ceiling. | `Admit(1.5m, 1.0m)`. | Ceiling method, first line: the result is not `Skip`. This is the S1 budget red witness. |
| PC-12 | walk-equal | V-4 | Compare with `>` so equality walks. | `Admit(1.0m, 1.0m)`. `Admit(1.5m, 1.0m)` still skips. | Ceiling method: the equal call is not `Skip`. |
| PC-13 | skip-under | V-5 | `Admit` returns `Skip` when spent is under the ceiling. | `Admit(0.4m, 1.0m)`. | Under method: the result is not `Walk`. |
| PC-14 | null-is-zero | V-5 | Treat a null ceiling as 0. | `Admit(100m, null)`. The 0.4 call still walks. | Under method: the null-ceiling call is not `Walk`. |
| PC-15 | window-two | V-6 | The null-options branch uses a window of 2. | Two runs, null options. | Default method: the second `claim` is not after the first `walk`, or a `spend` line is present. |
| PC-16 | take-all | V-6 | The window claims every same-eval candidate. | Three runs, one eval id, `MaxConcurrent` 2, null ceiling. | Default method: the third `claim` precedes the first `walk`. |
| PC-17 | span-evals | V-6 | One window spans two eval ids. | Two runs of eval A and one of eval B, `MaxConcurrent` 2. | Default method: B's `claim` precedes A's walks. |
| PC-18 | fold-null | V-6 | Fold a null `EvalId` into the preceding window. | Order A, null, A2, `MaxConcurrent` 2. | Default method: the null id's `claim` precedes A's `walk`. |
| PC-19 | spend-once | V-5 | Query spend once and reuse it for the later claim in the window. | Two queued runs, `MaxConcurrent` 2, ceiling above both. | Under method: the second `spend` is missing before the second `claim`. |
| PC-20 | claim-instead | V-4 | Call `Claim` instead of `SkipQueued`. | Spent 1.0, ceiling 1.0, one queued sibling. | Ceiling method: the log contains `claim` for that sibling. |
| PC-20 | walk-on-zero | V-4 | Walk the id when skip returns 0. | The same sibling, and the fake returns 0. | Ceiling method: that id has a `walk` line. |
| PC-21 | queued-counts | V-4 | `CountsTowardSpend(Queued)` returns true. | Direct call, then the fake sum. | Ceiling method: `CountsTowardSpend(Queued)` is true. |
| PC-22 | skip-lapsed | V-4 | `SkipQueued` the lapsed `Running` candidate. | A `Running` row older than the lease, at the ceiling. | Ceiling method: that id is skipped. |
| PC-23 | reuse-sum | V-4 | Reuse the first pass's sum. | First pass stores `Closed` cost 1.0. Ceiling 1.0. Sibling still queued. | Ceiling method: the second pass claims the sibling. |
| PC-24 | close-skips | V-3 | `Score` returns `skipped-budget` for `Closed`. | A `Closed` run with expectations. | Skipped method: the state is `skipped-budget`. |
| PC-25 | count-failed | V-3 | `Summarise` counts `skipped-budget` as failed. | One skipped-budget case. The shape assertions, including cost 0 against row cost 0.25, still pass. | Skipped method: `Failed` is not 0, or `Skipped` is not 1. |
| PC-26 | default-two | V-5 | Default `MaxConcurrent` is 2. | `new ReviewEvalBudgetSettings()`, after an executor scenario that passes its own settings. | Under method: `MaxConcurrent` is not 1. |
| PC-27 | concurrent-0 | V-5 | Delete the low bound. | `Problems` for concurrent 0. | Under method: the list is empty. |
| PC-27 | concurrent-9 | V-5 | Delete the high bound. | Concurrent 0 still refused. Concurrent 9. | Under method: concurrent 9 returns an empty list. |
| PC-27 | ceiling-0 | V-5 | Delete the ceiling check. | Concurrent 0 and 9 still refused. Ceiling 0. | Under method: ceiling 0 returns an empty list. |
| PC-28 | restore-stale | V-6 | Restore `importing labelled outcomes from past runs` and drop the import route. | Read `getting-started.md` after the executor assertions. | Default method: the route is absent, or the stale clause is present. |
| PC-29 | drop-testid | V-7 | Remove `data-testid="eval-case-latency"`. | `CaseScore` with `latencySeconds` 45. | The latency test's `getByTestId('eval-case-latency')` throws. |
| PC-30 | hide-tally | V-7 | Render no skipped tally when `skipped` is 2. | `EvalSummary` with `skipped` 2. The latency test still passes. | The tally test's `getByTestId('eval-skipped-tally')` throws. |
| PC-31 | admit-regressed | V-8 | `Allows` returns true for `Regressed`. | The red-witness argument list. | Regression method, first line: the result is true. This is the S2 red witness. |
| PC-32 | refuse-off | V-9 | `Allows` returns false when `enabled` is false. | `Allows(enabled: false, ...)` with a `Regressed` decision. | Switch method: the result is false. |
| PC-33 | ignore-live | V-10 | Ignore the live-hash comparison. | Live `zz`, hold live `aa`, `NoRegression`, candidate hashes match. | Stale method: the result is true. |
| PC-34 | ignore-candidate | V-10 | Ignore the candidate hash. | Live hashes match. Candidate `bb`, hold candidate `cc`. The live-mismatch call still returns false. | Stale method: the candidate mismatch returns true. |
| PC-35 | ignore-pending | V-8 | Ignore `pending`. | `NoRegression`, pending 1, hashes match. The `Regressed` call still returns false. | Regression method: the result is true. |
| PC-36 | ignore-skipped | V-8 | Ignore `skipped`. | `NoRegression`, skipped 1, pending 0, hashes match. | Regression method: the result is true. |
| PC-37 | refuse-clean | V-8 | Return false whenever `enabled` is true. | Clean `NoRegression`, pending 0, skipped 0, matching hashes. The refusal calls still return false. | Regression method: the clean call is false. |
| PC-38 | write-on-reject | V-8 | Write the draft when the hold is rejected. | In-memory hold, decision `Regressed`. | Regression method: the write count is not 0. |
| PC-38 | skip-write | V-8 | Skip the write when the hold is accepted. | The reject assertion still sees write count 0. | Regression method: the accepted write count is not 1. |
| PC-39 | default-on | V-9 | Default `Enabled` is true. | `new ReviewActivationEvalSettings()`. | Switch method: `Enabled` is true. |
| PC-40 | leave-s1-sentence | V-9 | Leave the S1 sentence and do not name the three gates. | `Allows(enabled: false)` is still true. | Switch method: the file does not name `Review:ActivationEval:Enabled` and the three writes. |
| PC-41 | pend-model | V-11 | Add a mapped property on `ReviewRun` and add no migration. | The existing model method. Unlisted. | `HasPendingModelChanges()` is true. |
| PC-42 | omit-finished | finished status | Omit `SkippedBudget` from the finished-status rule (refresh early return, poller settled filter, `RequestRoundAsync`, `ReviewRunActivityRule`, and the trace feed). | A walked `SkippedBudget` run. Pending. Not executed by Code. | `C2183_SkippedBudget_stays_finished_when_the_head_moves_or_the_pr_ends` or `C2183_SkippedBudget_is_finished_for_the_pruner_and_the_trace`: the status changes, the executor is woken, `RunsRefreshed` is not 0, the round is not refused with `review_run_finished`, Score state is not `skipped-budget`, the activity rule treats it as active, or the trace feed omits it from finished runs. |

The enum-length assertion and the `Closed` claim/skip absence are reachability inside G-25 and G-24. They are not extra PCs. PC-27's three variants and PC-38's two variants and PC-20's two variants are one map each.

### Out of scope

A UI to start a suite or import a case. A gate on an `Review:InstanceChecksPath` file drop, on `ProposeAsync`, on GH-62 `SaveAsync`, or on learn proposals. Killing a running case that exceeds `maxLatencySeconds` or the ceiling. A per-start ceiling override. Editing `MergeEvidence` or `ReviewLayerCandidateEvals.Result`. CARD-2164's forbidden methods, except the persist hook and the non-layer `DecideAsync` branch. Suite format, dry-run start, scoring besides the new check, the baseline UI, the labelled-import implementation, variants, and the #68 `MergeEvidence` gate. `ContractSnapshotTests` stays unlisted unless a review-eval snapshot actually drifts: it is selected by the `contracts` glob, it has no review-eval snapshot, and it boots a real host. Two servers stay the fake returning 0.

### Existing tests affected

CARD-1782 selects globs, not class-name rows. The plan's earlier "none" claim is the wrong inventory. Name these classes. They stay out of the closed table unless one goes red, and then the run is unlisted with the reason.

- `ReviewEvalsTests`. Existing methods stay green because a case with no latency bound gains no latency check. There is no `maxCostUsd` method to extend.
- `ReviewWorkflowExecutorUnitTests`. The fake gains the new methods, returning null and 0. Existing call lists stay exact because null options do not call them. If a default-branch edit calls them, run that class once, unlisted, with that reason.
- `AppDbContextModelTests` and `SessionTranscriptSummaryMigrationInvariantTests`, because `server/Domain/Enums/ReviewEngineEnums.cs` matches `persistence-model-checks`. V-11 runs the one model method. The transcript class reads `SessionTranscriptSummary` only and stays green.
- `ContractSnapshotTests`, because `client/src/api/reviewEvals.ts` and S2's `ReviewRunEndpoints.cs` match `contracts`. No method mentions a review eval. Run it only if a snapshot drifts.
- `ReviewLayerCandidateEvalTests` and `ReviewLayerReMergeTests`. No expectation change. S2 does not change `MergeEvidence` or learn-eval expectations.

### Checkpoints

One isolated build and one exact filter per row. CP-2 reuses CP-1's build. Both rows have `After` `S1`. CP-4 has its own directory because it runs in a later checkout. `Serial` is true. `Min` is the TUnit executed-result floor. There are no `[Arguments]` rows. CP-1 and CP-2 are `Min` 4 because the finished-status repair added one method to each class (`C2183_SkippedBudget_stays_finished_when_the_head_moves_or_the_pr_ends` and `C2183_SkippedBudget_is_finished_for_the_pruner_and_the_trace`) and the closed selection has to count them. CP-4 stays `Min` 3. The client row has no TRX. `Build`, `Group`, and `After` are unchanged. The CP-1 and CP-2 filters name the new methods. `Covers` is the V/R union. The four rows together cover V-1 through V-10 and R-1 through R-10. V-11 and R-11 stay outside that union for the reason on V-11. Do not add a fifth row. Do not put an expected failure in `Expect`. There is one `### Checkpoints` heading.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2183-s1/` | eval-latency | `/*/*/ReviewEvalsTests/(C2183_MaxLatencySeconds_fails_when_the_run_is_slower*)|(C2183_MaxLatencySeconds_passes_when_the_run_is_faster*)|(C2183_SkippedBudget_is_not_a_pass_or_a_failure*)|(C2183_SkippedBudget_stays_finished_when_the_head_moves_or_the_pr_ends*)` | V-1, V-2, V-3, R-1, R-2, R-3 | all listed, 0 failed | 4 | 14 | true |
| CP-2 | S1 | `CP-1` | eval-budget | `/*/*/ReviewEvalBudgetTests/(C2183_Spend_at_the_ceiling_skips_the_next_case*)\|(C2183_Spend_under_the_ceiling_walks*)\|(C2183_Default_budget_walks_one_run_at_a_time*)\|(C2183_SkippedBudget_is_finished_for_the_pruner_and_the_trace*)` | V-4, V-5, V-6, R-4, R-5, R-6 | all listed, 0 failed | 4 | 8 | true |
| CP-3 | S1 | n/a | eval-page | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/evals src/features/review/evals/ReviewEvalPage.test.tsx` | V-7, R-7 | `CLIENT TESTS EXIT CODE: 0`; 2 tests; the latency line and the skipped tally | n/a | 6 | true |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2183-s2/` | activation-eval | `/*/*/ReviewActivationEvalTests/(C2183_A_regression_does_not_admit*)|(C2183_The_switch_off_admits_without_an_eval*)|(C2183_A_stale_live_hash_does_not_admit*)` | V-8, V-9, V-10, R-8, R-9, R-10 | all listed, 0 failed | 3 | 14 | true |

Commands, lane, and head mode are in Performance budget. CP-4 starts only after CARD-2164's Code lands.

### Cost

Ordinary Code floor is the table sum: 14+8+6+14 = 42 minutes if one dispatch ran every row. S1's floor is 28 (CP-1 14 + CP-2 8 + CP-3 6). S2's floor is 14 (CP-4). Derived total for all four rows is `max(30, 2×42+10) = 94` minutes. S1 alone is `max(30, 2×28+10) = 66`. S2 alone is `max(30, 2×14+10) = 38`. Importer row ceilings are `max(15, 3×EstimatedMinutes)`: 42, 24, 18, and 42. CP-1 and CP-4 stay under the 45-minute advisory. Do not set `totalTimeoutMinutes` or `totalTimeoutOverrideReason`.

No p95 was measured for these rows. `docs/investigations/2026-11-30-dev-loop-speed.md` records `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), slot-wait median 45 seconds and p90 421 seconds, and rows of at most 20 tests at about 9 seconds of execution plus about 12 seconds of startup. Fourteen minutes covers that build p90 plus startup and stays under the advisory. It is provisional until the CP-1 receipt. CP-2 stays at 8 because it reuses CP-1's build. CP-3 stays at 6. Slot wait stays outside `EstimatedMinutes`. A granted build over 30 minutes is a Debug task with the receipt. Do not raise the column to absorb it.

V-11 adds 14 provisional minutes to the S1 dispatch, so S1 `--expect-about` is 42 plus authoring. S2 `--expect-about` is 14 plus authoring. The 14 is the same census ceiling, on a different project, and it is not a p95.

R10. Score, executor, document, and model tests start zero child processes. The document walk is in-process and does not start git. The client row pays one `scripts/antiphon test-client` invocation, and each test starts zero further processes. Two servers are the fake returning 0, not a second process. The fake log is the receipt. Pass and fail do not depend on host speed. The seams are `Admit`, `Allows`, `Problems`, and `Score`. The unbound service copy, the store `Where`, the `ValidateOnStart` line, and the real pin insert are the binding gaps under Guard inventory. They are not a missing seam and they do not send this design back to Plan.

Mutation floor, after land. PC-9 does not run until it is bound. The other 40 PCs run. A warm server cycle is 16 minutes (8 red + 8 green) after the census median, not a p95. The first server phase of a pack is the 14-minute cold build.

S1 server PCs are PC-1 through PC-8 and PC-10 through PC-28: 27 PCs. PC-20 has a second variant and PC-27 has two further variants, so the pack is 30 cycles and 60 phases: 14 + 59×8 = 486 minutes. S1 client PC-29 and PC-30 are 4 phases × 6 = 24 minutes. S1 model PC-41 is 2 × 14 = 28 minutes. S1 mutation floor is 538 minutes.

S2 is PC-31 through PC-40: 10 PCs, plus PC-38's second variant, so 11 cycles and 22 phases: 14 + 21×8 = 182 minutes.

Code plus mutation is 42 + 538 + 182 = 762 minutes before slot wait. Green rows stay nine TUnit results and two Vitest tests. Mutation does not shrink because mutants share files, so those cycles stay serial and one lease is taken per build. The saving is the packed green rows: about 40 separate cold builds would be about 560 minutes, and the four rows are 42.

## Mutation pack

SourceLanding runs each variant in the Positive controls table, method-scoped, with `--treenode-filter "/*/*/ClassName/ExactTestMethod"`. A zero-test result or a build error is not red. Restore every mutation before the next variant. PC-9 stays unbound until Code binds it. PC-42 stays pending for post-land Mutation and is not executed by Code. The sketch that used to sit here is the nine rows named in that table's introduction: PC-1, PC-2, PC-11, PC-13, PC-15, PC-25, PC-31, PC-32, and PC-29.

## Existing tests and CARD-1782

S1 adds methods to `ReviewEvalsTests` and the new classes `ReviewEvalBudgetTests` and `ReviewEvalPage.test.tsx`. The fake in `ReviewWorkflowExecutorUnitTests` gains the new interface methods returning null and 0. Its existing methods are not checkpoint rows and stay green because the default branch does not call them.

S2 adds `ReviewActivationEvalTests`. No existing MergeEvidence or learn-eval test changes expectation.

No migration. No new route in S1. S2's GET is new. `Skipped` and `latencySeconds` on the eval JSON are additive; `latencySeconds` is already on the server score record. CARD-1782 matches globs, not those class names. The classes it selects, and the correction to the earlier "none" claim, are in Verification design under Existing tests affected. `ReviewEvalsTests` has no `maxCostUsd` method. Existing score methods stay green because a case with no latency bound gains no latency check. They are not extra rows.

## Platform, restart, migration

Card platform is Any. This plan does not pin a host and does not name a fleet machine. Checkpoint lane is the Linux runner mirror this task is assigned to.

No migration. No `Down`. Proof: spend and the hold use columns that already exist (`ReviewRuns.CostUsd`, `ReviewRuns.Status` as `character varying(32)`, `ReviewRuns.EvalId`, `ReviewSourcePinEvents` with `SourceName` 200, `ConfigSha`/`FromSha`/`ToSha` 64, `Action` 32, `Draft` unbounded, `DraftOrigin` 16). `SkippedBudget` fits the status column. The settings are configuration, not schema. Do not add an EF migration. If `dotnet ef migrations add` produces an empty migration, delete it and do not commit it. Recipe owner: `docs/database-migrations.md`.

No runner restart. A master land is not activation. With the defaults (concurrency 1, no ceiling, switch off) a replaced process walks and writes as it does today. Setting the keys is an operator configuration change. This plan does not restart that process.

This plan does not add or change a session that waits for input. The activation hold is a database row and an HTTP GET. Nothing here releases a session, and CARD-1083's disabled parking does not gain a deadline.

## Coverage names

The closed behaviour is D-1 through D-12. The checkpoint `Covers` column lists the V and R ids in Verification design. Cases stay inside the named methods. There is one `### Checkpoints` table.
