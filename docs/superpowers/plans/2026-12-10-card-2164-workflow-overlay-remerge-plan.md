# CARD-2164 slice 1: instance overlay re-merge gate and audit

Task: Plan `cf2d30d2`. Branch: `feat/card-task-cf2d30d2`, fast-forward only from `e4edf886bd13b938f90e0f42d6ebaf0484605fed`.
Line numbers below are that commit. Investigation: `c2e8f36ec72ccd2f60f6449606cb86d576dcd1f9:docs/investigations/2026-12-10-card-2164-workflow-overlay.md` (points 1 and 2 are met on this base).
This plan is the first remaining slice: card points 3 and 5. The custom command node (point 4) is a later slice named at the end and is not in this roster.

Verification design is closed in this file (TestDesign `ee908fba`). Code runs the single `### Checkpoints` table under `## Verification design`. There is one `### Checkpoints` heading.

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

CARD-2410's Code edits `RefreshAsync`, `RequestRoundAsync`, and `DecideAsync`. Those methods do not include the line ranges above. CARD-2412's plan edits `SyncThreadsAsync` (`:1947`), which ends before `ReadIntakeAsync` (`:2055`) and before `SelectIntakeRevisionAsync`. Serialisation order: this slice's Code is last. Rebase onto CARD-2412 and onto CARD-2410's repair before the green commit so those hunks are already in the file. On a merge conflict, keep this slice's re-merge lines in the two intake methods and leave the four named methods to those cards. If CARD-2410 also appends optional constructor parameters, keep both parameter lists; append `overlayMergeAgent` and `overlayLayers` after every parameter already present. Do not drop theirs and do not insert ours in front of an existing parameter.

CARD-2185 (`ReviewSelectionSteps`, `ReviewIntakeSteps`, `pr-review.yaml`) and CARD-2280 (regex checks on `ReviewIntakeSteps` and `pr-review.yaml`) are different files. This slice does not touch them.

### Red witness

The closed red witnesses, filters, and decisive assertions are in `## Verification design`. Commit the tests before the production behaviour. The red commit may add `ReviewWorkflowOverlayReMerge.Classify` as a one-line forward to `ReviewWorkflowOverlay.Apply(newBase, overlayYaml)` that ignores `oldBase`. That forward is the bug. The green commit replaces it and wires intake. The gate method and the signature method are added in the green commit.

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

Ordinary Code floor is the sum of `EstimatedMinutes` in the closed table: 12 + 8 = 20 minutes. The mutation floor is the `### Cost` block under `## Verification design`. Not measured. Not run in this Plan task.

## Verification design

Closed roster for the one Code slice. No production code in this dispatch. Strings below are the sentences in Exact behaviour and D-6. Code binds each assertion to the landed file and line. No `[Arguments]`. A method counts as one executed test. `C2164_` is unused under `tests/` on this base. The three new method names do not suffix-match each other.

Payloads are bound to those sentences. Classification of every positive control is `higher-tier-required` until that file-and-line binding is in the green commit; after binding, SourceLanding runs the variants below.

### Inspection

| Bodies read | Boundary |
|---|---|
| This plan at `6f3341f3895814bf3908cf216bef906eff71fdaf`, and CARD-2164 | V-1 through V-16 and R-1 through R-12. Custom command node stays out. |
| `ReviewService` constructor (`ReviewService.cs:26-53`), `SelectIntakeRevisionAsync` (`:2102-2154`), `EnsureEffectiveRevisionAsync` (`:2162-2185`), `EnsureRevisionAsync` (`:2193-2217`) | V-8, V-9, V-14, R-7, R-8. Two optional parameters append after `completions`. |
| `ReviewWorkflowService.ResolveEffective` (`:84-121`) and `Report` (`:169-173`) | V-7, V-10. The rebased success log moves; the conflict log stays. |
| `ReviewWorkflowOverlay.Rebased` (`:18-19`), `ApplySet` (`:405-460`), `ApplyOverride` (`:595-634`) | V-1, V-2, R-1. `Apply` stays a blind replace. |
| `ReviewWorkflowValidator` unknown-step diagnostic (`ReviewWorkflowValidator.cs:125`) | V-11, R-9. |
| `ReviewSourcePinEvent` (`ReviewEngine.cs:712-757`); index is only `(SourceName, At)` (`ReviewEngineModel.cs:333-351`) | V-4, V-13, R-2, R-10. No unique key and no migration. |
| `ReviewOutboxCapture` Accepted arm (`ReviewOutboxCapture.cs:83-86`); `ReviewOutboxEvent` | V-15. Same `SaveChanges` as the pin row. |
| `ReviewLayerReMerge` gate contract (`:103-119`); `CompletionReviewLayerMergeAgent.MergeAsync` (`:569-574`) | V-5, V-6. Unconfigured `completions-deep` returns confidence 0 and does not call `CompleteAsync`. |
| `AntiphonComposition` `AddScoped<ReviewService>()` and `AddScoped<IReviewLayerMergeAgent, ...>` | V-14. DI supplies the registered agent. Existing positional calls stop at `completions`. |
| `getting-started.md:4711-4715` | V-16, R-12. `:4712` stays the UI-save bullet. |
| `ReviewWorkflowOverlayTests` rebased Apply witness (`:80-90`); `ReviewEndToEndApiTests.Overlay.cs` (`:16-140`); factory (`ReviewEndToEndApiTests.cs:25-28`, `:464-525`) | V-9, R-7. Those tests use `extends: pr-review` with no hash, so `Rebased` is false. The factory configures `completions-cheap` and not `completions-deep`. |

