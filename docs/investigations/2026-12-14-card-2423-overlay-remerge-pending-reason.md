# CARD-2423 overlay re-merge pending reason

Confirmed on `origin/master` `e28e35a82490344d3876d71598918475389caeee`. That tip is `6517fd443eff371fcb3d3c286800dd6715cfe617` plus `test(card-2338): lower the modern ConPTY brief ceiling in the reviewer delivery witness`, which does not touch the files cited below. This branch was cut from `6517fd44`. A below-bar instance-overlay proposal stays `Pending` and stores the numeric confidence, and the pin note stays the conflict list. It does not name the confidence or the bar. Do not close CARD-2423. The slice is tiny and can go straight to Code.

## What the card asks

CARD-2423 (Backlog, Low/Normal, rank 13, id `21281a25-e833-4bd2-af36-b7052e53b22c`) says review round 3 of CARD-2164 left this as a non-blocker (review note `7b78aed9`).

A below-bar overlay proposal held pending for low confidence alone records no distinct confidence reason. The card cites `Decide` refusing auto-approve at `ReviewWorkflowOverlayReMerge.cs:500-501` when `proposal.Confidence` is below `MergeMinConfidence`, and the stored pin note as only the conflict list joined at `:476`.

Acceptance: a proposal held pending for low confidence alone stores a note that names the confidence and the bar, separate from the conflict list.

CARD-2164 stays closed for this. The landed gate still accepts at 0.95 and stays `Pending` at 0.5 (`C2164_ReMerge_gate_records_method_confidence_and_approver`). This card does not reopen that land.

The card's line numbers have moved. On this master the confidence comparison is `server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs:512-516` and the note join is `:488-490`. The file is under `Workflows/`, not `server/Application/Review/ReviewWorkflowOverlayReMerge*.cs`. The claims still match the code.

`7b78aed9` is not a commit in this checkout and is not in `docs/`. The same gap is already written on this master in `docs/superpowers/plans/2026-12-10-card-2187-reverse-login-lookup-plan.md:151` and `docs/superpowers/plans/2026-12-10-card-2188-generic-oidc-sign-in-plan.md:268`. Both leave it with CARD-2164.

## Board search

`scripts/antiphon card search 'overlay re-merge' --board Antiphon --all` returned 1 card on board `8988ca03-7414-47ad-b0b6-51556c701703`: CARD-2423. No second card already records this reason.

## What already exists

### Three-way re-merge and the pending pin

CARD-2164's instance overlay re-merge is on this master.

| Piece | Where |
|---|---|
| Classify (both-sides, missing old base) | `ReviewWorkflowOverlayReMerge.Classify` `:233-258` |
| Intake: mechanical accept, or open the gate | `IntakeAsync` `:270-309` |
| Pending action | `IReviewWorkflowOverlayStore.Pending` = `"Pending"` (`server/Application/Interfaces/IReviewWorkflowOverlayStore.cs:16`); alias `ReviewWorkflowOverlayReMerge.Pending` `:195` |
| Source name | `workflow-overlay` (`IReviewWorkflowOverlayStore.cs:13`) |
| Pin row | `ReviewSourcePinEvent` (`server/Domain/Entities/ReviewEngine.cs:726-766`) |
| Newest pending read | `ReviewWorkflowOverlayStore.NewestPendingAsync` `:56-60` |

`ReviewSourcePinEvent` has no reason column and no status other than `Action`. The text field is `Note` (`:735`). Merge audit columns are `MergeMethod`, `MergeModel`, `MergeConfidence`, `OldHash`, `NewHash`, `PullRequestUrl` (`:756-766`). No migration is required to store a sentence in `Note`. `Cap` keeps a note at 2000 characters (`ReviewWorkflowOverlayReMerge.cs:809-810`). An empty join becomes null.

A pending row does not publish. `DbWorkflowOverlayLedger.RecordAccepted` enqueues `review.source.pin_moved` only when `Action` is `Accepted` (`:157-161`). The outbox payload is id, source, from, to, config sha, and actor (`ReviewWorkflowOverlayStore.cs:51-54`). It does not carry `Note` or `MergeConfidence`.

### Why a 0.5 proposal stays pending without a confidence sentence

`MergeMinConfidence` defaults to 0.8 (`server/Application/Settings/ReviewLayerSettings.cs:79`). `MergeMaxDiffLines` defaults to 0, which means no line limit (`:87`, and the overlay check at `ReviewWorkflowOverlayReMerge.cs:511`).

`Decide` (`:494-516`) auto-approves only when the proposal has no conflicts of its own, the proposal file is `workflow-overlay.yaml`, confidence is at least the bar, the diff is within the limit, and the draft applies and validates:

```512:516:server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs
        var approve = proposal.Conflicts.Count == 0 && !conflicts.Contains(ProposalMustBeOverlay, StringComparer.Ordinal)
            && proposal.Confidence >= _layers.MergeMinConfidence && within && valid;
        return approve
            ? new Decision(applied.Effective, applied, draft, conflicts)
            : new Decision(null, null, draft, conflicts);
```

A miss returns the same `conflicts` list. Nothing appends `confidence 0.50 < 0.80`.

`OpenGateAsync` then stores that list as the note and stores the number separately (`:488-490`):

