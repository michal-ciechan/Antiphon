# CARD-2180 — Node decision output on the run page

Project each select candidate and the approval verdict onto the run a client already loads, and show both in the node side panel. Points 1, 2 and 4 of the card are already on this base. This plan is point 3 only.

## Ground truth

Read at `991baa5976d8bc9169e0defc89d4a16b00fbb1c9` (`origin/master` on 2026-12-10, `fix(CARD-2226): name the selection language on files.changed`). Investigation `b3858f840444c2c0d40fe4480bf16fcd4d798d54:docs/investigations/2026-12-10-card-2180-dry-run-review.md` on `origin/feat/card-task-c7266619`. Card CARD-2180 (`afa2ce2c-9f93-4ed4-aa95-38e8db025869`, board Antiphon) is InProgress, High/Normal, rank 7, platform Any, external GitHub #88. The public issue stays open: this plan does not comment, label or close it.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this worktree (connection refused on `127.0.0.1:17202`). This plan names no host and no `--runner`. Checkpoints pass no `--platform`. The card's platform is Any.

| Card / investigation | What this tree does |
| --- | --- |
| The run page and `GET /api/review-runs/{id}` expose each node's select decisions and the approval verdict. | Dry-run visibility is already on the detail DTO and the header badge. Select contributes only the chosen checks' id, title, layer and derivedFrom. The verdict's required flag, reasons and not-checked list are not fields on that GET. |
| `ApprovalVerdict` is `Required`, `Reasons`, `NotChecked`, plus `PolicySource`. | `ReviewDecideSteps.cs` 25-38. Needs-human stores that record at 236-250. Bot-approve stores `ApprovalRecord` (41-45, 281, 317-322), which has `NotChecked` and `Rationale` and does not have `Required` or `Reasons`. |
| Each `CheckSelection` keeps selected, probability, reason and the rejected rows. | `ReviewSelectionSteps.cs` 16-32. `SelectChecksAsync` (117-238) writes every candidate, selected and rejected, into `SelectOutput.Candidates`. Reasons are server text (`glob matched <path>`, `applies p=0.91`, and on failure an exception message), already cut at 1000 characters in some other writers. The select loop is not this change. |
| The run GET already calls both readers. | `ReviewService.ToDto` 3140-3148 passes `NodeDecisionFields.Read` and `NodeApprovalFields.Read`. `NodeDecisionFields.SelectedChecks` (180-194) keeps `selected: true` only. `NodeApprovalFields.Read` (14-37) returns null unless rationale, facts or fact notes are present, and never reads `notChecked`. |
| Full stored JSON is a different route. | `GET /api/review-runs/{id}/executions/{executionId}/output` (`ReviewRunEndpoints.cs` 318-325) redacts and caps at 256 KiB (`ReviewExecutionArtifactReadService.cs` 281). That route stays the full document. |
| The side panel shows the chosen checks, the summary, the rationale and the facts. | `NodeSidePanel.tsx` 361-376 and 381-420. It renders text nodes. It has no `dangerouslySetInnerHTML`. |

## Decisions

- **D-1. Additive fields on the existing node DTOs. `selectedChecks` stays the chosen-check list.** `NodeDecisionDto` gains `Candidates` and `CandidatesOmitted`. A new `DecisionCandidateDto` carries one stored candidate. `NodeApprovalDto` gains `Required`, `Reasons`, `NotChecked` and `PolicySource`. `ReviewService.ToDto` is not edited. `DecisionCheckDto` is not edited. Rejected: replace `selectedChecks` with the full list. The existing GET contract, `GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null`, and the trace export (`ReviewTraceExport.cs` 497-498, ids only) all mean "chosen checks".
- **D-2. Missing stored keys are null. A present key keeps its value, including false, 0 and an empty array.** Readers parse field by field. They do not deserialize into `ApprovalVerdict` or `CheckSelection`: those records would turn a missing `required` into false and a missing `selected` into false. JSON null and a missing property are both absent. `ReviewWalk.Json` omits nulls (`WhenWritingNull`), and the API uses the same Web defaults, so a null field is omitted on the wire. The client treats a missing property and JSON null as absent. An empty `reasons` or `candidates` array is stored as empty and returned as empty. `candidatesOmitted` is `int?`: null when there is no `candidates` array, and `0` when the array was read and nothing was dropped. It does not follow `callsOmitted`, whose `0` default is already shipped on categorise rows.
- **D-3. The run GET returns every selected and shadow-selected candidate, and at most 32 rejected candidates.** `NodeDecisionFields.MaxReturnedRejectedCandidates` is 32. Always included, in stored order: `selected` true, then `shadowSelected` true (a shadow check is stored with `selected` false). Rejected are the rest. Among rejected, those with a numeric probability come first, highest probability first, ties by stored index. Rejected with no probability follow, in stored order. The list is cut at 32 rejected. `candidatesOmitted` is how many rejected were left out. The panel shows `{n} more rejected checks are on the execution output` when that count is greater than 0. The full array stays on the execution output route. This tree's seed catalogue is 7 markdown checks. The run-page fixture talks about 58 to 171 candidates, and a repo layer can add more. A projected candidate at the text cap is about 500 bytes. Thirty-two rejected rows are about 16 KiB. A 20-check selection is about 10 KiB. Three select nodes on one run add about 80 KiB. One hundred seventy-one uncapped candidates are about 85 KiB per node, and three such nodes are about 250 KiB, the same order as the 256 KiB cap on a single execution's output, added to a document that already holds every node.
- **D-4. Every new string is cut to 240 characters on the projection. The client does not cap again and does not interpret the text as HTML.** `NodeDecisionFields.MaxProjectedText` is 240. `NodeApprovalFields` uses that constant. The cut is surrogate-safe: a truncated value is the leading budget of 239 code units (one less when that would split a pair) plus `…`. Capped fields: candidate `reason`, `id`, `title`, `category`, `severity`, `layer`, `derivedFrom`; each approval `reasons` item; each `notChecked` item; `policySource`. `selectedChecks` strings are unchanged. The run GET does not call `ReviewCliTranscript.Redact`. Node summaries on this same response are already unredacted server text, and the output route remains the redacted full document. The panel renders the new strings as React text children, the way the rationale and the selected-check title are rendered today. A reason that contains a tag is visible text, not an element.
- **D-5. The side panel prefers the candidate list when the server sent one, and adds the verdict lines above the rationale.** When `candidates` is a non-empty array, the "Selected checks" list is not rendered and a "Check selection" list is. Each row is the check link, the title, a status word, `p` plus the existing percent formatter, and the reason on the next line when it is non-empty. Status words: `selected`, `shadow selected`, `not selected`, and `not selected · shadow` when `shadow` is true and the check was not shadow-selected. A null `selected` omits the status word. When `candidates` is null, today's "Selected checks" list stays, so an older server still shows chosen checks. Approval, in order, when present: `Human required` or `No human required` (`data-field="human-required"`) only when `required` is a boolean, including false; `Policy {policySource}` when that string is non-empty; a "Reasons" list; a "Not checked" list; then the existing rationale, facts and fact notes. `required: false` is enough to show the approval group. A bot-approve row with only `notChecked` shows that list and no human line. `Evaluated` is not a field on this DTO. It stays on the stored verdict and on the output route.
- **D-6. The Storybook run page gets the same three candidates and the two approval shapes through the fake seed.** No new story file. `makeExec` copies optional `decision` and `approval`. Synthesised `select`, `needs-human-approval` and `bot-approve` steps, and the rich run's select steps, use one fixture module. The fixture is display data. The vitest renders that fixture through `NodeSidePanel`. Storybook is not a checkpoint row.
- **D-7. No migration, no new route, no edit to the writers.** `OutputJson` is already the stored document. No file under `server/Migrations`, no `AppDbContext`, no `*Model.cs`. Old runs are readable without a backfill: keys that are present project, keys that are absent stay null. Shipping the server without the client leaves the extra JSON ignored by the old bundle. Shipping the client without the server leaves `candidates` and the verdict fields absent, and the panel keeps today's lists. A master land does not restart a host. Nothing in this plan waits for input. Parking stays as it is (CARD-1083).