No `new ReviewService(` call site exists on this base. Hand construction that passes arguments through `completions` keeps compiling because the two new parameters are optional and last. Excluded from V/R: `Apply` itself, `ReviewLayerReMerge.DraftAsync`, `ReviewSourceWatcher`, `ReviewSourcePinService.DecideAsync`, `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`, and the custom command node.

### Delivery inventory

One new delivery. It is not a new queue and not a user prompt. There is no `UserPrompt` transcript.

The producer is an inserted `ReviewSourcePinEvent` with `Action` `Accepted` and `SourceName` `workflow-overlay`. The destination is the existing `ReviewOutboxCapture` arm, which enqueues `review.source.pin_moved` with partition `review:source:workflow-overlay`. The persistence boundary is that same `SaveChanges`: the pin row and the outbox row commit together. Recovery is the existing outbox drainer. This slice does not edit it and does not start it. The durable receipt is the outbox row: `Type` `review.source.pin_moved`, `PartitionKey` `review:source:workflow-overlay`, and `Data` carrying `SourceName`, `FromSha`, `ToSha`, `ConfigSha`, and `Actor`, correlated to the pin `Id`. A pin insert alone is not the receipt. `Pending` and `Rejected` enqueue nothing.

Substitutes, because there is no second consumer process. Already eligible: a second intake of the same `(SourceName, ConfigSha, FromSha, ToSha)` reuses the row and enqueues nothing more. Busy: two intakes in one server process at once (V-13). Enqueue failure: a 422 accept does not save, so the `Pending` row remains and the outbox count stays 0. A crash between the two inserts is the same database transaction; this slice does not kill the process.

### Test recipe

Classifier, `C2164_Override_both_sides_is_a_conflict`. Copy `ReviewWorkflowYaml.LoadDefault()`. Old base sets `publish.description` to `old upstream`. New base sets it to `new upstream`. Overlay extends `pr-review@` plus the old hash's first 12 hex and overrides `publish.description` to `instance`. Then the same method, in this order: the `set: "publish.description": instance` message; a null old base; two stored `pr-review` rows with that hash prefix; a prefix shorter than 12; a non-hex prefix; an upstream change of `publish.run` only, with descriptions equal and the overlay setting only `description`; `replace` of `publish`. No database, no AppHost, no child process.

Gate, `C2164_ReMerge_gate_records_method_confidence_and_approver`. Construct `ReviewWorkflowOverlayReMerge` with a fake `IReviewLayerMergeAgent`, `ReviewLayerSettings` (bar 0.8), an in-memory revision and pin ledger, and the recording lock below. No Postgres and no child process. Order: mechanical clean accept; the same key again; confidence 0.5; confidence 0.95 with a `workflow-overlay.yaml` proposal that applies; a proposal whose only file is `pr-review.yaml`; a person accept of an edited draft that applies; a 422 draft; reject; a non-rebased anchor conflict (`override` of `renamed-upstream`); a matching `extends` hash, called twice; an overlay whose `override` sets `publish.run` to `NotARegisteredStep`; an agent that throws; a null agent; accept after the stored default hash no longer equals `ToSha`; accept with no row; two overlapping intakes.

