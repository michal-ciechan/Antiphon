# CARD-2409 · Gate and approval reasons still name a check by id only

**Open on current master.** All ten acceptance points are unmet. The server still stores gate and approval reasons as strings that keep only the check id, and the client still prints those strings or links the id with no title beside it. GitHub #227 is the same report and is still open. The card should stay open.

Compared `origin/master` `4e3bfb2e7bc5449509b64a46cb2e38272053f4e6` (2026-12-10 20:04:48 +0000, `fix(CARD-2410): refuse an approve that races the bot-round-limit hold`). The brief's pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` is an ancestor, 38 commits behind that tip. The card's cited upstream `300db028cbb5bee3a07d44d5393d5c87a7686a4d` and build `3e309545f3d332a69e986adc21e48a98eb844896` are ancestors too. No commit from `300db028` to `4e3bfb2e` touches the files the card cites. Those files match between this worktree (`041ffe85de1bbfc963018d76d86bb63dcdf6b33b`) and `origin/master`. `ReviewService.cs` does not: this worktree is behind `origin/master` by CARD-2410 (`645a90c720`, `db2feae5c9`, `4e3bfb2e`). Line numbers for that file are from `origin/master`.

No build, test, or browser pass was run. The mechanism is reconstructed from that source.

## Board and GitHub

`scripts/antiphon card get CARD-2409 --board Antiphon` returned the row `d3dc3bf8-931f-4725-a9ad-3a7353ab808b`, column In Progress, importance High, urgency Normal, rank 7, one revision, external `#227`. The acceptance list below is that card text.

GitHub issue #227 (public page, read only) is open, labelled `bug` and `status:backlog`, opened 2026-12-10, with the same body and no comments.

## Mechanism

`NeedsHumanApproval` walks selected checks that have `Id`, `Title` and `Severity` (`server/Application/Review/Checks/ReviewCheck.cs:24-28`) and keeps the id:

- `server/Application/Review/Execution/ReviewDecideSteps.cs:178` appends `$"check {check.Id} requires a human"`.
- `ReviewDecideSteps.cs:210` appends `$"high-severity check {check.Id} was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)"`.
- `ApprovalVerdict.Reasons` is `IReadOnlyList<string>` (`ReviewDecideSteps.cs:25`). The summary is that list joined into one sentence (`ReviewDecideSteps.cs:249`).
- The gate copies those strings onto `ReviewGate.Reasons` (`ReviewDecideSteps.cs:426-453`, `ReviewEngine.cs:696`) and into the wait summary (`ReviewDecideSteps.cs:470`). `GateOutput.Reasons` is the same string list (`ReviewDecideSteps.cs:47`).

`GET /api/review-runs/{id}` projects the execution as `NodeExecutionDto`, whose text is the summary string (`ReviewService.cs:3363-3384`, `ReviewDtos.cs:245-273`). `NodeApprovalFields` reads rationale and facts only (`NodeApprovalFields.cs:26-37`). `ReviewGateDto.Reasons` is `IReadOnlyList<string>` copied straight from the entity (`ReviewDtos.cs:567`, `ReviewService.cs:3426-3434`). The client types match: `reasons: string[]` (`client/src/api/reviewEngine.ts:653`) and `ReviewOpenGateDto` has id, kind, node, title, assignee and opened time (`reviewEngine.ts:177-188`, `ReviewDtos.cs:118-125`).

CARD-2410, which is the tip commit, still writes that string list. `AppendBotRoundLimitReasonAsync` appends `head now {sha}` onto `ReviewGate.Reasons` (`ReviewService.cs:2144-2156`). Its hold predicate ignores the reason string (`ReviewService.cs` comment above `IsBotRoundLimitHold`). That commit does not add check id, title or severity.

`CheckLink` can show a title after the id when `showTitle` is set (`client/src/features/review/checks/CheckLink.tsx:112-134`). `CheckReasonText` calls `CheckLink` with the id only (`CheckLink.tsx:159-163`). `splitCheckReason` matches one whole reason string (`client/src/features/review/checks/checkPaths.ts:17-26`), so a summary that has a prefix, a policy suffix, or several reasons joined by `; ` does not yield a check id.

The PR comment path already links the id and adds the title on first mention (`ReviewCheckLinks.cs:53-58,72-77`). That path parses the string back and looks the title up. It is the surface #202 already covered. It is not one of the ten acceptance points.

## Acceptance

