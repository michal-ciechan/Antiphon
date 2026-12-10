# CARD-2162 confidence-gated source conversion

GitHub #68 stays open. Read-only: no comment, label, or close. This plan is the open remainder only. The watcher and compare (`88bc1761c`), layer re-merge with confidence and `sources.lock` (`dccdcc778`, `763045da4`), pin history, and `Review:Layers:MergeEvidence` (`2e2ccd330`) stay as they are. Do not rebuild them.

Plain `Review:Sources` conversions still return Markdown with no confidence, no per-output rationale, and no write (`ReviewSourceDrafts.DraftAsync`, `server/Application/Review/ReviewSourceDrafts.cs:53-58`). `Review:SourceDraftChain` defaults null, so the periodic pass drafts nothing (`ReviewDecisionSettings.cs:617-622`, `ReviewSourceWatcher.DraftMovedAsync` at `689-693`). A moved source stays a person gate (`ReviewSourceWatcher.cs:178`). Accept stores the draft and moves the pin (`ReviewSourcePins.AcceptedDraft`, `69-84`). This plan adds the structured draft and the auto-accept of that pin.

One code slice. TestDesign is the next stage. This plan's `### Checkpoints` table is the closed row list TestDesign wraps. TestDesign does not add a second `### Checkpoints` heading.

Master at plan time: `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`. Investigate note: `8c4b4c0e607677d50e005d860f68b14b597d0da2:docs/investigations/2026-12-10-card-2162-upstream-prompt-source-watch.md`.

## Decisions

D-1. An approved conversion is stored on the pin event. It is not opened as a pull request. `Review:SourceDraftDelivery` is `draft` (the default) or `files`. `draft` matches `Review:Layers:MergeDelivery` (`ReviewLayerSettings.cs:89-99`): the proposal waits on the source, and the accept records it. `files` writes only the declared outputs that passed the guards, under `Review:InstanceChecksPath` for checks and onto an already configured instruction path for instructions. `pull-request` is refused at startup. Rejected: opening a PR. Instance checks live on the server filesystem, not in a bundle repo. Layer PR delivery (`ReviewSourceWatcher.DeliverAsync`) belongs to layer bundles and to `MergeEvidence`, which this card leaves alone. Rejected: writing on a person accept. `ReviewSourcePinService.DecideAsync` stays the human route and is not edited. A person accept still only stores the draft and moves the pin. File writes happen only from `ReviewSourceDraftAccept.CommitAsync`, and this slice calls that only from the auto-accept path.

D-2. `Review:SourceDraftAutoAccept` is a bool, default false. False keeps today's person gate even when confidence, diff size, and guards would pass. The draft still records confidence and rationales. True accepts the upstream pin when the gate below is `auto-approved`. The actor is `antiphon:source-draft`. Rejected: default true. The card's apply path is opt-in. Rejected: reusing `Review:Layers:MergeMinConfidence` as the switch. Layers and plain sources are different gates.

D-3. The confidence bar is `Review:SourceDraftMinConfidence`, a double, default 0.8, allowed 0 through 1 inclusive. That is the same range and the same default as `Review:Layers:MergeMinConfidence` (`ReviewLayerSettings.cs:79`). The effective confidence is the lesser of the envelope confidence and every changed output's confidence. A missing number is a conflict, not zero. Out of range is refused at startup by `ReviewSettings.SourceProblems`. Rejected: a second per-source bar. One instance bar is enough for this slice.

D-4. The size cap is `Review:SourceDraftMaxDiffLines`, an int, default 200. Zero means no limit, the same encoding as `Review:Layers:MergeMaxDiffLines` (`ReviewLayerSettings.cs:81-87`). Negative is refused at startup. The count is added plus removed lines in the path-scoped unified diff already on `ReviewSourceStatusDto.Diff`: a line counts when it starts with `+` or `-` and is not `+++` or `---`. A diff that is null, starts with `(diff unavailable:`, or contains the watcher's `\n[diff truncated]` marker (`ReviewSourceWatcher.cs:760`) never auto-accepts. Rejected: default 0. Layer re-merge shipped that default after the 2026-12-08 steer. This slice's auto-accept is off by default, and turning it on must still bound the diff. Two hundred lines is the cap an operator gets until they set another.

