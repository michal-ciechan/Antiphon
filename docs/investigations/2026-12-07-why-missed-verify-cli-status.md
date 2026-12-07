# Why the verify CLI diagnostic was missed before rc23

## Introducing commit

GitHub #151 commit `421fa446d2b1e070876d9607559aa8adb7c2f90f` put the verifier correlation ID ahead of the completion-chain diagnostic. The PR status keeps 140 characters. The CLI exit code survived in the node summary but fell beyond the status limit. The rc23 pin predates master fix `85a5c0dac96f9679f1c76649d781aa7dce1720d1`.

## Approving reviews

The introducing commit is on master's first-parent history. Its message names `ReviewVerifyUnitsTests`, `CompletionModelTests`, and `NodeSidePanel.test.tsx`. The available record does not establish a Full or Interim approval or an executed pre-land selection.

## Outside the documented selection

The tests named in the commit cover fallback responses and traces. The `Integration` class `tests/Antiphon.Tests/Review/ReviewCliFailureWorkflowTests.cs` already checked the bounded PR status after a real fixture CLI failure. It was absent from the commit's documented selection. Windows qualification run `eec4ac16` reported one failure in group 123. Linux reproduced the same `(True, False)` assertion failure at the rc23 pin.

## Cheapest pre-land check

Use `/*/*/ReviewCliFailureWorkflowTests/*` for changes to `server/Application/Review/Execution/ReviewReviewSteps.cs` that change failure text. The derived impact index already associates that file with the class.

## Exemption

None.
