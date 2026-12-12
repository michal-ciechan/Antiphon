# CARD-2338 Layered configuration bundles: acceptance against master

Investigate, 2026-12-12, task `39c43e8c`, branch `feat/card-task-39c43e8c`.

Read-only against fetched `origin/master` `ae271c40b1ff38a31756895a7302f6f826870da6` (2026-12-12 04:43:53 +0000, `test(review): C2109_S1 checks that validation adds no external calls, not that none were ever made`). The brief's pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` (2026-12-10) is an ancestor of that tip. No tests were run. GitHub issue #174 was read as a public page (still open, label `status:review`); the verdict is the code on this tip, not the label.

Card `a582cb3f-03dd-4ff0-8c0c-b33d45ddaf73`, board Antiphon, column InProgress, external #174. Acceptance points are the eight "Wanted (children)" plus the layer order and the bundle layout in the card body. The card text still says "only parts are built"; that sentence is the filing state (2026-12-06). The same day landed the commits below, and `docs/features/012-review-engine/design.md` section 10 ("As built") and `docs/features/012-review-engine/getting-started.md` (the bundle section, about line 2795) describe the code that is on this tip.

## Verdict

The layer stack, one bundle layout, anchored prompt patches, the workflow overlay stack, the effective-configuration view, guards on every kind, org/team agent re-merge, and layer-at-a-ref evals are on master. The card cannot close Done. Three remainders are still named "Not built yet" in the bundle guide and match the code: `models.yaml` has no tier definitions or reviewer counts; Antiphon does not write a repo-layer `sources.lock` (product repos are not watched); per-item lock hashes cover prompt anchors, workflow nodes and `checks.patch.yaml` fields only, not `models.yaml`, `policy.yaml` or whole `checks/` / `.tpl` copies. A fourth, smaller remainder: a re-merge pull request's running eval evidence lives in the watcher process and is dropped on restart.

## What landed (all ancestors of `ae271c40`)

| Commit | What the message claims |
|---|---|
| `f47f20f02a81f6bc2b68ab810c52fd0fc6e609a9` | #174 first cut of the stack |
| `62a314bf8fac6017c1a21ab7a1b3e1e1ceb9b090` | #175 team and facet selection per run |
| `303796865df75af34d4380f73a596967ef12b1e4` | #176 anchored prompt patches |
| `5971a483a621dcbcaf218efe42746c150aeb6a6a` | #177 per-item lock and drift |
| `e5792659ef94d7d5ecd922345bd772f8d4325b09` | #178 effective configuration view |
| `b2a7ec74446b0a84b5d3a0af670d12a1c89c8e31` | #179 guards |
| `dccdcc778da58dc290afa151a16700dfee378efb` | #68 drift-triggered re-merge, one PR per bundle |
| `714d5829f32b775410e6b517e7284ee23371ba2d` | #81 run-layer overlay, dotted `set`, skipped nodes |
| `0bd0a4fc7246491a84cd60215a09eb8fe28b3aec` | #160 org/team policy read from the bundle |
| `2e2ccd3304869a5fd46189238f7d335dcd6bccce` | #165 layer-at-a-ref eval on the golden set |
| `fcd20ef56640c368c54b8c80c92ceb394e56205a` | #177 follow-up: a floating `Ref` resolves to a commit at intake |

## Acceptance points

### 1. Layer sources and resolution — met

`ReviewLayerResolver` reads org, then team, then facets, then the repo bundle at the base SHA, then one path bundle, then run and eval candidates (`server/Application/Review/Layers/ReviewLayerResolver.cs:146-159`, repo read at `:279-315`). One layout is `ReviewBundleLayout` (`server/Application/Review/Layers/ReviewBundle.cs:36-55`): `layer.yaml`, `policy.yaml`, `workflow.yaml`, `models.yaml`, `checks/`, `checks.patch.yaml`, `prompts/`, `facets/<name>/`, `sources.lock`. Team choice is the run, else `Review:Layers:RepoTeams`, else the layer team (`ReviewLayerResolver.cs:153-158`, `ReviewLayerSelection.cs` / `ReviewLayerTeams`). Facet selection is `IReviewFacetSelector` from `layer.yaml` selectors (`ReviewBundle.cs:88-102`). The order in the guide matches the card: system, org/instance, team, facets, repo, path bundle, run/eval (`getting-started.md:2800-2805`). Tests: `tests/Antiphon.Tests/Review/ReviewLayerBundleTests.cs`, `ReviewLayerSelectionTests.cs`.

### 2. Prompt patches with named anchors — met

