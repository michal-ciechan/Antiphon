# CARD-2180 dry-run review of a real PR

Date: 2026-12-10. Task c7266619. Read-only compare against fetched `origin/master` `991baa5976d8bc9169e0defc89d4a16b00fbb1c9` (2026-12-10 19:06:45 +0000, `fix(CARD-2226): name the selection language on files.changed`). The brief named `8682a5129e4af9c3f72847bf07b6458f398c0d34`; that commit is an ancestor of this tip. Named tests were read on this tip and were not re-executed.

Card `afa2ce2c-9f93-4ed4-aa95-38e8db025869` is InProgress, High/Normal, external GitHub #88. The public issue page is still OPEN and its title matches the card. Verdict: do not close Done. Points 1, 2 and 4 are met. Point 3 is open.

## 1. `dryRun` on create and in New review — met

`CreateReviewRunRequest.DryRun` defaults false (`server/Application/Review/ReviewDtos.cs` 626-633). `POST /api/review-runs` takes that flag (`server/Api/Endpoints/ReviewRunEndpoints.cs` 254-260). New review sends `dryRun: true` only when the box is ticked (`client/src/features/review/runs/NewReviewModal.tsx` 487-497, 652-676, 806-818).

A dry run still reads the code host. Writes are wrapped: `ReviewWalk.DryRunAware` (`server/Application/Review/Execution/ReviewWalk.cs` 255-260) substitutes `ReviewDryRunCodeHost`, whose reads call the inner host and whose writes only append a `DryRunWriteDto` (`server/Application/Review/ReviewDryRunCodeHost.cs` 18-35, 82-105, 127-130). Kinds recorded: `review` (body and inline comments), `status`, `approve`.

Gates and waits do not park. `GateAsync` returns `Closed` / `would-wait` and opens no gate (`server/Application/Review/Execution/ReviewDecideSteps.cs` 429-436). `WaitAsync` does the same (520-522). Branch maintenance is not entered: `ReviewWorkflowExecutor.RunNodeAsync` stops with `dry-run-complete` (`server/Application/Review/ReviewWorkflowExecutor.cs` 525-528).

Read, not run: `ReviewEndToEndApiTests.A_dry_run_posts_nothing_and_records_the_review_and_statuses_it_would_have_sent` (`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DryRun.cs` 13-43) expects `Closed`, `await-fixes` outcome `would-wait`, `Reviews.Count` 0, `Statuses.Count` 0, one `review` write whose comment contains the finding, and a `status` write. `A_clean_dry_run_stops_at_the_merge_gate_and_can_publish_the_recorded_review_and_approval` (`ReviewEndToEndApiTests.PublishDryRunClaim.cs` 27-46) expects `merge-gate` outcome `would-wait`, `gates` length 0, write kinds `review` and `approve`, and host reviews, approvals, branch updates and merges all 0.

Landed in `4d24434cc236346e556fa04f1befc3ea2fb6eeb8`, which is an ancestor of this master tip.

## 2. Instance or per-repo shadow setting — met

`ReviewPolicySettings.DryRun` (`server/Application/Settings/ReviewPolicySettings.cs` 237-238) and per-repo `ReviewRepoPolicy.DryRun` (522). Merge is `policy.DryRun = entry.DryRun ?? DryRun` (409). `ShadowUntil` is the dated form, on the instance (240-248) and per repo (524), merged at 410. `IsDryRunAt` is `DryRun || utcNow < ShadowUntil` (248). Intake applies it: `request.DryRun || policy.ForRepo(repo).Policy.IsDryRunAt(Now())` (`server/Application/Review/ReviewService.cs` 330-331), and a later policy layer can still force dry (418-424). A dry run is not the PR's open run (329).

Read, not run: `A_repo_with_policy_dry_run_makes_its_runs_dry` (`ReviewEndToEndApiTests.PublishDryRunClaim.cs` 84). `ReviewRepoPolicyTests.ShadowUntil_set_on_the_instance_applies_to_every_repo_unless_a_repo_sets_its_own`. Operator text: `docs/features/012-review-engine/getting-started.md` 1781, 1787, 2084-2093.

`ShadowUntil` landed in `3ce5ab2a1e83f122d4b18bdbf2145d550f863995`, an ancestor of this tip.

## 3. Run page and `GET /api/review-runs/{id}` show the dry run and each node's decision output — open

