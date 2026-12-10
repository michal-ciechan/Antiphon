# CARD-2164 workflow overlay against master

2026-12-10 UTC. Board `8988ca03-7414-47ad-b0b6-51556c701703`. Card `9ed079c0-a3b0-45aa-9c1b-0e26a36bdcd3`, column InProgress, external GitHub [#81](https://github.com/michal-ciechan/Antiphon/issues/81) (`"state":"OPEN"`). Master `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`8682a5129e` is `origin/master` after `git fetch origin master`).

**Open. Do not close.** Two of five acceptance points are met. The instance overlay still has no agent three-way re-merge gate, no merge-result and approver history, and no custom command node.

Evidence is the card text, the public issue body (same five points), source, and the committed tests those sources name. No product build, test run, or database read. File:line is this master tip.

## Acceptance

| Point | Verdict | Where it stands |
| --- | --- | --- |
| 1. Overlay format and storage | met | `extends` / `add` / `insert` / `remove` / `removeEdges` / `override`, plus later `set` / `skip` / `replace`. Instance file, repo `.antiphon/review/workflow.yaml` when layers are on, and a stored revision. |
| 2. Intake resolution | met | Apply to the current default, validate, pin the revision, show `overlay` / `overlayLayer` on the Workflow tab. |
| 3. Re-merge on upstream change | open | A clean mechanical re-apply activates and a conflict keeps the last good graph. There is no three-way agent merge, no both-sides parameter conflict, and no approve/edit/reject gate for `Review:WorkflowOverlayPath`. |
| 4. Custom command node | open | No command kind. `AnalyseSarif` only ingests SARIF that already exists. Extension nodes call `ext.<name>` over HTTP. |
| 5. Audit | open | Each good effective graph is an unscoped revision whose name holds 12-hex prefixes. Merge method, confidence, and approver exist for layer-bundle re-merges, not for the instance overlay file. |

## 1. Overlay format — met

`1fdd245eb2b995e4f14d26ef4500ba1da9ff03ba` (2026-11-30, first slice of #81) added the instance overlay. `f47f20f02a81f6bc2b68ab810c52fd0fc6e609a9` (#174) and `714d5829f32b775410e6b517e7284ee23371ba2d` (#81 follow-up) added `set`, `skip`, `replace`, dotted param paths, and the run layer.

The parser requires `extends: <workflow>[@<hash>]` and accepts `add`, `insert`, `remove`, `removeEdges`, `override`, `set`, `skip`, and `replace` (`server/Application/Review/Workflows/ReviewWorkflowOverlay.cs:78–109,231–258`). Unknown keys are conflicts only in a layer stack (`:241–245`). Insert between an edge, override of named keys, and add of nodes and edges are the operations the card names. Committed witnesses: `tests/Antiphon.Tests/Review/ReviewWorkflowOverlayTests.cs:19–50` (insert `packs -> review` and override), `:93–138` (remove and add).

Storage:

- Instance file: `Review:WorkflowOverlayPath` (`server/Application/Settings/ReviewDecisionSettings.cs:596–600`), read on every resolve (`server/Application/Review/ReviewWorkflowService.cs:84–101`).
- Repo file: `.antiphon/review/workflow.yaml` (`server/Application/Review/Layers/ReviewBundle.cs:40,50,55–61`) at the base SHA when `Review:Layers` is configured (`server/Application/Review/Layers/ReviewLayerResolver.cs:179–183,279–292`). `RepoBundle` turns that read on with no other bundle (`server/Application/Settings/ReviewLayerSettings.cs:56–60,228`). The stack is `WorkflowOverlays` (`ReviewLayerResolver.cs:136–139`).
- Database: a successful apply is an unscoped `ReviewWorkflowRevision` (`server/Application/Review/ReviewService.cs:2162–2205`). A run may also post overlay YAML as the last layer (`ReviewService.cs:294–305`).

`docs/features/012-review-engine/getting-started.md:4711` still says a repo `.antiphon/review/` workflow is not read. That sentence is stale against the resolver above. It is not an open acceptance point.

## 2. Intake resolution — met

`ReviewWorkflowService.ResolveEffective` applies the instance file to the embedded default and appends validator errors as conflicts (`ReviewWorkflowService.cs:78–120`). Intake pins that revision (`ReviewService.cs:384–386,2102–2154,2162–2178`). A saved repository or instance revision still wins and the overlay is not applied (`:2126–2131`).

The run row stores `WorkflowRevisionId` and `WorkflowHash`, the effective graph hash (`server/Domain/Entities/ReviewEngine.cs:97–104`, `ReviewService.cs:452–454`). The revision name is `pr-review+overlay <overlay hash 12> on <base hash 12>` (`ReviewWorkflowService.cs:76–77,107`). The run's `WorkflowName` is the default name `pr-review`, not that revision name (`ReviewService.cs:2150–2154`). Both hashes are on record as those prefixes on the pinned revision. Full hash columns are point 5.

Nodes the overlay adds, inserts, overrides, sets, or replaces get param `overlay` (`ReviewWorkflowOverlay.cs:112,642–648`). A layer also sets `overlayLayer`. `ToDto` passes params through (`ReviewWorkflowService.cs:327–336`). The Workflow tab prints every param (`client/src/features/review/run/workflow/NodeSidePanel.tsx:634–676`). The API witness reads `overlayLayer` from the revision the tab uses (`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Overlay.cs:79–83`).

## 3. Re-merge on upstream change — open

What is present for the instance file:

- Re-apply onto the new default. `Rebased` is true when the `extends` hash is not a prefix of the current base hash (`ReviewWorkflowOverlay.cs:18–19`). A clean re-apply is logged once (`ReviewWorkflowService.cs:116–119`). Witness: `ReviewWorkflowOverlayTests.cs:80–90,193–238`. The test comment calls this a three-way re-apply; the call is `ReviewWorkflowOverlay.Apply` of the overlay operations onto the new graph. There is no old-base text and no model call.
- Validator failure yields no graph (`ReviewWorkflowService.cs:103–113`; `ReviewWorkflowOverlayTests.cs:245–258`).
- A missing anchor is a conflict and yields no graph (`ReviewWorkflowOverlay.cs:105–107`; `ReviewWorkflowOverlayTests.cs:54–77`).
- Until the overlay applies again, new runs keep the newest good unscoped revision whose name starts with `pr-review+overlay ` (`ReviewService.cs:2173–2178`). Witness: `ReviewEndToEndApiTests.Overlay.cs:14–37,96–122`. `bc4060fab9b919efc8519ce9b4c009fee273305e` (CARD-2218) makes a non-YAML apply failure the same conflict (`ReviewWorkflowOverlay.cs:264–268`).

What the point still requires, and the instance path does not do:

- A three-way merge of old base, new base, and overlay, with merge-agent confidence.
- A conflict when a parameter changed on both sides. `override` replaces the named keys (`ReviewWorkflowOverlay.cs:623–632`). An upstream edit of the same key is not a conflict.
- A gate whose diff a person can approve, edit, or reject. A conflict logs a warning and the run stays on the last good graph (`ReviewWorkflowService.cs:108–113`). No gate is opened.

The sibling that does have this shape is a layer bundle's `workflow.yaml`, not `Review:WorkflowOverlayPath`. `ReviewLayerReMerge` is an agent three-way merge (base = parent at the old commit, theirs = parent at the new commit, ours = the layer files), auto-approved at `Review:Layers:MergeMinConfidence` (default 0.8) or left on a person gate (`server/Application/Review/Layers/ReviewLayerReMerge.cs:103–119,137–186`; settings at `ReviewLayerSettings.cs:69–79`). `5971a483a621dcbcaf218efe42746c150aeb6a6a` keeps a drifted-touched layer overlay on the last merged node text (`ReviewLayerDrift.cs:306–325`). The shipped doc still separates the two: `getting-started.md:4713–4715`.

## 4. Custom command node — open

`ReviewNodeKind` is `Code`, `Decision`, `Completion`, `Agent`, `FanOut`, `Join`, `Gate`, `Wait`, `Prompt`, `Extension` (`server/Domain/Enums/ReviewEngineEnums.cs:42–56`). There is no command kind.

`AnalyseSarif` (`cfe5bc645cf945476afb18778e24b35b1ff51e76`, 2026-12-01) ingests SARIF that CI or a build already produced. The type comment says running the analyzers is not built (`server/Application/Review/ReviewSarif.cs:14–22`). A repo can insert that registered step with the overlay. That still requires the C# step the card says a custom command must avoid, and it does not run a command in the worktree.

An extension node is `run: ext.<name>` (`server/Application/Review/Execution/ReviewExtensionSteps.cs:45–48,107–110`) invoked through `HttpReviewExtensionRegistry`. It is not a worktree command with a time limit, a runner label, and SARIF, JSON-lines, or findings output. `onFailure: continue` already exists for ordinary nodes; it is not a command-node default.

`getting-started.md:4415–4417` and `:4713–4714` say the same thing.

## 5. Audit — open

Each distinct good effective graph is one unscoped revision: name, effective-graph hash, graph JSON, `CreatedAt` (`ReviewEngine.cs:225–248`; `ReviewService.cs:2193–2205`). `AuthorLogin` is for a saved GH-62 revision. `EnsureRevisionAsync` does not set it, and it does not store a merge result.

`ReviewSourcePinEvent` stores merge method, model, confidence, old and new hashes, pull-request URL, and the approver in `Actor` (`ReviewEngine.cs:712–757`). Those columns are written for a watched layer upstream's re-merge. Changing the embedded default under `Review:WorkflowOverlayPath` does not write one. A conflict is a single log line (`ReviewWorkflowService.cs:108–113,169–173`).

## Remaining gap

Two slices, both still to be designed before code.

1. Instance-overlay re-merge gate and its audit row (points 3 and 5). On a default-hash change, either activate a clean validated merge or open a gate with the diff. Record base hash, overlay hash, merge result, and who approved. The layer path already has the agent, the confidence bar, accept/reject, and `ReviewSourcePinEvent`. The instance file does not enter that watcher.
2. Custom command node (point 4). Run a command in the run's worktree at the head SHA, with a time limit and a runner label, and parse SARIF, JSON lines, or a findings schema into findings or a named output. Default `onFailure: continue`. `ReviewSarif` already turns SARIF text into findings.

Files for slice 1: `server/Application/Review/ReviewWorkflowService.cs` (`ResolveEffective`), `server/Application/Review/ReviewService.cs` (`EnsureEffectiveRevisionAsync` and `SelectIntakeRevisionAsync` only), and the existing layer re-merge and pin-event types if the gate is reused (`ReviewLayerReMerge.cs`, `ReviewEngine.cs` `ReviewSourcePinEvent`). Files for slice 2: `server/Domain/Enums/ReviewEngineEnums.cs`, a new step beside `server/Application/Review/ReviewSarif.cs`, `ReviewWorkflowSteps` registration, and the workflow validator. The Workflow tab already shows origin params, so it needs no change for these slices.

Overlap with the listed in-flight files: none of the remaining behavior lives in `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer` (auth scheme and viewer DTO, not the workflow graph), `CurrentUserMiddleware.cs`, `ReviewService.RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. Reviewer execution is `ReviewTaskGateway`, separate from the session dispatcher. A command node that shells out in the review worktree stays on that side of the line. `ReviewService.cs` overlap is only the intake revision methods above, not the four listed methods.

Size: each slice is one medium Code task. The gate-plus-audit slice is the smaller one if it reuses the layer re-merge gate. The command node is the card's first use case and is the larger of the two because of process, timeout, and output parsing.

## Uncertainties

- Tests named above were read, not re-run.
- No production `ReviewWorkflowRevisions` or `ReviewSourcePinEvents` rows were queried. The stamp and the missing audit row are what the write paths do.
- `getting-started.md:4711` disagrees with the repo-bundle reader. The reader is the behavior.

## Not done, noted

Reuse the layer re-merge confidence gate and `ReviewSourcePinEvent` for `Review:WorkflowOverlayPath`, and add a worktree command step whose SARIF output goes through `ReviewSarif`.
