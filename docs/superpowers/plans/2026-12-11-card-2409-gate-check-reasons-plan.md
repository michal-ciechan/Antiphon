# CARD-2409 — Structured check reasons on gate and approval output

Record each check reason as id, title and severity when the approval and the gate are written, and render that title beside a `CheckLink` on the five surfaces that today show a bare id or no reason at all.

## Ground truth

Read at `4e3bfb2e7bc5449509b64a46cb2e38272053f4e6` (`origin/master`, `fix(CARD-2410): refuse an approve that races the bot-round-limit hold`). Investigation `4eedac6c512a5518b47bf8ac894a17621b14f50a:docs/investigations/2026-12-10-card-2409-gate-approval-reasons-bare-check-ids.md` on `origin/feat/card-task-99267576`. Card CARD-2409 (`d3dc3bf8-931f-4725-a9ad-3a7353ab808b`, board Antiphon) is In Progress, High/Normal, rank 7, platform Any, external GitHub #227. The public issue stays open: this plan does not comment, label or close it.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this worktree (connection refused on `127.0.0.1:17202`). This plan names no host and no `--runner`. Checkpoints pass no `--platform`. The card's platform is Any.

| Card / investigation | What this tree does |
| --- | --- |
| Approval and gate reasons are strings that keep only the check id. | `ApprovalVerdict.Reasons` and `GateOutput.Reasons` are `IReadOnlyList<string>` (`ReviewDecideSteps.cs` 25 and 47). `NeedsHumanApprovalAsync` appends `check {id} requires a human` at 178 and `high-severity check {id} was marked unverified ...` at 210. The summary joins those strings at 249. `GateAsync` copies the strings onto `ReviewGate.Reasons` at 453 and into the wait summary at 470. |
| `gates[]` returns that string list. | `ReviewGate.Reasons` is `List<string>` (`ReviewEngine.cs` 696), a `text[]` column. `ReviewGateDto.Reasons` is `IReadOnlyList<string>` (`ReviewDtos.cs` 567). `ReviewService.ToDto(ReviewGate, …)` copies `g.Reasons` at 3432. |
| The run GET's execution is a summary string. | `NodeExecutionDto.Summary` (`ReviewDtos.cs` 261). `ReviewService.ToDto(ReviewNodeExecution)` at 3363-3384 sets it from `ReviewExecutionPreview` and sets `Approval` from `NodeApprovalFields.Read`, which reads rationale and facts only (`NodeApprovalFields.cs` 26-37). |
| The runs list and the header have no reasons. | `ReviewOpenGateDto` is id, kind, node, title, assignee, opened time (`ReviewDtos.cs` 118-125). `SummariesAsync` loads open `ReviewGate` rows and calls `ReviewOpenGateDto.From` (`ReviewService.cs` 3138-3164). It does not load `OutputJson`. |
| Four gate events carry no reasons. | One object: id, node, iteration, kind, assignee, decision, decidedBy, steerPrompt (`ReviewOutboxCapture.cs` 161-174), used for `review.gate.opened`, `assigned`, `decided` and `superseded`. |
| The client prints the string or links the id with no title. | Executions output is a `<pre>` (`NodeSidePanel.tsx` 215 and 234-236). `GatePanel.tsx` 126-129 maps each string through `CheckReasonText`. The queue shows `reasons[0]` plus `+N` (`ReviewQueuePage.tsx` 80-85). The header badge is `waiting on {label}` (`RunHeader.tsx` 216-219). The runs table badge is the waiting label (`RunsTable.tsx` 135-137). The board shows stage text (`RunsBoard.tsx` 31). `CheckLink` can show a title when `showTitle` is set (`CheckLink.tsx` 112-134, default false). `CheckReasonText` does not pass a title (`CheckLink.tsx` 159-163). |
| A later free-text line is appended to the same string list. | `AppendBotRoundLimitReasonAsync` appends `head now {sha}` (`ReviewService.cs` 2144-2156). `SupersedeGatesAsync` appends `superseded: {why}` (`ReviewService.cs` 915-916). The hold predicate ignores the reason text. |
| The PR comment already links the id and adds the title. | `ReviewCheckLinks.cs`. That surface is #202. It is not one of the ten acceptance points. |
| `antiphon/approval` still shortens a check to `{id} check`. | `ReviewGateSummary.cs` 181-187. The acceptance list does not require a change there. |

## Decisions

