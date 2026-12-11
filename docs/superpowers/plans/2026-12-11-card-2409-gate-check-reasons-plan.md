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

Add `Free_text_reasons_stay_on_the_string_list`. A gate whose `Reasons` are `check SOME_CHECK requires a human` and `head now abcdef0`, and whose `CheckReasonsJson` is the SOME_CHECK object, captures an opened event whose `checkReasons` has only that check. The payload has no `reasons` property. `gate.Reasons` is unchanged and still contains `head now abcdef0`. A `NodeExecutionDto` projected from an `ApprovalVerdict` serialized without `checkReasons` has `CheckReasons` null and does not throw. A gate with a null column omits `checkReasons` on the event. Commit and push S2 before CP-2. The migration scaffold is the unlisted build named above, in this slice, before the green row.

### S3 — client red

Add one test to `NodeSidePanel.test.tsx` and nothing else. `shows a check link and its title in the Executions output` renders a `needs-human-approval` execution whose summary is `A human must approve: check SOME_CHECK requires a human (policy: instance)` and whose `checkReasons` is one item, id `SOME_CHECK`, title `The change adds, removes or rewires resources and needs a person`, severity `Major`. The first failing assertion, before the panel change, is `getByTestId('check-link-SOME_CHECK')`, which throws because the summary is a `<pre>`. Commit and push S3 before CP-3. The 24 existing tests still pass.

### S4 — client green

Implement the client half of D-3 through D-5. The S3 test then finds `check-link-SOME_CHECK` whose text includes `SOME_CHECK` and the title. A second render with `checkReasons` omitted still finds the summary text and does not find `check-link-SOME_CHECK`.

`OpenGateSurfaces.test.tsx` gains three tests. The queue row renders two check reasons, each as `check-link-{id}` with its title, and renders `head now abcdef0` as text. The header renders those links next to the waiting badge. The table and the board render `data-testid="open-gate-check-count"` with text `2`, and the hover card contains both links and both titles. A run whose `openGate` has no `checkReasons` renders no count.

`GatePanel.test.tsx` gains two tests. With `checkReasons` set, the panel shows `check-link-SOME_CHECK` and the title. With `checkReasons` omitted, the id is still a `check-link-SOME_CHECK` and the title text is absent. Commit and push S4 before CP-4.

## Checkpoint roster

