# CARD-2337 remaining slice: one glob-selected repo path bundle

## Problem and evidence

CARD-2337 (Antiphon board, GitHub #175, card `213763f8-431b-4469-a677-b55de8306804`) is InProgress. The public issue is still open, labelled `enhancement` and `status:review`. Its body matches the board card. This plan does not comment, label, or close it.

The four Acceptance bullets are met on master `db4359f27188e80b3668339b8745a36f2934110c`. Do not redo them. The investigation `d76dfb2f6bafbcfca58927940842edf1fdee63f1:docs/investigations/2026-12-10-card-2337-team-facet-bundles.md` records the witnesses. This plan re-read the same lines on this branch, which is that master tip.

Wanted item 3 is the remaining clause: resolution order is system, org, team, facets, then the repo at the base SHA, then path layers by glob, then run overrides. Master reads one repo folder, `.antiphon/review`, at the base SHA. Nothing selects a further repo bundle by glob or stamps one after that root.

Complexity is **small**. One slice. No migration, no route, no new settings key. TestDesign is the next stage. This plan's `### Checkpoints` table is the closed row list TestDesign wraps. Do not add a second `### Checkpoints` heading.

This is not a new architectural seam. `ReviewLayerResolver` already owns the layer stack. Path selection stays there. The instructions loader gains one optional list applied after the repo file. Callers that would absorb that list if it were removed are the two instruction composers named in S1. No project boundary moves.

Source base: `db4359f27188e80b3668339b8745a36f2934110c`. Code rebases onto current `origin/master` before editing and does not merge `origin/master` into the branch. This plan branch is fast-forward-only from that tip and is not rebased here.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`.

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| The repo slot is one folder at the base SHA. | `ReviewLayerResolver.ResolveAsync` reads `.antiphon/review` only when layers are configured and `BaseSha` is set (`ReviewLayerResolver.cs` 277–297). `ReviewBundleReader.ReadRepoAsync` (`ReviewBundle.cs` 407–435) reads the named layer files plus `prompts/**/*.patch.md` and deck prompt files. | Open. The path bundle is a second read at the same SHA. |
| Layer kinds are org, team, facet, repo. | `ReviewLayerKinds` (`ReviewBundle.cs` 15–22). `All` is that order. `Overridable` is org, team, facet. | Open. Add `path` after `repo`. A second entry of kind `repo` is the wrong shape: `LoadAsync` (461–468) re-reads every `repo` entry through `ReadRepoAsync`, which always lists `.antiphon/review`, and `ReviewBundle.Label` (278) plus `ReviewConfigBundleStamp.Label` (589–590) collapse every repo entry to `repo@<sha12>`. |
| Later steps re-read the repo at the iteration base. | `LoadAsync` (447–477) uses the passed `baseSha` for kind `repo` and `entry.Sha` for every other kind. | Open for the path bundle. It is repo content, so it re-reads at the iteration `baseSha`. |
| List-order merge already applies a later bundle over an earlier one. | Workflow overlays walk `Bundles` in order (`ReviewLayerResolver.cs` 136–138). `models.yaml` does too (`ReviewBundleModels.Over`, `ReviewBundleModels.cs` 76). Anchored prompt patches do too (`ReviewPromptPatchSet.From`, `ReviewPromptPatches.cs` 514). Guard index is list order; the first `repo` index stays the root (`ReviewGuards.cs` 308), so the root's guards bind a later path bundle. | Keep. A path bundle placed after the root in the list is enough for these three. |
| Checks, reviewer instructions, templates, and the effective-config definer list special-case "everything except repo, then the first repo". | `ReviewCheckCatalogue.BundleLayers` skips only `repo` (186) and `Layer` applies the first repo patch last (307–320). Instructions pass `Kind != repo` and then the repo file (`ReviewSelectionSteps.cs` 445–452, `ReviewEffectiveConfigService.cs` 401–408, `ReviewReviewerInstructions.LoadAsync` 84–102). Templates do the same (`ReviewStateTemplate.cs` 68–93, `ReviewEffectiveConfigService.TemplatesAsync` 426–461). Definers use the same split (`ReviewEffectiveConfigService.cs` 270–281). | Open. A kind `path` left in the "not repo" bucket applies before the repo root. |
| Policy merge does not read a second repo-slot bundle. | `ReviewPolicyResolver` adds org, team, and facet bundles, then the repo file and its `policyPaths` (69–90), then the first repo bundle's policy guards (96–99). | Open. The path bundle's `policy.yaml` is a repo-scoped layer after that file and before the risk-tier index. |
| Globs are not a `Review:Layers` setting. | `ReviewLayerSettings` (6–13, 227) configures org, teams, facets, and `RepoBundle`. `IsConfigured` is those. `Problems()` checks `RepoTeams` path globs (266–282) and does not know a path bundle. | Keep. The manifest is the reviewed repo's own `layer.yaml`, read at the base SHA. `ReviewLayerSettings.cs` changes only the order comment. |
| The four Acceptance bullets. | Team map, facet decisions, team `checks.patch.yaml`, pinned SHA and floating ref. Witnesses are on master, cited by the investigation. | Met. This slice does not edit those tests' assertions. |

## Decisions

- D-1. One shape. The manifest is the reviewed repo's `.antiphon/review/layer.yaml`, which `ReadRepoAsync` already reads, under a `paths:` list. Each entry is a mapping `name` plus `match` (a list of repo-relative globs). The bundle folder is `.antiphon/review/paths/<name>/` and uses the ordinary bundle layout (`ReviewBundleLayout.InLayout`). Constant: `ReviewBundleLayout.PathsFolder = "paths/"`. The full folder is `RepoRoot + "/" + PathsFolder + name`. Rejected: a `Review:Layers` settings key. Path globs differ per repo, and the card's settings example has no such key. Rejected: a new `paths.yaml`. `layer.yaml` is already the bundle's selector file. Rejected: listing every `paths/<name>/` and reading each folder's own `selectors`, the way facets work. The manifest names the one folder to read.
- D-2. At most one path bundle per run. Normalize each changed path (`\` to `/`, strip a leading `/`), the same way `ReviewLayerTeams.Mapped` does (`ReviewLayerSelection.cs` 123). A path belongs to the longest matching glob. The entry that owns the most changed paths wins. A tie takes the earlier manifest entry. Count every changed path, the same population as `RepoTeams.Paths`, not the facet production-file population. No owned path: no path bundle and no problem. A `paths:` key that is not a sequence is one problem and no entries. An entry whose `name` fails `ReviewLayerSettings.IsFacetName`, or whose `match` glob is blank, contains `\`, or starts with `/`, is a problem and is skipped. The matcher is `Microsoft.Extensions.FileSystemGlobbing.Matcher` with `StringComparison.Ordinal` and `AddInclude`, the construction `ReviewLayerTeams.GlobMatcher` already uses (145–149). Keep it private on the resolver. Rejected: extracting a shared glob helper. Two call sites already construct the same matcher. Rejected: applying every matching entry, which is what `policyPaths` does. The clause this slice closes is one bundle.
- D-3. Kind is `path`. `ReviewLayerKinds.Path = "path"`, appended to `All` after `Repo`. It is not added to `Overridable`. `ReviewLayerKinds.AboveRepo(kind)` is true for org, team, and facet. Label stays the non-repo formula, `path <name>@<sha12>`. The stamp entry sits immediately after the repo-root entry. `Host` and `Repo` are the reviewed repo. `Path` is `.antiphon/review/paths/<name>`. `Sha` is the base SHA, `Pinned` is true, `Ref` is null. `Selected` is `path <name> (owns N of M changed files (<glob>))`, where `<glob>` is the winning entry's glob that matched the most of its files (tie: the longer glob, then ordinal). `Explain()` appends that `Selected` text, and only when a path bundle was stamped, so existing exact `Explain()` strings stay as they are. Rejected: a second kind `repo`. `LoadAsync` and `Label` cannot tell the two entries apart.
- D-4. Read after the repo-root block (277–297), inside the same `CanReadFiles` success path, from the root bundle's `layer.yaml` text. `ReviewBundleLayerFile` gains `Paths` (default empty). `Parse` (102–118) reads `paths` as a sequence of mappings; `match` uses `ReviewBundleYaml.List`. Then `ReviewBundleReader.ReadAsync` of that one folder at the same base SHA. A host failure adds one problem and stamps no path bundle, the same shape as the repo-root catch (293–296). An empty folder still stamps the entry (the selection happened; the folder held no layout files). Do not list sibling path folders. Do not read a losing entry's folder. A repo root that was not read (layers not configured, empty base, or the host cannot read files) selects nothing. `RepoBundle: true` is enough to configure layers. No new property and no `Problems()` change.
- D-5. `LoadAsync` treats kind `path` beside the `repo` branch, not in the generic `entry.Sha` branch. Read `entry.Path` at the iteration `baseSha`. Report a hash mismatch the way the generic branch does (476–477). An empty `baseSha` leaves the entry out. Candidate file overrides stay org, team, and repo (`ReviewLayerFileOverride.Problem`, 88). A path bundle is not a learn or prompt-change write target.
- D-6. Apply the path bundle after the repo root, before run overrides. List-order consumers in the ground-truth table need no edit once the bundle is last. The special-case sites must move kind `path` out of the before-repo bucket and apply it after the repo root:
  - Checks. `BundleLayers` also skips `path`. After the repo patch (`ReviewCheckCatalogue.cs` 307–320), apply each path bundle's checks, then its `checks.patch.yaml`, then its check prompt patches, at that bundle's list index so the root's guards bind it. Then `ApplyRemaining`.
  - Policy. After the repo file's `policyPaths` loop (`ReviewPolicyResolver.cs` 80–86) and before `tierIndex` (92), `AddBundles(ReviewLayerKinds.Path, ReviewPolicyLayering.RepoLayer)`. The risk tier stays after the whole repo slot.
  - Reviewer instructions. `ReviewReviewerInstructions.LoadAsync` gains an optional `afterRepo` list, inserted after the repo file (89–100) and before `Compose`. `ReviewSelectionSteps.cs` 445–452 and `ReviewEffectiveConfigService.InstructionsAsync` 401–408 pass `AboveRepo` bundles as today's `bundleLayers`, and path bundles as `afterRepo`, named with `BundlePrefix` plus the bundle label.
  - Templates. `ReviewStateTemplate.cs` 76–93 and `ReviewEffectiveConfigService.TemplatesAsync` 448–461 apply `AboveRepo` bundles, then the repo copy, then path bundles. The emptiness check that already treats `Kind != repo` as "someone has a template" stays, so a path-only template is not dropped.
  - Definers. `ReviewEffectiveConfigService.cs` 270–281 builds the order as above-repo bundles, then the repo patch, then path bundles.
- D-7. Docs. `docs/features/012-review-engine/getting-started.md` 2675–2679 gains the path clause in the order sentence, plus a short subsection after the facet section: the `paths:` example, the one-winner rule, and the folder. `docs/features/012-review-engine/design.md` 1519–1522 gains one sentence in the as-built order: after the repo root, one path bundle selected from that manifest. `ReviewLayerSettings` 9–13 states the same order.
- D-8. Out of this slice. The four Acceptance bullets. Learn proposals and prompt-change writes (`ReviewLearnService`, `ReviewPromptChangeService`) stay on the repo root. Re-merge does not watch path bundles. Categorise questions stay on the first repo bundle (`ReviewFinalPrompts.cs` 633 and 668). No session that waits for input. Parking stays disabled (CARD-1083). This slice adds no release deadline.
- D-9. No migration. The stamp is the existing `ConfigBundles` JSON with a new kind string. Old stamps still read. Activation is a server restart. No runner deploy, no client bundle, no settings change.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-9.

## Slices

### S1-red. The witness, committed before the production edit

File: `tests/Antiphon.Tests/Review/ReviewLayerSelectionTests.cs`. One new method. The class is already `[Category("Unit")]` and has four `[Test]` methods. No `[Arguments]`. The new name is not a prefix of those four, and none of them is a prefix of it.

`A_changed_path_reads_one_repo_path_bundle_after_the_repo_root`:

- `ScriptedCodeHost` with `CanReadFiles` true. The same host is the catalogue binding. Do not construct a second host.
- `ReviewLayerSettings.RepoBundle = true` and nothing else. `Problems()` is empty.
- At `BaseSha` (`d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3`, already in the class):
  - `.antiphon/review/layer.yaml` with two entries, `services` matching `services/**`, then `payments` matching `services/payments/**`.
  - `.antiphon/review/checks/pay/PAY-0001.md` whose title is `Root amounts`.
  - `.antiphon/review/paths/payments/checks/pay/PAY-0001.md` whose title is `Path amounts`.
  - `.antiphon/review/paths/payments/prompts/reviewer.md` = `Payments path rule.`
  - `.antiphon/review/paths/services/prompts/reviewer.md` = `Services path rule.`
- Resolve `acme/widgets` at `BaseSha` with changed paths `services/payments/Pay.cs` only.

The first failing assertion on this base, and the first assertion in the method, is:

```csharp
layers.Stamp!.Bundles.Select(b => (b.Kind, b.Path)).ShouldBe([
    (ReviewLayerKinds.Repo, ReviewBundleLayout.RepoRoot),
    ("path", ".antiphon/review/paths/payments"),
]);
```

Today the stamp has only the repo tuple, because `layer.yaml` is a repo-only file and `RepoBundle` makes the root bundle load. A red run whose first failure is an arrange exception, the catalogue title, or zero tests is a stub.

Later assertions in the same method, reached only after that stamp matches:

- The path entry's `Sha` is `BaseSha`, `Pinned` is true, `Ref` is null, and `Selected` is `path payments (owns 1 of 1 changed files (services/payments/**))`.
- The path bundle's `prompts/reviewer.md` is `Payments path rule.`
- `LoadAsync` of that stamp at the same base returns that same prompt.
- `ReviewCheckCatalogue.LoadAsync` on the same host, with the resolved bundles, returns `PAY-0001` titled `Path amounts`. Today the root check wins because no path bundle is applied after it. A fix that stamps the bundle and still applies its check before the repo check leaves the title `Root amounts` and fails here.
- Changed paths `services/payments/Pay.cs` and `services/search/Find.cs` stamp `.antiphon/review/paths/services` (one file each; the earlier entry wins) and that bundle's prompt is `Services path rule.`
- Changed path `README.md` stamps the repo root and no path bundle.

The four existing methods stay green on both commits.

### S1. Read, stamp, and apply the one path bundle

Production and docs, committed after S1-red is red. Files and the edits are D-1 through D-7. Do not edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, or `HostStats*`.

Green: the new method passes, including the title `Path amounts` and the services tie. The four existing methods still pass.

## Existing tests affected

No migration, public DTO field, route, operation label, remote script, or statement budget. The stamp JSON gains a kind string `path` on runs that select a path bundle. Old stamps still read.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782). None of the files in S1 match a row. No class is owed at Final from that table.

## Performance budget

No test was executed for this plan. The reading is source base `db4359f27188e80b3668339b8745a36f2934110c` on this Linux worktree. There is no measured p95 for the new method. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of this method. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's startup. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`. The table does not set `totalTimeoutMinutes`. The default `max(30, 2*sum+10)` is 66 minutes for the two rows together, and each Code invocation runs one `--after`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Fourteen minutes is under that line, so no Debug task is owed on the estimate. The investigation's 10–20 minute floor is the red witness plus the narrow green run once the project is built. The row estimate includes the build. Authoring is 50 minutes, inside the investigation's 40–70. The ordinary Code floor is the table sum, 28 minutes. `--expect-about` for Code is 78 minutes (28 + 50).

Selection: `ReviewLayerSelectionTests`, five methods after S1-red. Project: `tests/Antiphon.Tests`. Category: Unit. The assembly hook still starts `TestDbFixture` once per checkpoint run (`TestDbFixtureAssemblyHook.InitializeAsync`) even though this class never asks for a schema. That startup is once per row, not per test.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per checkpoint run, via the assembly hook. This class does not open a schema |
| Schema, seed, migrations | None for this class |
| Body | In-process resolver and catalogue over `ScriptedCodeHost`. No GitHub, no model call |
| Teardown | Assembly hook disposes the shared fixture |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately (CARD-1531). Output paths are `bin-c2337-red/` and `bin-c2337/` |

Recording: each row's `report.json` and TRX under its results root (gitignored). Membership is the five methods. External calls are the shared Postgres fixture's startup, not the test body. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

R10. The new method starts zero git, dotnet, shell, or phone-home processes. Assert stamp tuples, `Selected`, the prompt text, and the check title. Do not assert command text.

### Cost

Ordinary Code floor: 28 minutes, the sum of `EstimatedMinutes`. Authoring: 50 minutes. Code `--expect-about`: 78 minutes.

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows. The new method name was checked against the four existing methods in `ReviewLayerSelectionTests`: no suffix collision.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2337-red/` | path-red | `/*/*/ReviewLayerSelectionTests/*` | path bundle absent on the base; four acceptance methods stay green | 5 executed, 4 passed, 1 failed, 0 skipped, exit 1 | 5 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2337/` | path-green | `/*/*/ReviewLayerSelectionTests/*` | one path bundle after the repo root, and the path check wins; four acceptance methods stay green | 5 executed, 5 passed, 0 failed, 0 skipped, exit 0 | 5 | 14 |

A green CP-1 is a stub and does not count. CP-1's failed test is `A_changed_path_reads_one_repo_path_bundle_after_the_repo_root`. Its first failing assertion is the stamp `ShouldBe` of `(repo, .antiphon/review)` then `(path, .antiphon/review/paths/payments)`. A zero-test TRX is not a red witness.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2337-repo-path-bundle-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash. Neither output path contains the substring `ref`.

Lane is the default portable Linux-capable placement. The card's platform is Any.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. The two controls touch different files and the same test method, so they run one at a time, restored between them. Each red and each green is method-scoped:

`scripts/antiphon build-slot --label pc -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter "/*/*/ReviewLayerSelectionTests/A_changed_path_reads_one_repo_path_bundle_after_the_repo_root*"`

A build failure or zero tests is not a positive-control red. The red is exit 1 on that one method. Restore the source before the green run. Do not batch them. Do not use the other four methods as the red witness: they do not arrange a `paths:` manifest.

- **PC-1, selection.** In `ReviewLayerResolver.ResolveAsync`, do not add the path bundle after the repo root. Red: the stamp `ShouldBe` receives only `(repo, .antiphon/review)`. Restore. Green: both tuples, exit 0.
- **PC-2, order.** In `ReviewCheckCatalogue.Layer`, skip the after-repo path-bundle apply and leave the path bundle's checks in the before-repo bucket (or drop the after-repo loop). Red: `PAY-0001` title is `Root amounts`. Restore. Green: title is `Path amounts`, exit 0.

## Restart and deploy

Server restart to activate. No migration. No runner deploy. No client bundle. No settings key. A master land does not restart a host by itself. Verify the running server separately after activation.

## Separately scoped, no slices

The four Acceptance bullets stay as they are on master. Per-path team selection (`RepoTeams.Paths`) stays the team map. It does not become this path bundle. `policyPaths` stays a policy-only overlay of the repo file. It does not become this path bundle.