D-5. The model answer for a conversion is one JSON object, not Markdown. The conversion rules in `ReviewSourceDrafts.Guidance` stay, including the sentence that contains `process text` and the rule that a new check starts as `status: shadow`. The "Answer in Markdown" paragraph (`ReviewSourceDrafts.cs:33-36`) is replaced by the envelope below. Text that is not that object is stored as today (truncated at `MaxDraftChars`) with `Method` null, `Confidence` null, and gate `human`. `With_a_draft_chain_the_watcher_drafts_a_moved_source_once_per_upstream_commit_and_shows_it` keeps `Text == "## ACME-0001\nDrafted."`. Rejected: scraping confidence out of prose. The model output is untrusted and the rationale has to be a field.

D-6. Written checks stay `status: shadow` until a person promotes them by editing the file. This slice has no promotion route. `ReviewCheckParser.Parse` is called and not edited. A changed check is a guard hit unless parse errors are empty and `Status` is exactly `shadow`. Warnings do not block. `candidate`, `retired`, and `active` do not auto-write. Replacing an existing active file with a shadow file is allowed only when the model itself wrote `shadow`, and only on the `files` auto-accept path. That check then stops posting, which is the conservative outcome. Both `SourceDraftAutoAccept` and `SourceDraftDelivery=files` are off by default, so this does not happen until an operator sets both. Rejected: keeping the previous status. That would let a draft stay `active`, which is more permissive than shadow. Rejected: rewriting `active` to `shadow` in the stored bytes. The person must see the text the model produced.

D-7. A draft must not lower `requiresHuman` from true to false. The existing file is parsed with `ReviewCheckParser.Parse`. When that check has `RequiresHuman` true and the drafted check has it false, the output is a guard hit, nothing is written, and the pin does not move. Raising `requiresHuman`, or leaving it, is allowed. Rejected: a keyword scan of the prose for the words settings, secrets, workflow, or approvals. The writer never opens those files. The bound is the path allow-list and the check parser.

D-8. Every auto-accept writes one `ReviewSourcePinEvent` using the columns that already exist (`ReviewEngine.cs:712-757`, mapped at `ReviewEngineModel.cs:345-362`). No new column and no migration. `MergeMethod` is `agent`. `MergeModel` is the served model, capped at 200. `MergeConfidence` is the effective confidence. `OldHash` and `NewHash` are `ReviewBundle.HashOf` of the before and after maps, keyed `check:<id>` and `instructions:<path>`, lowercase hex, 64 characters. Unchanged outputs keep the current file text, or empty when the file is missing. `PullRequestUrl` stays null. `DraftOrigin` is `source-draft` (12 characters; the column max is 16). `Actor` is `antiphon:source-draft`. `Action` is `Accepted`. The `Draft` string is the rendered Markdown of the envelope, capped at `MaxDraftChars`, so the rationale survives a restart. The structured list lives on the in-memory draft only. Rejected: a JSON column for the outputs. That would be a migration.

D-9. `ReviewSourcePins.WithMerge` (`ReviewSourcePins.cs:90-100`) also copies those columns when `draft.Method` is `source-draft`. Today it returns unchanged unless `Method` is `agent-remerge`. A person accept of a parsed conversion therefore records the model's confidence too. The recorded confidence is the model's, including when the person edits the text. Rejected: scoring the edited text again. `DecideAsync`'s control flow is not otherwise changed.

D-10. Auto-accept of a source that flags a check should respect CARD-2183's passing-eval switch once that switch exists. It does not exist on this master. This slice does not call it and does not edit `DecideAsync`. The later slice is named under Overlap. Until an operator sets `SourceDraftAutoAccept`, no auto-accept runs, so the gap is closed by the default.