| # | Point | Verdict | Evidence on `4e3bfb2e` |
|---|---|---|---|
| 1 | `needs-human-approval` and `human-approve` executions expose structured reasons (check id, title, severity) on `GET /api/review-runs/{id}` | open | Reasons are strings (`ReviewDecideSteps.cs:25,178,210,249,470`). `NodeExecutionDto` carries `Summary` plus rationale/facts (`ReviewDtos.cs:261-273`, `NodeApprovalFields.cs:37`, `ReviewService.cs:3363-3384`). No structured reason field. |
| 2 | `gates[]` exposes the same structured reasons | open | `ReviewGate.Reasons` is `List<string>` (`ReviewEngine.cs:696`), stored at `ReviewDecideSteps.cs:453`, returned as `IReadOnlyList<string>` (`ReviewDtos.cs:567`, `ReviewService.cs:3432`). CARD-2410 appends another string, `head now {sha}` (`ReviewService.cs:2152-2156`). |
| 3 | Node-panel Executions output shows each check id as `CheckLink` (`/review-checks/{id}?run={runId}`, hover card) with the title after the id | open | Both summary renderers are a `<pre>` (`NodeSidePanel.tsx:215` and `:234-236`). `CheckLink` in that file is the selected-checks list (`:368-369`), not the execution summary. |
| 4 | Gate panel shows the title after each linked check id | open | Each reason goes through `CheckReasonText` (`GatePanel.tsx:126-129`), which renders `CheckLink` without a title (`CheckLink.tsx:162`). |
| 5 | Asks / review queue shows every check reason as a link with its title | open | Only `gate.reasons[0]` is a `CheckReasonText`. Further reasons are a `+N` count. The tooltip is `gate.reasons.join(' · ')` (`ReviewQueuePage.tsx:80-85`). |
| 6 | Run header shows the open gate's reasons, with check links and titles, next to the waiting badge | open | The header badge is `waiting on {label}` (`RunHeader.tsx:216-219`). `openGate` has no reasons (`ReviewDtos.cs:118-125`, `reviewEngine.ts:177-188`). |
| 7 | Review runs list shows the open gate's check reasons as links with titles, or a count whose hover lists them as links | open | List items carry `waitingOn` and `openGate` without reasons (`ReviewDtos.cs:80-83`). The table shows stage text and the waiting badge (`RunsTable.tsx:123,135-137`). The board shows stage text (`RunsBoard.tsx:31`). |
| 8 | `review.gate.opened`, `assigned`, `decided` and `superseded` carry structured reasons, including check id and title | open | One payload is shared: id, node, iteration, kind, assignee, decision, decidedBy, steerPrompt (`ReviewOutboxCapture.cs:161-174`). No reasons. |
| 9 | A server test asserts id, title and severity on the approval and gate outputs, and on the gate event payload | open | Existing tests assert the id string (`ReviewGateSummaryTests.cs:20`, `ReviewEvalCaseFormatTests.cs:90-98`) or the PR-comment link (`ReviewCheckLinksTests.cs:53-58`). `ReviewOutboxNodeEffectsTests.cs:50` asserts the topic name `review-events` for `review.gate.opened`. No test asserts a structured reason. |
| 10 | A client test renders the node panel and finds `check-link-SOME_CHECK` with the title in the Executions output | open | `ReviewCheckPage.test.tsx:92` asserts `check-link-DATA_CHECK` for a bare `CheckReasonText`, not the node panel. `NodeSidePanel.test.tsx:180-213` asserts the approval rationale block. |

## Outside the acceptance list

The `antiphon/approval` pending description still shortens a check reason to `{id} check` (`ReviewGateSummary.cs:181-187`). The card's surface table records that. The acceptance list does not require a change there.

## Overlap with the named in-flight files

The slice edits `ReviewService.cs` only at the gate and execution projections (`ToDto`, `ReviewService.cs:3363-3384` and `:3426-3434`).

`RefreshAsync` (`ReviewService.cs:662`), `RequestRoundAsync` (`:931`), `DecideAsync` (`:2832`) and `SyncThreadsAsync` (`:1987`) do not format check reasons. `RefreshAsync` (`:706`, `:846`) and `RequestRoundAsync` (`:1022`) call `SupersedeGatesAsync`, which appends a plain string onto `ReviewGate.Reasons` (`:915-916`). `DecideAsync` replaces the waiting execution summary with the decision (`:2876`). CARD-2410's `AppendBotRoundLimitReasonAsync` (`:2144-2156`) also appends a plain string, and `RefreshAsync` calls it (`:750`). A parallel structured field can leave those method bodies as they are. CARD-2410 just landed in this file, so a same-file edit is a real collision with that hold.

`ReviewCheck.cs` is read (`:25-28`). The slice does not need to change `ReviewCheck`, `ReviewCheckParser`, `FileConventions` or `ReviewCatalogue`.

`ReviewViewer.Via` is the BYOA suffix on an approval (`ReviewDecideSteps.cs:553`, `ReviewService.cs:2876`). It does not render reasons.

No overlap with `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, or `ICodeHost`.

## Remaining gap

One medium slice, after a plan. The plan decides where the structured reason is stored: on the execution output (`ApprovalVerdict` / `GateOutput`) and projected onto `gates[]` at read time, or also as a new column beside `ReviewGate.Reasons` (`List<string>`, primitive collection, so a column is a migration). Events need the id and title at publish time either way.

Files:

- `server/Application/Review/Execution/ReviewDecideSteps.cs` (build the structured reason next to the existing string)
- `server/Application/Review/ReviewDtos.cs` and `server/Application/Review/ReviewService.cs` projections
- `server/Domain/Entities/ReviewEngine.cs` only if the plan stores the structure on `ReviewGate`
- `server/Infrastructure/Data/ReviewOutboxCapture.cs`
- `client/src/api/reviewEngine.ts`
- `client/src/features/review/run/workflow/NodeSidePanel.tsx`
- `client/src/features/review/run/GatePanel.tsx`
- `client/src/features/review/ReviewQueuePage.tsx`
- `client/src/features/review/run/RunHeader.tsx`
- `client/src/features/review/runs/RunsTable.tsx` and `RunsBoard.tsx`
- `client/src/features/review/checks/CheckLink.tsx` (`CheckReasonText` already sits on `CheckLink`)
- one server test and one `NodeSidePanel` client test, as the last two acceptance points name them

## Remaining uncertainties

No live `GET /api/review-runs/{id}` and no stored gate row were read. The writer and the DTO have no structured field, so a live payload cannot carry id, title and severity until that shape exists. In-flight tasks were not enumerated beyond the file list in the brief.

## Not done, noted

Record each check reason as id, title and severity beside the existing text, and render that through `CheckLink` with the title visible.