- **D-1. Store the structured check list in two places, written together, and keep `Reasons` as the string list.** `ApprovalVerdict` and `GateOutput` gain a nullable `CheckReasons` property, serialized into the execution `OutputJson` the same way `Rationale`, `Evaluated` and `Carried` already are. `ReviewGate` gains a nullable `jsonb` column `CheckReasonsJson`, set only when `GateAsync` creates the row, from the same list copied onto `GateOutput`. The string properties `ApprovalVerdict.Reasons`, `GateOutput.Reasons` and `ReviewGate.Reasons` stay `string` lists and stay the sentences clients and `review.needs_human.decided` already read. Rejected: execution JSON only. `SummariesAsync`, `GetQueueAsync` and `ReviewOutboxCapture` already hold the `ReviewGate` row and do not load node `OutputJson`. A read-time join would be a new query of reviewer output on the runs list and the queue, and it would edit `SummariesAsync`, which this card must not touch. Later `assigned`, `decided` and `superseded` events fire when the execution is not in the change tracker. Rejected: a column only. The `needs-human-approval` execution is not the gate row, and the node panel reads `NodeExecutionDto`.
- **D-2. The title and severity are copied off the `ReviewCheck` at the moment the sentence is appended.** The two loops in `NeedsHumanApprovalAsync` already have `check.Id`, `check.Title` and `check.Severity`. The new item stores those three plus a kind. A later rename or deletion of the check file does not change a gate that has already opened. The visible label uses the stored title, so the row still shows it when the hover card's live fetch cannot load the check. Rejected: resolving the title at read time from the catalogue at the run's base SHA. That parses the catalogue on every run GET, queue row and event, and a missing checkout renders a bare id.
- **D-3. The wire object is `{ kind, checkId, title, severity }`.** `kind` is `check-requires-human` or `check-unverified-high`. `severity` is the enum name (`Major`, `Minor`, `Blocker`, `Nit`). `checkId` and `title` are the check's own strings. The sentence stays in the string list. The client pairs a string to an item with the existing `splitCheckReason` token, so the object does not repeat the sentence. Rejected: a 240-character title cap. A cut title is a different sentence from the check, and a gate carries a handful of checks.
- **D-4. The new API name is `checkReasons`, beside the string lists, and it is not a field of `approval`.** CARD-2180's Code (plan `de27eb26f1` on `origin/feat/card-task-a61eead6`, `docs/superpowers/plans/2026-12-10-card-2180-node-decision-output-plan.md`) adds `required`, `reasons`, `notChecked` and `policySource` on `NodeApprovalDto`. Its `approval.reasons` is `ApprovalVerdict.Reasons`, the same string list this card keeps. This card does not add, rename or replace that field, and it does not edit `NodeApprovalFields`. `checkReasons` lives on `NodeExecutionDto` (sibling of `approval`), on `ReviewGateDto` (sibling of `reasons`) and on `ReviewOpenGateDto`. Absent and JSON null both mean the writer did not store a list.
- **D-5. Old rows fall back to today's text. Nothing is rewritten.** A missing `checkReasons` property, a null column, or JSON that does not parse becomes null on the DTO. The API still returns the string list. The client treats null and a missing property as absent and renders what it renders today. An empty array means the new writer ran and recorded no check, which renders the same way. A present item renders a `CheckLink` with `showTitle`. A string the splitter does not recognize, including `head now {sha}` and `superseded: {why}`, stays plain text. No migration backfill, no rewrite of `OutputJson`, no rewrite of `Reasons`.
- **D-6. The four gate events gain `checkReasons` only when the column parses to a list.** The existing properties stay. When the column is null or unreadable, the property is left off the payload, so an old gate's `opened`, `assigned`, `decided` and `superseded` bodies stay the shape they have today. A consumer that reads only those existing properties still sees id, node, iteration, kind, assignee, decision, decidedBy and steerPrompt. These four events have no string `reasons` today, and this card does not add one. A consumer looking for a string list on the event still finds none. The string list that consumer already has is `gates[].reasons` on the API, and `approval.reasons` once CARD-2180 has landed: both remain the sentences, including a later `head now {sha}`. `review.needs_human.decided` already carries that string list (`ReviewWorkflowExecutor.cs` 481-482). This card does not change that event.
- **D-7. One Code task, four named slices, after CARD-2180's Code has landed on master.** The ordinary floor is 40 minutes. Each slice is under 30. The server writer and the five surfaces are one behavior. Dispatch them as one Code task. Do not open a second card to split the client from the server.
- **D-8. No session waits for input.** Parking stays as it is (CARD-1083). No feature flag. A master land does not restart a host.

## Overlap

CARD-2180, after its Code lands, projects `ApprovalVerdict.Reasons` onto `NodeExecutionDto.approval.reasons` as `string[]`, together with `required`, `notChecked` and `policySource`. Those four names are that card's. This card's list is `checkReasons` on the execution, the gate and the open-gate summary. `NodeApprovalFields.Read` is not edited. The execution `ToDto` keeps whatever `NodeApprovalFields.Read(n)` call their Code leaves, and adds one initializer beside it.

Code for this card starts from master only after that Code has landed. This plan is written against `4e3bfb2e`, which does not contain their fields. Expected touch on the files they also edit: `ReviewService.ToDto(ReviewNodeExecution)` (they said they would not edit it; if they did, keep their approval call), `client/src/api/reviewEngine.ts` (they extend `NodeApprovalDto`; this card adds a new interface and three optional properties), and `NodeSidePanel.tsx` (they edit the approval and selection blocks; this card edits `ExecutionOutput`). Their TestDesign being in flight does not unblock this Code. Their unlanded commit `de27eb26f` is not the base.

CARD-2410's `AppendBotRoundLimitReasonAsync` and `SupersedeGatesAsync` keep appending free text to `ReviewGate.Reasons`. They do not write `CheckReasonsJson`. The string list gains `head now {sha}` or `superseded: {why}`. The structured list stays the checks captured at open, which for a bot-round-limit gate is null. The client shows the new sentence as text.

CARD-2164's Code edits overlay methods in `ReviewService.cs`. This card touches two methods there and no others:

- `public static NodeExecutionDto ToDto(ReviewNodeExecution n)` at 3363-3384
- `private ReviewGateDto ToDto(ReviewGate g, GateSubject subject, WorkflowDefinition workflow)` at 3426-3434