## Behaviour

`NodeDecisionFields.Read`, for `Kind == Decision` only, still fills change kind, scores, categories, chosen checks, answers and calls. It also fills candidates from the `candidates` array:

- A non-object element is skipped. An object without a string `id` is skipped.
- `selected` is true or false only when the value is a JSON boolean. Any other kind, including a string `"true"`, is null.
- `probability` is a JSON number, read with `TryGetDouble`, including values outside 0..1. Any other kind is null. The reader does not clamp.
- `shadow` and `shadowSelected` follow the same boolean rule as `selected`.
- `title`, `category`, `severity`, `layer`, `derivedFrom` and `reason` are strings or null. `severity` stays the stored enum name (`Major`, `Minor`), not a client enum.
- After the cap in D-3, the returned order is: selected, then shadow-selected, then the kept rejected.
- A `candidates` array that is absent, or not an array, leaves both new fields null. An empty array returns an empty list and `candidatesOmitted` 0.
- Output that does not parse, or a root that is not an object, still returns null. A categorise object with no `candidates` property still returns its change kind and null candidates.

`NodeApprovalFields.Read`, for `Kind == Code` only:

- `required` is a JSON boolean or null. A string or a number is null.
- `reasons` and `notChecked` are arrays of strings, or null when the property is missing or not an array. Non-strings inside the array are dropped. A present empty array stays empty.
- `policySource` is a string or null.
- The existing rationale, facts and fact notes are unchanged.
- The DTO is returned when any of those fields is present, including a bot-approve object whose only verdict field is `notChecked`. It is still null when all of them are absent, for a non-code row, and for JSON that does not parse.
- `approvedSha`, `reviewedBase`, `by` and `evaluated` are not copied.

`GET /api/review-runs/{id}` gains the new properties on each node because `ToDto` already returns the two reader results (`ReviewService.cs` 3146-3148). No other route changes.

## Files

| File | Lines now | Edit |
| --- | --- | --- |
| `server/Application/Review/ReviewDtos.cs` | `NodeApprovalDto` 367-371, `NodeDecisionDto` 376-389, `DecisionCheckDto` 394-395 | Optional parameters on the two node records. New `DecisionCandidateDto` beside `DecisionCheckDto`. |
| `server/Application/Review/NodeDecisionFields.cs` | `Read` 114-147, `SelectedChecks` 180-194 | Constants, `Project`, and a `Candidates` reader. `SelectedChecks` stays. The null-decision condition also treats a non-null candidate list as a decision. |
| `server/Application/Review/NodeApprovalFields.cs` | `Read` 14-42 | Read the four verdict fields. Widen the null check. |
| `tests/Antiphon.Tests/Review/Card2180NodeVerdictProjectionTests.cs` | new | The red witness, then the green contract. `[Category("Unit")]`. |
| `tests/Antiphon.Tests/Review/ReviewWorkflowApiTests.cs` | `GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null` 732-787 | S2 only. Seed the two approval rows and assert the new JSON on the GET. |
| `client/src/api/reviewEngine.ts` | 468-488, 611-615 | Optional `candidates`, `candidatesOmitted`, and the four approval fields. New `DecisionCandidateDto`. Existing object literals stay valid. |
| `client/src/features/review/run/workflow/NodeSidePanel.tsx` | `decisionFields` 267-272, selected list 361-376, `approvalFields` 381-421 | D-5. |
| `client/src/features/review/run/workflow/NodeSidePanel.test.tsx` | decision describe 44-178, approval describe 180-214 | Two new tests. The 24 existing `it` blocks stay. |
| `client/src/features/review/fake/nodeDecisionFixture.ts` | new | The three candidates and the two approval objects. |
| `client/src/features/review/fake/seed.ts` | `makeExec` 191-221, `synthIteration` steps, `run618Nodes` select calls | Copy the fixture onto those executions. |