TestDesign owns `## Verification design` and may adjust this roster. This table is the closed input. It is not a folded verification section, and Code does not run it until that section exists.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2409-s1/` | reasons-red | `/*/*/Card2409CheckReasonTests/*` | V-1 | exit 1; 1 executed, 1 failed; first failure `TryGetProperty("checkReasons")` false | 1 | 14 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2409-s2/` | reasons-green | `/*/*/Card2409CheckReasonTests/*` | V-1, V-2, V-3, V-8 | 2 executed, 0 failed | 2 | 14 |
| CP-3 | S3 | n/a | panel-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx` | V-4 | exit 1; 25 tests; the new test failed; 24 passed | n/a | 6 |
| CP-4 | S4 | n/a | surfaces-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review src/features/review/run/workflow/NodeSidePanel.test.tsx src/features/review/OpenGateSurfaces.test.tsx src/features/review/run/GatePanel.test.tsx` | V-4, V-5, V-6, V-7, R-1 | `CLIENT TESTS EXIT CODE: 0`; 37 passed, 0 failed | n/a | 6 |

No `--platform`, no `--runner`. CP-1 and CP-2 cannot share a build. No `totalTimeoutMinutes`. A whole-table run is not a Code selection: each `After` is its own run. Derived row ceilings are `max(15, 3 * EstimatedMinutes)`: 42, 42, 18 and 18 minutes. The sum of `EstimatedMinutes` is 40. Each row is under 30 minutes. After CARD-2180 lands, add that card's new `NodeSidePanel` tests to the 24 and 25 counts and to the 37. The filter strings stay the same.

The V-ids the table covers, for TestDesign to expand:

- V-1. The approval output and the gate output of one human-required check carry `checkReasons[0]` with id `SOME_CHECK`, the stored title and severity `Major`.
- V-2. `review.gate.opened`, `assigned`, `decided` and `superseded` carry that same item. An old gate omits the property.
- V-3. `gates[].reasons` and the gate entity's `Reasons` still contain `head now abcdef0`. That sentence is not a `checkReasons` item. An old execution projects `checkReasons` null and does not throw.
- V-4. The node panel's Executions output has `check-link-SOME_CHECK` and the title. An execution with no `checkReasons` keeps the summary `<pre>` and has no such link.
- V-5. The gate panel shows the title after the linked id, and omits the title when `checkReasons` is absent.
- V-6. The queue shows every check reason as a link with its title, and shows `head now abcdef0` as text.
- V-7. The header shows the links and titles next to the waiting badge. The runs table and the board show the count `2` and a hover that lists the links and titles. No `checkReasons` shows no count.
- V-8. A null column and a missing output property do not throw.
- R-1. An execution that already has a summary and no `checkReasons` still shows that summary.

### Cost

The ordinary Code floor is 14 + 14 + 6 + 6 = 40 minutes. S1 is CP-1 (14). S2 is CP-2 (14). S3 is CP-3 (6). S4 is CP-4 (6). Each is under 30 minutes, so the card stays one Code task (D-7). A selection or run observed over 30 minutes gets a Debug task with that timing. Slot wait is outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

## Performance budget

No test was executed for this plan. The new writer and the new column do not exist yet, so there is no measured p95. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. CP-1 and CP-2 use 14 minutes, which covers 784 seconds plus that census's 12-second startup. Two times 784 seconds is 26.2 minutes, under the 42-minute importer ceiling. CP-3 and CP-4 use 6 minutes, the nearest client checkpoint shape (files through `test-client`, including its gates). `client/node_modules` was not installed for this plan, and `logs/client-tests.log` was not read as a measurement. If a row's wall exceeds its `EstimatedMinutes`, the Code report records the measured minutes. The column is not raised to absorb a hang.

The new work adds a few small objects per human-required check at write time, and a nullable `jsonb` column on the gate row the list and the queue already load. It does not load `OutputJson` on those paths and it does not read the catalogue at read time. A gate with a handful of checks adds a few kilobytes to a row that is already selected. Parsing that blob is per gate already in memory, not per reviewer output.

Phases, all provisional. CP-1 and CP-2 start no child process and no container. Record a catalogue load from a temp directory as the fixture phase if the walk does one, not as zero. CP-3 and CP-4 are typecheck, then lint of the `--lint-path`, then the Vitest body. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of the 6 minutes. The only client timeout is `testTimeout: 20_000` in `client/vite.config.ts`. A per-file override is refused. Do not add a row timeout. Do not set `totalTimeoutMinutes`. Recording is the checkpoint receipt, the TRX, and `logs/client-tests.log` for the client rows. Unavailable phases stay unknown.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. One method-scoped control at a time, restored before the next. A build or fixture error is not a red. The server controls use:

`/*/*/Card2409CheckReasonTests/Approval_and_gate_outputs_carry_the_check_id_title_and_severity`

and

`/*/*/Card2409CheckReasonTests/Free_text_reasons_stay_on_the_string_list`

The client control uses:

`scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx -t 'shows a check link and its title'`

- **PC-1, the title is the id.** In the `requires a human` loop, store `check.Id` in the title. Detecting: the approval test's title equals `The change adds, removes or rewires resources and needs a person`. Red: the title is `SOME_CHECK`. Restore. Green: the title is the sentence.
- **PC-2, the event drops the list.** Skip adding `checkReasons` in `ReviewOutboxCapture`. Detecting: `review.gate.opened` has `checkReasons[0].checkId` `SOME_CHECK`. Red: the property is absent. Restore. Green: the property is present. The old-gate assertion still sees the property absent.
- **PC-3, a missing property throws.** `ReviewCheckReasonJson` throws when `checkReasons` is missing. Detecting: the free-text test's old execution projects null and does not throw. Red: the test throws. Restore. Green: the property is null.
- **PC-4, the string list loses `head now`.** The gate projection builds `reasons` from `checkReasons` only. Detecting: `Free_text_reasons_stay_on_the_string_list` still finds `head now abcdef0` on `gate.Reasons`, and the event's `checkReasons` does not contain that sentence. Red: the string is gone from `Reasons`, or it appears as a check item. Restore. Green: the string remains on `Reasons` only.
- **PC-5, the link hides the title.** Render the execution check with `showTitle` false. Detecting: the client test's link text includes the title sentence. Red: the text is `SOME_CHECK` alone. Restore. Green: the title follows the id.

## Activation

The column is nullable and has no backfill. Old rows stay null and render as they do today. The server applies the migration on startup (`Database.Migrate()`). A previous build keeps working against the new schema because it does not select the column, and its inserts leave the column null. A master land does not restart either host, so landing the commit does not by itself show titles. Titles appear for gates and approval executions written after the new server is running. Rows written before that keep the string rendering. No feature flag. No runner restart is part of this card. Nothing in this plan waits for input.
