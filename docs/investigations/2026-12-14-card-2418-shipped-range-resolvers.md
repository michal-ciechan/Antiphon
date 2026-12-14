# CARD-2418 shipped-range resolvers — investigation

Date: 2026-12-14. Read-only against product code. The files below were read at `72e8c1a044f353f297c3390516a0cf0d9f23bfa1`. Before push, origin/master moved to `35694ed4bf` (CARD-2436 forced runner reset, eight commits). `git diff --stat 72e8c1a044..35694ed4bf` on every file cited here is empty, so the line numbers still match that tip. `git merge-tree --write-tree origin/master HEAD` is clean. No review run was executed. "Present" and "absent" are the source at `72e8c1a044`, unchanged on the moved tip.

`scripts/antiphon card search 'shipped range' --board Antiphon --all` returned one card: CARD-2418 (Backlog). `scripts/antiphon card search 'resolver' --board Antiphon --all` returned 88 cards because the word matches "resolve". The titles that touch this work are CARD-2418 and CARD-2185 (Review, external `#95`). The other titles in that preview are identity login, extension methods, land conflict resolution, policy, and unrelated "resolve" wording. Follow-up searches: `image.revision` returned CARD-2185, CARD-2418, and CARD-0910 (Backlog: `verify-card0660-codex-image.ps1 -SkipBuild` trusts the image revision label for provenance). `Chart.yaml` returned only CARD-2185 and CARD-2418. `kustomize` returned those two plus CARD-2338 (Done, layered configuration bundles) and CARD-2174 (Done, ConfigMap `..data` check duplication). Those two Done bodies were not re-read; the titles are not bump detectors.

## Verdict

**Do not close CARD-2418. Split it. Do not close CARD-2185.** This is not the CARD-2310 / CARD-2283 case. Those cards asked for something already on master. CARD-2418's six wanted items are still absent, and `docs/features/012-review-engine/getting-started.md:2606-2608` still says so: "Not built yet: resolvers from OCI image labels or a CI build lookup, a release-notes link, non-YAML bump detection, the commit list in the pack, and deployment-specific checks." The code matches that sentence.

CARD-2185 stays the card linked to GitHub `#95` (`external #95`, column Review, 12 revisions). CARD-2418 says closing it would push that issue closed. Its body is a stale work list. The "Today" section still says intake and packs see only the pull-request diff and that there is no notion of a version reference. That was true before `057b95b8a1` (`feat(review): review an image or version bump as the source range it ships`) and it is false after the selection land `0a4065c34e` (`feat(CARD-2185): select checks from a resolved shipped range`), both ancestors of this master tip. Use CARD-2418, not CARD-2185's "Today", as the remaining work.

I ran no tests. The landed behaviour is the code and the tests named below, not a run I executed.

## What already exists (do not rebuild)

One resolver exists: configured YAML keys, then `RefTemplate`.

