# CARD-2164 slice 1: instance overlay re-merge gate and audit

Task: Plan `cf2d30d2`. Branch: `feat/card-task-cf2d30d2`, fast-forward only from `e4edf886bd13b938f90e0f42d6ebaf0484605fed`.
Line numbers below are that commit. Investigation: `c2e8f36ec72ccd2f60f6449606cb86d576dcd1f9:docs/investigations/2026-12-10-card-2164-workflow-overlay.md` (points 1 and 2 are met on this base).
This plan is the first remaining slice: card points 3 and 5. The custom command node (point 4) is a later slice named at the end and is not in this roster.

Next stage is test-design. This file already has the closed `### Checkpoints` table. TestDesign edits that table in place and does not add a second `### Checkpoints` heading.

## Decisions

D-1. A both-sides conflict is only an `override` or a `set` of one field whose value differs between the old base and the new base. The overlay names that field. Compared fields for `override` are `description`, `run`, `kind`, and each param key `ApplyOverride` already copies (`ReviewWorkflowOverlay.cs:623-632`). Compared fields for `set` are the same node fields and one dotted param path, using the path rules `ApplySet` already uses (`:405-460`). Equality is ordinal for strings and node kind, and canonical JSON (`ReviewWorkflowService.GraphJsonOptions`) for a param value, so a stored revision and the embedded default do not disagree on boxed numbers. Absent and present differ. A key the overlay does not name is not a conflict, even when upstream changed it. `replace`, `add`, `insert`, `remove`, `removeEdges`, and `skip` are not both-sides conflicts. Rejected: treating every operation as both-sides. Rejected: changing `ApplyOverride` itself. Layer stacks and the run layer call `Apply` and must keep today's blind replace.

D-2. The re-merge runs only when `WorkflowOverlayResult.Rebased` is true (the `extends` hash is a non-empty prefix that is not a prefix of the current base hash, `ReviewWorkflowOverlay.cs:18-19`). A missing or matching `extends` hash stays on today's `Apply` path: a clean apply activates, an anchor or validator conflict logs once and keeps the last good graph, and no pin event is written. Rejected: opening the gate for every conflict, including an overlay the operator just saved against the current default.

D-3. Old base text is the unscoped `ReviewWorkflowRevision` whose `Name` equals the embedded default's name (`pr-review`) and whose `Hash` starts with the `extends` prefix. That row is the default revision `EnsureDefaultRevisionAsync` stored while that default was current (`ReviewService.cs:2187-2190`). It is not the effective overlay revision (those names start with `pr-review+overlay`). Zero matches, or more than one, means the old base is not stored. The prefix must be 12 to 64 hex digits. Anything shorter or non-hex is not stored. No new column and no migration. Rejected: searching git history for the embedded YAML. Rejected: a second revision at the same hash (unscoped hashes are unique; the default row already holds that graph).

D-4. On a rebase, intake does one of three things. A found old base, no both-sides conflict, and a clean validated `Apply` onto the new base activates that graph and writes one audit row (`mechanical`, confidence 1, no model call). A both-sides conflict, an `Apply` or validator conflict (anchor removed, edge gone, graph invalid), or a missing old base does not activate: the newest good unscoped overlay revision stays the run's graph, and the agent gate opens. A non-rebased result never enters this choice. Rejected: calling the model when the classifier already shows no overlap. That matches the layer lock-refresh path, which skips the model when nothing needs a merge (`ReviewLayerReMerge.cs:174-181`).

D-5. The gate reuses the layer contract at `ReviewLayerReMerge.cs:103-119` and does not call `DraftAsync`. There is no bundle repo and no pull request for `Review:WorkflowOverlayPath`. The agent is the existing `IReviewLayerMergeAgent`. The chain is `ReviewLayerSettings.EffectiveMergeChain` (default `completions-deep`). The bar is `MergeMinConfidence` (default 0.8). The line limit is `MergeMaxDiffLines` (0 means no limit), counted with `ReviewLayerMergeInputs.DiffLines` on the single key `workflow-overlay.yaml`. Auto-approve only when the proposal has no conflicts, confidence is at least the bar, the diff is within the limit, and the proposed overlay `Apply`s and validates on the new base. Otherwise the gate stays open for a person. A missing agent, an unconfigured chain, or a thrown merge becomes an open gate with the reason on the row and does not fail run creation. The proposal file must be `workflow-overlay.yaml`. A returned `pr-review.yaml` is a conflict ("the proposal must be an overlay, not a copy of the default"). Rejected: a new confidence setting. Rejected: delivering the instance file as a pull request. Rejected: rewriting the overlay file on disk.

