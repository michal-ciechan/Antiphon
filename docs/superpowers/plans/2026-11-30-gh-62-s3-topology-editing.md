# GH-62 S3 · Topology editing of a review workflow in the draft editor

For [GH-62](https://github.com/michal-ciechan/Antiphon/issues/62) / CARD-2109. Base: `origin/master` `0ba0487a4f1deb1f8821581d71b922015c3d37e1`, which carries the GH-62 stack: editor S1, the integrity repair, the server-side scoped save `e753973a68` (task b2e8c36b), `repositoryKey` on the run subject `349f939fa0` (task 98441588), and the client save action with revision history and compare `625ddf47b7` (task a09dc35b). The parent plan, `docs/superpowers/plans/2026-11-27-card-2109-workflow-editor-plan.md`, is on `origin/feat/card-task-b9c9508e` and not on master. This document replaces its S3 row for topology editing. Its NextRound half moves to a follow-up (D-1).

S3 lets an operator change the workflow graph in the local draft: add and remove steps, reorder them, and add, remove, rewire, relabel and limit routes. They can then save that graph as a revision for new runs at instance or repository scope. Runs already in flight keep their pinned revision.

## Ground truth: what the card and brief assume vs what the code does

| Assumption | Code at `0ba0487a4` | Consequence |
|---|---|---|
| The client refuses a revision with different topology | Yes. `WorkflowTab.tsx:82-91` `alignNodes` returns null when node ids or kinds differ, and `openRevisionAsDraft` and `compareRevision` then show `OTHER_STEPS` (`:91`, `:174-190`). The draft is also aligned by index: `dirty` (`:117`), `changeDraftNode` (`:158-162`) and `WorkflowDraftComparison.tsx:31-35` all compare `draft.nodes[i]` with `base.nodes[i]`. | T2 re-keys the draft by node id and replaces the refusal with a structural diff. |
| The server refuses topology changes on save | Yes. S2 added `ReviewWorkflowEditorService.TopologyChange` (`ReviewWorkflowEditorService.cs:45`, `:114-127`), which refuses any node id/kind or edge endpoint/label change with `workflow_topology_change`. The S2 report flagged it as an unrequested guard to keep "until S3 makes topology edits safe". `api.md:311` documents it. | T1 replaces it with one targeted entry guard (D-3), after the two runtime fixes below. |
| The runtime already follows a pinned graph | Mostly. The executor loads the pinned graph (`ReviewWorkflowExecutor.cs:185`). It routes by outcome label (`ReviewWorkflowRouting.cs:11-13`), applies `maxIterations` and overflow per edge (`:414-421`), and resolves gates from the pinned graph (`ReviewService.cs:1040-1041`, `:1143-1145`). | Adding, removing and rewiring steps is safe once the exceptions below are fixed. |
| Exception: wait events | `ReviewService.RefreshAsync` (`:289`) and `RequestRoundAsync` (`:455`) read a parked wait's `on` list from `workflows.Default`, not from the run's pinned graph. | A pinned graph whose wait id is not in the default gets an empty event list. Push, base-moved and recheck are never delivered, so the run stays parked indefinitely, an AVAILABILITY blocker. Instance overlays (#81, `ReviewWorkflowOverlay.cs:18-33`, `add`/`remove`) can already reach this. T1 fixes it. |
| Exception: the entry node id | `PendingIntake` hard-codes `NodeId = "intake"` (`ReviewService.cs:1336-1345`). Create (`:196`), Refresh (`:356`) and RequestRound (`:499`) use it, and Refresh checks `ReviewIntake.NodeId` (`:255`). The executor's entry is the first node that runs `Intake` (`ReviewWorkflowRouting.cs:8-9`). An unknown frontier id throws (`ReviewWorkflowExecutor.cs:214-215`). | An entry with another id, or a second `Intake` node, fails the run. T1 adds the entry guard (D-3). |
| Exception: the base-drift trigger | `StartIteration` maps `("base-drift", "affected")` to trigger `base-moved` by node id (`ReviewWorkflowExecutor.cs:454`). | A renamed drift check labels its same-round iteration `affected`. This mislabels the iteration but does not stall the run or lose data. T1 keys it by step (D-5). |
| A step catalogue exists for a node picker | No route. `/api/review-workflows` has `GET /default`, `GET /revisions/{id}` and `POST /validate` (`ReviewRunEndpoints.cs:144-153`), plus the S2 `POST`/`GET /revisions`. The registry is `ReviewWorkflowSteps` (`ReviewWorkflowSteps.cs:58-99`). The client mirror's `STEPS` (`fake/validateWorkflow.ts:3-8`) lacks `SimpleChange`, so it has already drifted. | T1 adds `GET /api/review-workflows/steps` (D-6). |
| The client validates drafts | The real client always calls the server: `useValidateWorkflow` posts to `POST /api/review-workflows/validate` (debounced at 350 ms, `WorkflowTab.tsx:123-134`). `fake/validateWorkflow.ts` is the fake-mode mirror only, used by stories and Vitest. | The server stays the authority (D-2). T4 extends the mirror only for the rules topology edits can now break. |
| The canvas can show an edited graph | It always renders the pinned `graph` ("Graph shows pinned execution", `:579`). Edge diagnostics map against pinned edges (`:209`), and the focusable diagnostic ids come from pinned nodes (`:197`). `workflowLayout.ts` can lay out any graph: unsectioned nodes go to an "Other steps" band. It takes `isBackEdge` from the DTO, which the server computes on read (`ReviewWorkflow.cs:91-120`). | T3 adds a Draft/Pinned view. T2 computes `isBackEdge` on the client (D-15). |
| Edge order matters | Routing takes the first edge whose labels contain the outcome, else the first unlabelled edge (`ReviewWorkflowRouting.cs:11-13`). The validator refuses a second route for one outcome (`ambiguous-route`). | In a valid graph, edge order has no runtime effect. The editor does not reorder edges (D-10). |
| Node ids are cosmetic | No. `Review:Policy:OnFailure:<node>` and `GatesOff:<node>` are keyed by node id (`ReviewWorkflowPolicy`), and so is execution history (`ReviewNodeExecution.NodeId`). | No rename in S3 (D-7). |
| "This run's next round" is part of S3 | The CARD-2109 S3 row bundled it. No `NextRound` scope exists (`WorkflowScope = 'Instance' \| 'Repository'`). An in-flight run never changes revision, because `SelectIntakeRevisionAsync` (`ReviewService.cs:657-670`) runs only on the new-run path. | It is deferred (D-1). Topology edits in this S3 never touch a run in flight. |
| The Prompt node can be authored | GH-63 landed the runtime (`ReviewWorkflowSteps.cs:62-63`) and a read-only inspector (`385e0b0c04`). | Prompt is not creatable in S3 (D-8). |

### Server validator vs client mirror

The server validator (`ReviewWorkflowValidator.cs`) runs on every `POST /validate` and again on every save. It already enforces every rule a topology edit can break:

| Rule (server code) | Server | Fake mirror today | Mirror after T4 |
|---|---|---|---|
| duplicate-node, unknown-node (edge endpoint, section member, fan-out child, join `from`, overflow target) | yes | partly: `duplicate-node`, edge `unknown-node`, `section-unknown-node` | the same, with the section code renamed to the server's `unknown-node` |
| invalid-node-id, invalid-kind, unknown-step, kind-mismatch | yes | no invalid-node-id; the others yes | adds `invalid-node-id` |
| missing-entry (no node runs `Intake`, or the entry is a fan-out child) | yes | no | yes |
| missing-successor (an outcome of a step with no route), missing-failure-route | yes | no | `missing-successor` only (the failure route depends on server policy) |
| unknown-output (edge label not among the source's outputs, gate decisions or wait events), unsupported-output | yes | unsupported-output only | adds `unknown-output` |
| max-iterations, missing-overflow, overflow-not-gate | yes | no | yes |
| unbounded-cycle, ambiguous-route, child-only, section-overlap | yes | yes (section-overlap as `node-in-two-sections`) | renamed to the server code |
| required step order (GroupChecks needs SelectChecks, Publish and Verify need Collate, FanOut needs Group and Packs), collate needs a fan-out, unavailable-input | yes | no | no (D-2; fake mode never claims it) |
| gate decisions and auto rules, wait `on` events, chain registry, Publish/Prompt params | yes | partly | no change |
| **entry is `intake` running `Intake` (new, save only)** | T1, as `workflow_entry_fixed` on save | n/a | the editor itself prevents it (entry locked) |

The client also enforces edit-time invariants as editor rules rather than diagnostics: a new id must be unique and match `^[A-Za-z][A-Za-z0-9_-]*$`; the entry node cannot be deleted or have its `run` changed; Add is disabled at 256 nodes or 1024 edges (the server's `MaxNodes`/`MaxEdges`); and deletion cascades (D-9).

## Decisions

| ID | Decision and reason | Rejected alternative |
|---|---|---|
| D-1 | **S3 covers topology editing and saving for new runs only.** Instance and repository scope already work. NextRound staging for a run in flight moves to a follow-up plan (S4). It needs an iteration pin and an executor graph switch at the round boundary, which is the lease/frontier path the parent plan rates high-risk, and topology editing ships value without it. | Bundle NextRound: doubles the risk, with no slice under about 300 lines. |
| D-2 | **The server validator stays the only authority.** The client enforces only edit-time structural invariants. The fake mirror gains the topology rules a Vitest witness needs, with the server's codes. | Port the whole validator to TypeScript: two contracts, the drift CARD-2109 D-4 warned about. |
| D-3 | **Replace the blanket `workflow_topology_change` guard with one entry guard.** Exactly one node runs `Intake`, and its id is `intake`, otherwise `workflow_entry_fixed`, a 422 with diagnostics. This keeps `PendingIntake` and Refresh correct without touching four intake call sites. | Generalize `ReviewService` to the pinned entry id: four call sites plus the Refresh pending check, more risk, and no need to rename intake. Keep the blanket guard: blocks S3. |
| D-4 | **Wait events come from the run's pinned graph** (`ReviewService.cs:289`, `:455`), through `workflows.LoadPinnedAsync(db, run.WorkflowRevisionId, ct)`, which falls back to the default for unpinned legacy runs. This lands in the same slice as the guard change, and the guard is never lifted without it. It also fixes the overlay path. | Lift the guard first: a new wait would park indefinitely. |
| D-5 | **The base-drift trigger is keyed by step.** `from.Run == "BaseDriftCheck" && outcome == "affected"` gives `base-moved`. It is extracted as `ReviewWorkflowRouting.IterationTrigger(WorkflowNode from, string? outcome)` so it can be unit-tested. | Leave it keyed by id: mislabels iterations after a rename-by-replace. |
| D-6 | **Add the server step catalogue `GET /api/review-workflows/steps`,** built from `ReviewWorkflowSteps` (`AllowRepositoryReview`, like `/default`). It returns `{ steps: [{ run, kind, outputs, chain: { family, default } \| null, acceptsInputs, requiredSteps }], gateDecisions, waitEvents }`. The gate decisions come from `ReviewGateRule.All`; the wait events are the validator's six. The fake serves the same shape from its `STEPS`, with `SimpleChange` added. | Hard-code the list in the client: it has already drifted. |
| D-7 | **Node ids are immutable after creation.** To rename, add a new node, rewire it and delete the old one. Policy overrides (`OnFailure`/`GatesOff:<node>`) and execution history are keyed by id, so a silent rename would detach configured overrides. | Rename with a cascade. |
| D-8 | **Creatable kinds in S3:** every registered Code, Decision or Completion step from the catalogue except `Intake` (unique entry) and `CollateFindings` (needs a fan-out); a Gate (decisions chosen from approve, another-round and close, `queue: owning-team`); and a Wait (`on` chosen from push, merge, close, base-moved, recheck and update-requested). FanOut, Agent and Join (the review fan-out block) and Prompt (GH-63 owns authoring; its inspector is read-only) can be kept, rewired, reordered or deleted, but not created. | Offer every kind: a fan-out needs a child Agent and a Join pair, and a Prompt would be uneditable. |
| D-9 | **Deleting a node** removes its incident edges and section membership, clears any edge `overflow` that points at it (its `maxIterations` stays, so the validator shows `missing-overflow`), and removes a deleted fan-out's child Agent. It leaves `inputs`, join `from` and `fallback` references for the validator to flag. | Rewriting `inputs` silently would hide the break. |
| D-10 | **Edge editing happens in the inspector** with keyboard-accessible forms on the selected node's "Routes" list: target, label (from the source's outcomes, or Unlabelled), `maxIterations` with an overflow gate, remove, and add route. Canvas drag-to-connect stays off (`nodesConnectable={false}`). Edge order is not editable; new edges are appended. | Canvas gestures: not testable in jsdom, and the parent plan required inspector alternatives anyway. |
| D-11 | **Reordering is limited to Up/Down within a section and "Move to section" (or none).** A new node joins the selected node's section, or none. Sections cannot be created, renamed or deleted in S3. | Section authoring: cosmetic, and still possible in YAML or an overlay. |
| D-12 | **Draft view vs pinned view.** While a draft exists, a `Draft \| Pinned run` control picks the canvas. The draft view renders the draft graph with no execution overlay and with draft diagnostics, and becomes the default once the topology differs. The pinned view is today's overlay. Edge diagnostics map into the validated graph by `edge.index`, falling back to from/to (D-16). | Overlaying executions on the draft: the node ids may not exist. |
| D-13 | **Draft identity is by node id.** `dirty` means the canonical JSON of the draft differs from the base (stable key order). The store shape `{ base, graph }` stays, so the in-memory per-tab store needs no migration. | Index alignment: breaks on any add, remove or reorder. |
| D-14 | **Opening or comparing a revision with different topology.** "Open as draft" replaces the draft graph wholesale, after the existing unsaved-changes confirm; the base stays the pinned graph. "Compare" shows a structural diff: nodes added or removed, kind or `run` changed, field changes on common nodes, edges added, removed or changed (keyed by `from`, `to` and label, with the index shown), and section moves. The `OTHER_STEPS` text is removed. | Keep the refusal. |
| D-15 | **The client computes `isBackEdge`** by porting `WorkflowDefinition.BackEdges()` exactly: roots are nodes with no incoming edge, then all nodes, in declaration order; an edge with `maxIterations` is always a back edge. The server recomputes on save and on read, so a mismatch affects only the preview drawing. | Ask the server per edit: round trips for drawing. |
| D-16 | **Diagnostics stay keyed to the graph they validated** (the existing `validate.variables === candidate` guard). Node markers use draft ids, and the focusable id set is the candidate's nodes. | — |
| D-17 | **Order: T1 in parallel with T2, then T3, then T4.** T3 calls the T1 route in real mode; if the route is absent it shows "Step catalogue unavailable" and disables Add, so T3 can still land alone. | — |

### Open questions, with the default taken

| ID | Question | Default |
|---|---|---|
| O-1 | NextRound staging (CARD-2109 D-2) | Deferred to a follow-up S4 plan (D-1). Nothing in T1-T4 blocks it. |
| O-2 | D-5 of the parent plan (operator allow-list for saves) and a save concurrency token | Out of S3, unchanged. Save authority stays the S2 grant rules. |
| O-3 | Should the server refuse unreachable nodes? | No new rule. `missing-successor` and `unavailable-input` already cover runtime-relevant reachability; an orphan node is inert. |
| O-4 | Section create, rename and delete | Deferred (D-11). |

## Slices

| Slice | Value | Prod lines (est.) | Server change | Depends on | Restart |
|---|---|---:|---|---|---|
| **T1** · topology-safe saves and the step catalogue (server) | Topology drafts can be saved; new waits wake; the catalogue route exists | ~140 | **yes** | — | Server, after the rc pick that contains it (product hosts track rc). No migration. |
| **T2** · id-keyed draft model, structural compare, open any topology (client) | Revisions with other steps open and compare; the draft can express topology | ~270 | no | — (parallel with T1) | None (client assets) |
| **T3** · draft canvas view, add, delete and reorder steps (client) | Operators add, delete and reorder steps and see the draft graph | ~280 | no (uses the T1 route) | T2; T1 for real-mode Add | None |
| **T4** · route editing and the topology mirror (client) | Add, rewire, relabel and remove routes, iteration limit with overflow gate; fake validator catches topology breaks | ~240 | no | T3 | None |

### T1 · topology-safe saves and the step catalogue (server)

Files:
- `server/Application/Review/ReviewService.cs`: at `:289` and `:455`, read `ListParam("on")` from `await workflows.LoadPinnedAsync(db, run.WorkflowRevisionId, ct)`. Load it once per call (D-4).
- `server/Application/Review/ReviewWorkflowExecutor.cs`: `StartIteration` uses `ReviewWorkflowRouting.IterationTrigger(from, outcome)` (D-5).
- `server/Application/Review/Workflows/ReviewWorkflowRouting.cs`: add `IterationTrigger`.
- `server/Application/Review/ReviewWorkflowEditorService.cs`: delete `TopologyChange` and add `EntryChange`, which returns `workflow_entry_fixed` when the draft does not have exactly one node running `Intake` with id `intake` (D-3). Update the class summary.
- `server/Application/Review/ReviewWorkflowService.cs`: add `GetSteps()`, mapping the registry to the DTO (D-6).
- `server/Application/Review/Workflows/ReviewWorkflowSteps.cs`: expose a read-only enumeration of registrations, if `Names`/`Find` are not enough.
- `server/Application/Review/ReviewDtos.cs`: add `WorkflowStepCatalogueDto` and `WorkflowStepDto`.
- `server/Api/Endpoints/ReviewRunEndpoints.cs`: add `workflows.MapGet("/steps", …).AllowRepositoryReview()`.
- Docs: in `docs/features/012-review-engine/api.md`, add the steps route row, replace "Until S3 … `workflow_topology_change`" with the entry rule, and add the read-scope table row near `:360`. Add the route to the review-engine paragraph of `docs/antiphon-api.md`.

Behaviour: a save with added, removed or rewired nodes and edges is stored if the server validator passes and the entry rule holds. A run pinned to a graph whose wait has any id wakes on the events in that wait's own `on` list, through both Refresh and RequestRound. The catalogue lists every registered step with its contract outputs, chain family and default, `acceptsInputs` and `requiredSteps`, plus the gate decisions and wait events.

Red witnesses: commit 1 holds the witnesses plus the behaviour-preserving `IterationTrigger` extraction, so it compiles and is red on assertions. Commit 2 is the fix.
- `ReviewWorkflowScopedSaveApiTests.C62S3_save_accepts_added_removed_and_rewired_nodes_and_refuses_a_moved_entry`: today the accepted case gets 422 `workflow_topology_change`. Use the default graph with a `RecordBaseDrift` step `note-publish` inserted on `publish -> route`, and `simple-change` removed with `delta -> categorise` rewired. This graph validates clean on the server. A graph whose `Intake` node has id `start` gets 422 `workflow_entry_fixed`, and nothing is stored.
- `ReviewWorkflowApiTests.C62S3_step_catalogue_lists_registered_steps_gate_decisions_and_wait_events`: today a 404. Assert `SimpleChange` (outputs `simple`, `normal`), `VerifyFindings` (Completion, chain family Completion), `gateDecisions` equal to approve, another-round and close, and the six `waitEvents`.
- `ReviewEndToEndApiTests.C62S3_a_run_pinned_to_a_graph_with_a_new_wait_wakes_on_push` (new partial `ReviewEndToEndApiTests.Topology.cs`): use an instance overlay, the existing pattern in `ReviewEndToEndApiTests.Overlay.cs`. It runs `remove: [await-fixes]`, adds `await-author` with the same `on`, and re-adds every route that touched `await-fixes`, including the `[push|recheck] -> intake` back edge with `maxIterations: 20` and overflow `human-review`. If the overlay cannot express a limited edge, seed the revision row and run directly instead (the pattern at `ReviewEndToEndApiTests.Publish.cs:564-571`). Walk to the wait, push and Refresh. Assert iteration 2 started with trigger `push`, polling with a bounded wait of at most 30 s. Today the wait stays `Waiting`.
- `ReviewEndToEndApiTests.C62S3_request_round_completes_a_new_wait_with_recheck`: the same overlay. `POST /rounds` completes `await-author` with outcome `recheck`. Today it supersedes the wait as a non-recheck wait.
- `ReviewWorkflowRoutingTests.C62S3_iteration_trigger_follows_the_base_drift_step_not_its_node_id` (new class `tests/Antiphon.Tests/Review/ReviewWorkflowRoutingTests.cs`): a node `drift-2` running `BaseDriftCheck` with outcome `affected` gives `base-moved`.

### T2 · id-keyed draft model, structural compare, open any topology (client)

Files:
- New `client/src/features/review/run/workflow/workflowDraft.ts`, pure with no React. It exports:
  - `canonicalGraph`, `draftDirty` (D-13);
  - `addNode(graph, node, sectionId | null)`, `removeNode(graph, id)` (D-9 cascade) and `moveNode(graph, id, 'up' | 'down' | { section })`;
  - `addEdge`, `updateEdge(graph, index, patch)` and `removeEdge(graph, index)`;
  - `backEdges(graph)` (D-15), applied as `withBackEdges(graph)` after every edit;
  - `newNodeId(graph, run)`, giving a kebab-case id with a numeric suffix;
  - `entryNodeId(graph)`, which mirrors `ReviewWorkflowRouting.Entry`;
  - `structuralDiff(base, draft)` (D-14).
- `WorkflowTab.tsx`:
  - drop `alignNodes`/`OTHER_STEPS`;
  - `dirty = draftDirty(draft)`;
  - `changeDraftNode` replaces by id;
  - `openRevisionAsDraft` takes the revision as is;
  - `compareRevision` stores the revision;
  - diagnostics map into the candidate (D-16).
- `WorkflowDraftComparison.tsx`: render `structuralDiff`, with sections for steps added, removed and changed and routes added, removed and changed, keeping the existing field rows for common nodes and the label props.
- `WorkflowRevisions.tsx`: drop the "different steps" handling if any; the `onOpen`/`onCompare` contracts are unchanged.

Behaviour: no new editing UI yet. Any saved revision can be opened as a draft or compared, whatever its steps. The comparison lists topology changes. A config-only edit behaves as today.

Red witnesses: commit 1 holds `workflowDraft.ts` stubs that return the input unchanged (lint-clean, so typecheck passes and assertions fail) plus the tests.
- `workflowDraft.test.ts`:
  - `GH62_S3_remove_node_drops_incident_edges_section_entry_and_overflow_reference`
  - `GH62_S3_remove_fan_out_drops_its_child_agent`
  - `GH62_S3_add_node_refuses_a_duplicate_or_invalid_id_and_the_entry_cannot_be_removed`
  - `GH62_S3_back_edges_match_the_server_rule_on_the_default_graph`: the seed's server-computed `isBackEdge` flags must equal `backEdges(seed)`.
  - `GH62_S3_structural_diff_lists_added_and_removed_steps_and_changed_routes`
- `WorkflowTab.test.tsx`: `GH62_S3_opens_and_compares_a_revision_with_different_steps`. Today the alert shows "This revision has different steps…".
- The existing `C2109_S2_*` tests in `WorkflowTab.test.tsx` stay green.

### T3 · draft canvas view, add, delete and reorder steps (client)

Files:
- `client/src/api/reviewEngine.ts`: add `WorkflowStepCatalogueDto`, `getWorkflowSteps()` on `ReviewApi`.
- `client/src/features/review/reviewApi.ts`: `GET /api/review-workflows/steps`.
- `useReview.ts`: `useWorkflowSteps()`, with `staleTime: Infinity`.
- `fake/fakeReviewApi.ts` and `fake/validateWorkflow.ts`: export `FAKE_STEP_CATALOGUE` from `STEPS` and `STEP_OUTPUTS`, with `SimpleChange` added.
- New `run/workflow/WorkflowTopologyControls.tsx`:
  - an "Add step" form: kind or step picker from the catalogue, per D-8; an id prefilled from `newNodeId` and validated as typed; a section; the Gate decisions or Wait events;
  - "Delete step", with a confirm naming the routes it removes (disabled for the entry, with the reason shown);
  - Up/Down and "Move to section".
- `WorkflowTab.tsx`:
  - the `Draft | Pinned run` control (D-12);
  - the canvas renders `candidate` in the draft view, with empty `execs`/`agentsByStep` and the layout fed by `withBackEdges`;
  - `knownNodes` taken from the candidate;
  - the inspector resolves `selectedDef` from the candidate in the draft view, so a new node is selectable;
  - the topology controls render in the draft inspector, beside `WorkflowNodeDraftFields`.

Behaviour: in the draft view an operator adds a step, deletes one or moves one, and sees the graph, its diagnostics and a dirty state. Save (S2 UI) sends the edited graph unchanged. The pinned view and execution overlays are unchanged.

Red witnesses (`WorkflowTab.test.tsx`; commit 1 holds the tests only and compiles, because the tests drive the UI through roles and labels):
- `GH62_S3_adds_a_catalogue_step_and_the_draft_view_shows_it`: add a `NeedsHumanApproval` step; its node shows on the draft canvas, and the fake validation reports `missing-successor` for it once T4's mirror lands. Until then, the witness asserts that the node renders and the draft is dirty.
- `GH62_S3_deletes_a_step_after_confirm_and_its_routes_go`
- `GH62_S3_entry_step_cannot_be_deleted`
- `GH62_S3_draft_view_hides_the_run_overlay_and_pinned_view_keeps_it`
- `GH62_S3_moves_a_step_to_another_section`

### T4 · route editing and the topology mirror (client)

Files:
- New `run/workflow/WorkflowRouteFields.tsx`. It renders the selected node's outgoing edges as a "Routes" list, each with:
  - a target select (any non-child node);
  - a label select (Unlabelled, plus the source's outcomes from the catalogue outputs, `outputs` param, gate decisions with `approve` when optional, and wait `on` events);
  - `maxIterations` (whole number ≥ 1, or blank), and when it is set an overflow select listing Gate nodes;
  - Remove;
  - and "Add route" (D-10).
- `WorkflowTab.tsx`: render it in the draft inspector.
- `WorkflowNodeDraftFields.tsx`: the `fallback` select already reads labels from the draft graph; no change expected.
- `fake/validateWorkflow.ts`: add `invalid-node-id`, `missing-entry`, `missing-successor` (catalogue outputs, or the unlabelled outcome), `unknown-output`, `max-iterations`, `missing-overflow` and `overflow-not-gate`; rename `section-unknown-node` to `unknown-node` and `node-in-two-sections` to `section-overlap` (D-2).
- `docs/features/012-review-engine/getting-started.md`: a short "Editing the workflow graph" section covering the draft view, add, delete, routes, the entry rule, what a save applies to, and no rename.

Behaviour: an operator rewires a route, relabels it, limits a back edge with an overflow gate or removes it. Diagnostics follow as they edit (debounced), and an edge error marks the right edge.

Red witnesses (`WorkflowTab.test.tsx`):
- `GH62_S3_adds_relabels_rewires_and_removes_a_route_from_the_inspector`
- `GH62_S3_limits_a_back_edge_with_an_overflow_gate_and_clearing_the_gate_shows_missing_overflow`: this exercises the mirror.
- `GH62_S3_removing_a_required_route_shows_missing_successor`: this exercises the mirror.

## Shared files and order

1. Dispatch **T1** (server) and **T2** (client) now, in parallel. They share no files.
2. **T3** after T2 lands; both edit `WorkflowTab.tsx`. T3 adds client API types beside the S2 additions in `reviewEngine.ts`, `reviewApi.ts` and `useReview.ts`.
3. **T4** after T3 lands, for `WorkflowTab.tsx` and the inspector slot.
4. Siblings: GH-56 S1 and S2 edit `ReviewService.cs`, but in close, intake and polling hunks, not `:289`, `:455` or `PendingIntake`. Whichever lands second re-merges. GH-63 owns Prompt authoring, and T3 does not offer Prompt (D-8).

Restart line: **T1**: restart the server once the reviewed rc pick containing T1 is on the product host (AppHost through `scripts/antiphon restart-apphost`, or the server2 rollout per `docs/docker-stack.md`). No migration. **T2-T4**: none. These are client assets; wait for the 17203 watcher rebuild before judging a browser observation.

## Verification design

Folded into this plan by the brief (next stage: Code). Operator testing policy v2 (2026-11-30): each slice runs one red witness row before the fix and the same row green after, plus one narrow green row of the touched classes. No mutants, guard batches or derived-index checks; wider coverage goes to rc qualification.

### Checkpoints

Lane: linux, the server2 default (`GET /api/runner-defaults` gives `globalRunnerId: server2`). No `--runner` or `--platform` flags.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | T1 | `tests/Antiphon.Tests -> bin-gh62s3-t1/` | t1-witness | `/*/*/(ReviewWorkflowScopedSaveApiTests*)\|(ReviewWorkflowApiTests*)\|(ReviewEndToEndApiTests*)\|(ReviewWorkflowRoutingTests*)/C62S3_*` | T1 witnesses | At the witness commit, 5 executed and 5 failed on assertions with the build green. At the fix, 5 passed, 0 failed or skipped. | 5 | 12 | true |
| CP-2 | T1 | CP-1 | t1-green | `/*/*/(ReviewWorkflowScopedSaveApiTests*)\|(ReviewWorkflowRoutingTests*)\|(ReviewEngineRouteDocumentationTests*)/*` | touched classes, route docs | 0 failed or skipped | 7 | 8 | true |
| CP-3 | T2 | n/a | t2-client | `pwsh -NoProfile -File scripts/test-client.ps1 workflowDraft.test.ts WorkflowTab.test.tsx -JsonResultPath ../.antiphon/gh62-s3-t2.json` | T2 witnesses plus the existing tab tests | At the witness commit, typecheck and lint pass and the 6 `GH62_S3_*` fail on assertions. At the fix, all pass, 0 failed or skipped. | n/a | 4 | true |
| CP-4 | T3 | n/a | t3-client | `pwsh -NoProfile -File scripts/test-client.ps1 WorkflowTab.test.tsx workflowDraft.test.ts -JsonResultPath ../.antiphon/gh62-s3-t3.json` | T3 witnesses | Red: 5 new fail on assertions. Green: all pass. | n/a | 4 | true |
| CP-5 | T4 | n/a | t4-client | `pwsh -NoProfile -File scripts/test-client.ps1 WorkflowTab.test.tsx workflowDraft.test.ts -JsonResultPath ../.antiphon/gh62-s3-t4.json` | T4 witnesses | Red: 3 new fail on assertions. Green: all pass. | n/a | 4 | true |

Suffix check (against the current tests tree): `ReviewWorkflowApiTests*`, `ReviewWorkflowScopedSaveApiTests*`, `ReviewEndToEndApiTests*` (one partial class), `ReviewEngineRouteDocumentationTests*` and the new `ReviewWorkflowRoutingTests*` each match exactly one class. `ReviewWorkflowOverlayTests` and `ReviewWorkflowValidatorTests` share the `ReviewWorkflow` stem but match none of these operands. The `C62S3_*` method operand matches only the new witnesses.

### Existing tests affected (impacted classes, CARD-1782)

| Category | Affected |
|---|---|
| Public routes/DTOs/client API | T1 adds `GET /api/review-workflows/steps` and `WorkflowStepCatalogueDto`. `ReviewEngineRouteDocumentationTests` is in CP-2. `ContractSnapshotTests` (E2E) and the derived impact index go to the Merge regeneration and rc qualification, per policy v2. T3 consumes the route in `reviewEngine.ts`. |
| EF model and migrations | None. |
| Operation labels | None. |
| Remote script functions or statement budgets | None. |

Code runs `scripts/antiphon impacted-classes --range <base>..<tip> --json` and reports the result, but does not widen its rows for it (policy v2).

## Performance budget

Per `docs/testing-and-build.md#performance-standards` and `docs/test-performance-standards.md`. No rows ran at planning time, so these numbers are provisional, taken from the GH-62 S2 receipts on loaded server2 (2026-11-30).

- **Builds:** one `Antiphon.Tests` build for T1 (CP-2 reuses CP-1). It took about 6-15 min under load. The S2 run recorded one cold build+row at about 49 min, so pass `--row-timeout 45m` as task 98441588 did. Slot wait is reported separately.
- **Shared setup:** each Antiphon.Tests review class starts one web host and Postgres schema per class and resets per test. The two end-to-end witnesses share the `ReviewEndToEndApiTests` factory and its fake code host. Their body is under 30 s each, with a bounded poll of at most 30 s, about 2x the expected walk.
- **Rows:** CP-1 has 5 tests and a body under 2 min. CP-2 runs under 3 min. The client rows each take about 1-3 min: typecheck about 9 s warm, lint about 65 s cold or 2.5 s warm, scoped Vitest about 17 s warm. Every row stays far below 30 min. No timeout is widened, and the client keeps its global `testTimeout: 20_000`.
- **Out of scope:** everything else goes to rc qualification.

Input-wait checklist: no slice adds or changes an Antiphon session that waits for input. Review workflow waits hold no seat and are released by code-host events or gate decisions. T1 fixes exactly that release for waits with new ids. With parking disabled, an input-waiting session has no automatic release deadline (CARD-1083); nothing here changes that.

## Code briefs, ready to paste

**T1. Title:** "GH-62 S3 T1: topology-safe workflow saves (pinned wait events, entry guard) and the step catalogue route"
- Base: `origin/master`. Scope: `server/Application/Review/**`, `server/Api/Endpoints/ReviewRunEndpoints.cs`, `tests/Antiphon.Tests/Review/{ReviewWorkflowScopedSaveApiTests,ReviewWorkflowApiTests,ReviewEndToEndApiTests.Topology,ReviewWorkflowRoutingTests}.cs`, `docs/features/012-review-engine/api.md`, `docs/antiphon-api.md`.
- Goal: implement T1 of `docs/superpowers/plans/2026-11-30-gh-62-s3-topology-editing.md` (D-3 to D-6). Commit 1 holds the 5 witnesses plus the behaviour-preserving `IterationTrigger` extraction, and must be red on CP-1. Commit 2 holds the fix, with CP-1 and CP-2 green. Restart: server after the rc pick.

**T2. Title:** "GH-62 S3 T2: id-keyed workflow draft model, structural compare, open revisions with other steps"
- Base: `origin/master`. Scope: `client/src/features/review/run/workflow/**`. Implement T2 (D-7, D-9, D-13 to D-16) with lint-clean stubs in the witness commit. Run CP-3 red, then green. Restart: none.

**T3** and **T4** briefs follow the same shape, after their predecessor lands (see "Shared files and order").