| Piece | Where | What it does |
|---|---|---|
| Config | `ReviewShippedSource` (`server/Application/Settings/ReviewPolicySettings.cs:1033-1045`) | `Files`, `Keys`, `SourceRepo`, `RefTemplate` (default `{version}`). No OCI, CI, or release-notes field. |
| Detect | `ReviewShippedChanges.DetectAsync` (`server/Application/Review/ReviewShippedChanges.cs:32-70`) | Modified files whose path matches `Files`. Both sides are read and flattened as YAML by `ReviewSimpleChange.ChangedValues` (`ReviewSimpleChange.cs:277-288`). A `YamlException` or `CodeHostException` skips the file (`ReviewShippedChanges.cs:51-53`). A changed leaf whose dotted path matches `Keys` becomes a `ShippedBump`. `RefTemplate` replaces `{version}` (`:63-65`). Same-text quoting changes are not bumps (`:59`). |
| Resolve | `ResolveAsync` (`ReviewShippedChanges.cs:86-121`) | `CodeHostRouter.Resolve` to `SourceRepo`, then `CompareAsync` and `GetDiffAsync` on `FromRef`..`ToRef`. Cap 5 (`MaxResolvedBumps`, `:77`). Past the cap: `OverCap`, no host read. A failed compare stores `Failure` and a null comparison. |
| Pack section | `Section` (`:123-176`) | Heading, range, `AheadBy` and file count (`:145-146`), migration and schema paths first (`:147-150`), at most 100 file lines, diff inside the budget. No commit subjects. |
| Summary | `Notes` (`:179-184`) and `ShippedRange.Note` (`:19-21`) | `reviewed bump X -> Y = repo a..b (N commits, M files)` or `source range not resolved`. |
| Simple gate | `ReviewIntakeSteps.cs:243-246` | After the rule verdict is already simple, `NormalReason` (`ReviewShippedChanges.cs:190-204`) refuses simple for the first `/migrations/` segment, `.sql`, `.proto`, or path containing `schema` (`IsSchemaOrMigration`, `:206-209`). Unresolved, missing, and over-cap ranges add nothing and leave simple in place. |
| Selection | `FilesForSelection` (`ReviewSelectionSteps.cs:784-811`), called at `:129` | Pull-request files, then files from a resolved comparison. A repeated path keeps the pull-request object. Failed, missing, and over-cap ranges add no paths. |
| When it runs | Not in `DeltaAsync` (`ReviewIntakeSteps.cs:48-116`) | First caller resolves. `TemplateBumpsAsync` (`ReviewWalk.cs:641-649`) detects from `ListChangedFilesAsync` of `WholeRange` (`:822`, base and head, no `SinceSha`). `TemplateBumpRangesAsync` (`:652-659`) caches the resolve. Callers: simple-change (`ReviewIntakeSteps.cs:244`), select (`ReviewSelectionSteps.cs:129`), packs (`:431-434` via `ShippedRangesAsync` at `:765-767`), and the template slots `bump.detected()` / `bump.source_range()` (`ReviewStateTemplate.cs:198-201`). |
| Tests | `tests/Antiphon.Tests/Review/ReviewShippedChangesTests.cs`, `ReviewShippedRangeSelectionTests.cs`, `ReviewEndToEndApiTests.ShippedChanges.cs` | The section test pins `12 commits, 2 files` and does not require a commit subject (`ReviewShippedChangesTests.cs:44-66`). |

`GitHubCodeHost.CompareAsync` (`server/Infrastructure/Review/GitHubCodeHost.cs:377-396`) reads the compare payload's `commits` array only to take the last commit's SHA as `ToSha`. Messages are discarded. `CodeHostComparison` (`ICodeHost.cs:428-435`) is from SHA, to SHA, merge base, ahead, behind, and files.

The commit-list host call already exists and is not wired to this section. `ListCommitsAsync` (`ICodeHost.cs:99-105`) returns `CodeHostCommit` (SHA, parents, message, `Subject`, `IsMerge`) at `ICodeHost.cs:519-524`. GitHub's implementation is a compare read that keeps messages, capped by the host at 250 (`GitHubCodeHost.cs:297-315`). `LocalGitCodeHost.ListCommitsAsync` is at `server/Infrastructure/Git/LocalGitCodeHost.cs:71`. `ReviewWalk.TemplateCommitsAsync` (`ReviewWalk.cs:606-614`) lists commits of the reviewed repository's own base..head. That is the deployment pull request, not `SourceRepo` `FromRef`..`ToRef`.

## Adjacent work that is not this card

These look similar and do not produce a `ShippedBump` or a `ShippedRange`. They do not feed `FilesForSelection` or `NormalReason`.