The recording lock delegates to `SemaphoreSlim(1, 1)`, counts `WaitAsync`, and sets `Inside` for the duration of the returned release. The ledger's find increments `outsideReads` when `Inside` is false. Production code takes that lock (the private semaphore when the test passes none) before the read and releases it after the save. The overlap arrangement starts both intakes with `Task.WhenAll`.

Signature and doc, `C2164_ReviewService_trailing_parameters_and_getting_started_sentences`. Reflection only, plus one file read. Walk up from `AppContext.BaseDirectory` to `Antiphon.sln`, then read `docs/features/012-review-engine/getting-started.md`. No child process. The single constructor's last two parameters are `overlayMergeAgent` and `overlayLayers`, both with a null default. `completions` still has a default and sits before them. The parameter count is not pinned, because CARD-2410 may already have appended parameters. The doc contains the replacement sentences from the Files section (`workflow.yaml` read when `Review:Layers` is on; the re-merge gate with approve, edit, or reject; `ReviewSourcePinEvent`; no pull request; a custom command node is still not built). `Saving workflow edits from the UI` remains. `only checks/ is read` does not.

Intake, `C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted`, on the existing factory. `Decisions.Offline = true`. Do not add a `completions-deep` chain. Write the overlay beside the existing tests, and clear `WorkflowOverlayPath` and delete the file in `finally`. First file: `extends: pr-review` and `override` of `publish.description` to `First overlay.`; create a run. Insert one unscoped `pr-review` revision whose graph is the default with `publish.description` `old upstream`, `Hash` that graph's hash, `GraphJson` via `ToDto`. Point the file at `extends: pr-review@<that full hash>` and `override` `publish.description` to `instance tune`. Create a second run. Then create a third that also posts `workflowOverlay` `extends: pr-review\nskip: [context-plan]\n`. Read pins and outbox rows from the factory's `AppDbContext`. GET `/api/review-workflow-overlay/remerge`. POST accept with the applying overlay text as an edited draft. Create one more run. The method does not poll and does not call a live model. Two of the creates that open the gate are started together with `Task.WhenAll`.

### Proves it works now

