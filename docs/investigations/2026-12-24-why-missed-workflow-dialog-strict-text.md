# Why missed: the workflow dialog's loose WORKFLOW.md text locator

rc qualification run 0c6601c5 (pin 66d8be764b1712847543e94032723c8d3cf53ef2), Impact group e2e-ordinary-all-split-39 on the
Windows desktop: `BoardE2ETests.Board_user_can_edit_workflow_md_and_reload_persists_version`, line 419,
`GetByRole(Dialog).GetByText("WORKFLOW.md")` resolved to two elements, the Modal's `h2` title and a `p` in its body.

No recent client commit added either element. `client/src/features/board/WorkflowEditor.tsx` shows the title `WORKFLOW.md`
and, under it, `{data?.name ?? 'Workflow'}`; for a board with no saved definition the server returns its default name,
`WorkflowDefinitionLoader.WorkflowFileName` = `WORKFLOW.md`. Both have been there since the editor was added. Before the
`GET /boards/{id}/workflow` response arrives the paragraph reads `Workflow` and the locator matches only the title; after
it, it matches both, for good. The test passed whenever the first poll found the visible title before the fetch
resolved. That is a race, and it went the other way on the desktop this time.
On Linux the unchanged test is green; it goes red with the exact Windows message when it first waits for the `v0` badge
(data loaded). The fix asserts the heading by role and exact name. Showing the default name twice is harmless; it is
left as it is.

Sweep: the other dialog-scoped `GetByText` locators are all in `BoardE2ETests` (10/10 green on Linux with the fix).
The page-level ones in the other E2E classes match text the client renders once.

## Introducing commit/card

introducing commit/card: d6720b89319fb7d29268b91b7565bee7de86c816 (feat(e09): add workflow definition editor and reload; no card)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- no Antiphon Review record in the tree; the commit predates the Review stage.

## Outside the selection

why the failing test was outside that selection (lane/category/path): it was not outside it. The test has run in the E2E
ordinary lane (tests/Antiphon.E2E/BoardE2ETests.cs) since May and passed by timing until this run.

## Cheapest pre-land check

No selection catches a race that usually passes. The rule that prevents it: in a dialog, assert the title with
`GetByRole(AriaRole.Heading, new() { Name = ..., Exact = true })`, never `GetByText` on text the body can also show.
The pre-land entry for the editor itself:

`client/src/features/board/WorkflowEditor.tsx` -> `/*/*/BoardE2ETests/Board_user_can_edit_workflow_md_and_reload_persists_version`

## Exemption

none