## Ground truth

| The card assumes | What this master does |
|---|---|
| A job compares each source's upstream SHA with the recorded pin | Met. `ReviewSourceWatcher` is a `BackgroundService`. `SourceWatchMinutes` defaults to 0 (on request). `POST /api/review-sources/check` runs a check. Left alone. |
| The agent drafts merged checks and instructions with a confidence and a rationale per change | Open for plain sources. `DraftAsync` returns Markdown, model, and cost. Layer re-merge already stores per-item rationale and confidence (`ReviewLayerReMerge.cs:241-243`). Not a substitute. |
| Auto-apply when policy, confidence, and diff size allow | Open. Layer re-merge auto-approves at `ReviewLayerReMerge.cs:212-239`. A plain moved source stays a person gate. Accept does not write check files. |
| Re-merge only changed paths, and keep old SHA, new SHA, diff, and approver | Met for the compare and for `ReviewSourcePinEvent`. The merge columns (`MergeMethod`, `MergeModel`, `MergeConfidence`, `OldHash`, `NewHash`, `PullRequestUrl`) are nullable and already mapped. `WithMerge` fills them only for `agent-remerge`. |
| Optional A/B on the gate | Met for layer pull requests via `Review:Layers:MergeEvidence`, default false. Left alone, including for this auto-accept. |
| `LearnProposal` is the gate | Stale. `LearnProposal` is the learn-from-findings loop (`ReviewLearnService.RefuseAsync`, `ReviewService.DecideAsync`). This slice does not use it. The gate remains `POST /api/review-sources/{name}/accept\|reject`. |

## Envelope

`ReviewSourceDrafts.Request` still sends four inputs: `source`, `upstream-diff`, `converted-checks`, `converted-instructions`. Bounds sent to the model, all existing constants: the diff body is capped at `ReviewSourceWatcher.MaxDiffChars` (20_000) inside `Request`, even when a caller passes a longer `status.Diff`; each converted corpus stays capped at `MaxOutputChars` (40_000); the model text stored as `Text` stays capped at `MaxDraftChars` (100_000). A cap that fires adds the truncation marker and, for a parsed envelope, a conflict, so auto-accept does not run on a truncated diff or a truncated draft.

The object, with no Markdown fence around it:

```json
{
  "confidence": 0.91,
  "outputs": [
    {
      "kind": "check",
      "name": "ACME-0001",
      "rationale": "upstream now flags unbounded retries",
      "confidence": 0.91,
      "unchanged": false,
      "text": "---\nid: ACME-0001\nstatus: shadow\n---\n# @model: Prompt\n...\n"
    }
  ],
  "dropped": ["process: how to post the comment"]
}
```

`kind` is `check` or `instructions`. `name` is the declared check id or the declared instruction path. Every declared output appears once. An unknown name, a duplicate, or a missing declared output is a conflict. `unchanged: true` records the rationale and does not write; `text` is ignored. A changed output needs `text` and `confidence`. `dropped` is notes only and is never written. `rationale` is capped at 500 characters in the stored output.

A parsed envelope sets `Method` to `source-draft`, renders Markdown into `Text` (one heading per output, the rationale, then the file text, then Unchanged and Dropped), and fills `Outputs`. `Files` holds changed texts only, keyed `check:<id>` and `instructions:<path>`.

## Gate

Same shape as `ReviewLayerReMerge.cs:212-239`. Reasons, any one of which sets the gate to `human`:

- any conflict (not the envelope, truncated diff, truncated draft, unavailable diff, missing or extra output, parser errors, id mismatch)
- effective confidence below `SourceDraftMinConfidence`
- `SourceDraftMaxDiffLines > 0` and the diff line count is greater
- any guard hit
- `SourceDraftAutoAccept` is false

Guard hits:

- a changed check whose parse has errors, whose front-matter id differs from the declared id (ordinal, ignore case), or whose status is not `shadow`
- `requiresHuman` lowered from true to false against the existing file
- a check path that is not under `Review:InstanceChecksPath` after `Path.GetFullPath`
- an instruction path that is not an exact full-path match to `Review:ReviewerInstructionsPath` or one `Review:RepoReviewerInstructions` path
- a declared path that contains a `..` segment
- a changed text longer than `MaxOutputChars`

`Review:SourceDraftAutoAccept` false is a reason even when nothing else fired, so the default stays a person gate. The draft still carries confidence, rationales, `DiffLines`, `GuardHits`, `Conflicts`, and `Reasons`. Gate strings are the existing `auto-approved` and `human` constants on `ReviewLayerReMerge`. `ApprovalRule` is `source-draft` when the gate is `auto-approved`, and null otherwise. `MergeGate` reuses `ReviewLayerMergeGateDto` with the two new setting keys as the source labels.

Check paths. `ReviewSourceDrafts` gains `internal static string? FindCheckFile`, using the match already in `ConvertedChecks` (`ReviewSourceDrafts.cs:66-74`): file name without extension, else a front-matter `id:` line in the first 20 lines, via `ReviewCheckCatalogue.InstanceFiles`. An existing file is overwritten only when its full path is inside the instance root. A new file is `{category}/{id}.md` only when the parsed category and the id are each one segment matching `^[A-Za-z0-9][A-Za-z0-9-]{0,40}$` and `^[A-Za-z0-9][A-Za-z0-9-]{0,80}$`. No new folder is invented. `delivery=files` with a missing instance directory is a guard hit and does not accept.

Instruction paths. The allow-list is the non-empty `ReviewerInstructionsPath` and each `RepoReviewerInstructions.Path`. The declared path must equal one of those after `GetFullPath`. A relative path that merely canonicalizes onto an allowed file is still refused when it contains `..`. A missing allowed file is created only when its parent directory already exists. A new instruction path the operator did not configure is a guard hit.

Write order when the gate is `auto-approved` and delivery is `files`. Read the old bytes. Write each target to a sibling temp (`<name>.antiphon-draft`). If a temp write fails, delete the temps, restore nothing, do not pin, and leave the gate `human` with the IO error. Then replace. If a replace fails, write the old bytes back for every target already replaced (delete the file when it did not exist), delete remaining temps, do not pin, and leave the gate `human`. Pin only after every replace succeeds. `delivery=draft` skips the file steps and pins. Pin failure after a successful replace leaves the files in place and the source `moved`; the next pass may draft again and rewrite the same bytes. That residual is accepted. Pin-before-write is rejected: a pin that moved with stale files would not be retried, because the source would read as `current`.

The pin row matches `AcceptReMergeAsync` (`ReviewSourceWatcher.cs:391-406`) with this slice's actor, origin, and hashes. `FlaggedOutputs` stays the declared `check:` and `instructions:` lines. `ChangedPaths` is the path-scoped compare. The note is capped at 2000 and names the rule, the confidence, the bar, the line count, the cap, the chain, the model, and the upstream range. `WithMerge` fills the merge columns. When no `IReviewSourcePinStore` is registered, auto-accept logs and leaves the in-memory draft, the same as `AcceptReMergeAsync` when the store is missing. Production registers the store.

## Failure modes