D-6. Audit rows are `ReviewSourcePinEvent` (`ReviewEngine.cs:712-757`). No new column, no new table, no migration, and therefore no `Down`. `SourceName` is `workflow-overlay`. `ConfigSha` and `OldHash` are the overlay file hash (64 hex). `FromSha` is the old base hash, or the `extends` prefix when the old base is not stored. `ToSha` is the new base hash. `NewHash` is the effective graph hash when one was activated, else null. `Action` is `Accepted`, `Rejected`, or `Pending` (the column is `varchar(32)` and has no check constraint). `Actor` is the approver: `antiphon:workflow-overlay` for a mechanical accept, `ReviewLayerReMerge.Actor` (`antiphon:agent-remerge`) for an auto-approved agent merge, and the viewer's login for a person. `MergeMethod` is `mechanical` or `agent`. `MergeConfidence` and `MergeModel` use the existing columns. `Draft` (unbounded `text`) is the proposed overlay YAML. `DraftOrigin` reuses `proposed`, `edited`, `manual`, and `agent-remerge` (all fit `varchar(16)`). `ChangedPaths` lists the conflict paths (`publish.description`, `review.params.maxReviewers`). `PullRequestUrl` stays null. An `Accepted` row publishes the existing `review.source.pin_moved` outbox event (`ReviewOutboxCapture.cs:83-86`) with this source name and these hashes. That is the audit leaving the process. It does not move a git pin. `Pending` and `Rejected` do not publish. Rejected: suppressing the outbox. Rejected: a new action table.

D-7. One row per (`SourceName`, `ConfigSha`, `FromSha`, `ToSha`) outcome. A later intake that sees `Pending` or `Rejected` does not call the agent again. `Accepted` activates the stored `NewHash` revision and does not `Apply` the file again. A missing revision row re-opens the gate instead of failing the run. Accept and reject require the current default hash to equal `toSha`; a newer default returns 409 `review_overlay_remerge_base_moved` and leaves the row. Accept of a draft that does not `Apply` and validate returns 422 `review_overlay_remerge_invalid` and leaves `Pending`. An edited draft sets `DraftOrigin` to `edited`. No open row returns 409 `review_overlay_remerge_not_open`. The overlay file on disk is never written. A later edit of that file changes `ConfigSha`, so the old decision no longer matches and a new cycle starts. Rejected: in-memory drafts only. A restart would call the model again, and the layer watcher can do that only because it has no durable proposal.

D-8. While the gate is open or the rebase was rejected, `EnsureEffectiveRevisionAsync` returns the newest good unscoped `pr-review+overlay ` revision, else the embedded default. That is the existing null-workflow branch (`ReviewService.cs:2173-2178`). `SelectIntakeRevisionAsync` stacks layer and run overlays on that graph, not on a second mechanical `ResolveEffective()`. A saved GH-62 revision still returns at `ReviewService.cs:2126-2131` before any re-merge. Rejected: re-merging on intakes that will not pin the effective default.

D-9. `ResolveEffective` stays the synchronous mechanical apply for `ReviewEffectiveConfigService` (`:612`), `ReviewLayerDrift` (`:526`), and `MissingLockedNodes` (`ReviewWorkflowService.cs:164`). Those callers are not edited. They can still observe a mechanical both-sides graph. The graph a new run pins is the one D-8 names. The rebased success log at `ReviewWorkflowService.cs:116-119` moves to the helper so that line is not emitted before the classification. The conflict log at `:108-113` stays for conflicts `Apply` itself already produced.

D-10. Routes, same instance gate as `/api/review-sources`, reusing `ReviewSourceDecisionRequest` (no new DTO): `GET /api/review-workflow-overlay/remerge`, `POST /api/review-workflow-overlay/remerge/accept`, `POST /api/review-workflow-overlay/remerge/reject`. The GET payload is `open`, `conflicts`, `currentOverlay`, `proposal`, `parts` (path, old value, new value, overlay value), `confidence`, `model`, `mergeMethod`, `fromSha`, `toSha`, `overlayHash`, and `reasons`. That payload is the diff a person approves, edits, or rejects. Mapping is added beside the source routes in `ReviewRunEndpoints.cs` (the group ends at line 113). The handler is a new type, not `ReviewSourcePinService.DecideAsync`. Rejected: registering `workflow-overlay` as a watched git source. The watcher compares git SHAs and would need `ReviewSourceWatcher`, which this slice does not edit.