Not edited, and a formatting change does not land in them: `ReviewService` `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`; `ReviewService.ToDto` (3140-3148); `ReviewFixVerifier`; `ReviewThreadSync`; `ICodeHost`; `ReviewIdentity*`; `ReviewViewer.cs`; `ReviewStateTemplate.cs`; `ReviewSelectionSteps.SelectChecksAsync` (117-238) and `LanguageOf`; `ReviewCheckDetailService`; `ReviewCheckPage.tsx`; `ReviewTraceExport.cs`; `ReviewExecutionArtifactReadService`; `ReviewRunEndpoints.cs`; `RunnerTerminalSession.cs`; `AgentSessionService.cs`; `AgentTaskDispatcher*.cs`; `PhoneHome*`; `HostStats*`.

Existing tests affected (CARD-1782): `client/src/api/reviewEngine.ts` matches the `contracts` row of `tests/impacted-classes.json` (`client/src/api/**` → `ContractSnapshotTests`). That class does not snapshot `GET /api/review-runs/{id}`. No snapshot update is in this slice, and the class is not a checkpoint row. `ReviewDtos.cs` is not under `server/**/Dtos/**`, and no endpoint file changes, so that row is not selected by the server files. No migration, operation-label, remote-script or statement-budget row matches.

This is a projection onto readers the run DTO already uses. No new project reference and no new shared seam. The stored `OutputJson` remains the source. The output route remains the full document.

## Slices

- **S1, red witness.** Add `Card2180NodeVerdictProjectionTests` only. No production edit. Three `[Test]` methods, no `[Arguments]`, one TUnit result each. Commit and push S1 before CP-1 and before S2. The accepted red is exit 1, 3 executed, 3 failed, at the assertions below. A pass, a compile error, or zero tests is not the witness.

  `Select_candidates_keep_probability_reason_and_rejected_checks` builds a Decision execution whose `OutputJson` is `ReviewWalk.ToJson` of a `SelectOutput` with `sec-01` selected at probability 0.9 reason `touches parsing`, and `perf-02` not selected at 0.1 reason `no loops`. It serializes `NodeDecisionFields.Read` with `ReviewWalk.Json`. The first statement, and the one that fails on this base, is:

```csharp
document.RootElement.TryGetProperty("candidates", out var candidates).ShouldBeTrue();
```

  Actual is false: the DTO has no `candidates` property. The rest of the method, reached only after S2, asserts length 2, `perf-02` selected false, probability 0.1 and reason `no loops`, `sec-01` selected true, and `selectedChecks` still the single id `sec-01`. A second execution appends a candidate object with no `selected` and no `probability`, a candidate whose `selected` is the string `"true"`, a candidate with no `id`, and a `reason` of 300 `a` characters. Missing and wrong-typed `selected` and `probability` are absent (`TryGetProperty` false). The no-id object is not in the list. The long reason's length is 240 and it ends with `…`. A categorise object `{"changeKind":"bugfix"}` still reads `bugfix` and does not have `candidates` or `candidatesOmitted`. `OutputJson` `{broken` returns null.

  `Rejected_candidates_stop_at_thirty_two_preferring_a_probability` first statement, also false on this base:

```csharp
document.RootElement.TryGetProperty("candidatesOmitted", out var omitted).ShouldBeTrue();
```

  The execution has one selected check and 33 rejected checks with probabilities `0.01 * (i + 1)`. After S2, `candidatesOmitted` is 1, the selected check is first, 32 rejected remain, and the rejected id with probability 0.01 is the one left out. A second execution has 40 shadow-selected checks and those same 33 rejected: all 40 shadow-selected ids are present and `candidatesOmitted` is still 1. A third has two rejected at probability 0.2 (stored `low-a` then `low-b`) and 40 with no probability: both scored ids come first, `low-a` before `low-b`, then 30 unscored, and `candidatesOmitted` is 10.

  `Approval_fields_project_the_verdict_and_leave_missing_keys_null` stores `new ApprovalVerdict(true, ["the PR is large (size L, LargeSizes)"], ["author is new to the repo"], "instance")` on a Code execution. The first statement, and the one that fails on this base, is:

```csharp
NodeApprovalFields.Read(execution).ShouldNotBeNull();
```

  Actual is null: `NodeApprovalFields.cs` 37 returns null because that object has no rationale, facts or notes. After S2 the serialized object has `required` true, that reason, that not-checked item and `policySource` `instance`. A Code row of `{"rationale":"because"}` has the rationale and `TryGetProperty` is false for `required`, `reasons`, `notChecked` and `policySource`. An `ApprovalRecord` with not-checked `ci-green` and `no-open-human-threads` and a null rationale is not null, has those two items, and has no `required`. `required` stored as `"true"` is absent. A 300-character not-checked item is cut to 240 and ends with `…`. A Decision row and `{broken` return null.

