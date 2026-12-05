# CARD-2178 · Gate names on parked Review Engine runs

2026-12-05 · Investigate · Historical mechanism confirmed. The requested run labels and filter are already on master.

## Verdict

The card accurately describes the old list and detail header. The executor knew the gate kind and stored it in the gate row. The run summary omitted it, and the list and header displayed the generic run stage. Master now exposes the stored gate as `openGate` and uses it in the requested views. The server reachable from the worktree reported a build before the fix and returned zero Review Engine runs. The exact dependency-bump PR and the three parked runs in the card remain unverified.

Source examined at the assigned `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5`. Fetched `origin/master` was `b7447ce3e0e5e6ac13b1e5e713319cd8245040f0`. Each of these changes is an ancestor of both.

| Commit | Change |
| --- | --- |
| `9c621f72ebab89d9bb18b3de947e4352eca6a1db` | Added the summary/detail projection and API gate filter. Wired the title into the header, table and board. |
| `56c26128dcb24947c29df323795e6e52e2ceb948` | Added the KPI breakdown, queue and Timeline labels, and the URL-backed gate selector. |
| `7ac3659a7698f752020e481f6389c6f12cd8771b` | Resolved custom gate titles from the run's pinned workflow. |

The board still listed CARD-2178 in Backlog, tracking GitHub #90. Searching the board for `runs parked on a gate` returned CARD-2178 alone. `open gate` returned CARD-2178, CARD-2231 (BYOA context consumes #90) and CARD-0198 (tracker sync). CARD-2214 is the separate simple-change card whose landed batch also carried the custom-title follow-up.

## Where the gate kind was lost

1. The default workflow has separate `human-approve`, `human-review` and `merge-gate` nodes. `GateKindOf` reads the configured kind, or derives approval from the node ID and otherwise uses `ReviewGate`. `GateAsync` creates or reuses a `ReviewGates` row for the run, node and iteration and records the kind, status, owner and opening time. Its waiting output also contains the gate ID. `server/Application/Review/Workflows/pr-review.yaml:35`, `server/Application/Review/Execution/ReviewDecideSteps.cs:319`, `:351`, `:372`, `server/Domain/Entities/ReviewEngine.cs:413`, `server/Infrastructure/Data/ReviewEngineModel.cs:228`.
2. The executor sets the waiting node execution to `Waiting` and the run to `AtGate / HumanGate / Humans`. The stage mapping and re-park path use the same generic stage. `server/Application/Review/ReviewWorkflowExecutor.cs:443`, `:640`, `:651`, `:725`.
3. In the first fix's parent `c03f9fd11970bebcddfc28d64de398e6d643c0b5`, the summary ended at `WaitingOn`, detail carried a separate `Gates` collection, and `StageText` accepted only `stage`. That split produced a generic list and header with a typed gate banner and queue. The list route also lacked the `gate` filter. At that revision, see `server/Application/Review/ReviewDtos.cs:42`, `:67`, `:79`, `server/Api/Endpoints/ReviewRunEndpoints.cs:22` and `client/src/features/review/components/ReviewBadges.tsx:38`.

## What master serves and displays