## Ground truth

| What the card assumes | What the code does | What this slice does |
|---|---|---|
| A rebase is a three-way merge of old base, new base, and overlay | `Apply` copies `override` keys onto the new graph (`ReviewWorkflowOverlay.cs:623-632`). `Rebased` is only a hash-prefix check (`:18-19`). The test at `ReviewWorkflowOverlayTests.cs:80-90` calls that a three-way re-apply and passes with no old base | D-1 classifier on the instance path. `Apply` stays a blind replace. The existing test stays green |
| A parameter both sides changed is a conflict | It is not. The overlay value wins | D-1 message `override: 'publish.description' changed on the default and in the overlay` (and the same shape for `set: '<path>'`) |
| An anchor removed or an edge gone on a rebase opens a person gate | `Apply` already yields no graph (`:105-107`). Intake logs and keeps the last good revision (`ReviewWorkflowService.cs:108-113`, `ReviewService.cs:2173-2178`). No agent and no audit row | D-4 opens the gate and writes `Pending` or an auto `Accepted`. The last good revision stays the run pin until then |
| A clean merge activates | A clean `Apply` already activates, including a fake `extends` hash (`ReviewWorkflowOverlayTests.cs:86-89`) | Activates only when the old base is stored and the classifier finds no both-sides conflict, then writes the mechanical audit row. An unknown `extends` hash opens the gate |
| Low agent confidence asks a person | The instance file never calls `IReviewLayerMergeAgent`. Layers do (`ReviewLayerReMerge.cs:107-109, 212-229`) | D-5 uses that bar and that agent. No pull request |
| Audit stores merge method, confidence, and approver | `ReviewSourcePinEvent` has the columns (`ReviewEngine.cs:743-755`) and layers write them (`ReviewSourceWatcher.cs:391-406`). The instance path writes none | D-6 writes them for `workflow-overlay` |
| The newest good graph stays active during a conflict | True for anchor conflicts (`ReviewEndToEndApiTests.Overlay.cs:96-122`). False for a both-sides `override`: the new graph is stored | D-8 |
| `getting-started.md:4711-4715` matches the code | `:4711` says a repo `.antiphon/review/` workflow is not read. `ReviewBundleLayout.WorkflowFile` is `workflow.yaml` and the resolver reads it when layers are on. `:4713-4715` says the instance file has no re-merge gate. The custom command node is still absent | Replace those sentences. Leave the UI-save bullet at `:4712` |

## Architecture

The new seam is `ReviewWorkflowOverlayReMerge` in `server/Application/Review/Workflows/`. Deletion test: without it, `EnsureEffectiveRevisionAsync` would again store every clean `Apply`, including a both-sides override, and no instance row would land on `ReviewSourcePinEvents`. The contract that keeps the seam is one classifier and one audit writer for `Review:WorkflowOverlayPath`. `ReviewLayerReMerge.DraftAsync` stays the bundle and pull-request path. Callers that would absorb the work if the seam were inlined are only `EnsureEffectiveRevisionAsync`, `SelectIntakeRevisionAsync`, and the three new routes.

`ReviewService` gains two optional trailing constructor parameters after `completions` (`ReviewService.cs:53`): `IReviewLayerMergeAgent? overlayMergeAgent = null` and `IOptions<ReviewLayerSettings>? overlayLayers = null`. Null uses a person gate with no model call and `new ReviewLayerSettings()` for the 0.8 bar. Existing positional `new ReviewService(...)` calls keep compiling.

## Exact behaviour

Instance file only (`Review:WorkflowOverlayPath`), and only when `Rebased` is true.

1. Load the overlay text as `ResolveEffective` does today (`ReviewWorkflowService.cs:84-101`). Unreadable file: unchanged, no gate.
2. Load the old base (D-3) from `db.ReviewWorkflowRevisions` and parse it with `ReviewWorkflowService.FromStoredGraph`.
3. Classify (D-1). Also keep every conflict `Apply` and `ReviewWorkflowValidator` already produce against the new base.
4. Read the newest `ReviewSourcePinEvent` for `workflow-overlay` with this overlay hash, from-sha, and to-sha.
5. `Accepted`: pin that `NewHash` revision. `Rejected` or `Pending`: pin the last good graph (D-8) and do not call the agent. No row: mechanical accept (D-4) or one `MergeAsync` (D-5), then `Accepted` or `Pending`.
6. A person `GET`s the payload (D-10), then `POST`s accept or reject (D-7). The next intake observes that row.