- **Dependency graph (GitHub #222).** `ReviewDependencyGraph` parses `packages.lock.json`, `package-lock.json`, `poetry.lock`, `go.mod`, and project files for the "Dependency graph" pack (`ReviewDependencyGraph.cs` around the parsers at `:328`, `:423`, `:505`, `:590`). Getting-started documents that pack at `getting-started.md:2610-2646`. A package bump stays in the reviewed repository. It is not a source-repo compare.
- **First-party package sources (GitHub #232).** `ReviewPackageSources` maps a package id prefix to another repo's tag (`ReviewPolicySettings.cs:1047-1063`). It lists that repo's release notes and commit subjects (`ReviewPackageSources.cs:161-180`, rendered at `:252-264`) via `ListReleasesAsync` (`ICodeHost.cs:114-119`) and `ListCommitsAsync`. The section is "First-party package sources", not "Shipped changes". Getting-started: `getting-started.md:2648-2714`.
- **Promotion soak and rollback (GitHub #239).** `Promotion.SoakUntil` (`server/Domain/Entities/AfterMerge.cs:127-156`) is the gate before a release enters an environment. `Deployment.IsRollback` is `:115` on the deployment row above that class. Neither is a review check over a shipped diff.
- **SEED-0003.** `server/Application/Review/Checks/Seed/data/SEED-0003.md` is the data-loss seed. Triggers are migration and SQL globs. The prompt tells the model to look for a Down step that drops data. It is not a deterministic deployment check, and the landed decision is that `IsSchemaOrMigration` stays a predicate.
- **OCI label outside review.** `org.opencontainers.image.revision` is read by `scripts/lib/Antiphon.Nightly/CodexImageQualification.cs:109` (`RevisionFormat`) for Codex image qualification. No type under `server/Application/Review` reads that label. CARD-0910 is that script's provenance trust, not a review resolver.
- **Deck check counts.** `ReviewDeckBuilder.cs:825-829` counts check-run conclusions for an explainer deck. It does not map an image tag to a build.

## What CARD-2418 still lacks

The wanted list is the card body, checked against the files above. CARD-2185's plan names the same list as out of scope and undesigned (`docs/superpowers/plans/2026-12-10-card-2185-shipped-range-selection-plan.md:117-126`).

| # | Wanted | State on `72e8c1a044` |
|---|---|---|
| 1 | OCI label resolver (`org.opencontainers.image.revision`) | **Absent.** `ResolveAsync` only compares the `RefTemplate` refs. No registry client in the review assembly. |
| 2 | CI build lookup resolver | **Absent.** No review method maps a version to a workflow run, artifact, or check and then to a commit. |
| 3 | Release-notes link in the pull-request body | **Absent.** Nothing scans the deployment pull-request body for a link and uses it as the range. `ListReleasesAsync` serves #232 package versions, not this. |
| 4 | Non-YAML detection, and detection inside `DeltaAsync` | **Absent as detectors. YAML-shaped files are a narrower gap.** `DetectAsync` has no branch for `*.csproj`, lock files, or gitlinks. `CodeHostChangedFile` (`ICodeHost.cs:356-361`) is path, status, additions, deletions, and previous path: no old or new blob SHA, so a submodule gitlink's two SHAs are not on the file record. `Chart.yaml` dependencies and kustomize `images:` are YAML. `ChangedValues` would see a dotted path such as a sequence index (`ReviewSimpleChange.Join`, `:578`) if an operator set `Files` and `Keys` for that file. There is still one `SourceRepo` per `ReviewShippedSource`, so a chart with several dependencies, or a kustomize `newName` paired with `newTag`, has no built-in mapping. I did not execute `DetectAsync` on a Chart.yaml or a csproj fixture. `DeltaAsync` does not call `TemplateBumpsAsync` or `DetectAsync`. |
| 5 | Commit list in the pack section | **Absent.** The section prints the count from `CodeHostComparison.AheadBy`. It does not call `ListCommitsAsync`. The compare used for the range throws the commit messages away (`GitHubCodeHost.CompareAsync:389-391`). |
| 6 | Deployment-specific checks (rollback compatibility, config keys added or removed, other services on the same build, deployment strategy and downtime, soak of that build) | **Absent.** `IsSchemaOrMigration` orders the file list and feeds `NormalReason`. It is not a check. The seven seeds are correctness, security, data, concurrency, errors, tests, and contracts. None of those titles is a deployment-strategy or soak check. #239 soak is environment promotion. |

An unresolved or over-cap range still adds no paths and leaves a matching simple-change rule simple. That is the landed decision recorded on CARD-2418. It is not remaining work.

## Recommended slice order

Split. One Code stage for all six items would put a registry client, a pack line, and new checks in one change. Sizes are from the current types, not from a timed build. Small means the host call or the cache already exists and the edit is the call site plus the existing test class. Medium means a new parser or a new host call. Medium-large means a new external client.

1. **Commit subjects in the shipped section. Small.** Call `ListCommitsAsync` for the source repo's `FromRef`..`ToRef` (the commits `CompareAsync` already fetched and dropped) and print subjects in `Section`. `ReviewShippedChanges` and `ReviewShippedChangesTests`. The GitHub implementation already caps the list at 250. Do not list `TemplateCommitsAsync`: that cache is the deployment repository.
2. **Detect inside delta, keep resolve lazy. Small.** `DeltaAsync` calls `TemplateBumpsAsync` (detect only). `TemplateBumpRangesAsync` stays the first compare, still from simple-change, select, or packs. A run that never reaches those callers would start paying the YAML file reads at delta. That cost is the point of the card's "detection belongs in the delta step" sentence.
3. **Release-notes link in the pull-request body. Small to medium.** The body is already loaded for the run. No registry. A link that is not a ref the code host can compare fails the way a missing ref fails today (`source range not resolved`).
4. **Submodule gitlinks. Medium.** Needs the old and new SHAs. `CodeHostChangedFile` does not carry them, so this is a host read, then the existing compare. It is not a YAML `ChangedValues` change.
5. **Chart.yaml dependencies and kustomize `images:`. Medium.** The flatten path can see YAML leaves when `Files` and `Keys` are configured. The missing part is a name-to-repo map (one `SourceRepo` per entry is not enough for a multi-dependency chart) and pairing `newName` with `newTag`. Operator-configured YAML keys are not this slice.
6. **CI build lookup. Medium.** New host call from a version to a build, then the existing compare. Deck check counts are not a start.
7. **OCI `org.opencontainers.image.revision`. Medium-large.** New registry read. The nightly image-qualification label format is a different program (`CodexImageQualification.cs:109`) and is not a client to reuse inside the review host. `RefTemplate` stays the resolver when the label is missing; the card's landed rule is that an unresolved range adds no paths.
8. **`*.csproj` and lock files. Medium, and the plan states the boundary.** #222 already parses those files into the dependency-graph pack. #232 already maps a configured package prefix to another repo and lists that repo's notes and commits. Neither unions the other repo's files into check selection or into `NormalReason`. This slice is that union, or it is not this card. Do not rebuild the lock parsers.
9. **Deployment checks. Five small notes, large if kept together.** They can start from a YAML-resolved range and do not wait for slices 3-8. `IsSchemaOrMigration` stays a predicate, not a new seed. SEED-0003 stays the data-loss model check. Each of rollback compatibility, config keys added or removed, other services on the same build, deployment strategy and downtime, and soak of that build is its own note in the shipped section or its own check file. #239's `SoakUntil` is not the soak check: that field is environment promotion, not "this image's source SHA was soaked".

Slices 1 and 2 are unblocked and independent of each other. Slice 9 is unblocked for YAML bumps. Slices 3-7 are independent resolvers beside `RefTemplate`. Slice 8 waits on the sentence in its row.

## Not done, noted

A shared resolver interface is a plan choice; `ResolveAsync` is the only resolver and each new source can stay a branch there until a second one exists.

## Uncertainties

- No fixture was executed. Chart.yaml and kustomize behaviour for a hand-configured `ShippedSources` entry is inferred from `ChangedValues` and `KeyMatches` (`ReviewSimpleChange.cs:580-586`). A csproj taking the `YamlException` skip is inferred from `DetectAsync`'s catch and from the absence of any other parser in that method.
- CARD-2338 and CARD-2174 matched the `kustomize` search. Their bodies were not re-read. CARD-0910's body was not re-read; its title is the verify script's revision label.
- The 88-card `resolver` search was judged from the CLI title preview, not from every body. The distinctive searches (`shipped range`, `image.revision`, `Chart.yaml`, `kustomize`) are the ones cited above.