- V-1 | `C2164_Override_both_sides_is_a_conflict` | override and set both contain the Exact behaviour sentences and yield no graph.
- V-2 | same method | an upstream `publish.run` change is not a conflict when the overlay only sets `description` and the descriptions match; `replace` of `publish` is not a both-sides conflict.
- V-3 | same method | a missing base, two matching rows, a short prefix, and a non-hex prefix each produce the "not stored" sentence and no graph.
- V-4 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | one `Accepted` row, `MergeMethod` `mechanical`, confidence 1, actor `antiphon:workflow-overlay`, `SourceName` `workflow-overlay`, `NewHash` set, `MergeAsync` count 0. The second call stays at one row and does not apply again.
- V-5 | same method | confidence 0.5 stays `Pending` with no graph. Confidence 0.95 and a proposal that applies writes `Accepted`, actor `antiphon:agent-remerge`, and `NewHash`. A `pr-review.yaml` proposal stays `Pending` and its conflict says the proposal must be an overlay, not a copy of the default.
- V-6 | same method | an edited applying draft is `Accepted` with `DraftOrigin` `edited`. A draft that does not apply throws 422 `review_overlay_remerge_invalid` and leaves `Pending`. Reject leaves no graph and does not call the agent again. A moved base is 409 `review_overlay_remerge_base_moved` and leaves the row. No open row is 409 `review_overlay_remerge_not_open`.
- V-7 | same method | a non-rebased anchor conflict writes no pin row. A matching `extends` writes no pin row; the second call inserts no second revision.
- V-8 | same method | `publish.run: NotARegisteredStep` stays `Pending` and does not activate. A thrown merge and a null agent each leave `Pending` and do not throw out of intake.
- V-9 | `C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` | while the gate is open, `publish.description` is `First overlay.` on the run with no run overlay and on the run that skips `context-plan`. `context-plan` is absent from that second graph.
- V-10 | same method | GET is open, the override conflict is present, and the result is not auto-approved. One `Pending` row. Zero `review.source.pin_moved` rows.
- V-11 | same method | after accept, the next run's `publish.description` is `instance tune`. One `Accepted` row.
- V-12 | same method | `GetRequiredService<ReviewService>()` returns. The host registered `IReviewLayerMergeAgent` and did not add `completions-deep`.
- V-13 | gate method, and the two `Task.WhenAll` creates in the intake method | two in-flight intakes write one pin row. The unit ledger reports `Entries` 2 and `outsideReads` 0.
- V-14 | `C2164_ReviewService_trailing_parameters_and_getting_started_sentences` | the two new parameters are last, optional, and default null, and `completions` still precedes them and has a default.
- V-15 | intake method, after accept | exactly one outbox row of type `review.source.pin_moved` and partition `review:source:workflow-overlay`. The 422 path adds none.
- V-16 | signature method | the replacement sentences are present, the UI-save bullet remains, and `only checks/ is read` is absent.
- V-17 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | a 0.95 `workflow-overlay.yaml` proposal that sets `human-approve.decisions` stays `Pending` and the note names that node. A clean mechanical merge that does the same stays `Pending`. Accept of that draft is 422 `review_overlay_remerge_invalid` and the row stays `Pending`.
- V-18 | same method | the same proposal with `lockNodes` `human-approve` stays `Pending` and the note says the node is locked. Accept of a draft that overrides locked `publish` is 422 and stays `Pending`. A mechanical `publish.run` set under that lock stays `Pending` and the note says locked.
- V-19 | same method | an added `side-gate`, an inserted `hop-gate`, a retarget of `human-approve[approve]` from `merge-gate` to `base-moved`, a relabel of that edge to `approve|close`, and `record-drift` becoming a gate each stay `Pending` on the 0.95 path and on a clean mechanical merge, and accept is 422 `review_overlay_remerge_invalid` with that sentence on the `draft` field error. The pending row is left unchanged. The 0.95 and mechanical pin notes name the node id or the edge ends, stay within 2000 characters, and do not contain the overlay description. A description-only re-add of `human-approve[approve] -> merge-gate`, and `maxIterations` 21 on `await-fixes[push|recheck] -> intake`, stay `Accepted`. Removing `human-review` stays `Pending` and the note names that gate node. `publish` is not the retarget witness: collate must precede it on every path.

### Guards the regression