Conflict text, one line each, ordinal paths:

- `override: '<node>.<field>' changed on the default and in the overlay`
- `set: '<node>.<field-or-param-path>' changed on the default and in the overlay`
- `The overlay extends pr-review@<prefix> and that default is not stored, so the re-merge cannot see the old base.`

`Apply`'s own messages stay as they are (`override: node 'x' is not in the default.`, and the insert/remove/edge messages).

Agent request: `ReviewLayerMergeRequest` with `Layer = "instance"`, `Parent = "pr-review"`, `FromSha` / `ToSha` as above, `Base` and `Theirs` holding `pr-review.yaml` as the graph JSON of the old and new bases (`ToDto` plus `GraphJsonOptions`; omit `Base` when the old base is missing), `Ours` holding `workflow-overlay.yaml` as the file text, `Chain` the effective merge chain, `Commits` empty, `Guards` empty. Each conflict is a `ReviewLayerMergeItem` of kind `workflow`, state `ReviewDriftStates.DriftedTouched` or `Conflict`, target the node id, and one part whose `LockedText` / `NewText` are the old and new JSON values.

## Slice

One Code slice. Commit the red tests first, then the fix.

### Files

New:

- `server/Application/Review/Workflows/ReviewWorkflowOverlayReMerge.cs`. Constants `SourceName = "workflow-overlay"`, `MechanicalActor = "antiphon:workflow-overlay"`, `MechanicalMethod = "mechanical"`, `Pending = "Pending"`. `Classify(oldBase, newBase, overlayYaml)` is pure. `IntakeAsync(...)` is what the two `ReviewService` methods call. `GetAsync`, `AcceptAsync`, and `RejectAsync` back the routes. `GraphForIntake` returns the graph `SelectIntakeRevisionAsync` must stack on (null while the gate is open or the rebase was rejected).

Edit:

- `ReviewWorkflowService.ResolveEffective` (`:84-121`). Remove the rebased success log at `:116-119`. Add `ReportRebase` next to `Report` (`:169-173`) and call it from the helper, still once per key. Do not change the return tuple. Do not change `ResolveLayered`.
- `ReviewService.EnsureEffectiveRevisionAsync` (`:2162-2185`) only. After the existing `ResolveEffective()` call, when `overlay.Rebased` is true, replace `workflow` with `IntakeAsync`'s graph (null keeps the last-good branch). Stash that outcome for `SelectIntakeRevisionAsync`. Do not edit `EnsureRevisionAsync` (`:2193`) or `EnsureDefaultRevisionAsync` (`:2188`).
- `ReviewService.SelectIntakeRevisionAsync` (`:2134-2140`) only, inside the method that starts at `:2102`. Replace the second `ResolveEffective()` with the stashed `GraphForIntake` result. Skipped instance nodes are recorded only when that graph was applied. The layer baseline stays `instanceGraph ?? LoadPinnedAsync(...)`. The early saved-revision return at `:2126-2131` stays ahead of this. Do not edit `NamedRevisionAsync` (`:2078`).
- `ReviewService` constructor: the two optional parameters in Architecture. No other member.
- `server/Api/Endpoints/ReviewRunEndpoints.cs` after the source group (`:90-113`): the three routes in D-10, `AllowRepositoryReview`, no-store on the GET.
- `docs/features/012-review-engine/getting-started.md:4711-4715`. Replace `:4711` with: a repository `.antiphon/review/` bundle is read when `Review:Layers` is on (`workflow.yaml` as that layer's overlay; `checks/`, `prompts/reviewer.md`, and `policy.yaml` stay with the readers that already own them). Leave `:4712` (saving workflow edits from the UI is still not built). Replace `:4713-4715` with: when `Review:WorkflowOverlayPath` extends an older default, a clean three-way result activates and a conflict or a low-confidence agent merge opens a gate (approve, edit, or reject) while runs keep the last good graph; the audit is a `ReviewSourcePinEvent` (method, confidence, approver) and there is no pull request. A custom command node is still not built.

Do not edit:

- `ReviewWorkflowOverlay.Apply`, `ApplyOverride` (`:595-634`), `ApplySet` (`:405-483`), or `ApplyStack`.
- `ReviewLayerReMerge.DraftAsync` and `ReviewSourceWatcher`.
- `ReviewSourcePinService.DecideAsync` (`ReviewSourcePins.cs:172-205`).
- `ReviewEngine.cs` `ReviewSourcePinEvent` (`:712-757`) and `ReviewEngineModel.cs` (`:333-351`).
- `ReviewEffectiveConfigService.cs`, `ReviewLayerDrift.cs`.
- `RefreshAsync` (`ReviewService.cs:662`), `RequestRoundAsync` (`:901`), `DecideAsync` (`:2642`), `SyncThreadsAsync` (`:1947`).
- `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`.
- `ReviewSelectionSteps`, `ReviewIntakeSteps`, and `server/Application/Review/Workflows/pr-review.yaml` (CARD-2185 and CARD-2280).

### Overlap and serialisation

`ReviewService.cs` is also in flight elsewhere. This slice's hunks are the constructor's two new trailing parameters, `SelectIntakeRevisionAsync` at `:2134-2140`, and `EnsureEffectiveRevisionAsync` at `:2162-2185`.

CARD-2410's Code edits `RefreshAsync`, `RequestRoundAsync`, and `DecideAsync`. Those methods do not include the line ranges above. CARD-2412's plan edits `SyncThreadsAsync` (`:1947`), which ends before `ReadIntakeAsync` (`:2055`) and before `SelectIntakeRevisionAsync`. Land either order. On a merge conflict, keep this slice's re-merge lines in the two intake methods and leave the four named methods to those cards. If CARD-2410 also appends optional constructor parameters, keep both parameter lists; do not drop theirs and do not insert ours in front of an existing parameter.

CARD-2185 (`ReviewSelectionSteps`, `ReviewIntakeSteps`, `pr-review.yaml`) and CARD-2280 (regex checks on `ReviewIntakeSteps` and `pr-review.yaml`) are different files. This slice does not touch them.

### Red witness

Commit the tests before the production behaviour. The red commit may add `ReviewWorkflowOverlayReMerge.Classify` as a one-line forward to `ReviewWorkflowOverlay.Apply(newBase, overlayYaml)` that ignores `oldBase`. That forward is the bug. The green commit replaces it and wires intake.

Exact failing assertion, first in `ReviewWorkflowOverlayReMergeTests.C2164_Override_both_sides_is_a_conflict`:

```csharp
result.Conflicts.ShouldContain("override: 'publish.description' changed on the default and in the overlay");
```

Setup: copy `ReviewWorkflowYaml.LoadDefault()`. Old base sets `publish`'s description to `old upstream`. New base sets it to `new upstream`. The overlay is `extends: pr-review@<old hash 12 hex>` and `override: publish: { description: instance }`. The same method then asserts the `set: 'publish.description' changed on the default and in the overlay` message for `set: "publish.description": instance`, asserts a missing old base produces the "not stored" message and no graph, asserts an upstream change to `publish.run` alone is not a conflict when the overlay only sets `description` and the descriptions match, and asserts `replace` of `publish` is not a both-sides conflict. Those later assertions may already pass on the forwarder. The override `ShouldContain` fails because `Apply` returns no conflicts.

Second red assertion, first failing line of `ReviewEndToEndApiTests.C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` (partial file `ReviewEndToEndApiTests.Overlay.cs`):

```csharp
publish.GetProperty("description").GetString().ShouldBe("First overlay.",
    "a both-sides re-merge keeps the newest good graph while the gate is open");
```

Setup, on the existing factory (`Decisions.Offline = true`, do not add a `completions-deep` chain): write `extends: pr-review` with `override: publish: { description: "First overlay." }`, create a run, and remember that revision. Insert a second unscoped revision named `pr-review` whose graph is the default with `publish.description` `old upstream` and whose `Hash` is that graph's hash, `GraphJson` via `ToDto`. Point the file at `extends: pr-review@<that full hash>` with `override: publish: { description: "instance tune" }`. Create a second run that also posts `workflowOverlay` `extends: pr-review\nskip: [context-plan]\n`. Read the pinned revision's `publish.description`. Today intake stores the mechanical override (`instance tune`) and the assertion fails. After the fix the description is still `First overlay.` The same method then GETs the gate (open, the override conflict present, confidence not auto-approved because the test host's merge chain is unconfigured and the agent returns a conflict at confidence 0) and asserts one `Pending` `ReviewSourcePinEvent` for `workflow-overlay` with `MergeMethod` null or `agent` and a non-empty `Actor` only after accept. It does not call a live model.

`ReviewWorkflowOverlayTests.An_overlay_written_against_an_older_default_is_reapplied_and_marked_rebased` (`:80-90`) and `An_overlay_reapplied_to_a_changed_default_keeps_the_upstream_change_and_its_own` (`:193-238`) stay green. They call `Apply`, which this slice does not change. `A_run_pins_the_overlaid_workflow_and_a_conflicting_overlay_keeps_the_last_good_one` and `A_conflicting_overlay_keeps_the_newest_of_two_good_overlay_graphs` stay green: those overlays are not rebased.

### Later slice

CARD-2164 custom command node. A worktree command step beside `ReviewSarif`: time limit, runner label, SARIF / JSON-lines / findings output, default `onFailure: continue`. Not this plan, not these checkpoints, not these files.

## Performance budget

Standards: `docs/test-performance-standards.md` and `docs/testing-and-build.md` (checkpoint manifest, CARD-0585 / CARD-0617 / CARD-1720).

No p95 was measured for this plan. The figures are provisional. The importer floor `max(15, 3 * EstimatedMinutes)` is not an R5 budget. Do not set `totalTimeoutMinutes` or `totalTimeoutOverrideReason`. A row over 30 minutes is a Debug task, not a raised estimate. The first green checkpoint receipt (per-test duration, row wall, slot wait, SHA, lane) is the sample Code records.

Phases, unknown until that receipt: slot wait, build, discovery, test body, teardown. CP-1 has no database and no AppHost. CP-2 pays the existing `ReviewEndToEndApiTests` factory once per process (one cloned database, shared host). It does not start that host per assertion and does not call a completion provider. The merge agent takes the unconfigured-chain branch (`CompletionReviewLayerMergeAgent` returns confidence 0 and does not call `CompleteAsync`). No sleeps.

Ordinary Code floor is the sum of `EstimatedMinutes`: 6 + 8 = 14 minutes. Mutation floor is separate: about 2 minutes per control after one build of `tests/Antiphon.Tests`, about 16 minutes for the eight controls. Not measured. Not run in this Plan task.

## Checkpoints

Closed list for this slice. Lane: the Linux runner mirror. No `--runner` and no `--platform`. One build of `tests/Antiphon.Tests`. CP-2 reuses it because both rows are `After` S1. `Serial` true keeps the rows from overlapping. Custom output paths end with a forward slash. Direct builds, if any, use the worktree's native output and `scripts/antiphon build-slot`, with no `-o` / `--output` / `OutputPath`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2164-s1/` | overlay-remerge-unit | `/*/*/ReviewWorkflowOverlayReMergeTests/(C2164_Override_both_sides_is_a_conflict*)\|(C2164_ReMerge_gate_records_method_confidence_and_approver*)` | V-1, V-2, V-3, V-4, R-1, R-2 | both methods, 0 failed | 2 | 6 | true |
| CP-2 | S1 | `CP-1` | overlay-remerge-intake | `/*/*/ReviewEndToEndApiTests/C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` | V-5, V-6, R-3 | C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted, 0 failed | 1 | 8 | true |

CP-1's second method is the fake-agent gate: mechanical accept writes `MergeMethod` `mechanical`, confidence 1, actor `antiphon:workflow-overlay`, and zero `MergeAsync` calls; a both-sides conflict with confidence 0.5 stays `Pending` and returns no graph; confidence 0.95 with a proposal that applies writes `Accepted`, actor `antiphon:agent-remerge`, and `NewHash`; a second call does not call the agent again; reject keeps the graph null; accept of a draft that does not apply throws the 422 and leaves `Pending`; a non-rebased conflict writes no row. No `[Arguments]`. Min is 2. The two method names do not suffix-match each other. No current test method uses either prefix (grep of `C2164_` under `tests/` is empty on this base).

CP-2 is category Integration on the existing factory, not Slow. Min is 1. Its class timeout stays the class's current timeout. The new method must not poll.

Red assertions, which fail on this base:

- CP-1: `result.Conflicts.ShouldContain("override: 'publish.description' changed on the default and in the overlay")`.
- CP-2: `publish.GetProperty("description").GetString().ShouldBe("First overlay.", "a both-sides re-merge keeps the newest good graph while the gate is open")`.

Run a committed slice with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2164-workflow-overlay-remerge-plan.md --expected-source-sha <full HEAD> --rows CP-n`. The red run of CP-1 is that row after the red commit (the forwarder is in place, so the override assertion fails and the gate method is not in the red commit). Add `C2164_ReMerge_gate_records_method_confidence_and_approver` in the green commit; the green CP-1 row is the first run whose Min of 2 can pass. The red run of CP-2 is the same filter after the red commit and fails the description assertion before the new route is called.

## Mutation pack

Pending. SourceLanding runs each control method-scoped with `--treenode-filter "/*/*/ClassName/ExactTestMethod"`. A zero-test result or a build error is not red. Restore every mutation before the next control.

- PC-1. `Classify` ignores the old base and returns `Apply` on the new base. Detecting: `C2164_Override_both_sides_is_a_conflict` (the override `ShouldContain` fails). Filter `/*/*/ReviewWorkflowOverlayReMergeTests/C2164_Override_both_sides_is_a_conflict`.
- PC-2. `Classify` ignores `set`. Same detecting method (the `set:` message fails).
- PC-3. A missing old base still activates `Apply`. Same detecting method (the "not stored" assertion fails).
- PC-4. The mechanical path calls `MergeAsync`. Detecting: `C2164_ReMerge_gate_records_method_confidence_and_approver` (call count is not 0). Filter `/*/*/ReviewWorkflowOverlayReMergeTests/C2164_ReMerge_gate_records_method_confidence_and_approver`.
- PC-5. Confidence 0.5 auto-approves. Same detecting method (the row is `Accepted` instead of `Pending`).
- PC-6. Accept stores a graph the proposal did not `Apply` cleanly. Same detecting method (no 422, or `Pending` was replaced).
- PC-7. `EnsureEffectiveRevisionAsync` ignores `IntakeAsync` and stores the mechanical graph. Detecting: `C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` (description is `instance tune`). Filter `/*/*/ReviewEndToEndApiTests/C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted`.
- PC-8. `SelectIntakeRevisionAsync` stacks on `ResolveEffective()` again. Same detecting method: the run overlay skips `context-plan`, and a mechanical baseline still carries `instance tune` into the pinned revision.

## Existing tests and CARD-1782

No migration. No new public DTO (`ReviewSourceDecisionRequest` is reused). The three routes are new. `tests/impacted-classes.json` has no row for `ReviewRunEndpoints.cs`, `ReviewService.cs`, or `ReviewWorkflowOverlayReMerge`. CARD-1782 for this plan: none. Do not add the historical guard union, `ReviewWorkflowOverlayTests`, or `ReviewEndToEndApiTests` as a whole class to the checkpoint table. The existing overlay methods named above stay green and are not extra rows.

## Platform, restart, migration

Card platform is already Any. This plan does not pin a host and does not name a fleet machine. Checkpoint lane is the Linux runner mirror this task is assigned to.

No migration. No `Down`. No new setting. No runner restart. The routes and the intake branch are dormant until the server process that hosts review runs is replaced with a build that contains them. This plan does not restart that process. A master land is not activation.

This plan does not add or change a session that waits for input. The person gate is the HTTP accept/reject pair. Nothing here releases a session, and CARD-1083's disabled parking does not gain a deadline.

## Coverage names

- V-1. Both-sides `override` and `set` are conflicts and yield no graph.
- V-2. An upstream edit of a key the overlay does not set stays mechanical. `replace` is not a both-sides conflict.
- V-3. A missing or ambiguous old base is a conflict and does not activate.
- V-4. A clean rebase writes one `Accepted` row: `mechanical`, confidence 1, actor `antiphon:workflow-overlay`, no model call.
- V-5. A conflict calls the agent once. Low confidence, a proposal conflict, a missing agent, or an agent exception leaves `Pending` and the newest good graph.
- V-6. Accept of a validating draft pins that graph and records the approver. A draft that does not apply is refused. Reject leaves the last good graph and does not call the agent again. A non-rebased conflict writes no row.
- R-1. The conflict lines are the three sentences in Exact behaviour, plus `Apply`'s existing anchor messages.
- R-2. The audit row uses the existing `ReviewSourcePinEvent` columns named in D-6.
- R-3. Intake pins the last good description while the gate is open, including when a run overlay is stacked on that graph.