| Case | What happens |
|---|---|
| Model throws `DecisionChainException` | Logged. That source is not accepted. The loop continues with the next moved source. The next watch pass tries the failed source again, because its draft is still absent. `SourceWatchMinutes` defaults to 0, so this does not spend on a timer unless an operator sets one. No new retry cap. |
| Partial envelope | Parsed outputs are kept on the draft for the person. Conflicts force `human`. No write and no pin. |
| Restart mid-draft | Drafts live in `ReviewSourceWatcher._drafts` only. A restart before `CommitAsync` leaves no pin and no file write. The next pass drafts that upstream SHA again. |
| Restart after accept | The pin event is the record. The source reads as `current`. The model is not called for that SHA. |
| Same SHA, same process | `DraftMovedAsync` still skips a source whose draft is already stored (`Draft: null` at `695`). One model call per upstream SHA until the process drops the draft. |
| Two sources move in one pass | The existing sequential loop. One failure does not drop the other. Each pin key is that source's name. |
| Diff truncated or unavailable | Draft may still be stored for a person. Auto-accept does not run. |
| Replace fails halfway | Old bytes restored. No pin. Gate `human` with the IO error. |
| Non-JSON model text | Stored as today. No confidence. No auto-accept. The existing watcher test stays green. |

## Overlap with CARD-2183

CARD-2183's plan is `docs/superpowers/plans/2026-12-10-card-2183-eval-budget-and-activation-plan.md` on `origin/feat/card-task-a42ccec4`. Its S2 adds `Review:ActivationEval:Enabled` (default false) and `ReviewActivationEval.Allows`. For a check set it inserts a hold inside `ReviewSourcePinService.DecideAsync` when the action is Accepted, the source mode is not layer, and a flagged output starts with `check:`, before `pins.AddAsync`. The hold's `SourceName` is `activation-checks`. That type and that edit are not on this master.

An auto-accepted conversion that flags a check should respect that switch. This slice's auto-accept does not go through `DecideAsync`, so 2183's hook would not see it. The later slice, after 2183 S2 has landed `ReviewActivationEval.Allows` and `ReviewActivationEvalGate.AdvanceAsync`, edits only `ReviewSourceDraftAccept.TryAcceptAsync`: when the switch is on and any flagged line starts with `check:`, call `ReviewActivationEval.Allows` before `CommitAsync`. A refusal inserts the `activation-checks` hold and returns. `AdvanceAsync` is the only later caller of `CommitAsync` for that hold. When the switch is off, `TryAcceptAsync` commits as this plan says. Do not add that call here. Do not edit `DecideAsync` in this slice. 2183 also said a file dropped into `Review:InstanceChecksPath` stays ungated because nothing writes it. `WriteDeclaredOutputs` is that writer. The later slice gates it by the `TryAcceptAsync` hook above, not by a second copy of the check inside `DecideAsync`.