Do not edit `AppendBotRoundLimitReasonAsync`, `HoldBotRoundLimitHeadAsync`, `SupersedeGatesAsync`, `SummariesAsync`, `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, or the overlay methods. Do not edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, `ReviewCheckParser`, `ReviewCheckCatalogue`, `CheckPromptPatcher`, `ReviewStateTemplate.cs`, or `ReviewSelectionSteps.cs`. `SelectedChecksAsync` is called as it stands.

## Behaviour

`NeedsHumanApprovalAsync` builds a `List<ReviewCheckReason>` next to `reasons`.

- For each selected check with `RequiresHuman`, it still appends `check {check.Id} requires a human`, and it appends `{ kind: "check-requires-human", checkId: check.Id, title: check.Title, severity: check.Severity.ToString() }`.
- For each selected check with severity at least `Major` that collate left unverified, while `HumanRequiredWhenUnverifiedHighSeverity` is on, it still appends the existing unverified sentence, and it appends kind `check-unverified-high` with that check's id, title and severity name.
- Every other sentence (sticky round, category, blast, size, extension, facts, conceded disputes) stays a string with no structured item.
- The verdict sets `CheckReasons` to that list, including an empty list when no check fired. Existing `new ApprovalVerdict(...)` call sites keep compiling: the property is init-only, like `Rationale`.

`GateReasons` returns the string list it returns today and the check list copied from the previous `GateOutput` and, when the previous node ran `NeedsHumanApproval`, from that verdict. A missing `CheckReasons` on every source leaves the result null. A present list is copied. Strings stay `Distinct()`. Check items are distinct by `(kind, checkId)`.

`GateAsync` writes `Reasons` as today. On the row it creates, it sets `CheckReasonsJson` to the serialized list when the list is non-null, and leaves the column null when the list is null. The `GateOutput` it stores carries the same `CheckReasons` value. An already-open gate is left unchanged, including its column. A dry run stores the list on `GateOutput` and does not insert a gate row. `AnnounceGateAsync` and `ReviewGateSummary` keep receiving the string list.

`ReviewCheckReasonJson` (new, application layer) parses either blob field by field. A missing property, a null, a non-array, or a `JsonException` yields null. An element without a string `checkId` is skipped. `kind`, `title` and `severity` are strings or empty. An empty array yields an empty list.

`ReviewService.ToDto(ReviewNodeExecution)` sets `CheckReasons` from that parser on `OutputJson`. It does not deserialize into `ApprovalVerdict`. `ReviewService.ToDto(ReviewGate, …)` copies `g.Reasons` as today and sets `CheckReasons` from the column. `ReviewOpenGateDto.From` copies the same parsed list onto the summary. `SummariesAsync` is unchanged and already passes the loaded gate into `From`.

`ReviewOutboxCapture` builds the existing anonymous object, serializes it, and adds `checkReasons` only when the column parses to a list. The four event types share that object, so all four carry the list. A parse failure leaves the property off and does not fail the save.

Client, when `checkReasons` is null or missing:

- Executions output stays the summary `<pre>`.
- The gate panel and the queue keep `CheckReasonText` (link, no title).
- The header stays the waiting badge.
- The runs table and the board stay the waiting badge and the stage text.

Client, when `checkReasons` has one or more items:

- Executions output, for every execution, renders a list labelled `Check reasons` above the summary `<pre>`. Each item is a `CheckLink` to `/review-checks/{checkId}?run={runId}` with `showTitle` and the stored title. The `<pre>` stays, so a non-check sentence in the summary remains visible. `showTitle` stays false when the stored title is empty.
- The gate panel renders every string through a line that, when `splitCheckReason` yields a `checkId` present in `checkReasons`, passes that item's title and `showTitle` into `CheckLink`. Any other string, including `head now {sha}`, renders as today's `CheckReasonText`.
- The queue renders every string that way, including those after the first. The `+N` suffix goes away. A free-text string stays text.
- The run header renders each open-gate check reason as that `CheckLink` plus title, next to the waiting badge.
- The runs table and the board show the count of `openGate.checkReasons` and a hover card that lists those links with titles. A null or empty list shows no count.

The hover card is the existing `CheckLink` card. Its body still loads the live check. The stored title is the label, so a deleted check still shows the title it had when the gate opened.

`CheckReasonText` itself stays title-less, so the #202 call sites that pass only a string do not change.

## Files

- `server/Application/Review/Execution/ReviewDecideSteps.cs` — the record, the two loops, `GateReasons`, `GateAsync`.
- `server/Application/Review/ReviewCheckReasonJson.cs` — new parser and serializer.
- `server/Domain/Entities/ReviewEngine.cs` — `ReviewGate.CheckReasonsJson`, next to `Reasons` at 696.
- `server/Infrastructure/Data/ReviewEngineModel.cs` — `jsonb` mapping inside the `ReviewGate` entity block at 586-601.
- `server/Migrations/` — one new migration `AddReviewGateCheckReasons`, scaffolded so its id sorts after `20261210171506_AddReviewViewerIdentities`. Nullable `jsonb` column `CheckReasonsJson` on `ReviewGates`. No data SQL.
- `server/Application/Review/ReviewDtos.cs` — `CheckReasons` init properties on `NodeExecutionDto`, `ReviewGateDto` and `ReviewOpenGateDto`. `ReviewOpenGateDto.From` copies the parsed list.
- `server/Application/Review/ReviewService.cs` — the two `ToDto` methods named above, and no other method.
- `server/Infrastructure/Data/ReviewOutboxCapture.cs` — additive `checkReasons` on the shared gate object, 161-174.
- `docs/features/012-review-engine/kafka-events.md` — the two gate-event rows at 77-78 gain the optional `checkReasons` array.
- `client/src/api/reviewEngine.ts` — `ReviewCheckReasonDto`, and optional `checkReasons` on `NodeExecutionDto`, `ReviewGateDto` and `ReviewOpenGateDto`.
- `client/src/features/review/checks/CheckLink.tsx` — a line helper and a list helper. `CheckLink`'s `showTitle` default stays false.
- `client/src/features/review/run/workflow/NodeSidePanel.tsx` — the list inside `ExecutionOutput` (560-589).
- `client/src/features/review/run/GatePanel.tsx` — 126-129.
- `client/src/features/review/ReviewQueuePage.tsx` — 80-85.
- `client/src/features/review/run/RunHeader.tsx` — beside 216-219.
- `client/src/features/review/runs/RunsTable.tsx` and `RunsBoard.tsx` — a shared count with a hover of links.
- `tests/Antiphon.Tests/Review/Card2409CheckReasonTests.cs` — new.
- `client/src/features/review/run/workflow/NodeSidePanel.test.tsx` — one new test.
- `client/src/features/review/OpenGateSurfaces.test.tsx` — queue, header, table and board.
- `client/src/features/review/run/GatePanel.test.tsx` — new.

## Architecture

The string list remains the sentence store. The new list is the check identity captured with the sentence. Views derive from those two stores. The column is the copy the gate row already in hand can project, so the runs list, the queue and the outbox do not grow a second read. Removing the column would push that read onto `OutputJson` or drop titles from those three callers. The execution property stays because the approval node is not the gate.

## Existing tests affected

Public DTO fields and a migration. Impacted-classes (CARD-1782):

- `migrations` — `server/Migrations/**` and `server/Infrastructure/Data/**/*Model.cs` (`ReviewEngineModel.cs`). Classes include `AppDbContextModelTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, `WholeMigrationHistoryTests`.
- `persistence-model-checks` — `server/Infrastructure/Data/**` and `server/Domain/**`. Classes `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`.
- `contracts` — `client/src/api/**` selects `ContractSnapshotTests` (OptIn E2E). That class does not snapshot `GET /api/review-runs`.