- R-1 | The three Exact behaviour sentences, and `Apply`'s existing anchor messages, stay the conflict text. V-1, V-2, V-3.
- R-2 | The audit row uses the `ReviewSourcePinEvent` columns in D-6, including `SourceName` `workflow-overlay`. V-4.
- R-3 | A second intake of the same key does not insert a row, call the agent, or apply again. V-4.
- R-4 | Below the 0.8 bar, or a proposal that is not an overlay, stays `Pending`. V-5.
- R-5 | A non-applying accept is 422 and leaves `Pending`. Reject does not activate. V-6.
- R-6 | A matching or missing `extends` hash does not open this gate. V-7.
- R-7 | The newest good description stays the run pin while the gate is open, including under a run overlay that skips `context-plan`. V-9.
- R-8 | Accept after the default hash moves is 409 `review_overlay_remerge_base_moved` and leaves the row. No open row is 409 `review_overlay_remerge_not_open`. V-6.
- R-9 | A validator error does not activate. V-8.
- R-10 | `Pending` publishes no `review.source.pin_moved`. One `Accepted` publishes one. V-10, V-15.
- R-11 | The two constructor parameters stay optional and trailing. V-12, V-14.
- R-12 | The not-built list no longer says the instance file has no re-merge gate. V-16.
- R-13 | A change to a gate node's kind, decisions, queue, or gateKind does not auto-approve, does not activate a clean mechanical merge, and is 422 on accept. V-17.
- R-14 | An instance `lockNodes` hit does not auto-approve, does not activate a clean mechanical merge, and is 422 on accept. V-18.
- R-15 | A gate only the applied graph has, a node whose baseline kind is not gate, or a changed edge with a gate endpoint does not auto-approve, does not activate a clean mechanical merge, and is 422 on accept. An edge that only joins non-gate nodes still merges. A description-only edit of a gate edge still merges. V-19.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1. A both-sides `override` is a conflict and yields no graph. | PC-1 |
| G-2 | D-1. A both-sides `set` is a conflict and yields no graph. | PC-2 |
| G-3 | D-3. Zero stored old bases do not activate. | PC-3 |
| G-4 | D-3. Two stored old bases do not activate. | PC-4 |
| G-5 | D-3. A prefix that is not 12 to 64 hex digits is not a stored base. | PC-5 |
| G-6 | D-1. A key the overlay does not name is not a conflict. | PC-6 |
| G-7 | D-1. `replace` is not a both-sides conflict. | PC-7 |
| G-8 | D-4. A clean rebase is mechanical: confidence 1, no `MergeAsync`. | PC-8 |
| G-9 | D-5. Confidence 0.5 does not auto-approve. | PC-9 |
| G-10 | D-5. Confidence 0.95 and a proposal that applies does auto-approve. | PC-10 |
| G-11 | D-5. A `pr-review.yaml` proposal is a conflict. | PC-11 |
| G-12 | D-7. The second intake reuses the row. | PC-12 |
| G-13 | D-7. A draft that does not apply is 422 and stays `Pending`. | PC-13 |
| G-14 | D-7. Reject does not activate and does not call the agent again. | PC-14 |
| G-15 | D-2. A non-rebased conflict writes no pin row. | PC-15 |
| G-16 | D-2. A matching `extends` writes no pin row and a repeat inserts no revision. | PC-16 |
| G-17 | D-4. A validator error does not activate. | PC-17 |
| G-18 | D-6. `SourceName` is `workflow-overlay`. | PC-18 |
| G-19 | D-8. `EnsureEffectiveRevisionAsync` keeps the last good graph while the gate is open. | PC-19 |
| G-20 | D-8. `SelectIntakeRevisionAsync` stacks on that graph, not on a second `ResolveEffective()`. | PC-20 |
| G-21 | D-7. Two in-flight intakes take one lock around the read and the insert. | PC-21 |
| G-22 | Architecture. The two new `ReviewService` parameters are optional and last. | PC-22 |
| G-23 | Files. The stale not-built sentences are replaced. | PC-23 |
| G-24 | D-5. A thrown merge or a null agent stays `Pending` and does not fail intake. | PC-24 |
| G-25 | D-7. A moved base is 409 and leaves the row. | PC-25 |
| G-26 | D-7. An edited draft sets `DraftOrigin` to `edited`. | PC-26 |
| G-27 | D-7. No open row is 409. | PC-27 |
| G-28 | D-6. A valid accept is `Accepted`, so the existing capture enqueues one outbox row. | PC-28 |
| G-29 | A change to a `kind: gate` node's kind, decisions, queue, or gateKind stays `Pending`, including a clean mechanical merge and a person accept. | PC-29 |
| G-30 | An instance `lockNodes` hit stays `Pending`, and accept of that draft is 422 `review_overlay_remerge_invalid`. | PC-30 |
| G-31 | A gate only the applied graph has, a node whose baseline kind is not gate, or a changed edge with a gate endpoint stays `Pending`, including a clean mechanical merge and a person accept. An edge that only joins non-gate nodes still merges. | PC-31 |

31 guards, 31 controls, none missing, no control mapped to two guards.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs every variant after land, method-scoped, one variant at a time, on the landed SHA. Filter `/*/*/Class/ExactMethod`. Each variant is baseline, compiling edit, red, restore, green. A fresh build for each phase. Local inherited execution only. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit before the next variant.

Baseline and restored: exit 0, executed 1, passed 1, failed 0, skipped 0. Mutant: exit 1, executed 1, passed 0, failed 1, skipped 0, and the failed assertion is the one named here.