- **S2, server projection.** Implement D-1 through D-4 in the three server files. Extend `GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null`: the select node gains `candidates` length 2, `perf-02` selected false, probability 0.1, reason `no loops`, and `candidatesOmitted` 0, while `selectedChecks` stays the `sec-01` pair. Seed a `needs-human-approval` Code row with the S1 verdict and a `bot-approve` Code row with an `ApprovalRecord` whose not-checked list is `ci-green`, `no-open-human-threads`. The GET shows `approval.required` true and `approval.notChecked` containing `ci-green`. A Code row `{"rationale":"because"}` keeps the rationale and `Absent` is true for `required`. Commit and push S2 before CP-2.

- **S3, client red.** Add two tests to `NodeSidePanel.test.tsx` and nothing else. `shows each candidate's probability, reason and a rejected check` renders the fixture's three candidates. The first failing assertion, before the panel change, is that the list named `Check selection` is absent (`queryByRole` returns null, and the test expects the list). `shows the verdict, including a false required and a not-checked list` renders `required: false`, one reason, and not-checked `ci-green`, and expects `data-field="human-required"` to read `No human required`. On this base `approvalFields` returns null when rationale, facts and notes are empty, so that node is missing. Commit and push S3 before CP-4. The 24 existing tests still pass.

- **S4, panel and fixture.** Implement D-5 and D-6. The selection test then sees, in order, `sec-01` with `selected` and `p 90%` (probability 0.9; the file's existing percent assertions already expect `90%`), reason `touches parsing`, then `perf-02` with `not selected`, then the shadow-selected id with `shadow selected`. A reason `<img src=x onerror=alert(1)>` is text: `querySelector('img')` is null and the text is present. `candidatesOmitted: 1` renders `1 more rejected checks are on the execution output`. The verdict test sees `No human required`, the reason, and `ci-green`. A second render with `required: true` and a null rationale sees `Human required` and no rationale node. Commit and push S4 before CP-5.

## Verification design

Appended to the landed plan. D-1 through D-7 stand. Code runs the V/R rows. Review judges this section before land. Mutation runs every PC after land, one method-scoped cycle at a time. The compiling line of each PC does not exist until S2 or S4; Code binds file, line and assertion text on the committed SHA, and Mutation uses that binding.

### Inspection

| Bodies read | Boundary |
|---|---|
| `NodeDecisionFields.Read` (114-147), `SelectedChecks` (180-194), `ReviewWalk.Json` (`WhenWritingNull`) | Decision projection, cap, order, 240-cut, malformed JSON. V-1, V-2. G-2, G-3, G-5, G-6, G-7, G-8, G-9, G-10, G-11, G-14, G-15, G-16. |
| `NodeApprovalFields.Read` (14-42) | Verdict projection and malformed JSON. V-3. G-1, G-12, G-13. |
| `ReviewDtos` `NodeDecisionDto` (382-389), `NodeApprovalDto` (371), `DecisionCheckDto` (395) | Additive fields. `DecisionCheckDto` stays the chosen-check shape. V-1. |
| `ReviewService.ToDto` (3140-3148) | Already calls both readers. The method is not edited. V-4 reaches it through the run GET. |
| `ReviewWorkflowApiTests.GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null` (732-791) and its `SelectOutput` seed (`sec-01`, `perf-02`) | Nearest HTTP fixture. V-4, R-4. |
| `NodeSidePanel.tsx` `decisionFields` (267-272), selected list (361-376), `approvalFields` (381-421). No `dangerouslySetInnerHTML`. | Text children. V-5, V-6. G-4. |
| `NodeSidePanel.test.tsx` decision describe (44-178) and approval describe (180-214): 24 `it` blocks. `execution()` is the nearest client fixture. `formatProbability(0.9)` is already asserted as `90%`. | R-1. The two new tests are V-5 and V-6. |
| `seed.ts` `makeExec` (191-221). `fakeReviewApi.test.ts`: 5 `it` blocks. | R-2. |
| `ReviewRunEndpoints.cs` output `MapGet` (318-325). `ReviewExecutionArtifactReadService.ReadOutputAsync` and `MaxOutputBytes` (281, 287). | Unchanged full document. R-3. Excluded from the table: a new test of this route cannot go red. |

### Delivery inventory

No new queue, outbox, session input or recovery path. `OutputJson` is already stored. `ToDto` reads it in the same process that builds `GET /api/review-runs/{id}`. The recipient is that response body, keyed by the run id in the URL and `nodeId` on each node. GH61 is the producer-to-recipient test: the seeded rows are the producer, the GET is the recipient, and a request or a database insert alone is not the receipt. There is no busy, already-eligible, or enqueue-failure case, and no `UserPrompt`, because nothing is dispatched. The execution output route is a different synchronous read of the same stored document; this slice does not change its producer. Substitutes: none for GH61. The unit rows call the readers directly and do not stand in for the GET.

### Proves it works now

Each server method below is one `[Test]` with no `[Arguments]`, so one TUnit result. The extra cases are further executions inside that method. On this base the method still fails at the first statement S1 names, before those cases run. Classification is on each V line.

- V-1: A select document projects every returned candidate, leaves missing and wrong-typed fields absent, keeps a stored false and a stored 0, keeps an empty array empty, cuts text at 240, and still returns null for `{broken`. A categorise object with no `candidates` property keeps `changeKind` and omits both new fields. | Unit `Card2180NodeVerdictProjectionTests.Select_candidates_keep_probability_reason_and_rejected_checks` | CP-1 red, CP-2 green | `candidates` present; `perf-02` selected false, probability 0.1, reason `no loops`; `sec-01` selected true; `selectedChecks` is only `sec-01`. A candidate with no `selected` and no `probability`, and one whose `selected` is the string `"true"`, omit those properties. A candidate with no `id` is absent. A stored `selected: false` and `probability: 0` stay false and 0. `{"candidates":[]}` returns an empty list and `candidatesOmitted` 0. A 300-`a` reason has length 240 and ends with `…`. A reason of 238 `a` characters plus U+1F600 plus `zzz` projects to 238 `a` characters plus `…` (length 239); the character before `…` is `a`. `{"changeKind":"bugfix"}` reads `bugfix` and omits `candidates` and `candidatesOmitted`. `{broken` returns null.
- V-2: Rejected rows stop at 32, highest numeric probability first, ties by stored index. Shadow-selected rows stay, outside that cap. A stored 0 sorts as a number, ahead of a missing probability. | Unit `Rejected_candidates_stop_at_thirty_two_preferring_a_probability` | CP-1 red, CP-2 green | One selected plus 33 rejected at `0.01 * (i + 1)`: `candidatesOmitted` 1, the selected id first, 32 rejected, the 0.01 id omitted. Forty shadow-selected plus those 33: all 40 shadow ids present, `candidatesOmitted` still 1. Two rejected at 0.2 stored `low-a` then `low-b`, plus 40 with no probability: `low-a` before `low-b`, then 30 unscored, `candidatesOmitted` 10. Thirty-three rejected all at 0.2, stored `tie-00` through `tie-32`: `tie-32` is the omitted id. Thirty-two rejected at probability 0, stored `z-00` through `z-31`, plus one earlier rejected with no probability: the unscored id is omitted and `z-31` is present.
- V-3: The verdict's boolean, string lists and `policySource` project, including false, empty and a bot-approve row that only has `notChecked`. Missing keys stay absent. | Unit `Approval_fields_project_the_verdict_and_leave_missing_keys_null` | CP-1 red, CP-2 green | The S1 `ApprovalVerdict` is not null and has `required` true, that reason, that not-checked item and `policySource` `instance`. `{"rationale":"because"}` keeps the rationale and omits `required`, `reasons`, `notChecked` and `policySource`. An `ApprovalRecord` with `ci-green` and `no-open-human-threads` and a null rationale is not null, has those two items, and omits `required`. `required` stored as `"true"` is absent. `{"required":false}` is not null and `required` is false. `"reasons":[]` and `"notChecked":[]` stay empty arrays. A 300-character not-checked item has length 240 and ends with `…`. A Decision row and `{broken` return null.
- V-4: `GET /api/review-runs/{id}` shows the new fields because `ToDto` already returns the readers. | Integration `ReviewWorkflowApiTests.GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null` | CP-3 | Select `candidates` length 2, `perf-02` selected false, probability 0.1, reason `no loops`, `candidatesOmitted` 0, `selectedChecks` still the `sec-01` pair. The seeded needs-human row has `approval.required` true. The seeded bot-approve row has `approval.notChecked` containing `ci-green`. `{"rationale":"because"}` keeps the rationale and `required` is absent. The existing categorise, legacy, odd and group assertions still hold.
- V-5: The panel lists the fixture's three candidates as text, including a rejected row, a shadow-selected row, `p 90%`, and the omitted-count sentence. A reason that looks like a tag is text. | Client `NodeSidePanel.test.tsx` `shows each candidate's probability, reason and a rejected check` | CP-4 red, CP-5 green | The list named `Check selection` shows, in order, `sec-01` with `selected` and `p 90%` and reason `touches parsing`, then `perf-02` with `not selected`, then the shadow-selected id with `shadow selected`. `querySelector('img')` is null while the text `<img src=x onerror=alert(1)>` is present. `candidatesOmitted: 1` shows `1 more rejected checks are on the execution output`. On S3 the list is absent.
- V-6: `required: false` shows `No human required`. `required: true` shows `Human required`. A bot-approve object with only `notChecked` shows that list and no human line. | Client `shows the verdict, including a false required and a not-checked list` | CP-4 red, CP-5 green | `data-field="human-required"` reads `No human required`, the reason is present, and `ci-green` is present. A second render with `required: true` and a null rationale shows `Human required` and no rationale node. A third render whose only verdict field is `notChecked: ['ci-green']` shows `ci-green` and no `human-required` node. On S3 the approval group is absent.

Recipe for V-1 through V-3: build a `ReviewNodeExecution` with `OutputJson` from `ReviewWalk.ToJson` of a `SelectOutput`, `ApprovalVerdict` or `ApprovalRecord`, or from the raw JSON named above. Call `NodeDecisionFields.Read` or `NodeApprovalFields.Read`. Serialize with `ReviewWalk.Json`. Reachability is the reader on `Kind == Decision` or `Kind == Code`; a non-object element and a missing `id` are skipped inside the candidate loop; the cut runs on each projected string. Oracle is the property assertions on that line. Variant is the executions inside the one method, not a parameterized row.

Recipe for V-4: the class factory and `SeedAsync` already used by GH61. Add the two Code rows from S2. One GET. Reachability is `ToDto` to `Read`. Oracle is the JSON properties above. The output route is not called.

Recipe for V-5 and V-6: `nodeDecisionFixture.ts` holds the three candidates and the two approval objects. The tests render it through `NodeSidePanel` the way the existing 24 tests render `execution()`. `makeExec` copies optional `decision` and `approval` onto the synthesised select, needs-human, bot-approve and rich-run select steps. Reachability is `decisionFields` / `approvalFields` and React text children. Oracle is the role, `data-field` and `querySelector` assertions. CP-4's first failure is the missing `Check selection` list and the missing approval group.

### Guards the regression

- R-1: An older decision with no `candidates` array still renders `Selected checks`, and an approval with no rationale, facts or notes still renders no approval group. | The 24 existing `it` blocks in `NodeSidePanel.test.tsx`. Decisive: the selected-checks list text in the first decision test, and `queryAllByRole('group', { name: 'Approval rationale' })` length 0 in the second approval test. CP-4 passes these 24 while the two new tests fail. CP-5 passes all 26.
- R-2: Copying `decision` and `approval` onto seeded executions leaves the fake API's finding batch, round, assign and workflow validation results as they are. | `fakeReviewApi.test.ts`, 5 tests, all passed on CP-5.
- R-3: `GET /api/review-runs/{id}/executions/{executionId}/output` stays the redacted 256 KiB document. | No new test. A test of an unedited route cannot fail on this base, so it would be a stub. Review's decisive check is the diff: `ReviewRunEndpoints.cs` and `ReviewExecutionArtifactReadService` are untouched, and GH61 does not call that route.
- R-4: GH61's categorise scores, the legacy and odd decisions, and the group row stay without a `decision` object, and `selectedChecks` stays the chosen pair. | The assertions already in that method, plus V-4's `selectedChecks` pair. CP-3.

### Guard inventory

| Guard | Plan invariant | PC |
|---|---|---|
| G-1 | D-2. A missing `required` stays absent. A false default would show `No human required`. | PC-1 |
| G-2 | D-3. At most 32 rejected candidates. | PC-2 |
| G-3 | D-3. Numeric probabilities come first, highest first. | PC-3 |
| G-4 | D-4 and D-5. A candidate reason is a React text child. | PC-4 |
| G-5 | D-3. Shadow-selected candidates stay in the list and do not consume the rejected cap. | PC-5 |
| G-6 | D-4. Projected text is cut to 240 characters and ends with `…`. | PC-6 |
| G-7 | D-4. The cut steps back one code unit when it would split a surrogate pair. | PC-7 |
| G-8 | D-2. A missing or non-boolean `selected` stays absent, so the candidate is not forced into the rejected cap. | PC-8 |
| G-9 | D-2. A missing or non-numeric `probability` stays absent, so it does not sort as 0. | PC-9 |
| G-10 | D-3. Equal probabilities keep stored order, which decides who is omitted inside a tie. | PC-10 |
| G-11 | Behaviour. Decision JSON that does not parse returns null instead of failing the run GET. | PC-11 |
| G-12 | Behaviour. Approval JSON that does not parse returns null instead of failing the run GET. | PC-12 |
| G-13 | D-2 and D-5. A stored `required: false` stays false. | PC-13 |
| G-14 | D-2. A present empty `candidates` array stays empty and `candidatesOmitted` is 0. Null would hide the array and fall back to the chosen-check list. | PC-14 |
| G-15 | D-2 and D-3. A stored probability 0 stays a number and sorts ahead of a missing probability. | PC-15 |
| G-16 | D-2. `candidatesOmitted` stays absent when there is no `candidates` array. It does not take `callsOmitted`'s shipped 0 default. | PC-16 |

Sixteen guards, sixteen PCs, none unmapped, no guard shares a PC. Contract cases that are not their own guard are the V assertions above (wrong-typed `"true"`, no `id`, bot-approve `notChecked`, rationale-only absence).

### Positive controls

Post-land Mutation only. One cycle at a time: one compiling edit, one method-scoped run, confirm the named assertion is the failure, restore, run that same method green. A build error, a fixture error, or zero tests is not a red. Server filter is the method path. The client control uses the vitest name.

Server methods:

`/*/*/Card2180NodeVerdictProjectionTests/Select_candidates_keep_probability_reason_and_rejected_checks`

`/*/*/Card2180NodeVerdictProjectionTests/Rejected_candidates_stop_at_thirty_two_preferring_a_probability`

`/*/*/Card2180NodeVerdictProjectionTests/Approval_fields_project_the_verdict_and_leave_missing_keys_null`

- PC-1, breaks G-1. In `NodeApprovalFields.Read`, when `required` is missing, set it false. Method: `Approval_fields_project_the_verdict_and_leave_missing_keys_null`. Red: the rationale-only row has `required` present and false. Green: that property is absent.
- PC-2, breaks G-2. Drop the `Take(32)` on rejected candidates. Method: `Rejected_candidates_stop_at_thirty_two_preferring_a_probability`. Red: the 33-rejected execution has `candidatesOmitted` 0 and 33 rejected ids. Green: omitted is 1 and the 0.01 id is the one left out.
- PC-3, breaks G-3. Sort rejected by stored index only. Same method. Red: the 0.01 id is kept and the highest probability is omitted. Green: the 0.01 id is the omitted id.
- PC-4, breaks G-4. Render the candidate reason with `dangerouslySetInnerHTML`. Command: `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx -t 'shows each candidate'`. Red: `querySelector('img')` finds an element. Green: it is null and the tag is text.
- PC-5, breaks G-5. Treat `shadowSelected` as rejected and let the cap apply. Method: `Rejected_candidates_stop_at_thirty_two_preferring_a_probability`. Red: on the 40-shadow execution a shadow id is absent, or `candidatesOmitted` is not 1. Green: all 40 ids are present and omitted is 1.
- PC-6, breaks G-6. Return projected strings unchanged. Method: `Select_candidates_keep_probability_reason_and_rejected_checks`. Red: the 300-`a` reason has length 300. Green: length 240 and it ends with `…`.
- PC-7, breaks G-7. Cut to 239 code units plus `…` with no surrogate backstep. Same method. Red: the character before `…` in the U+1F600 fixture is a high surrogate. Green: the value is 238 `a` characters plus `…`.
- PC-8, breaks G-8. When `selected` is missing or not a JSON boolean, store false. Same method. Red: the candidate with no `selected` has that property present and false. Green: the property is absent.
- PC-9, breaks G-9. When `probability` is missing or not a JSON number, store 0. Same method. Red: the candidate with no `probability` has that property present and 0. Green: the property is absent.
- PC-10, breaks G-10. On equal probabilities, sort by descending stored index. Method: `Rejected_candidates_stop_at_thirty_two_preferring_a_probability`. Red: `tie-00` is omitted and `tie-32` is kept. Green: `tie-32` is the omitted id.
- PC-11, breaks G-11. Remove the `JsonException` catch in `NodeDecisionFields.Read`. Method: `Select_candidates_keep_probability_reason_and_rejected_checks`. Red: `{broken` throws. Green: `Read` returns null.
- PC-12, breaks G-12. Remove the `JsonException` catch in `NodeApprovalFields.Read`. Method: `Approval_fields_project_the_verdict_and_leave_missing_keys_null`. Red: `{broken` throws. Green: `Read` returns null.
- PC-13, breaks G-13. Leave `required` unset when the JSON boolean is false. Same method. Red: `{"required":false}` omits `required`. Green: `required` is present and false.
- PC-14, breaks G-14. When the projected candidate list is empty, leave `candidates` and `candidatesOmitted` null. Method: `Select_candidates_keep_probability_reason_and_rejected_checks`. Red: `{"candidates":[]}` omits `candidates`. Green: the array is empty and `candidatesOmitted` is 0.
- PC-15, breaks G-15. Treat probability 0 as missing. Method: `Rejected_candidates_stop_at_thirty_two_preferring_a_probability`. Red: the unscored id is kept and `z-31` is omitted. Green: the unscored id is omitted and `z-31` is present.
- PC-16, breaks G-16. Set `candidatesOmitted` to 0 when the object has no `candidates` array. Method: `Select_candidates_keep_probability_reason_and_rejected_checks`. Red: `{"changeKind":"bugfix"}` has `candidatesOmitted` 0. Green: that property is absent and `changeKind` is still `bugfix`.

Payloads (the 300-`a` string, the surrogate string, `<img src=x onerror=alert(1)>`, the probability sequences, `tie-00`..`tie-32`, `z-00`..`z-31`) are the literals named here. Line binding is after Code.

### Out of scope

`SelectChecksAsync`, `LanguageOf`, `ReviewService.ToDto`, the execution output route, `ReviewCliTranscript.Redact` on the run GET, `Evaluated`, the trace export, Storybook as a row, migrations, a new route, and card points 1, 2 and 4. A master land does not restart a host. No feature flag. Parking stays as it is (CARD-1083). No `--platform` and no `--runner`.

### Existing tests affected

`client/src/api/**` matches the `contracts` row of `tests/impacted-classes.json` (`ContractSnapshotTests`). That class does not snapshot `GET /api/review-runs/{id}`. It is not a checkpoint row. `ReviewDtos.cs` is not under `server/**/Dtos/**`, and no endpoint file changes, so the server side of that row is not selected. No migration, operation-label, remote-script or statement-budget row matches.

`NodeDecisionCallsTests` and `DecisionChainTests` call `NodeDecisionFields.Read` and are not in the closed list. Their fixtures carry `changeKind` or calls. V-1's categorise object is the witness that a decision without `candidates` still returns. `ReviewWorkflowApiTests` contributes only GH61. The other methods of that class are not ordinary scope.

### Checkpoints

Adopted CP-1 through CP-5. One isolated build per building row, fresh `bin-c2180-s1/` and `bin-c2180-s2/`. CP-3 reuses CP-2 because both are `After` S2; a second bin of the same project and `After` is the duplicate the importer warns on. CP-1 and CP-2 cannot share a build. Client rows are command rows through `scripts/antiphon test-client`. Min is the TUnit executed-result floor. The two client rows are `n/a`. No `totalTimeoutMinutes`. Each `After` is its own run. Derived row ceilings `max(15, 3 * EstimatedMinutes)` are 42, 42, 24, 18 and 18 minutes, each under the 45-minute advisory.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2180-s1/` | verdict-red | `/*/*/Card2180NodeVerdictProjectionTests/*` | V-1, V-2, V-3 | exit 1; 3 executed, 3 failed; first failures are `candidates` absent, `candidatesOmitted` absent, and `Read` null | 3 | 14 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2180-s2/` | verdict-green | `/*/*/Card2180NodeVerdictProjectionTests/*` | V-1, V-2, V-3 | 3 executed, 0 failed | 3 | 14 |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2180-s2-rw-cp-3/` | verdict-route | `/*/*/ReviewWorkflowApiTests/GH61_decision_executions_carry_structured_fields_and_legacy_rows_read_null` | V-4, R-4 | that method, 0 failed | 1 | 8 |
| CP-4 | S3 | n/a | panel-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx` | V-5, V-6, R-1 | exit 1; 26 tests; the two new tests failed; 24 passed | n/a | 6 |
| CP-5 | S4 | n/a | panel-green | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx src/features/review/fake/fakeReviewApi.test.ts` | V-5, V-6, R-1, R-2 | `CLIENT TESTS EXIT CODE: 0`; 31 passed, 0 failed | n/a | 6 |

`nodeDecisionFixture.ts` and `seed.ts` sit under `client/src/features/review/fake/`. CP-4 and CP-5 lint `client/src/features/review/run` only. Both files are in `tsconfig.app.json`, which has `noUnusedLocals` and `noUnusedParameters`, and CP-5 executes them through the panel test and `fakeReviewApi`. A second lint path would be a second command row and would repeat typecheck and Vitest. That is the recorded lint gap, not a missing seam.

### Cost

Ordinary V/R floor is 14 + 14 + 8 + 6 + 6 = 48 minutes. S1 is CP-1 (14). S2 is CP-2 and CP-3 (22). S3 is CP-4 (6). S4 is CP-5 (6). Each slice is under 30 minutes. Slot wait is outside the column.

PC floor, provisional, using the same 14-minute unit figure for each server build-and-run and the 6-minute client figure: 15 server controls (every PC except PC-4) times a red run and a green run, plus PC-4 twice. 15 * 2 * 14 + 2 * 6 = 432 minutes. Each cycle re-leases its own build. There is no measured p95 of these methods; the 14 and 6 are the census stand-ins in the performance budget below. Code records a measured row that exceeds its `EstimatedMinutes` and does not raise the column to hide it.

R10. V-1 through V-3 start no child process: in-process `JsonDocument` only. CP-3 starts no CLI. The class factory boots one in-process TestServer and one isolated schema on the assembly Postgres container, once for the class, then one HTTP GET. Record that boot as the fixture phase. CP-4 and CP-5 start tsc, eslint and vitest inside the one `test-client` process; each test starts nothing further. No assertion matches command text. No pass or fail depends on host speed. The `90%` oracle is the formatter the existing answer test already uses. `npm ci` is once per worktree when `client/node_modules` is missing, reported beside the row, and is not part of the 6 minutes.

Saving against a fresh bin on CP-3 is one `Antiphon.Tests` compile. The cited census median is 507 seconds. That is the quantified saving. The unit rows share no build with the client rows, and CP-1 cannot reuse CP-2.

## Performance budget

No test was executed for this plan. The new methods do not exist yet, so there is no measured p95. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. CP-1 and CP-2 use 14 minutes, which covers 784 seconds plus that census's 12-second startup. Two times 784 seconds is 26.2 minutes, under the 42-minute importer ceiling. CP-3 reuses the build. Its 8 minutes is a provisional host-startup ceiling for one integration method on the class's existing Postgres factory, not a measured p95. CP-4 and CP-5 use 6 minutes, the nearest client checkpoint shape (one file through `test-client`, including its gates). `client/node_modules` was not installed for this plan, and `logs/client-tests.log` was not read as a measurement. If a row's wall exceeds its `EstimatedMinutes`, the Code report records the measured minutes. The column is not raised to absorb a hang.

The ordinary Code floor is 14 + 14 + 8 + 6 + 6 = 48 minutes, the same figure as Verification design's Cost. The PC floor there is 432 minutes. S1 is CP-1 (14). S2 is CP-2 and CP-3 (22). S3 is CP-4 (6). S4 is CP-5 (6). Each is under 30 minutes. A selection or run observed over 30 minutes gets a Debug task with that timing. Slot wait is outside `EstimatedMinutes`. The same census reports slot-wait median 45 seconds and p90 421 seconds. Exit 4 is reported and is not retried unleased.

Phases, all provisional. CP-1 and CP-2 start no child process and no container. CP-3 uses the factory the class already owns: one web host and its Postgres for the class, not per assertion. Record that startup as the fixture phase, not as zero. CP-4 and CP-5 are typecheck, then lint of `client/src/features/review/run`, then the Vitest body. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of the 6 minutes. The only client timeout is `testTimeout: 20_000` in `client/vite.config.ts`. A per-file override is refused. Do not add a row timeout. Do not set `totalTimeoutMinutes`. Recording is the checkpoint receipt, the TRX, and `logs/client-tests.log` for the client rows. Unavailable phases stay unknown.

## Mutation pack

The closed pack is Verification design's positive controls, PC-1 through PC-16. PC-1 through PC-4 below match that section. SourceLanding, after Review. Not part of the checkpoint table. One method-scoped control at a time, restored before the next. A build or fixture error is not a red. The server controls use:

`/*/*/Card2180NodeVerdictProjectionTests/Select_candidates_keep_probability_reason_and_rejected_checks`

and

`/*/*/Card2180NodeVerdictProjectionTests/Rejected_candidates_stop_at_thirty_two_preferring_a_probability`

and

`/*/*/Card2180NodeVerdictProjectionTests/Approval_fields_project_the_verdict_and_leave_missing_keys_null`

The client control uses:

`scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/workflow/NodeSidePanel.test.tsx -t 'shows each candidate'`

- **PC-1, missing `required` becomes false.** In `NodeApprovalFields.Read`, set `required` from `GetBoolean` with a false default when the property is missing. Detecting: the rationale-only row, where `TryGetProperty("required")` must be false. Red: the property is present and false. Restore. Green: the property is absent.
- **PC-2, the cap keeps every rejected row.** Compare `MaxReturnedRejectedCandidates` as if it were the full list (drop the `Take(32)`). Detecting: `Rejected_candidates_stop_at_thirty_two_preferring_a_probability`, `candidatesOmitted` 1. Red: omitted is 0 and 33 rejected are returned. Restore. Green: omitted is 1.
- **PC-3, stored order replaces probability order.** Sort rejected by stored index only. Detecting: the same method, the probability-0.01 id is the one omitted and the two 0.2 ids come first. Red: the first rejected ids are the stored prefix, so 0.01 is kept and a high probability is omitted. Restore. Green: 0.01 is the omitted id.
- **PC-4, the reason is HTML.** Render the candidate reason with `dangerouslySetInnerHTML`. Detecting: the client test's `querySelector('img')` is null. Red: an `img` element is present. Restore. Green: the tag is text and `img` is null.

## Activation

No schema change, so nothing is applied before the new server reads old rows. Rows written by today's `SelectChecksAsync` and `BotApproveAsync` already contain the keys this reader projects. Rows that predate a key show that field absent. The new client hides a missing list and keeps the chosen-check list. The old client ignores the new JSON. No feature flag. No runner restart. A master land does not activate the server.