| Surface | Current behavior and source |
| --- | --- |
| Runs API and detail | The nullable `openGate` carries `id, kind, nodeId, title, assignee, openedAt`. List and detail use the same DTO. The summary selects the newest non-`Done` row. Built-in names cover Merge, Approval, bot-round-limit review, Disputed findings and Learn proposal. A custom review node takes the pinned workflow title or falls back to its node ID. `server/Application/Review/ReviewDtos.cs:78`, `:93`, `:99`, `:117`, `:125`, `server/Application/Review/ReviewService.cs:1945`, `:2086`. |
| Gate filter | `GET /api/review-runs?gate=MergeGate` filters on a non-`Done` gate of that kind. Invalid kinds raise validation. The selector restores from the URL and supplies the matching query parameter. `server/Api/Endpoints/ReviewRunEndpoints.cs:137`, `:495`, `server/Infrastructure/Data/ReviewStore.cs:69`, `client/src/features/review/ReviewRunsPage.tsx:129`, `:148`, `:243`, `client/src/api/reviewEngine.ts:986`. |
| Table, board and detail header | `StageText` renders `At merge gate` or the equivalent title, with an assignee tooltip. Absent gate data yields the old stage display. `At gate` can still appear as a status, and the detail activity also spells out the gate title. `client/src/features/review/components/ReviewBadges.tsx:40`, `client/src/features/review/runs/RunsTable.tsx:99`, `client/src/features/review/runs/RunsBoard.tsx:31`, `client/src/features/review/run/RunHeader.tsx:73`, `client/src/features/review/components/RunActivity.tsx:5`. |
| KPI and drill-down | The card retains the aggregate “Waiting on humans” label and counts gate titles under it. Clicking it filters rows to `waitingOn === 'Humans'`, where the table or board shows each run's gate. The page heading also keeps a generic total for the category. `client/src/features/review/runs/RunsKpiStrip.tsx:32`, `client/src/features/review/runs/runFilters.ts:45`, `:55`, `client/src/features/review/ReviewRunsPage.tsx:209`. |
| Review Queue and gate controls | The queue API includes the row's typed `gate` and a run summary. The queue badge uses the more specific title when the row matches `run.openGate.id`, and uses the row's kind otherwise. The detail banner and decision panel still use kind labels, so a custom `ReviewGate` can read “Review gate” there while the header shows its title. `server/Api/Endpoints/ReviewRunEndpoints.cs:371`, `server/Application/Review/ReviewService.cs:1561`, `:1576`, `client/src/features/review/ReviewQueuePage.tsx:66`, `client/src/features/review/ReviewRunPage.tsx:138`, `client/src/features/review/run/GatePanel.tsx:113`, `client/src/features/review/reviewMeta.ts:144`. |
| Timeline, Trace and BYOA | Timeline uses the title for the matching waiting gate and uses node IDs for other parks. Trace carries the gate kind and node ID in its opening event. BYOA run context includes the open-gate title, kind and ID. `client/src/features/review/run/TimelineTab.tsx:93`, `:164`, `server/Application/Review/ReviewTraceExport.cs:206`, `client/src/features/byoa/pageContexts.ts:28`. |
| Attention | The global Attention projection covers agent/task and operational conditions. The file search for `ReviewRun` or `ReviewGate` in its endpoint, service parts, DTOs and UI returned zero references. Parked PR Review work surfaces in the Review Queue. `server/Api/Endpoints/AttentionEndpoints.cs:15`, `server/Application/Services/AttentionService.cs:217`, `:385`. |
| Notifications | SignalR sends `ReviewRunChanged { runId }` as a cache invalidation, and the client refetches the list, detail, queue and KPIs. Kafka gate events carry kind and node ID. Code-host pending approval and round comments distinguish human approval from human review and give reasons. The merge branch preserves the existing approval and skips the opening announcement. Those two code-host labels also cover other non-merge kinds through the human-review branch. `server/Application/Review/ReviewDtos.cs:593`, `server/Application/Review/ReviewWorkflowExecutor.cs:788`, `client/src/hooks/useSignalRInvalidation.ts:180`, `server/Infrastructure/Data/ReviewOutboxCapture.cs:138`, `server/Application/Review/Execution/ReviewDecideSteps.cs:339`, `:361`, `server/Application/Review/Execution/ReviewGateSummary.cs:54`, `:156`. |

## Scope and remaining uncertainty