Dry-run visibility is met. The detail DTO sets `DryRun` and `DryRunWrites` (`server/Application/Review/ReviewService.cs` 3100-3111; `ReviewDtos.cs` 94-95, 173-174). The run header badge is `dry run · N writes held` (`client/src/features/review/run/RunHeader.tsx` 185-199).

Select decisions are only partly on that GET. `NodeDecisionDto.SelectedChecks` is filled by `NodeDecisionFields.SelectedChecks`, which keeps candidates whose `selected` flag is true and copies id, title, layer and derivedFrom (`server/Application/Review/NodeDecisionFields.cs` 180-194). The side panel lists those (`client/src/features/review/run/workflow/NodeSidePanel.tsx` 361-375). Read, not run: `ReviewEndToEndApiTests.Sources.cs` 70 reads `decision.selectedChecks` on the select node. The stored row is the full list: `CheckSelection` keeps probability, selected, reason, and rejected candidates (`server/Application/Review/Execution/ReviewSelectionSteps.cs` 16-32). Those fields are not on `NodeDecisionDto` (`ReviewDtos.cs` 382-389).

The approval verdict is not a structured field on this GET. `ApprovalVerdict` is `Required`, `Reasons`, `NotChecked`, `PolicySource` (`ReviewDecideSteps.cs` 25). `ApprovalRecord.NotChecked` is what bot-approve stores (41, 281, 319-322). `NodeApprovalDto` is rationale, facts and fact notes only (`ReviewDtos.cs` 371). `NodeApprovalFields.Read` never reads `notChecked` (`NodeApprovalFields.cs` 14-37). `git grep NotChecked` on `ReviewDtos.cs` is empty. The words `not checked: ci-green, no-open-human-threads` are asserted only on the bot-approve summary string (`ReviewEndToEndApiTests.cs` 314). The run page shows that summary plus rationale and facts (`NodeSidePanel.tsx` 381-420), not a not-checked field.

Full stored JSON is a different route, GitHub #167: `GET /api/review-runs/{id}/executions/{executionId}/output` (`ReviewRunEndpoints.cs` 318-325). The card names the run page and `GET /api/review-runs/{id}`.

## 4. Publish the recorded review for the same head, without re-running models — met

`PublishDryRunAsync` posts the last recorded review and, with `approve`, the recorded approval, and its comment says no model is re-run (`ReviewService.cs` 1116-1136). `PublishableDryRunAsync` refuses a moved head with `review_dry_run_stale` (1276-1279). The run header button is **Publish dry run** (`RunHeader.tsx` 56). The clean-dry-run test above posts `publish-dry-run?approve=true`, then expects one review and one approval and zero merges, and a second post is 409 `review_dry_run_published`.

`POST /api/review-runs/{id}/promote-dry-run` (`ReviewRunEndpoints.cs` 552; `ReviewService.PromoteDryRunAsync` 1298-1356) is the later GitHub #145 continue-live path. It also posts the recording before re-queueing only the stopping step. The card's "publish now" is the publish route.

Landed in `270759f2bc39600e7805af227e2766054d88659e` (publish) and `fd014d259e726ddc5ba2ea5c21862b37d0d5cf89` (promote). Both are ancestors of this tip. CARD-2217's single-post lock is `ab2814f4d9`, also an ancestor.

## Remaining gap

`GET /api/review-runs/{id}` and the run page do not expose `ApprovalVerdict` (`Required`, `Reasons`, `NotChecked`) as node fields, and they do not expose each select candidate's probability, selected flag and reason. Both are already stored on the node.

## Overlap

The slice does not need `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. `ReviewService.ToDto` already calls `NodeDecisionFields.Read` and `NodeApprovalFields.Read` (`ReviewService.cs` 3140-3148), so `RefreshAsync`, `RequestRoundAsync`, `DecideAsync` and `SyncThreadsAsync` stay untouched. Since the named master SHA, `ReviewSelectionSteps.cs` gained `LanguageOf` for CARD-2226 (three lines on this tip). That helper is not this gap.

## Recommended slice

Small. One plan, then one code task: project `ApprovalVerdict` and each `CheckSelection` (selected, probability, reason, including rejected) onto the existing node DTO and the run-page side panel.

## Not done, noted

Project `ApprovalVerdict.NotChecked` (with `Required` and `Reasons`) and each select candidate's selected flag, probability and reason onto the run-detail node and the run page.

## Next

plan