| PC | Variant | Case | Compiling defect and reachability | Oracle |
|---|---|---|---|---|
| PC-1 | v1 | `C2164_Override_both_sides_is_a_conflict` | `Classify` ignores the old base and returns `Apply` on the new base. | The override `ShouldContain` fails. Later assertions are not reached. |
| PC-2 | v1 | same | `Classify` ignores `set`. The override arrangement still passes. | The `set:` `ShouldContain` fails. |
| PC-3 | v1 | same | A missing old base still activates `Apply`. | The "not stored" assertion fails. |
| PC-4 | v1 | same | Two matching rows pick the first and apply. The zero-row arrangement still passes. | The two-row "not stored" assertion fails. |
| PC-5 | v1 | same | A prefix shorter than 12 is treated as stored. | That arrangement's "not stored" assertion fails. |
| PC-5 | v2 | same | A non-hex prefix is treated as stored. The short-prefix arrangement still passes. | The non-hex "not stored" assertion fails. |
| PC-6 | v1 | same | Any upstream field change is a conflict. | The `publish.run` arrangement's empty-conflict assertion fails. |
| PC-7 | v1 | same | `replace` is classified as both-sides. | The replace assertion fails. |
| PC-8 | v1 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | The mechanical path calls `MergeAsync`. | The call count is not 0. |
| PC-9 | v1 | same | Confidence 0.5 auto-approves. | The row is `Accepted` instead of `Pending`. |
| PC-10 | v1 | same | Confidence 0.95 stays `Pending`. | The `Accepted` assertion fails. |
| PC-11 | v1 | same | A `pr-review.yaml` proposal is accepted. | The `Pending` assertion, or the "must be an overlay" assertion, fails. |
| PC-12 | v1 | same | The existing-row return is skipped. | The second call's pin count is not 1. |
| PC-13 | v1 | same | Accept stores a graph the draft did not apply cleanly. | No 422, or `Pending` was replaced. |
| PC-14 | v1 | same | Reject activates the proposal. | The graph-null assertion fails. |
| PC-15 | v1 | same | A non-rebased anchor conflict writes a pin row. | The zero-row assertion fails. |
| PC-16 | v1 | same | A matching `extends` takes the re-merge path. | The zero-pin assertion fails, or the second call inserts a revision. |
| PC-17 | v1 | same | Validator diagnostics are ignored and the graph activates. | The `NotARegisteredStep` arrangement activates. |
| PC-18 | v1 | same | `SourceName` is `workflow` instead of `workflow-overlay`. | The `SourceName` assertion fails. |
| PC-19 | v1 | `C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` | `EnsureEffectiveRevisionAsync` ignores `IntakeAsync` and stores the mechanical graph. | `publish.description` is `instance tune`. |
| PC-20 | v1 | same | `SelectIntakeRevisionAsync` stacks on `ResolveEffective()` again. The no-overlay run still shows `First overlay.` | The run that skips `context-plan` carries `instance tune`. |
| PC-21 | v1 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | `WaitAsync` is not called. The field can stay so the file compiles. | `Entries` is not 2. |
| PC-21 | v2 | same | The read and the insert run before `WaitAsync`. `Entries` is still 2. | `outsideReads` is not 0. |
| PC-22 | v1 | `C2164_ReviewService_trailing_parameters_and_getting_started_sentences` | Remove `= null` from `overlayMergeAgent`. | `HasDefaultValue` fails. The e2e resolve can stay green: `IReviewLayerMergeAgent` is registered. This reflection assertion is the red. |
| PC-23 | v1 | same | Leave the stale `only checks/ is read` bullet in place. | The replacement-sentence `ShouldContain` fails. |
| PC-24 | v1 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | A thrown `MergeAsync` escapes `IntakeAsync`. | `Should.NotThrow` fails, so the `Pending` row is not reached. |
| PC-24 | v2 | same | A null agent throws. The throw arrangement still passes. | The null-agent `Pending` assertion fails. |
| PC-25 | v1 | same | Accept after the default hash moves returns 200 and stores the graph. | The 409 assertion fails, or the row is no longer `Pending`. |
| PC-26 | v1 | same | An edited body is stored as `proposed`. | `DraftOrigin` is not `edited`. |
| PC-27 | v1 | same | Accept with no row returns 200. | The 409 `review_overlay_remerge_not_open` assertion fails. |
| PC-28 | v1 | same | A valid accept leaves `Action` as `Pending`. | The `Accepted` assertion fails. The e2e outbox count is the same defect's recipient check, not a second control. |
| PC-29 | v1 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | `Decide` treats a gate-node decisions change as approvable. | The 0.95 `human-approve.decisions` row is `Accepted`. |
| PC-29 | v2 | same | The mechanical branch skips the gate comparison. The 0.95 arrangement still passes. | The mechanical gate intake is `Accepted`. |
| PC-29 | v3 | same | `AcceptAsync` does not compare gate nodes. The intake arrangements still pass. | Accept of the gate draft does not throw 422, or the row is no longer `Pending`. |
| PC-30 | v1 | same | `Decide` calls `Apply` with a null lock callback. The gate comparison still keeps the row `Pending`. | The `lockNodes` note does not say the node is locked. |
| PC-30 | v2 | same | `AcceptAsync` calls `Apply` with a null lock callback. The lock note assertion still passes. | Accept of the locked `publish` draft does not throw 422. |
| PC-30 | v3 | same | The mechanical branch calls `Apply` with a null lock callback. The gate mechanical arrangement still passes. | The mechanical `publish` lock intake is `Accepted`. |
| PC-31 | v1 | `C2164_ReMerge_gate_records_method_confidence_and_approver` | `GateTouch` ignores a gate that exists only on the applied graph and ignores edges. Pending for Mutation. Do not run it in this Code round. | The 0.95 `side-gate` row is `Accepted`. |