`ReviewPromptPatchFile` parses `@append`, `@prepend`, `@replace` and `@remove` against a named anchor, plus `extends:` (`server/Application/Review/Layers/ReviewPromptPatches.cs:232-247`, operations checked at `:318-327`). Conflicts and locked anchors are recorded on the run (`design.md:1592-1606`). Tests: `tests/Antiphon.Tests/Review/ReviewPromptPatchTests.cs`. Commit `303796865df75af34d4380f73a596967ef12b1e4`.

### 3. Workflow overlay stack per layer — met

Each bundle's `workflow.yaml` is stacked in layer order (`ReviewLayerResolver.cs:136-139`). Ops include `set`, `skip`, `replace` and sub-path `insert` (`server/Application/Review/Workflows/ReviewWorkflowOverlay.cs:86-107`, unknown-op check `:242`, `skip` `:333`, `replace` `:380`, dotted `set` `:400-408`, sub-path `insert` `:513-525`). The run layer is applied after the bundles (`ReviewService.cs:375-382`). Tests: `tests/Antiphon.Tests/Review/ReviewWorkflowOverlayTests.cs`. Commit `714d5829f32b775410e6b517e7284ee23371ba2d`.

### 4. Provenance lock and drift per item — open

What is built, for prompt patches, workflow overlays and `checks.patch.yaml`: `ReviewLayerLock` stores per-item parent hashes for anchors, nodes and patched check fields (`server/Application/Review/Layers/ReviewLayerLock.cs:11-47`, `:53-76`). Drift states are `current`, `drifted-clean`, `drifted-touched`, `conflict`, `unlocked` (`ReviewLayerDrift.cs:14-28`). Detection is hash comparison of those three kinds only (`ReviewLayerDrift.cs:87-90`). `GET /api/review-layers` reports org, team and facet bundles and can propose a lock (`ReviewRunEndpoints.cs:115-123`, `ReviewLayerReport.cs:62-96` and `:132-144`). A floating ref is stamped as its resolved commit (`fcd20ef56640c368c54b8c80c92ceb394e56205a`). Tests: `tests/Antiphon.Tests/Review/ReviewLayerDriftTests.cs`.

Still open, and named as such at `getting-started.md:3230-3233` and `design.md:1622`:

- A repo-layer lock is not written by Antiphon. The watcher registers only org bundles and team bundles that have their own `Teams` entry (`ReviewLayerReMerge.cs:13-18`, `ReviewLayerWatch.SourcesAsync` at `:36-41`). The layers report never includes a product repo (`ReviewLayerReport.cs:69-96`). Re-merge is requested only for org and team (`ReviewLayerReport.cs:123-129`).
- `models.yaml`, `policy.yaml` and whole `checks/` or non-patch `prompts/` copies are not `sources.lock` items. `ReviewLockItem.KindOf` maps only `workflow.yaml`, `checks.patch.yaml` and everything else to prompt (`ReviewLayerLock.cs:35-38`). At re-merge time those files are classed against the parent commit instead: a whole copy by file hash, a keyed file when a key the layer sets changed (`ReviewLayerMergeInputs.cs:11-17`, `:38-63`, `:81-85`).

### 5. Agent three-way re-merge — met for org and team bundles

`ReviewLayerReMerge` is base = parent at the locked commit, theirs = parent now, ours = the layer files (`ReviewLayerReMerge.cs:103-119`). Default chain is `completions-deep` (`ReviewLayerSettings.cs:23-24`, `:69-72`, `:230`). The gate approves without a person on `lock-refresh` or on no conflict plus confidence, diff limit and no guarded part (`ReviewLayerReMerge.cs:111-119`). `MergeMaxDiffLines` defaults to 0, which means no limit (`ReviewLayerSettings.cs:81-87`; guide `getting-started.md:2838-2841`). With `MergeDelivery: pull-request`, one labelled pull request is opened on the bundle repo (`ReviewSourceWatcher.cs:608-610`). Default delivery is `draft`, not a pull request (`ReviewLayerSettings.cs:99`, guide `:2841`). Tests: `tests/Antiphon.Tests/Review/ReviewLayerReMergeTests.cs`. Commit `dccdcc778da58dc290afa151a16700dfee378efb`.

A standalone facets source is listed by `GET /api/review-layers` (`ReviewLayerReport.cs:87-93`) but is not a watched parent (`ReviewLayerWatch.SourcesAsync` never adds `Facets`). Nested `facets/<name>/` inside an org or team bundle move with that bundle's re-merge. The guide's "not built yet" list does not call the facet watcher out; the code simply does not register it.

### 6. Effective configuration view — met

`GET /api/review-runs/{id}/config`, `POST /api/review-config/preview` and `POST /api/review-config/diff` (`server/Api/Endpoints/ReviewPolicyEndpoints.cs:44-65`). `ReviewEffectiveConfigService` composes checks, prompts, workflow, models and policy with the layer that set each value (`server/Application/Review/ReviewEffectiveConfigService.cs:21-22`, `:217-374`). Commit `e5792659ef94d7d5ecd922345bd772f8d4325b09`.