- The executor writes the gate. Assign and pass update assignee and status, while decision, close and supersession can mark it `Done`. The title projection is a read of those existing rows and the pinned workflow. Gate decisions use their gate-ID write path. The three landed changes contain zero migration files. `server/Application/Review/ReviewService.cs:467`, `:625`, `:1622`, `:1641`, `:1701`, `:1720`.
- The list filter accepts any non-`Done` matching row, the summary picks the newest non-`Done` row, and the detail controls prefer review, approval or merge kinds. Concurrent transitions between the list and summary reads, or more than one open row, can make those selections diverge. The live probe returned no rows with which to evaluate that edge or the historical PR. `server/Infrastructure/Data/ReviewStore.cs:69`, `server/Application/Review/ReviewService.cs:94`, `:1945`, `server/Application/Review/ReviewDtos.cs:117`, `client/src/features/review/run/gateRules.ts:27`.
- The original enhancement has zero remaining implementation slices. This evidence-only slice has restart designation **none**. Showing the feature on the measured older instance requires a server release and matching client bundle carrying the landed commits. The label feature requires neither a runner update nor a migration. The original PR URL or run ID and that instance's server and client revisions would resolve any claim that the report still reproduces after activation. The operator owns release timing.
- The API guide's DTO example omits `openGate`, and the operator HTTP table omits `gate` even though the Review API route table lists it. The control-panel and code-host label differences above are narrower than the original generic-everywhere symptom. `docs/features/012-review-engine/api.md:74`, `:321`, `docs/ops-http.md:474`.

## Reproduction and verification

Read-only GETs against the worktree's configured Antiphon API on 2026-12-05, using the task header when available.

```text
GET /api/version                           200 version=5c0883bf203d122fdc7d4556e79087af2a683669
GET /api/review-auth/status                200 mode=None, signedIn=false
GET /api/review-runs                       200 total=0
GET /api/review-runs?status=AtGate         200 total=0
GET /api/review-runs?status=AtGate&gate=MergeGate  200 total=0
GET /api/review-runs?gate=NotAGate         200 total=0
GET /api/review-queue                      200 total=0
```

The serving SHA contains the merge-gate workflow and predates the summary/filter fix. Its source list handler has no `gate` parameter and its summary DTO has no `openGate`. The invalid-kind request is a live witness for that API difference. Its zero rows leave the original run and browser bundle unverified. At the serving SHA see `server/Api/Endpoints/ReviewRunEndpoints.cs:21`, `server/Application/Review/ReviewDtos.cs:42`, `:59` and `server/Application/Review/Workflows/pr-review.yaml:37`.

```sh
scripts/antiphon build-slot --label card-2178-open-gate-witness -- scripts/antiphon test-client OpenGateSurfaces.test StageText.test
```

Pinned source `62fa24cd8898b04ed0d1c05c9e1895a82d16fea5`. Slot granted and released. Typecheck and lint both exited 0. Vitest exited 0 with 2 files and 9 passed, 0 failed (16.06 s). The tests verify the missing-payload fallback, merge gate text in the list and detail, KPI counts, a specific Review Queue label, a Timeline park and the URL/API filter. `client/src/features/review/OpenGateSurfaces.test.tsx:40`, `client/src/features/review/components/StageText.test.tsx:6`.

```sh
scripts/antiphon build-slot --label card-2178-api-witness-build -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false --nologo
scripts/antiphon build-slot --label card-2178-api-witness -- dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -- --treenode-filter '/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged)|(An_unknown_gate_filter_is_refused_naming_the_gate_kinds)'
```

The native-output build on the same pinned SHA exited 0 in 11m 39s with 2,568 warnings and 0 errors. The two exact TUnit methods below passed against the isolated Postgres fixture in 1m 07s, with 0 failed and 0 skipped. Both build slots were granted and released. The test run logged connection refusals for the local Kafka broker. Its green assertions cover the HTTP workflow and filter.

The existing first API witness is `ReviewEndToEndApiTests.A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged`. At its first gate it expects `openGate` with `ApprovalGate / human-approve / Approval gate` in the detail and an Approval gate title on the filtered list item. The old detail fails at `GetProperty("openGate")` because the property is absent. `ReviewEndToEndApiTests.An_unknown_gate_filter_is_refused_naming_the_gate_kinds` expects HTTP 422, where the older API gives 200. The existing UI witness `GH90_runs_table_and_board_name_the_gate_and_keep_human_gate_without_one` expects `At merge gate`, where the old component produces `Human gate`. `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:199`, `:212`, `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.GateFilter.cs:12`, `client/src/features/review/OpenGateSurfaces.test.tsx:41`.

## Not done, noted

Follow-up candidates are the API guide omissions and exact titles in the two gate-control badges if the operator wants those surfaces aligned.

Disposition `next: none`. The original enhancement is already on master.