38 variants. guards=31, mapped=31, missing=0, duplicate PC maps=0.

### Out of scope

The custom command node. `ReviewWorkflowOverlay.Apply`, `ApplyOverride`, `ApplySet`, and `ApplyStack`. `ReviewLayerReMerge.DraftAsync`, `ReviewSourceWatcher`, and `ReviewSourcePinService.DecideAsync`. `RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, and `SyncThreadsAsync` (CARD-2410's repair and CARD-2412; this Code is last and does not edit them). `ReviewEffectiveConfigService` and `ReviewLayerDrift`. A new table, column, migration, or unique index. A pull request, a write of the overlay file, and a live model call. A second server process: the admission lock is in-process because D-6 forbids a migration. Parking stays disabled (CARD-1083). No runner restart. `ReviewWorkflowOverlayTests` and the whole `ReviewEndToEndApiTests` class are not checkpoint rows.

### Existing tests affected

New class `ReviewWorkflowOverlayReMergeTests`. Edited partial `ReviewEndToEndApiTests` (method on `ReviewEndToEndApiTests.Overlay.cs`).

No migration, new public DTO, operation label, remote script, or statement budget. The three routes are new. `tests/impacted-classes.json` has no row for `ReviewRunEndpoints.cs`, `ReviewService.cs`, or `ReviewWorkflowOverlayReMerge`. CARD-1782 for this plan: none. The existing methods `An_overlay_written_against_an_older_default_is_reapplied_and_marked_rebased`, `An_overlay_reapplied_to_a_changed_default_keeps_the_upstream_change_and_its_own`, `A_run_pins_the_overlaid_workflow_and_a_conflicting_overlay_keeps_the_last_good_one`, and `A_conflicting_overlay_keeps_the_newest_of_two_good_overlay_graphs` stay green because they are not rebased. They are not extra rows.

### Cost

No measured p95 exists for these methods. The figures stay provisional until the first green checkpoint receipt (per-test duration, row wall, slot wait, SHA, lane). R5's 2× p95 is not available. The importer floor `max(15, 3 × EstimatedMinutes)` is not this budget. No `totalTimeoutMinutes`, no `totalTimeoutOverrideReason`, and no `--row-timeout`. CP-1 is 12 because it builds `tests/Antiphon.Tests`; that matches the build-dominated provisional used for a one-method row of the same project. CP-2 reuses the build, pays the class factory once (one cloned database, shared host), and does not poll or call a completion provider. 8 minutes is the provisional wall for that one method.

Ordinary Code floor is the table sum, 20 minutes. Derived total for both rows is `max(30, 2×20+10) = 50` minutes. A measured wall over 30 minutes on that invocation is a Debug timing task with the receipt, the SHA, the host, and the load.

R10 process starts. All three unit methods start zero child processes. Setup is in-memory graphs, an in-memory ledger, reflection, and one doc file read. The intake method starts zero git, dotnet, or shell processes. The factory's Postgres clone is the existing per-class template, once, not per assertion. No sleep and no poll. The overlap arrangement is `Task.WhenAll` on the recording semaphore. Pass and fail do not depend on host speed.

PC floor: 38 variants × 3 phases × 12 minutes = 1368 minutes. Twelve minutes is the same provisional build-dominated method run. The variants edit overlapping sites in one new type and in `ReviewService`, so they run one at a time. The saving against a class-wide or assembly phase is the unrun methods (the assembly is about 25.5 minutes of tests). The build remains. That saving is not zero.

Slot-queue time is unknown. It is not counted as zero. Build and slot wait stay off the test-body clock. Recording is the checkpoint TRX, the `CHECKPOINT` line, and the `BUILD SLOT` line.

Code floor 20 minutes. PC floor 1368. Total 1388 minutes before authoring and before slot queue time. All 38 variants run at Mutation. They stay pending for this Code round. PC-29, PC-30 and PC-31 stay pending.

Red witnesses are unlisted. A checkpoint `Expect` cannot record an expected failure. Reason: `CARD-2164 red witness before the production edit`. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`. Two leases each: one `scripts/antiphon build-slot` around `dotnet build -p:UseAppHost=false`, then one around `dotnet run --no-build -p:UseAppHost=false`. `TEMP=/tmp` and `ANTIPHON_LINUX_COMPILER_POLICY=0`. Exit 4 means that witness did not run. Do not retry it unleased or with `--no-slot`. Each witness is provisional 12 minutes, 24 together, outside the 20.