No operation-label, remote-script, or statement-budget row matches. The Code closed list below is the new server class and the client files. The three rows above are the land selection, not Code rows. The scaffold updates `AppDbContextModelSnapshot.cs` with the new column so `AppDbContextModelTests` still matches the model.

The migration is additive and nullable. The previous server does not select the column. An old insert leaves it null. `Down` drops the new column. Production does not run `Down`. Follow `docs/database-migrations.md`: scaffold with `scripts/antiphon build-slot --label migration-scaffold -- dotnet ef migrations add AddReviewGateCheckReasons --project src/Antiphon.Server.Persistence --startup-project server --output-dir ../../server/Migrations`. That scaffold is one unlisted build, reported as schema generation, not a checkpoint row.

## Slices

Counts below are against this base: 24 tests in `NodeSidePanel.test.tsx`, 7 in `OpenGateSurfaces.test.tsx`. After CARD-2180 lands, keep their new tests in the passed count.

### S1 — server red

Add `Card2409CheckReasonTests` only. One method, `Approval_and_gate_outputs_carry_the_check_id_title_and_severity`, `[Category("Unit")]`. No Postgres and no web host.

Stand up an in-memory walk the way `ReviewVerifyUnitsTests` loads one check through the catalogue and `ScriptedCodeHost` (`tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`). One check file: id `SOME_CHECK`, title `The change adds, removes or rewires resources and needs a person`, severity `major`, `requiresHuman: true`. Plant a succeeded select node whose `SelectOutput` selects `SOME_CHECK`. Plant a succeeded `NeedsHumanApproval` node whose stored `ApprovalVerdict.Facts.HeadSha` equals the walk head, so `FactsAsync` does not resolve facts. `ConcededDisputesAsync` returns 0. `ListChangedFilesAsync` returns an empty list. `Run.EffectivePolicy` may be the default `ReviewPolicySettings`: `HumanRequiredWhenUnverifiedHighSeverity` stays true with no collate unverified list, and an empty diff is not `L` or `XL`. Register `IOptions<ReviewPolicySettings>` for a run whose stamp does not supply a policy. Do not edit `ReviewSelectionSteps` or `ReviewCheckCatalogue`.

Call `ReviewDecideSteps.NeedsHumanApprovalAsync`. Serialize `NodeResult.Output` with `ReviewWalk.ToJson`. The first assertion, and the one that fails on this base, is:

```csharp
using var approval = JsonDocument.Parse(ReviewWalk.ToJson(result.Output!));
approval.RootElement.TryGetProperty("checkReasons", out _).ShouldBeTrue();
```

Actual is false: the stored verdict has `reasons` and no `checkReasons`. If the fixture throws before that line, the throw is not the witness. Adjust the fixture until that assertion is the failure. Commit and push S1 before CP-1.

### S2 — server green

Implement D-1 through D-6 on the server, plus the kafka-events rows. Extend the S1 method so the item at `checkReasons[0]` has `kind` `check-requires-human`, `checkId` `SOME_CHECK`, `title` `The change adds, removes or rewires resources and needs a person`, and `severity` `Major`. Call `GateAsync` on that walk with a host whose status and comment calls succeed without a network. The stored `GateOutput.CheckReasons` has the same item. Add the created `ReviewGate` to the in-memory context `ReviewOutboxNodeEffectsTests` already uses (`CreateContext` stays private; copy the small helper into the new file). Capture. `review.gate.opened` has `checkReasons[0]` with that id, title and severity. On the same tracked gate, set an assignee and capture (`assigned`), set `Decision` and capture (`decided`), then set `Status` to `Done` with `Decision` null and capture (`superseded`). All three payloads carry the same `checkReasons[0].checkId`.