`LearnProposal`, `ReviewService.DecideAsync`, `ReviewCheckParser`, and `MergeEvidence` stay untouched. Also untouched: `ReviewStateTemplate.cs`, the select loop and `SimpleChangeAsync` in `ReviewSelectionSteps.cs`, `ReviewCheckCatalogue.CheckPromptPatcher`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`. Shadow promotion is the existing select behavior (`ReviewSelectionSteps.cs:131-135`): a shadow check is a separate candidate when `Review:Policy:ShadowChecks` is on. This slice does not edit that loop. A written shadow check is therefore not posted.

## Files

New: `server/Application/Review/ReviewSourceDraftAccept.cs`. Owns `Parse`, `Decide`, `TryAcceptAsync`, `CommitAsync`, and `WriteDeclaredOutputs`. Deletion test: without it, `DraftAsync`, `DraftMovedAsync`, and `WithMerge` would each reimplement the envelope, the gate, and the write. The contract is one parse, one decision, and one commit. Those three are the callers. Keep the seam. No new project and no new dependency. Not a structural change under `docs/architecture-principles.md`.

Edit:

- `server/Application/Review/ReviewSourceDrafts.cs`. Guidance paragraph, `Request` caps the diff, `DraftAsync` returns the parsed draft, `FindCheckFile` shared with `ConvertedChecks`.
- `server/Application/Review/ReviewSourceWatcher.cs`. Init-only `Outputs` on `ReviewSourceDraftDto` (`IReadOnlyList<ReviewSourceDraftOutputDto>?`). `DraftMovedAsync` calls `TryAcceptAsync` after `KeepDraft` when the draft method is `source-draft`. No change to layer re-merge, `DeliverAsync`, or `AdvanceEvidenceAsync`.
- `server/Application/Review/ReviewSourcePins.cs`. `WithMerge` only, so a `source-draft` method copies the merge columns. `DecideAsync` is not edited.
- `server/Application/Settings/ReviewDecisionSettings.cs`. The four settings and the `SourceProblems` refusals. `ReviewSourceSettingsValidator` already returns `SourceProblems` and needs no new type.
- `docs/features/012-review-engine/getting-started.md`. The watch paragraph that says auto-applying a move is not built (`2541`) and the conversion-gate paragraphs (`2561-2578`). Document the four keys, the default `draft` delivery, the shadow rule, and that a person accept still does not write files.
- `tests/Antiphon.Tests/Review/ReviewSourceConversionTests.cs`. The new methods below. The class stays `[Category("Unit")]`.

DTO and UI. `GET /api/review-sources` and `POST /api/review-sources/{name}/draft` already return the draft record. New init properties appear in that JSON. No new route. No client page reads `/api/review-sources` (no match under `client/` in `*.ts` or `*.tsx`). No client change and no `scripts/antiphon test-client` row. History already returns the merge columns; they are null until a `source-draft` or layer re-merge accept fills them.

Migration. None. The six merge columns are already nullable. `Down` is not involved. `tests/impacted-classes.json` has no row for `ReviewSourceDrafts`, `ReviewSourceWatcher`, `ReviewSourcePins`, or `ReviewDecisionSettings`. CARD-1782 for this plan: none.

## Behaviour the tests pin

Existing six methods stay, none with `[Arguments]`. Fifteen new methods, none with `[Arguments]`. Green count is 21.

1. `A_draft_records_confidence_and_a_rationale_per_declared_output`. JSON envelope, confidence 0.91, one shadow check. Asserts `draft.Confidence` and `draft.Outputs.Single().Rationale`. Also asserts the `upstream-diff` input of a 30_000 character diff is capped at `MaxDiffChars` plus the truncation marker.
2. `Policy_off_keeps_a_person_gate_and_writes_no_pin`. High confidence, small diff, policy false. Gate `human`, reason contains `SourceDraftAutoAccept`, pin store empty, instance directory unchanged.
3. `Confidence_below_the_bar_stays_with_a_person`. Policy true, confidence 0.79, bar 0.8. No pin.
4. `A_diff_over_the_line_cap_stays_with_a_person`. Cap 1, two added lines. No pin.
5. `A_truncated_diff_is_not_auto_accepted`. Diff ends with `\n[diff truncated]`. No pin.
6. `A_non_shadow_status_is_a_guard_and_is_not_written`. `status: active` under `delivery=files`. No file and no pin.
7. `A_parser_error_or_a_mismatched_id_is_not_stored`. One draft with a broken front matter, one whose `id` is not the declared id. Neither pins or writes.
8. `A_path_escape_is_not_written`. Instruction path `../appsettings.json`, and a check category `../secret`. No write outside the temp root. No pin.
9. `Delivery_draft_writes_no_file_and_files_writes_one_shadow_check`. Same clean envelope. `draft` leaves the directory empty and still pins. `files` writes `{root}/correctness/ACME-0001.md` whose parsed status is `shadow`, and the full path stays under the root.
10. `An_auto_accept_records_method_model_confidence_and_hashes`. One event: `Action` Accepted, actor `antiphon:source-draft`, `DraftOrigin` `source-draft`, `MergeMethod` `agent`, model set, `MergeConfidence` 0.91, both hashes 64 lowercase hex and different when the text changed, `PullRequestUrl` null.
11. `A_model_error_leaves_that_source_and_the_other_still_drafts`. First source throws `DecisionChainException`. Second source is drafted. Only the second can pin.
12. `Startup_refuses_an_out_of_range_bar_a_negative_cap_and_pull_request_delivery`. Three `SourceProblems` messages, each naming `Review:SourceDraftMinConfidence`, `Review:SourceDraftMaxDiffLines`, or `Review:SourceDraftDelivery`.
13. `A_draft_cannot_lower_requiresHuman`. Existing file `requiresHuman: true`, draft `false`, status shadow. No write and no pin.
14. `A_failed_replace_restores_the_old_file_and_does_not_move_the_pin`. Two changed checks. The second target's parent is a file, so the replace fails. The first file's old bytes are back. No pin.
15. `A_restart_redrafts_until_the_pin_is_accepted`. A second watcher over the same pin store does not call the model after accept. A fresh watcher with policy off, and therefore no pin, does call the model.

`FindCheckFile` is covered by test 9 (existing file overwritten in place) and test 6 (refused write). No separate method.

## Red witness

S1 red adds the output record, the unset `Outputs` property, and test 1 only. `DraftAsync` is still the constructor at `ReviewSourceDrafts.cs:58`, which does not pass confidence. The test compiles because `Confidence` already exists on `ReviewSourceDraftDto` and `Outputs` was added as an unset init property.

The method asserts confidence first, then the rationale, then the diff cap. The cap assertion would also fail on this master, because `Request` does not truncate yet. It must not be the first assertion.

First failing assertion, in `A_draft_records_confidence_and_a_rationale_per_declared_output`:

```csharp
draft.Confidence.ShouldBe(0.91);
```

Actual value on this master: `null`. The next assertion in that method, reached only after confidence is set, is:

```csharp
draft.Outputs.ShouldNotBeNull().Single().Rationale.ShouldBe("upstream now flags unbounded retries");
```

A green CP-1 is a stub. A zero-test TRX is not a red witness.

## Performance budget

Selection is one Unit class, `ReviewSourceConversionTests`, in `tests/Antiphon.Tests`. No Integration, no Slow, no client row. The class starts no web host, database, migration, or child process. The model is an in-memory `ICompletionModel`. The code host is the existing `ScriptedCodeHost`. File tests use one temp directory per test and delete it at the end. There is no shared container to hoist. Per-test `ServiceCollection` matches the class that is already there. Do not introduce a fixture for this slice.

No measured p95 exists for this class. `EstimatedMinutes` 8 on each row is provisional: one `Antiphon.Tests` compile plus this class, the same order of magnitude as other Unit rows on this tree, not a 2x p95. TestDesign may replace the 8 from a measurement. No new `[Timeout]`. The TUnit default stands. No row, batch, or run is expected over 30 minutes, so no Debug task. Slot wait is outside `EstimatedMinutes`. Build time is outside the test body. Phases that do not exist (container start, readiness, migrations, snapshot restore, host startup) are none, not zero-duration measurements. External calls are none. The recording artifact is the checkpoint receipt and its TRX. Membership is the class filter on CP-2 and the one method on CP-1.

Ordinary Code floor is 16 minutes (CP-1 plus CP-2). Authoring is about 50 minutes and is not part of the floor. Mutation is not paid by Code.

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows. The new method names do not prefix each other. The class segment `ReviewSourceConversionTests` matches the class declared in `tests/Antiphon.Tests/Review/ReviewSourceConversionTests.cs` and does not match `ReviewSourceWatcherTests`. Runner defaults were read at plan time: revision 2, `kindDefaults` empty. Session runners include both `windows` and `linux`. These rows do not pin a host or an OS.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2162-red/` | source-draft-red | `/*/*/ReviewSourceConversionTests/A_draft_records_confidence_and_a_rationale_per_declared_output*` | D-5 red witness | 1 executed, 1 failed, 0 skipped, exit 1 | 1 | 8 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2162/` | source-draft | `/*/*/ReviewSourceConversionTests/*` | D-1 through D-9 and the fifteen new methods; six existing methods stay green | 21 executed, 21 passed, 0 failed, 0 skipped, exit 0 | 21 | 8 |

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2162-confidence-gated-source-conversion-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash.

Lane is portable Unit. The card's platform is Any.

## Mutation pack

SourceLanding runs these. Code does not. Each positive control is one method on `ReviewSourceDraftAccept` or `ReviewSourceDrafts`, restored before the next. The filter is `/*/*/ReviewSourceConversionTests/<method>*`. A zero-test result or a build error is not red. Provisional floor is 64 minutes: 16 controls, about 4 minutes each for a red run and a restored green run of this Unit method, incremental compile, no host. Not measured. Not part of the Code floor.

| PC | Mutate | Test method | Expected red assertion |
|---|---|---|---|
| PC-1 | Drop the envelope confidence | `A_draft_records_confidence_and_a_rationale_per_declared_output` | `Confidence.ShouldBe(0.91)` |
| PC-2 | Drop the per-output rationale | same method | `Rationale.ShouldBe("upstream now flags unbounded retries")` |
| PC-3 | Ignore `SourceDraftAutoAccept` false | `Policy_off_keeps_a_person_gate_and_writes_no_pin` | pin store empty |
| PC-4 | Compare confidence the wrong way | `Confidence_below_the_bar_stays_with_a_person` | no pin |
| PC-5 | Ignore the line cap | `A_diff_over_the_line_cap_stays_with_a_person` | no pin |
| PC-6 | Treat a truncated diff as complete | `A_truncated_diff_is_not_auto_accepted` | no pin |
| PC-7 | Allow `status: active` | `A_non_shadow_status_is_a_guard_and_is_not_written` | no file |
| PC-8 | Ignore parser errors | `A_parser_error_or_a_mismatched_id_is_not_stored` | no pin |
| PC-9 | Skip the full-path prefix check | `A_path_escape_is_not_written` | no file outside the root |
| PC-10 | Write files when delivery is `draft` | `Delivery_draft_writes_no_file_and_files_writes_one_shadow_check` | directory empty on `draft` |
| PC-11 | Leave `MergeConfidence` null | `An_auto_accept_records_method_model_confidence_and_hashes` | `MergeConfidence` 0.91 |
| PC-12 | Stop the loop after a model error | `A_model_error_leaves_that_source_and_the_other_still_drafts` | second source drafted |
| PC-13 | Accept a bar above 1 | `Startup_refuses_an_out_of_range_bar_a_negative_cap_and_pull_request_delivery` | startup failure names the key |
| PC-14 | Allow `requiresHuman` true to false | `A_draft_cannot_lower_requiresHuman` | no write |
| PC-15 | Pin after a failed replace | `A_failed_replace_restores_the_old_file_and_does_not_move_the_pin` | old bytes restored and no pin |
| PC-16 | Draft the same accepted SHA again | `A_restart_redrafts_until_the_pin_is_accepted` | no second model call |

## Activation

No migration. No runner restart. A master land is not activation. The server process that loads this build uses the new defaults: auto-accept off, delivery `draft`, bar 0.8, line cap 200. With those defaults a moved source is still a person gate, and no file is written. The prompt text changes only when `Review:SourceDraftChain` is set. Non-JSON drafts stay text. Setting the four keys is an operator configuration change. This plan does not restart that process.

A check written under `delivery=files` is `shadow`. It is not posted. Promoting it is a later edit of the file, outside this slice. CARD-2183's switch, once landed, is honored by the later hook on `TryAcceptAsync` described above. Until that hook exists, an operator who turns `SourceDraftAutoAccept` on accepts the pin without a passing eval. The default leaves that off.

This plan does not add or change a session that waits for input. Nothing here releases a session. Parking stays disabled, and CARD-1083 does not gain a deadline.

## Out of scope

Layer re-merge, `sources.lock`, `MergeEvidence`, learn proposals, workflow-overlay re-merge, the check parser, check selection, regex checks, and any PR delivery of a plain source. A person accept that also writes files, and the CARD-2183 hold inside `TryAcceptAsync`, are the later slice named above.