The classifier witness is committed with the one-line `Classify` forwarder and before the other two methods exist. Filter `/*/*/ReviewWorkflowOverlayReMergeTests/C2164_Override_both_sides_is_a_conflict`. Decisive failure: `result.Conflicts.ShouldContain("override: 'publish.description' changed on the default and in the overlay")`. The intake witness is the same red commit. Filter `/*/*/ReviewEndToEndApiTests/C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted`. Decisive failure: `publish.GetProperty("description").GetString().ShouldBe("First overlay.", "a both-sides re-merge keeps the newest good graph while the gate is open")`. The closed CP-1 row is the first run whose Min of 3 can pass, after the green commit adds the gate method and the signature method.

Lane: the Linux runner mirror. No `--runner` and no `--platform`. One fresh build directory `bin-c2164-s1/` (no `ref` substring). CP-2's `Build` is `CP-1` because both rows are `After` S1 and the same project; that is the schema's reuse form, and each row still has its own TRX. `Serial` true keeps the rows from overlapping. Direct builds, if any, use the worktree's native output and `scripts/antiphon build-slot`.

`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2164-workflow-overlay-remerge-plan.md --expected-source-sha <full HEAD> --rows CP-1,CP-2`

Head mode. The checkpoint tool takes its own slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2164-s1/` | overlay-remerge-unit | `/*/*/ReviewWorkflowOverlayReMergeTests/(C2164_Override_both_sides_is_a_conflict*)\|(C2164_ReMerge_gate_records_method_confidence_and_approver*)\|(C2164_ReviewService_trailing_parameters_and_getting_started_sentences*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-13, V-14, V-16, V-17, V-18, V-19, R-1, R-2, R-3, R-4, R-5, R-6, R-8, R-9, R-11, R-12, R-13, R-14, R-15 | all listed, 0 failed | 3 | 12 | true |
| CP-2 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2164-s1-rw-cp-2/` | overlay-remerge-intake | `/*/*/ReviewEndToEndApiTests/C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted` | V-9, V-10, V-11, V-12, V-13, V-15, R-7, R-10 | all listed, 0 failed | 1 | 8 | true |

## Mutation pack

The closed pack is `### Positive controls` above. SourceLanding runs each variant method-scoped with `--treenode-filter "/*/*/ClassName/ExactTestMethod"`. A zero-test result or a build error is not red. Restore every mutation before the next variant.

## Existing tests and CARD-1782

The closed class list is `### Existing tests affected`. No migration. No new public DTO (`ReviewSourceDecisionRequest` is reused). The three routes are new. `tests/impacted-classes.json` has no row for `ReviewRunEndpoints.cs`, `ReviewService.cs`, or `ReviewWorkflowOverlayReMerge`. CARD-1782 for this plan: none. Do not add the historical guard union, `ReviewWorkflowOverlayTests`, or `ReviewEndToEndApiTests` as a whole class to the checkpoint table. The existing overlay methods named above stay green and are not extra rows.

## Platform, restart, migration

Card platform is already Any. This plan does not pin a host and does not name a fleet machine. Checkpoint lane is the Linux runner mirror this task is assigned to.

No migration. No `Down`. No new setting. No runner restart. The routes and the intake branch are dormant until the server process that hosts review runs is replaced with a build that contains them. This plan does not restart that process. A master land is not activation.

This plan does not add or change a session that waits for input. The person gate is the HTTP accept/reject pair. Nothing here releases a session, and CARD-1083's disabled parking does not gain a deadline.

## Coverage names

The closed V and R list is `### Proves it works now` and `### Guards the regression`.
