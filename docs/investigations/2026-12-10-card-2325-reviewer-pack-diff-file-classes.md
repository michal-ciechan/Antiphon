# CARD-2325 reviewer pack diff by file class

2026-12-10 UTC · Board card `64a7b774-6447-4c4a-8a65-4d3d1127c610` (InProgress, High/Normal) · GitHub [#161](https://github.com/michal-ciechan/Antiphon/issues/161) open, label `status:review` · Master `7ede5be6a3fd40a26befaa68e4b11307125afaf2`

**Both acceptance points are met on current master.** The card can close Done. No product build or test was run; the evidence is the landed source and the committed assertions. The brief's pin `9c870a16acf9dbb41c32d95253d597012ca2b03f` is four commits behind that tip. Those four commits are CARD-2337 (repo path bundles). Their only edit in `ReviewSelectionSteps.cs` is a reviewer-instruction bundle prefix; the pack-diff path is unchanged.

## Mechanism

`c45411f74a3550fe47b9ba45eb92d8a13b371d8e` (`feat(review): rank and summarise the reviewer pack diff by file class (#161)`, 2026-12-06) is an ancestor of master. `ReviewSelectionSteps.Prefix` no longer fills `PackDiffTokenBudget` in changed-file order. It builds the `## Diff` section through `ReviewPackDiff.Build` (`server/Application/Review/Execution/ReviewSelectionSteps.cs:921–927`).

When the sections fit the character budget (`PackDiffTokenBudget * 4`), they stay in changed-file order and nothing is summarised (`server/Application/Review/ReviewPackDiff.cs:113–121`). When they do not fit, summarised classes become one count line per class, and the rest are ordered production, then tests, then config and docs, then by relevance, then by changed-line count, then by git order (`server/Application/Review/ReviewPackDiff.cs:124–131`, `server/Application/Review/ReviewDiffRanking.cs:37–43`). Snapshots and generated files are summarised by default; fixture globs sit in the snapshot class (`server/Application/Review/ReviewFileClassifier.cs:40–44,69–71,133–138`). Summarising happens only when some other class also changed (`ReviewDiffRanking.cs:41–43`). A production file that does not fit is reserved a quarter of the budget for its first 12 hunk headers (`ReviewPackDiff.cs:88–94,135–164,193–200`).

## Acceptance

| Point | Verdict | Evidence |
| --- | --- | --- |
| A pack for a PR with 200 or more snapshot files and a few production files contains every production diff that fits the budget, and the snapshots appear only as a count. | Met | `tests/Antiphon.Tests/Review/ReviewPackDiffTests.cs:31–61` builds 218 `IntegrationTests/Approvals/*.verified.txt` files, three `src/Billing` files and one test, over a 6,000-token budget. It asserts each production and test diff is in the prefix, no `+++ b/IntegrationTests/` hunk is, and the count line is `218 snapshot/fixture files changed, +218 -0 lines; summarised, not shown; see the changed files list`. `DescribeByClass()` is `3 of 3 production files, 1 of 1 test file, 0 of 218 snapshot/fixture files (summarised)`. |
| A unit test on `Prefix` with a snapshot folder that sorts first. | Met | The same method calls `ReviewSelectionSteps.Prefix`. The snapshot paths are listed before `src/` and `tests/`, which is the order that used to fill the budget. |

The four Wanted behaviors are in the same commit. They are not a residual slice.

1. Class order and snapshot, fixture and generated counts match the decision window. The card's phrase "unless no production change fits" is the landed rule "unless no other class changed" (`docs/features/012-review-engine/design.md:659–667`): a test, config or docs change is enough to count the snapshots, and a snapshot-only diff that does not fit is still shown.
2. Within a class, rank is relevance, then size, then git order (`ReviewDiffRanking.cs:37–39`). Relevance is the checks' own triggers: 2 for a glob, 2 for a symbol in the diff, 1 for language (`ReviewSelectionSteps.cs:773–808`). The shared prefix scores every selected group's checks together so the prefix stays identical (`ReviewSelectionSteps.cs:836–839,926–927`). #107 unit scoring stays on per-check packs; the design says it needs head files and a model (`design.md:661–665`). Each group's suffix names the left-out files that group's checks point at (`ReviewSelectionSteps.cs:811–827,1053–1062`). Witness: `ReviewPackDiffTests.cs:85–105`.
3. A production file over the budget is hunk headers only. Witness: `ReviewPackDiffTests.cs:64–82`.
4. The pack ledger reason names the class and the outcome, and `Included` is only the full section (`ReviewSelectionSteps.cs:936–949`, ledger assertions at `ReviewPackDiffTests.cs:56–61`). The packs node summary appends `Diff: ` plus `DescribeByClass()` (`ReviewSelectionSteps.cs:495–497`) and stores `DiffClasses` (`:529`). The operator text is in `docs/features/012-review-engine/getting-started.md:1769`.

## Not done, noted

None. GitHub #161 is still open with `status:review`; the board card is still InProgress. That is bookkeeping. The behavior the card asks for is on master.

## Overlap

No remaining edit. `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, `CliProfile*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, and the finding, gate and fix-check code named for CARD-2410..2413 do not need a change for this card.