```488:490:server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs
        var note = Cap(string.Join('\n', decision.Conflicts.Distinct(StringComparer.Ordinal)));
        await _ledger.AddPinAsync(Pin(overlayHash, fromSha, toSha, Pending, "", method, proposal?.Confidence, null, proposal?.Model,
            hits.Select(hit => hit.Path).ToList(), note, decision.Draft, decision.Draft is null ? null : ReviewSourcePins.DraftProposed), ct);
```

`Pin` copies `confidence` onto `MergeConfidence` (`:607`). `Actor` is `""`. `NewHash` is null.

The witnessed low-confidence arm is `C2164_ReMerge_gate_records_method_confidence_and_approver` (`tests/Antiphon.Tests/Review/ReviewWorkflowOverlayReMergeTests.cs:99-110`). It sets proposal confidence `0.5`, proposal conflicts empty, and a valid `workflow-overlay.yaml`, then intakes `BothSides()` (`:529-530`), which changes `publish.description` on the old base and in the overlay. `Classify` therefore already has `override: 'publish.description' changed on the default and in the overlay` (`:803-807`). That string is the note. The arm asserts `Action == Pending`, null `NewHash`, blank `Actor`, and `MergeMethod == agent`. It does not assert `Note` or `MergeConfidence`.

Other arms in the same method do assert `Note`, for a copy of the default (`:132-133`), a gate edit (`:233`), a lock (`:243-244`), and a removed gate (`:301-302`). The 0.95 arm (`:111-122`) asserts `Accepted`. The landed accept-versus-pending behaviour is covered. The missing sentence is not.

The layer re-merge, which this gate reuses for the bar, does write the sentence. `ReviewLayerReMerge.cs:224-225` adds `confidence {score} < {bar} ({source})` to `reasons` when flagged items are below the bar, and `:239` puts that list in the human-gate reason. The overlay `Decide` does not.

### API

Routes, instance access, `Cache-Control: no-store` on GET: `server/Api/Endpoints/ReviewRunEndpoints.cs:116-134`.

`GET /api/review-workflow-overlay/remerge` returns `WorkflowOverlayRemergeDto` (`ReviewWorkflowOverlayReMerge.cs:18-34`): `open`, `conflicts`, `currentOverlay`, `proposal`, `parts`, `confidence`, `model`, `mergeMethod`, `fromSha`, `toSha`, `overlayHash`, `reasons`. Documented at `docs/features/012-review-engine/api.md:500` and `docs/antiphon-api.md:1521`.

`GetAsync` (`:317-346`) sets `open` from a pending row, `confidence` from `pending.MergeConfidence`, and `reasons` to the same list as `conflicts`. Conflicts are recomputed from the on-disk overlay. The stored note is copied in only when that live list is empty (`:340-341`). CARD-2164 does not rewrite the overlay file, so a both-sides file still classifies as a conflict after the proposal is held. `reasons` stays the both-sides line. The note, including any later confidence sentence, is not added. The bar is not a DTO field.

`C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` (`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Overlay.cs:199-207`) asserts `open` and the both-sides conflict string. If `confidence` is a number it must be `< 0.8`. A null confidence still passes. It does not require a confidence sentence.

### UI

A search of `client/` for `remerge`, `workflow-overlay`, `WorkflowOverlay`, and `overlayHash` found no matches. `client/src` has no `review-sources` or `mergeConfidence` reads. There is no page that shows this gate or its note. `docs/features/012-review-engine/getting-started.md:5055` says the audit is a `ReviewSourcePinEvent` (method, confidence, approver). That matches the columns. It does not say the note names the bar. The test at `ReviewWorkflowOverlayReMergeTests.cs:329-330` requires that sentence.

## What is missing

On this master, for a proposal whose own conflict list is empty and whose only failed auto-approve check is `proposal.Confidence < MergeMinConfidence`:

- `ReviewSourcePinEvent.Note` does not name the confidence or the bar. It is the conflict list already collected (for the 0.5 `BothSides` arm, the both-sides line).
- `MergeConfidence` holds the number. Nothing stores the bar or a comparison.
- `Action` is `Pending`. That says a person must decide. It does not say why.
- No outbox event is written for the pending row.
- `GET` `reasons` repeats the live conflict list and does not include the pin note while that list is non-empty. `confidence` is the bare number. The bar is absent.
- No UI reads the route.

## Smallest slice

Tiny Code on CARD-2423. Do not close it. No new column.

Files and the test that already has the red case:

- `server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs` (`Decide` `:512-516` and the note at `:488`)
- `tests/Antiphon.Tests/Review/ReviewWorkflowOverlayReMergeTests.cs`, the 0.5 arm of `C2164_ReMerge_gate_records_method_confidence_and_approver` (`:99-110`)

The acceptance is the stored note. `GET` `reasons` will still omit that note while the on-disk overlay classifies as a conflict (`GetAsync` `:340-341`). A slice that only changes the note does not change the GET body for the both-sides case the unit test uses.

Not done, noted: no confidence sentence was added to the pending note.

## Uncertainties

- `7b78aed9` was not found in this checkout. The card text is the only local record of that review note. The two plans cited above describe the same `Decide` gap.
- This pass did not execute the test class and did not read a live `ReviewSourcePinEvents` row. The 0.5 arm's inputs and `Decide`'s return are enough to reconstruct the note.
- The same `approve` expression also refuses when `MergeMaxDiffLines` is exceeded (`:511`) and adds no sentence for that either. CARD-2423's acceptance is the confidence bar only.