### 7. Guards for every kind and every layer — met

Kinds are checks, workflow, models, prompts and policy (`server/Application/Review/Layers/ReviewGuards.cs:11-19`). Rules are `lockChecks`, `requiresHumanRaiseOnly`, `lockNodes`, `minModelTier`, `lockAnchors` and `policy` (`:22-32`, example at `:85-92`). Any bundle `layer.yaml` `guards:` is parsed (`ReviewBundle.cs:109-132`). A pull request's own review config is audited, including the repo head (`ReviewGuardAudit.cs:42-66`). Policy from a bundle file is merged by key (`ReviewPolicyResolver.cs:153-156`, commit `0bd0a4fc7246491a84cd60215a09eb8fe28b3aec`). Tests: `tests/Antiphon.Tests/Review/ReviewGuardTests.cs`. Commit `b2a7ec74446b0a84b5d3a0af670d12a1c89c8e31`.

### 8. Evals of a layer change before merging — met, with two limits

`POST /api/review-evals/layer-candidates` starts the golden-set comparison of a layer at a ref against the current pin (`ReviewRunEndpoints.cs:181-189`, `server/Application/Review/Layers/ReviewLayerCandidateEvals.cs:10-16`). When `Review:Layers:MergeEvidence` is true and delivery is `pull-request`, opening the re-merge pull request starts that comparison and an approved merge waits for no must-find or must-not-post regression (`ReviewSourceWatcher.cs:627-636`, guide `getting-started.md:3197-3208`). Commit `2e2ccd3304869a5fd46189238f7d335dcd6bccce`. Tests: `tests/Antiphon.Tests/Review/ReviewLayerCandidateEvalTests.cs`.

Limits, both stated in the guide: `MergeEvidence` defaults to false, so a re-merge does not eval unless the setting is on (`getting-started.md:2846`, `:3207-3208`). Running evidence is held on the in-memory draft dictionary (`ReviewSourceWatcher.cs:192`, advanced at `:439-442`). A restart leaves the pull request to a person (`getting-started.md:3208-3209` and `:3232-3233`). That is fail-closed, and it is the piece the guide still calls not built.

### Layer order — met

Same order as the card, plus the path bundle CARD-2337 added after the repo root. See point 1.

### Bundle layout — open on `models.yaml`

Every named file is in `ReviewBundleLayout` (point 1). `models.yaml` accepts only `categories`, `paths` and `chainFallback` (`server/Application/Review/Layers/ReviewBundleModels.cs:8-15`, unknown keys rejected at `:31-33`). The card's layout line asks for tiers and reviewer counts. The guide narrowed the line to the three keys that parse (`getting-started.md:2814`) and then lists tiers and reviewer counts as not built (`:3230-3231`). Tier definitions and reviewer counts stay `Review:Agents`.

`sources.lock` "written by Antiphon, never by hand" holds for org and team re-merge proposals (`ReviewLayerLock.Write` at `ReviewLayerLock.cs:162-165`). It does not hold for the repo layer (point 4).

## In-flight overlap

The open remainder is `server/Application/Review/Layers/` (`ReviewBundleModels.cs`, `ReviewLayerLock.cs`, `ReviewLayerDrift.cs`, `ReviewLayerMergeInputs.cs`, `ReviewLayerReMerge.cs`, `ReviewLayerReport.cs`) and the in-memory drafts in `server/Application/Review/ReviewSourceWatcher.cs`. It does not touch `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. Re-merge already calls the existing pull-request and merge methods on the code host.

## Stale guide text (not a functional gap)

`getting-started.md` section 1 (about line 44) and section 12 (line 4834) still say a repo `policy.yaml`, prompts and workflow are not read. The bundle section and `ReviewPolicyResolver.cs:153-156` contradict that. Section 12 was not updated when #174 landed. Do not treat section 12 as the remainder of this card.

## Recommended slice

One plan, then one code slice, covering only the four lines at `getting-started.md:3230-3233`. Size is a single plan: the behaviour is already named, and the open design choice is how a product repo gets a `sources.lock` without putting every enrolled repo on the source watcher. The `models.yaml` keys for tiers and reviewer counts are not specified beyond those two words. Facet-source watching is a yes/no beside that, not a fifth feature.

Not done, noted: propose a repo `sources.lock` from the run's stamped bundles the same way `GET /api/review-layers` proposes one for an org or team bundle, instead of watching every product repo.

## Uncertainties

- Tests named above were not executed.
- GitHub #174's `status:review` label was not changed; this pass is read-only.
- Whether a standalone `Review:Layers:Facets` source should be watched is an inference from `ReviewLayerWatch.SourcesAsync` omitting it. The guide does not list that omission under "Not built yet".