Add `Free_text_reasons_stay_on_the_string_list`. A gate whose `Reasons` are `check SOME_CHECK requires a human` and `head now abcdef0`, and whose `CheckReasonsJson` is the SOME_CHECK object, captures an opened event whose `checkReasons` has only that check. The payload has no `reasons` property. `gate.Reasons` is unchanged and still contains `head now abcdef0`. A `NodeExecutionDto` projected from an `ApprovalVerdict` serialized without `checkReasons` has `CheckReasons` null and does not throw. A gate with a null column omits `checkReasons` on the event. Commit and push S2 before CP-2. The migration scaffold is the unlisted build named above, in this slice, before the green row. The same two methods carry the extra assertions in Verification design (the sibling clause of V-1, V-3's `superseded:` sentence, V-9, V-10, V-11). Do not add a third method.

### S3 — client red

Add one test to `NodeSidePanel.test.tsx` and nothing else. `shows a check link and its title in the Executions output` renders a `needs-human-approval` execution whose summary is `A human must approve: check SOME_CHECK requires a human (policy: instance)` and whose `checkReasons` is one item, id `SOME_CHECK`, title `The change adds, removes or rewires resources and needs a person`, severity `Major`. The first failing assertion, before the panel change, is `getByTestId('check-link-SOME_CHECK')`, which throws because the summary is a `<pre>`. Commit and push S3 before CP-3. The 24 existing tests still pass.

### S4 — client green

Implement the client half of D-3 through D-5. The S3 test's title is that sentence plus ` <b>not-html</b>` (V-12). It finds `check-link-SOME_CHECK` whose text includes `SOME_CHECK` and that title, with no `b` element, and the link label stays the stored title when `GET /api/review-checks/:id` returns `RENAMED`. A second render with `checkReasons` omitted still finds the summary text and does not find `check-link-SOME_CHECK`.

`OpenGateSurfaces.test.tsx` gains three tests. `queue and header show every check reason title and leave head now as text`: the queue row renders two check reasons, each as `check-link-{id}` with its title, and renders `head now abcdef0` as text; the header renders those links next to the waiting badge. `table and board show the check count and hover titles`: both render `data-testid="open-gate-check-count"` with text `2`, and the hover card contains both links and both titles. `renders no check count when openGate has no checkReasons`: no count.

`GatePanel.test.tsx` gains two tests. `shows the stored title beside the check link`: with `checkReasons` set, the panel shows `check-link-SOME_CHECK` and the title. `keeps the id link and omits the title when checkReasons is absent`: the id is still a `check-link-SOME_CHECK` and the title text is absent. Commit and push S4 before CP-4.

## Verification design

Appended to the plan. The decisions, files and slices above stay the fix. Counts below were read on this branch at `c152db74125f191aeb3d907346ec97ee82fe950f`: `NodeSidePanel.test.tsx` has 24 `it` calls, `OpenGateSurfaces.test.tsx` has 7, and `GatePanel.test.tsx` does not exist yet.

### Inspection

- `ReviewDecideSteps.NeedsHumanApprovalAsync` requires-human loop (177-178) and unverified-high loop (205-210); `GateReasons` (558-568); `GateAsync` create path (439-472) | Write-time sentences and the new list. V-1, V-9, V-10, V-11. Dry-run returns at 429-436 before `AddGate`: same `GateOutput` list, no row, no PC.
- `ReviewGate.Reasons` (`ReviewEngine.cs` 696) and `ReviewService.ToDto(ReviewNodeExecution)` (3363-3384), `ToDto(ReviewGate)` (3426-3434) | String list copied through; structured list is a new sibling. V-1, V-3, V-8, R-2.
- `ReviewOutboxCapture` gate object and the four `Enqueue` calls (160-174), `Enqueue` (329-342), `CapText` 4096 (277-284, not applied to check titles), `ReviewOutboxDispatcher.DispatchNextAsync` (106-148) | Payload additive on the existing outbox row. V-2, V-8, R-2. Dispatcher retry, advisory lock and dead-letter are not edited and are excluded.
- `CheckLink` / `CheckReasonText` (`CheckLink.tsx` 112-164) and `splitCheckReason` (`checkPaths.ts` 17-26) | Label is the `title` prop; the fallback linker passes no title. V-4 through V-7, V-12, R-1, R-3.
- `NodeSidePanel.test.tsx` (24 tests), `OpenGateSurfaces.test.tsx` (7), `ReviewOutboxNodeEffectsTests` capture via `ReviewOutboxEvents.Local`, `ReviewEndToEndFakes.ScriptedCodeHost` | Nearest fixtures. No new test file exists yet. `ScriptedCodeHost.ListChangedFilesAsync` is in-process.

### Delivery inventory

The four `review.gate.*` types already exist. This card adds an optional `checkReasons` array to their payload. It does not add a queue, a topic or a session input. There is no `UserPrompt` transcript.

| Producer | Destination | Persistence boundary | Recovery and receipt |
| --- | --- | --- | --- |
| `NeedsHumanApprovalAsync` and `GateAsync` | Verdict `OutputJson`, `GateOutput`, and `ReviewGates.CheckReasonsJson` on the row `GateAsync` inserts | Same save as the gate. Null when every source list is null. No backfill. | CP-2 reads the verdict JSON, `GateOutput.CheckReasons` and the in-memory column. A failed save leaves the new column uncommitted with the row. |
| `ReviewOutboxCapture.Enqueue` | `ReviewOutboxEvents` row, then `DispatchNextAsync` publishes `row.Data` after `AttachTranscriptLinksAsync` on topic `review-events` | The outbox `Data` JSON. Existing properties stay. `checkReasons` is added only when the column parses to a list. | Substitute, the same one `ReviewOutboxNodeEffectsTests` uses: `ReviewOutboxEvents.Local` after `Capture`, keyed by `Type` + `Data`. That JSON is what the dispatcher forwards. It is not a Kafka consumer offset. Busy (`pg_try_advisory_xact_lock` false), already-eligible (`NextAttemptAt` in the future) and publish-exception retry stay on `DispatchNextAsync`, which this card does not change, so those three real-queue cases are not new rows. A consumer that reads only the existing properties still sees id, node, iteration, kind, assignee, decision, decidedBy and steerPrompt. These events still have no string `reasons`. |

Restart. The column is nullable, with no default and no data SQL. A previous server's insert omits it and PostgreSQL stores null. Old rows and a missing `checkReasons` property take the V-8 path. `Database.Migrate()` applies `Up` on startup. A master land does not restart a host (D-8), so titles appear only on rows the new server writes.

### Proves it works now

- V-1: One requires-human check is stored as `{ kind: check-requires-human, checkId: SOME_CHECK, title: The change adds, removes or rewires resources and needs a person, severity: Major }` on the approval output, on `GateOutput.CheckReasons`, and on the new gate column. `reasons` elements stay JSON strings, including `check SOME_CHECK requires a human`. On the execution DTO, `checkReasons` is a sibling of `approval` and is not a property of `approval`. | server, in-memory walk | CP-2 `Approval_and_gate_outputs_carry_the_check_id_title_and_severity` | `checkReasons[0]` equals that object; root `reasons[0]` is the sentence; DTO `CheckReasons` is set; serialized `approval` has no `checkReasons`.
- V-2: `review.gate.opened`, `assigned`, `decided` and `superseded` each carry that `checkReasons[0].checkId`. A null column omits the property rather than sending `[]`. | server, outbox substitute | CP-2, both methods | the four payloads have the id; the null-column payload has no `checkReasons` property.
- V-3: `Reasons` still contains `check SOME_CHECK requires a human`, `head now abcdef0` and `superseded: a later round`. None of those sentences is a `checkReasons` item. The event payload has no `reasons` property. | server | CP-2 `Free_text_reasons_stay_on_the_string_list` | the three strings are on `gate.Reasons`; `checkReasons` has only the check; `payload.TryGetProperty("reasons")` is false.
- V-4: The Executions list shows `check-link-SOME_CHECK` and the stored title above the summary `<pre>`. An execution with no `checkReasons` keeps the summary and has no such link. | client | CP-3 red, CP-4 green, `shows a check link and its title in the Executions output` | red: `getByTestId('check-link-SOME_CHECK')` throws. Green: the link text includes `SOME_CHECK` and the title; the omitted render finds the summary and not the link.
- V-5: The gate panel shows the title after the linked id, and omits the title when `checkReasons` is absent. | client | CP-4 `shows the stored title beside the check link` and `keeps the id link and omits the title when checkReasons is absent` | title present, then absent, as those names say.
- V-6: The queue shows every check reason as a link with its title, and shows `head now abcdef0` as text. The `+N` suffix is gone. | client | CP-4 `queue and header show every check reason title and leave head now as text` | two `check-link-*` nodes with titles; the head-now sentence is text.
- V-7: The header shows those links and titles next to the waiting badge. The runs table and the board show `open-gate-check-count` text `2` and a hover that lists both links and both titles. No `checkReasons` shows no count. | client | CP-4, the queue/header test and the two count tests | badge remains; count is `2`; the empty open gate has no count node.
- V-8: A missing output property, a null column, a non-array and a `JsonException` project null and do not throw. | server | CP-2 `Free_text_reasons_stay_on_the_string_list` | `CheckReasons` is null; the capture returns.
- V-9: A selected check with severity at least Major, not `requiresHuman`, left unverified while `HumanRequiredWhenUnverifiedHighSeverity` is on, adds kind `check-unverified-high` with that check's id, title and severity name, beside the existing unverified sentence. | server | CP-2, the approval method, S2 fixture only | `checkReasons` contains that second item. S1's fixture has no unverified list, so CP-1 does not require it.
- V-10: That unverified check's title is 4097 characters and ends with ` <b>not-html</b>`. The approval JSON, the column and `review.gate.opened` store it unchanged. | server | CP-2, the approval method | stored title length is 4097 and the suffix is present. This is the rejected 240 cap and `CapText`'s 4096 cut, both refused by exact equality.
- V-11: After the gate is open, the test writes a sentinel into `CheckReasonsJson` and calls `GateAsync` again. The sentinel remains. | server | CP-2, the approval method | column JSON is still the sentinel.
- V-12: The panel title string is the SOME_CHECK sentence plus ` <b>not-html</b>`. The link's `textContent` includes both, and the link contains no `b` element. `GET /api/review-checks/:id` returns a check whose title is `RENAMED`; after that response settles, the link label still has the stored sentence and does not have `RENAMED`. A 404 body leaves the stored sentence as well. | client | CP-4, the NodeSidePanel test | `querySelector('b')` is null; `RENAMED` is absent from the link.

### Guards the regression

- R-1: An execution that already has a summary and no `checkReasons` still shows that summary. | the second render in `shows a check link and its title in the Executions output`.
- R-2: Projecting a gate does not rebuild `Reasons` from `checkReasons`. | `Free_text_reasons_stay_on_the_string_list` finds `head now abcdef0` and `superseded: a later round` on `gate.Reasons`.
- R-3: A missing `checkReasons` does not invent a title or a count. | `keeps the id link and omits the title when checkReasons is absent` (link text is the id, title sentence absent) and `renders no check count when openGate has no checkReasons` (no `open-gate-check-count`).

### Guard inventory

- G-1: D-2. The stored title is `check.Title` at the moment the requires-human sentence is appended. | PC-1
- G-2: D-6. The four gate events carry `checkReasons` when the column parses to a list. | PC-2
- G-3: D-5 and D-6. Missing, null, non-array or unreadable `checkReasons` yields null and does not throw. | PC-3
- G-4: D-1 and D-5. `Reasons` stays the sentence list, including `head now` and `superseded:`. | PC-4
- G-5: D-2 and D-5. The visible label is the stored title, including when the live check title differs or the check GET fails. | PC-5
- G-6: D-5. `CheckReasonText` stays title-less, so a missing list renders as today. | PC-6
- G-7: A title that contains markup is rendered as text. | PC-7
- G-8: D-3. The stored title is not cut at 240 characters or by `CapText` (4096). | PC-8
- G-9: D-6. A null column omits `checkReasons` on the event. An empty array is a different shape. | PC-9
- G-10: The unverified-high loop stores that check's id, title, severity name and kind `check-unverified-high`. | PC-10
- G-11: D-2. `GateAsync` does not rewrite `CheckReasonsJson` on a gate that is already open. | PC-11
- G-12: D-4. `checkReasons` is a sibling of `approval` and of `reasons`. It is not a field of `approval`, and `approval.reasons` stays the string list CARD-2180 projects. | PC-12

guards=12, mapped=12, missing=0, duplicate PC maps=0.

### Positive controls

SourceLanding, after Review. Not a checkpoint row. One variant at a time, method-scoped, restored before the next. A build or fixture error is not a red. The code these defects edit does not exist yet: Code binds the file and the edited statement to the Code SHA before handoff. Code runs V/R. Review judges the recipes. Mutation runs break, red, restore, green.

Server filter, approval method: `/*/*/Card2409CheckReasonTests/Approval_and_gate_outputs_carry_the_check_id_title_and_severity`

Server filter, free-text method: `/*/*/Card2409CheckReasonTests/Free_text_reasons_stay_on_the_string_list`

Client filters are the `scripts/antiphon test-client` commands below. Each is one Vitest name.

- PC-1: break G-1 by storing `check.Id` in the title inside the requires-human loop. Recipe: one-line assignment. Variant: title field only. Case: approval method. Oracle: `checkReasons[0].title` equals the SOME_CHECK sentence. Reachability: that check has `requiresHuman: true` and is selected. Classification: wrong stored title. Red: title is `SOME_CHECK`.
- PC-2: break G-2 by skipping the `checkReasons` add in `ReviewOutboxCapture`. Case: approval method, `review.gate.opened`. Oracle: `checkReasons[0].checkId` is `SOME_CHECK`. Reachability: the new gate's column parses to a list and `Capture` runs. Classification: dropped payload. Red: the property is absent. The null-column assertion stays absent and is not this red.
- PC-3: break G-3 by throwing in `ReviewCheckReasonJson` when `checkReasons` is missing. Case: `Free_text_reasons_stay_on_the_string_list`. Oracle: the old execution's `CheckReasons` is null and the method returns. Reachability: the verdict JSON has `reasons` and no `checkReasons`. Classification: throw on an old shape. Red: the test throws.
- PC-4: break G-4 by building the gate's `Reasons` from `checkReasons` only. Case: free-text method. Oracle: `gate.Reasons` contains `head now abcdef0` and `superseded: a later round`, and `checkReasons` does not. Reachability: the planted gate has both sentences and one check item. Classification: string list replaced. Red: a sentence is gone from `Reasons`, or a sentence appears as a check item.
- PC-5: break G-5 by rendering the execution `CheckLink` with `showTitle` false. Variant 2, same method, separate cycle: set the link title from the loaded check (`RENAMED`) when `GET /api/review-checks/:id` succeeds. Case: `shows a check link and its title in the Executions output`. Command: `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx -t 'shows a check link and its title'`. Oracle: link text includes the stored sentence and, after the GET settles, does not include `RENAMED`. Reachability: the execution JSON has the item; MSW returns title `RENAMED`. Classification: label is not the stored title. Red: variant 1 text is `SOME_CHECK` alone; variant 2 text includes `RENAMED`.
- PC-6: break G-6 by passing `showTitle` and `title={checkId}` from `CheckReasonText`. Case: `keeps the id link and omits the title when checkReasons is absent`. Command: `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/GatePanel.test.tsx -t 'omits the title when checkReasons is absent'`. Oracle: the link text is the id once and the stored sentence is absent. Reachability: the panel's `checkReasons` prop is omitted and the reason string is `check SOME_CHECK requires a human`. Classification: old row grows a title. Red: the link text is `SOME_CHECK SOME_CHECK`.
- PC-7: break G-7 by rendering the stored title through `dangerouslySetInnerHTML`. Case: the NodeSidePanel test named under PC-5, same command. Oracle: link `textContent` includes `<b>not-html</b>` and `querySelector('b')` is null. Reachability: the fixture title ends with that suffix. Classification: markup parsed as HTML. Red: the link contains a `b` element.
- PC-8: break G-8 by storing `check.Title[..240]` when the title is longer. Case: approval method. Oracle: the unverified item's title length is 4097 and it ends with ` <b>not-html</b>`. Reachability: that check is selected, unverified, and severity Major. Classification: truncated title. Red: length is 240.
- PC-9: break G-9 by adding `checkReasons: []` on the event when the column does not parse to a list. Case: free-text method's null-column capture. Oracle: the payload has no `checkReasons` property. Reachability: `CheckReasonsJson` is null and `Capture` runs. Classification: old event grows an empty array. Red: the property is present.
- PC-10: break G-10 by appending the unverified sentence and not the structured item. Case: approval method. Oracle: `checkReasons` contains kind `check-unverified-high` for that check id. Reachability: S2 plants the collate unverified id and the policy flag stays on. Classification: second writer dropped. Red: the kind is absent. S1 does not plant this check, so this PC runs only on the S2 SHA.
- PC-11: break G-11 by assigning `CheckReasonsJson` from the new list on the already-open branch. Case: approval method. Oracle: the sentinel written before the second `GateAsync` is still the column value. Reachability: the first call inserts the gate; the test then overwrites the column; the second call finds it open. Classification: stored title replaced. Red: the column equals the new serialization.
- PC-12: break G-12 by writing `checkReasons` only under a nested `approval` object and leaving it off the verdict root and the execution DTO sibling. Do not edit `NodeApprovalFields`. Case: approval method. Oracle: root `TryGetProperty("checkReasons")` is true, DTO `CheckReasons` is set, and `approval` has no `checkReasons`. Reachability: `ToDto(ReviewNodeExecution)` parses `OutputJson`. Classification: field collision with `approval.reasons`. Red: the root property is missing or the DTO sibling is null.

### Out of scope

- `ReviewGateSummary` still shortens a check to `{id} check`. The acceptance list does not change `antiphon/approval`.
- PR comment links stay #202. `CheckReasonText` call sites that pass only a string do not gain a title.
- `review.needs_human.decided` already carries the string list. This card does not change that event.
- `DispatchNextAsync` busy, already-eligible and publish-failure paths. The outbox substitute above is the receipt this card adds.
- `SummariesAsync`, `NodeApprovalFields`, catalogue parsing, and a read-time title lookup. Rejected in D-1 and D-2.
- No backfill and no host restart. A dry run stores the list on `GateOutput` and inserts no gate row; that branch writes no column, so it has no PC. The approval method still asserts it.
- Executing `Down`. Production never runs it. See the migration note.

### Existing tests affected

No existing test method changes. New server class `Card2409CheckReasonTests`. Client: one new `it` in `NodeSidePanel.test.tsx`, three new `it`s in `OpenGateSurfaces.test.tsx`, and a new `GatePanel.test.tsx` with two `it`s.

CARD-1782 land selection, not Code rows. Code does not add a checkpoint for them:

- `migrations`: `AppDbContextModelTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, `WholeMigrationHistoryTests`.
- `persistence-model-checks`: `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`.
- `contracts`: `ContractSnapshotTests` does not snapshot `GET /api/review-runs`.

Migration note. Scaffold with the command in the plan's existing-tests section. That scaffold is one unlisted build, reported as schema generation, before CP-2. On this base the latest id is `20261210171506_AddReviewViewerIdentities`. If master has a newer id when Code starts, remove the unpublished migration and re-scaffold so the new id sorts last. Code reads `Up` and `Down` and reports the operations: `Up` adds nullable `jsonb` `CheckReasonsJson` on `ReviewGates` and has no data SQL; `Down` drops only that column. Do not add a test that calls `MigrateAsync(<target>)`, `IMigrator.MigrateAsync`, `MigrationDatabase.ClonePredecessorAsync`, `.Down(`, or `CreateIsolatedSchemaAsync` followed by a backwards `MigrateAsync`. The downgrade selector would then owe that fixture, and a `Down` that throws fails every rewind of a tip clone. Empty-to-tip and tip-to-tip stay on the migrations lane (`tests/Antiphon.Migrations.Tests`), which is nightly and rc, not this Code task. Merge runs `scripts/antiphon impacted-classes --range <base>..<tip> --json` and the migrations row it emits. A reviewer who only reruns `Card2409CheckReasonTests` has not reviewed the migration.

### Checkpoints

Closed list. One `### Checkpoints` heading. Run each row once, after its `After` slice is committed, with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-11-card-2409-gate-check-reasons-plan.md --expected-source-sha <committed HEAD> --rows CP-n`. CP-1 runs at the S1 commit only: exit 1 is the witness. Do not re-run CP-1 at the S2 SHA. A later failure is fixed and that same CP is re-run. No `--platform` and no `--runner`. Command rows run under `/bin/sh -lc` (Windows `cmd.exe /d /s /c`). The commands contain no `#`.

CP-1 and CP-2 each build `tests/Antiphon.Tests` into their own fresh `bin-c2409-s1/` and `bin-c2409-s2/`. The names contain no `ref` substring. A reused `CP-n` build is refused because S1 and S2 are different `After` groups. Client rows are command rows: Build `n/a`, Min `n/a`, and they take their own slot inside `test-client`. `Serial` true keeps a combined run from overlapping the two Vitest processes. Code runs one `After` at a time, so the four rows are four runs.

On this base CP-3 is 25 tests (24 existing plus the new one) and CP-4 is 37 (25 + 7 existing OpenGate tests + 3 new + 2 GatePanel). After CARD-2180 lands, add that card's new `NodeSidePanel` `it` count to the 24, the 25 and the 37. The filter strings stay the same.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: | --- |
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2409-s1/` | reasons-red | `/*/*/Card2409CheckReasonTests/*` | V-1 | exit 1; 1 executed, 1 failed; first failure is `TryGetProperty("checkReasons")` false | 1 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2409-s2/` | reasons-green | `/*/*/Card2409CheckReasonTests/*` | V-1, V-2, V-3, V-8, V-9, V-10, V-11, R-2 | 2 executed, 0 failed | 2 | 14 | false |
| CP-3 | S3 | n/a | panel-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx` | V-4 | exit 1; 25 tests on base 4e3bfb2e; the new test failed; 24 passed | n/a | 6 | true |
| CP-4 | S4 | n/a | surfaces-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review src/features/review/run/workflow/NodeSidePanel.test.tsx src/features/review/OpenGateSurfaces.test.tsx src/features/review/run/GatePanel.test.tsx` | V-4, V-5, V-6, V-7, V-12, R-1, R-3 | `CLIENT TESTS EXIT CODE: 0`; 37 passed, 0 failed on base 4e3bfb2e | n/a | 6 | true |

### Cost

Ordinary V/R floor is 14 + 14 + 6 + 6 = 40 minutes. S1 is CP-1, S2 is CP-2, S3 is CP-3, S4 is CP-4. Each row is under 30 minutes, so the card stays one Code task (D-7). Derived row deadlines are `max(15, 3 * EstimatedMinutes)`: 42, 42, 18 and 18 minutes. No `totalTimeoutMinutes` line. A single-row run's derived total is `max(30, 2 * EstimatedMinutes + 10)`: 38, 38, 30 and 30 minutes. A whole-table run, which is not the Code selection, derives `max(30, 2 * 40 + 10)` = 90 minutes. Slot wait is outside the 40. Exit 4 is reported and is not retried unleased.

No p95 was measured at this SHA. The 14 and 6 minute figures stay the plan's provisional estimates (checkpoint-build census p90 784 seconds plus startup for the server rows; nearest `test-client` shape for the client rows). They are not raised to a 2x census figure. If a row's wall exceeds its `EstimatedMinutes`, the Code report records the measured minutes.

PC floor, provisional, same per-row estimates, red build plus green build, nothing credited for incremental compile. Nine server cycles (PC-1, PC-2, PC-8, PC-10, PC-11 and PC-12 on the approval method; PC-3, PC-4 and PC-9 on the free-text method) at 28 minutes. Four client cycles (PC-5 variant 1, PC-5 variant 2, PC-6 and PC-7) at 12 minutes. That is 9 * 28 + 4 * 12 = 252 + 48 = 300 minutes. Mutation is post-land and is not part of the 40 minute Code floor.

R10. Each new server test starts no child process: `ScriptedCodeHost`, an in-memory context, and a catalogue read from a temp directory. Count a git or dotnet child as a seam gap if the walk actually starts one; the plan does not. Each client test starts no child of its own. `npm ci`, when `client/node_modules` is missing, is once per worktree and is outside the 6 minutes. No seam sends this card back to Plan.

## Performance budget

No test was executed for this plan. The new writer and the new column do not exist yet, so there is no measured p95. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. CP-1 and CP-2 use 14 minutes, which covers 784 seconds plus that census's 12-second startup. Two times 784 seconds is 26.2 minutes, under the 42-minute importer ceiling. CP-3 and CP-4 use 6 minutes, the nearest client checkpoint shape (files through `test-client`, including its gates). `client/node_modules` was not installed for this plan, and `logs/client-tests.log` was not read as a measurement. If a row's wall exceeds its `EstimatedMinutes`, the Code report records the measured minutes. The column is not raised to absorb a hang.

The new work adds a few small objects per human-required check at write time, and a nullable `jsonb` column on the gate row the list and the queue already load. It does not load `OutputJson` on those paths and it does not read the catalogue at read time. A gate with a handful of checks adds a few kilobytes to a row that is already selected. Parsing that blob is per gate already in memory, not per reviewer output.

Phases, all provisional. CP-1 and CP-2 start no child process and no container. Record a catalogue load from a temp directory as the fixture phase if the walk does one, not as zero. CP-3 and CP-4 are typecheck, then lint of the `--lint-path`, then the Vitest body. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of the 6 minutes. The only client timeout is `testTimeout: 20_000` in `client/vite.config.ts`. A per-file override is refused. Do not add a row timeout. Do not set `totalTimeoutMinutes`. Recording is the checkpoint receipt, the TRX, and `logs/client-tests.log` for the client rows. Unavailable phases stay unknown.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. One method-scoped control at a time, restored before the next. A build or fixture error is not a red. The server controls use:

`/*/*/Card2409CheckReasonTests/Approval_and_gate_outputs_carry_the_check_id_title_and_severity`

and

`/*/*/Card2409CheckReasonTests/Free_text_reasons_stay_on_the_string_list`

The client controls and the twelve PC recipes are the closed pack under Verification design, Positive controls. Do not run a fifth, older recipe from this section.

## Activation

The column is nullable and has no backfill. Old rows stay null and render as they do today. The server applies the migration on startup (`Database.Migrate()`). A previous build keeps working against the new schema because it does not select the column, and its inserts leave the column null. A master land does not restart either host, so landing the commit does not by itself show titles. Titles appear for gates and approval executions written after the new server is running. Rows written before that keep the string rendering. No feature flag. No runner restart is part of this card. Nothing in this plan waits for input.
