# CARD-2418 shipped-range resolvers

Base `effdfba335eb9e066d5eae36dec569546d52c8a1` on `feat/card-task-1ad6527a`. Investigation `docs/investigations/2026-12-14-card-2418-shipped-range-resolvers.md` (task cb8ddb47). `git merge-tree --write-tree origin/master HEAD` at plan time wrote `db36b1edacd9660c9923fe707f2ae8253fcc0e51` and was clean. `GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this runner (connection refused on port 17202). The closed checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

Do not close CARD-2418. Do not close CARD-2185 (GitHub #95). CARD-2185's "Today" section is stale. The selection slice is already on master (`0a4065c34e` and the plan `docs/superpowers/plans/2026-12-10-card-2185-shipped-range-selection-plan.md`). This plan is the remaining work. It does not rebuild that slice.

No session waits for input, so the parking release question does not apply (CARD-1083).

S1 and S2 do not add a project, a package, a route, a migration, or a layer crossing. S7 adds one infrastructure seam, recorded in D-10.

## Decisions

D-1. Commit subjects are loaded in `ResolveAsync` with `ListCommitsAsync` and printed by `Section`. `CompareAsync` stays as it is.

`GitHubCodeHost.CompareAsync` (`GitHubCodeHost.cs:377-396`) reads the compare payload's `commits` array only to take the last SHA. Messages are discarded. `ListCommitsAsync` (`GitHubCodeHost.cs:297-315`) is the compare read that keeps messages. GitHub returns at most 250 commits and the client does not page. `LocalGitCodeHost.ListCommitsAsync` (`LocalGitCodeHost.cs:71-77`) returns the whole `base..head` log with no cap. `ICodeHost.ListCommitsAsync` defaults to null (`ICodeHost.cs:104-105`), which means the host cannot list them.

`ResolveAsync` calls `ListCommitsAsync` on the source binding (no pull-request number) with `bump.FromRef` and `bump.ToRef`, the same refs `CompareAsync` just used, and only after that compare succeeded. It does not call `ReviewWalk.TemplateCommitsAsync`. That cache is the deployment repository (`ReviewWalk.cs:606-614`). An over-cap bump and a failed compare do not call it. A `CodeHostException` from the list is stored on the range and the comparison, the file list, and the diff stay. `Section` stays synchronous.

`ShippedRange` gains init-only properties, so every existing `new ShippedRange(...)` call keeps compiling:

- `IReadOnlyList<CodeHostCommit>? Commits`
- `string? CommitListFailure`

`Section` prints, after the `{repo} {from}..{to}: {ahead} commits, {files} files.` line:

- `Commits` null and `CommitListFailure` null: no commit lines. The existing section fixture and the shipped end-to-end pack stay valid.
- `CommitListFailure` set: `Commit subjects were not listed: {message}`, message cut at 200 characters. Then the file list and the diff, as today.
- empty list: `Commit subjects: none.`
- otherwise: `Host listed {count} of {AheadBy} commits.` when `count < AheadBy` (GitHub's 250 cap, or a short payload). Then `Commits:` and one line `- {sha7} {subject}` per shown commit. `sha7` is the first 7 characters, or the whole SHA when it is shorter. `subject` is `CodeHostCommit.Subject` cut at 120 characters, with no ellipsis. An empty subject omits the trailing space. Merge commits (`IsMerge`) are omitted, and when any were omitted the block ends with `Merge commits omitted: {n}.` Non-merge subjects beyond 40 are omitted from the oldest side: `TakeLast(40)` keeps list order, and the block ends with `and {n} older commit subjects.`

Rejected: teaching `CompareAsync` to keep messages on `CodeHostComparison`. Every compare caller would take a new field, and the brief asks for `ListCommitsAsync`. Rejected: caching the compare body inside `GitHubCodeHost` so the second GET is free. That retains a credentialed response across calls. The extra compare, at most one per resolved bump and at most five bumps, is the cost. Rejected: printing message bodies. A body is unbounded. Rejected: listing all 250 subjects in the pack.

D-2. `DeltaAsync` detects. Resolve stays lazy.

`ReviewIntakeSteps.DeltaAsync` (`ReviewIntakeSteps.cs:48-116`) does not call `TemplateBumpsAsync`. The first detect today is whichever of simple-change, select, packs, or the template slots calls it (`ReviewWalk.cs:641-659`).

At the end of `DeltaAsync`, after the incremental finding recheck and before the return, call `walk.TemplateBumpsAsync`. When the list is non-empty, append a line to the summary: `Shipped bumps detected: {n}.` When it is empty, append nothing, so a run with no sources keeps today's summary. Catch `CodeHostException` around that call, append nothing, and return the delta result anyway. Do not catch inside `TemplateBumpsAsync`: a list failure must leave `_templateBumps` unset so a later caller can retry. Do not call `TemplateBumpRangesAsync` from delta. A later caller still pays the compare and the diff.

Rejected: passing `scope.Files` into a second detect path. `TemplateBumpsAsync` already lists `WholeRange` with `SinceSha` null, which is the pull-request file list the selection plan pinned. A second path can disagree with it. Rejected: failing the delta node when the list throws. Delta's job is the range classification; detection is best-effort.

D-3. A release-notes link is a bump parsed from the pull-request body. The body is not fetched again, and the link is not requested.

`ReviewWalk.PullRequestDescriptionAsync` (`ReviewWalk.cs:271-272`) already loads the body. A new `ReviewShippedLinks.LinkBumps` reads that string. `TemplateBumpsAsync` concatenates those bumps with `DetectAsync` and applies the same `DistinctBy` key `(SourceRepo, FromRef, ToRef)`.

Accepted link, and only this shape: `https://github.com/{owner}/{repo}/compare/{from}...{to}` with a three-dot compare. Host `github.com` only, unless `ReviewCodeHost` gains `WebUrl` and the URL host equals that value exactly. Scheme `https`. No userinfo. Owner and repo match `^[A-Za-z0-9_.-]+$`. Refs reject whitespace, `@`, and `..`. Scan the first 65536 characters and at most five links. Anything else is ignored. There is no HTTP request to the link. The bump is `File` `pull request body`, `Key` `release-notes`, `From`/`To` and `FromRef`/`ToRef` the two refs, `SourceRepo` `owner/repo`. `RefTemplate` is not applied. A compare that fails is the existing unresolved range (`source range not resolved`).

Rejected: deriving an enterprise web host from the API root. That mapping is a separate host setting, and a wrong host would be an outbound compare. Rejected: a release-tag URL. A tag is one ref, not a range. Rejected: two-dot compare links in this slice.

D-4. A submodule gitlink is detected from the two SHAs on the changed file. `RefTemplate` is not applied.

`CodeHostChangedFile` (`ICodeHost.cs:356-361`) has no blob SHAs. Add optional `GitLinkFromSha` and `GitLinkToSha` at the end of the positional record, default null, so existing constructors keep compiling. `GitHubCodeHost.ParseFile` fills them only when the file's `patch` contains a removed line `Subproject commit {40 hex}` and an added line of the same shape. No patch, no SHAs, no bump. `LocalGitCodeHost` leaves the SHAs null in this slice. A gitlink without SHAs is not a bump.

`DetectAsync`: when both SHAs match `^[0-9a-f]{40}$`, skip the YAML read for that file. Each matching `ReviewShippedSource` (file glob and non-empty `SourceRepo`) emits one bump whose refs are the two SHAs. `Keys` are ignored for that file. Added and deleted gitlinks are not a from..to range.

Rejected: a contents API or `git ls-tree` per path. The compare payload already carries the patch when GitHub sends it. Rejected: parsing a gitlink as YAML.

D-5. Chart.yaml dependencies and kustomize `images:` use a name-to-repo map. Operator-configured `Files` and `Keys` on `ReviewShippedSource` stay the single-repo YAML path.

One `ReviewShippedSource` has one `SourceRepo`. A chart with two dependencies, or a kustomize `newName` paired with `newTag`, cannot be that entry. `ChangedValues` would see `dependencies.0.version` (`ReviewSimpleChange.Join`, index segment). The index moves when the sequence is reordered, and the name is a sibling field, not the key.

Add `ReviewShippedNamedSource` on the policy beside `ShippedSources`:

- `Files`, `Sequence` (`dependencies` or `images`), `NameField`, `VersionField`, optional `PairField`
- `Repos`: map of name to `SourceRepo` plus `RefTemplate` (default `{version}`)

Helm: sequence `dependencies`, name `name`, version `version`, no pair field. Kustomize: sequence `images`, name `name`, version `newTag`, pair field `newName`. The map key is `PairField` when that scalar is non-empty, otherwise `NameField`. A version whose text changed, for a name present in `Repos`, is a bump. Quoting-only changes are not bumps. An added or removed entry is not a from..to bump. A name absent from `Repos` is ignored and makes no outbound call. The chart's own `repository:` URL is not a host that is called.

Rejected: asking operators to set `Keys` to `dependencies.0.version`. Rejected: one `SourceRepo` per file.

D-6. A CI build lookup is an optional workflow field on `ReviewShippedSource`. It uses the existing GitHub token and timeout. It does not download artifacts or logs.

When `Workflow` is null or empty, resolve stays the `RefTemplate` compare (D-1). When it is set, `ResolveAsync` asks a new `ICodeHost.WorkflowHeadShaAsync` for each of the old and new versions, then `CompareAsync` on the two SHAs. The default interface method returns null. Null from either side, or a `CodeHostException`, is an unresolved range and does not fall through to the raw version refs.

GitHub implementation: one `GET repos/{repo}/actions/workflows/{workflow}/runs?per_page=30` through the existing `GetAsync` (`GitHubCodeHost.cs:1407-1450`). `TimeoutSeconds` stays the host's (default 30, `ReviewCodeHostSettings.cs:100`). The bearer is the existing `AuthorizeAsync` (`:1522-1531`). One page. The first run whose `display_title` or `name` equals the version, or whose `head_branch` equals `RefTemplate` with `{version}` replaced, supplies `head_sha`. No match: failure `no workflow run named {version}`. `Workflow` must be one path segment matching `^[A-Za-z0-9_.-]+$` or a decimal workflow id. The name comes from configuration, never from the pull-request body.

The section may name the workflow file and the two SHAs. It must not contain the token, the `Authorization` header, or the request URL.

Rejected: the check-run counts in `ReviewDeckBuilder`. Those count conclusions for a deck. They do not map a version to a commit. Rejected: artifact or log download.

D-7. OCI `org.opencontainers.image.revision` is a new registry read with an allowlist. A missing label falls back to `RefTemplate`. A failed read does not.

`ResolveAsync` calls `IImageRevisionReader` only when the shipped source sets `ImageRegistry` (an `https` URI whose host is in `Review:Oci:AllowHosts`, ordinal, case-insensitive). The repository and the tag are the configured image repository and the version text. The registry host is not parsed out of the pull-request value. A host that is not allowlisted is not called, and resolve uses `RefTemplate`.

The reader returns a found SHA, a missing label, or a failure. A SHA must match `^[0-9a-f]{40}$`. Both sides found: `CompareAsync` on those SHAs. Either side missing: `RefTemplate` compare, the landed fallback. Either side failed (timeout, non-success, redirect off the host, oversize body): unresolved range, no `RefTemplate` fallback.

The client lives in Infrastructure. Timeout 10 seconds, one attempt, no layer download. Manifest and config blob each capped at 1 MiB. HTTPS only. A redirect to another host is a failure. Token from `Review:Oci:Registries:{host}:Token`, sent only to that host. Anonymous when unset. A `401` with a realm on the same allowlisted host may do one token exchange. A realm on another host is a failure. The token is not logged, not placed in the pack, and not copied into the failure message. `scripts/lib/Antiphon.Nightly/CodexImageQualification.cs` is a different program and is not referenced.

Deletion test for the seam: if `IImageRevisionReader` were removed, `ResolveAsync` would take an HTTP client in Application. The interface stays so the registry client remains in Infrastructure. Callers that would absorb the work: only `ResolveAsync`. No resolver-strategy interface (D-11).

Rejected: calling whatever registry host is written in the values file. Rejected: reusing the nightly Codex qualification reader.

D-8. `*.csproj` and lock-file bumps stay held. The difference from #222 and #232 is the selection union, and this card does not build that union.

#222 (`ReviewDependencyGraph`) parses `packages.lock.json`, `package-lock.json`, `poetry.lock`, `go.mod`, and project files into the "Dependency graph" pack. The version change stays in the reviewed repository. It does not compare another repository. #232 (`ReviewPackageSources`) maps a package id prefix to another repository, lists that repository's release notes and commit subjects (`ReviewPackageSources.cs:161-180`), and can check the package out. It does not add that repository's files to `FilesForSelection` or to `NormalReason`.

The union would be a `ShippedBump` whose resolved files enter selection and can refuse simple. The parsers that already know the version run at packs, after delta, and a .NET project without a lock file restores (45 second timeout, network). Moving that into `DeltaAsync` is a different cost. A second parser is the rebuild the investigation forbids. This plan does not schedule a Code slice for it. A follow-up card owns the union, at packs, beside the graph, not inside `DeltaAsync`.

D-9. Deployment checks are pack notes. `IsSchemaOrMigration` stays a predicate. SEED-0003 stays the data-loss model check. No new seed file.

On a resolved range, `Section` adds these lines after the commit block (after the file-count line when D-1 printed nothing):

1. Rollback. The first comparison path that contains a `/migrations/` segment: `Rollback: {path} is in the range; a rollback has to undo that migration.` No `Down` parser.
2. Config keys. At detect, leaves of the bump file where one side is null or whitespace, capped at 20, stored as init-only `KeysAdded` and `KeysRemoved` on `ShippedBump`. `Config keys added: {names}.` and `Config keys removed: {names}.` A side with none is omitted. These are the deployment file's keys, not the source repository.
3. Same build. When two bumps in the section share `To` ordinally: `Same build {to} also changes {other file keys}.`
4. Strategy. Changed leaves whose key matches `**.strategy.type`, `**.maxUnavailable`, or `**.replicas`, capped at 5: `Deployment: {key}={value}.` When none of those keys changed: `Deployment strategy: not named in {file}.`
5. Soak. `SoakEnvironment` empty: `Soak: no lower environment is configured.` and no host call. Set: `ListDeploymentsAsync` on the source repository, max 20, existing timeout and token. A deployment of `comparison.ToSha` with a success status: `Soak: {env} has {sha} ({status}).` Otherwise: `Soak: {env} has no successful deployment of {sha}.` A `CodeHostException`: `Soak: {env} was not read ({message}).` with the message cut at 200 characters, and the range stays resolved. The token is not part of that message. #239 `Promotion.SoakUntil` is environment promotion and is not read here.

Rejected: a new seed, or folding these notes into `NormalReason`. An unread or ordinary range stays on the landed simple-edge rule.

D-10. Security of every new outbound call.

| Call | Slice | Host | Timeout | Credential | What may enter the pack |
|---|---|---|---|---|---|
| `ListCommitsAsync` | S1 | The source repo's existing code host. GitHub GET compare. | `ReviewCodeHost.TimeoutSeconds` (default 30). | Existing bearer or GitHub App token in `AuthorizeAsync`. | Short SHA and subject. No token, header, or request URL. |
| Workflow runs | S6 | Same GitHub host. One page of 30. | Same 30 seconds. | Same token. | Workflow file name and SHAs. The workflow name is configuration, not pull-request text. |
| Deployments | S9 soak | Same GitHub host. `ListDeploymentsAsync`, max 20. | Same 30 seconds. | Same token. | Environment name, SHA, status. Empty `SoakEnvironment` makes no call. |
| OCI manifest and config blob | S7 | Allowlisted `https` registry only. | 10 seconds, one attempt. | `Review:Oci:Registries:{host}:Token` or anonymous. Sent only to that host. | The revision SHA, or a failure that does not contain the token. No layers. |

Release-notes links (S3) and named YAML bumps (S5) make no new outbound call. Their compare is the existing `ResolveAsync` path. Gitlink SHAs (S4) come from the patch GitHub already returned.

A commit subject can contain a secret an author wrote. The pack already includes the diff, which has the same trust boundary. This card truncates the subject and does not add a redactor.

D-11. No resolver-strategy interface.

`ResolveAsync` remains the only resolver. Link bumps, gitlinks, and named YAML sources are detect-time branches that emit a `ShippedBump`. Workflow and OCI are branches inside `ResolveAsync`. A strategy interface appears when a caller other than `ResolveAsync` must choose a resolver. That caller does not exist.

Rejected: adding `IShippedResolver` before S6. S1 through S5 would have nothing to put behind it.

## Ground truth

| What the card assumes | What the code does on `effdfba335eb` |
|---|---|
| The pack lists commit subjects | `Section` prints `AheadBy` and the file count (`ReviewShippedChanges.cs:145-146`). `CompareAsync` drops messages (`GitHubCodeHost.cs:389-391`). `ListCommitsAsync` exists and is not called from this section. |
| Detection runs in delta | `DeltaAsync` returns the incremental/full classification (`ReviewIntakeSteps.cs:115`). `TemplateBumpsAsync` runs when a later caller asks (`ReviewWalk.cs:641-649`). |
| A release-notes link is a range | Nothing reads the pull-request body for a compare URL. `ListReleasesAsync` serves #232. |
| A gitlink's two SHAs are on the file | `CodeHostChangedFile` is path, status, additions, deletions, previous path (`ICodeHost.cs:356-361`). `ParseFile` drops `patch` (`GitHubCodeHost.cs:1323-1336`). |
| Chart and kustomize map several names to several repos | One `ReviewShippedSource` has one `SourceRepo` (`ReviewPolicySettings.cs:1033-1045`). YAML leaves are visible to `ChangedValues` when `Files` and `Keys` are set. |
| A version can be a CI run | No review method maps a version to a workflow run. Deck check counts are not that map. |
| An image label is a commit | No type under `server/Application/Review` reads `org.opencontainers.image.revision`. |
| A csproj or lock bump is a shipped range | #222 and #232 own those files. Neither unions the other repository into selection. D-8 holds this. |
| Deployment checks exist | `IsSchemaOrMigration` orders lines and feeds `NormalReason` (`ReviewShippedChanges.cs:206-209`). It is not a check. |
| An unresolved range adds no paths | Landed. Not work in this plan. |

## Overlap

CARD-2154 has landed. No slice here edits `ReviewService` or `ReviewThreadVerdicts`. Do not dispatch a slice into those files.

CARD-2184 (proxy anchor) has landed. Its files include `ReviewThreadSync.cs`, `ReviewEngineModel.cs`, `ReviewEndToEndApiTests.ProxyAnchor.cs`, and the `ProxyAnchor` row in `getting-started.md` (about line 1907). This plan's documentation edit is the shipped paragraph at `getting-started.md:2606-2608` and, for S2, one sentence that detection runs in delta. Do not edit the `ProxyAnchor` row or the CARD-2184 files.

`ReviewShippedChanges.cs` is the shared source area for S1, S4, S5, and S9. Those four are not dispatched together. S2 edits `ReviewIntakeSteps.DeltaAsync` only. S3 adds `ReviewShippedLinks.cs` and edits `TemplateBumpsAsync` only. S6 edits `ResolveAsync`, `ICodeHost`, and `GitHubCodeHost`. S7 adds the registry client and a branch in `ResolveAsync`. S6 and S7 are not dispatched together or with S1.

## Slices

Each slice is one Code dispatch: red commit, then green commit, on its own branch from master after the previous wave has landed when the wave says so. Red tests fail at the named assertion. A pass, a compile error, or zero tests is not that witness.

### S1. Commit subjects. Small. Independently landable. Wave A.

Files: `server/Application/Review/ReviewShippedChanges.cs`, `tests/Antiphon.Tests/Review/ReviewShippedChangesTests.cs`, `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs` (a `ListCommitsFailure` func beside `DiffFailure`, green commit only), `docs/features/012-review-engine/getting-started.md` (delete "the commit list in the pack" from the not-built sentence).

Red method `The_section_lists_commit_subjects_from_the_source_repo` on `ReviewShippedChangesTests`. It uses the class `Router` helper and `Bump("1.2.100", "1.2.150", "v{version}")`. `SourceComparisons[("acme/orders", "v1.2.100", "v1.2.150")]` is a comparison with `AheadBy` 2 and one file. `RangeCommits` at that same key returns two commits: SHA `1111111111111111111111111111111111111111`, message `ship the outbox\nsecret body line`, one parent; and a merge whose subject is `merge me`. The first failing assertion, on today's section, is:

```csharp
section.ShouldContain("1111111 ship the outbox");
```

The same method then asserts the body is absent, `merge me` is absent, `Merge commits omitted: 1.` is present, a 41-subject list contains `and 1 older commit subjects.` and contains the newest subject, and a comparison with `AheadBy` 300 and two returned commits contains `Host listed 2 of 300 commits.` The omission line keeps the plural. Those assertions are not reached until the first `ShouldContain` passes.

Green adds `A_commit_list_failure_keeps_the_resolved_range`. `ListCommitsFailure` throws `CodeHostException`. The range's `Failure` is null, `CommitListFailure` is set, the section contains `Commit subjects were not listed:`, and it still contains the comparison file.

### S2. Detect in delta. Small. Independently landable. Wave A, parallel with S1.

Files: `server/Application/Review/Execution/ReviewIntakeSteps.cs`, new `tests/Antiphon.Tests/Review/ReviewShippedDeltaDetectionTests.cs`, the shipped paragraph in `getting-started.md` (one sentence: detection runs at delta, resolve stays on the later caller).

The walk follows `ReviewBaseMovedScopeTests.World`: `SupportsCommitStatuses` false, `ReviewWorkflowYaml.LoadDefault()`, policy `ShippedSources` as in `ReviewShippedChangesTests.Orders`, file contents for the values file at base and head, `CanReadFiles` true. `pr.Increments[base]` is only `README.md`, so a detect that used the compare list would miss the values file. That shape is the selection plan's V-6, reused here.

Red method `Delta_detects_a_bump_without_resolving_it`. First failing assertion:

```csharp
delta.Summary.ShouldContain("Shipped bumps detected: 1.");
```

Then `SourceReads` has no `compare` for `acme/orders`. Then `TemplateBumpRangesAsync` performs that compare (the scripted comparison is present) and returns one range. The later assertions run once the summary line exists.

Green adds `Delta_with_no_shipped_sources_leaves_the_summary`. The summary does not contain `Shipped bumps detected`. This method is not in the red commit: on today's code it would pass.

### S3. Release-notes link. Small. Wave A, parallel with S1 and S2.

Files: new `server/Application/Review/ReviewShippedLinks.cs`, `ReviewWalk.TemplateBumpsAsync`, new tests on `ReviewShippedLinksTests`. Red: a body containing one `https://github.com/acme/orders/compare/v1.2.100...v1.2.150` produces that bump, and a `http://`, a userinfo URL, and a sixth link do not. First assertion is the bump equality; today `LinkBumps` does not exist, so the red commit adds the test and a stub that returns an empty list. The stub is the red. Green replaces the stub and wires `TemplateBumpsAsync`.

### S4. Gitlink SHAs. Medium. After S1 has landed. Not parallel with S1, S5, or S9.

Files: `ICodeHost.cs` (`CodeHostChangedFile` optional SHAs), `GitHubCodeHost.ParseFile`, `ReviewShippedChanges.DetectAsync`, `GitHubCodeHostTests` for the patch, `ReviewShippedChangesTests` for the bump. Red: a modified file whose record carries the two SHAs, matching `Files`, becomes a bump with those refs and no `RefTemplate` prefix. Today `DetectAsync` tries YAML and skips. The red commit adds the optional fields (defaults null) and the failing assertion. Existing `new CodeHostChangedFile(...)` calls stay source-compatible. No migration, no route, no HTTP DTO. `CodeHostChangedFile` is an application record; CARD-1782's public-DTO row does not apply.

### S5. Chart.yaml and kustomize names. Medium. After S4 has landed. Not parallel with S4.

Files: `ReviewPolicySettings.cs` (`ReviewShippedNamedSource`), `ReviewShippedChanges.DetectAsync`, new fixtures in `ReviewShippedChangesTests`. Red: a `Chart.yaml` with `redis` `17.11.2` to `17.11.3` mapped to `acme/redis` and `RefTemplate` `v{version}` yields `v17.11.2`..`v17.11.3`, and a second dependency whose name is absent from `Repos` yields nothing. A kustomize `images` entry uses `newName` plus `newTag`. No outbound call in the test. The red commit adds the settings type and a detect call that returns empty until the parser exists.

### S6. CI build lookup. Medium. After S9 has landed. Not parallel with S7.

Files: `ICodeHost.WorkflowHeadShaAsync` with a null default, `GitHubCodeHost`, `ScriptedCodeHost`, `ReviewShippedSource.Workflow`, `ResolveAsync`, `GitHubCodeHostTests` for one scripted runs page (handler, no network), `ReviewShippedChangesTests` for the resolve branch. Red: `Workflow` `release.yml` and a scripted head SHA for `1.2.150` make `CompareAsync` use the SHAs, and a version with no run is an unresolved range whose failure contains `no workflow run named`. The section does not contain `Bearer` or `Authorization`. Default hosts still compare `RefTemplate` refs.

### S7. OCI revision label. Medium-large. After S6 has landed. Not parallel with S6.

Files: `IImageRevisionReader` in Application, implementation in `server/Infrastructure/Review`, registration beside `AddHttpClient<GitHubCodeHost>` in `server/Composition/AntiphonComposition.cs` (line 1843), `Review:Oci` settings, a branch in `ResolveAsync`, tests with a fake reader and a handler test for allowlist, timeout, and token absence from the failure string. Red: a found pair of SHAs is what `CompareAsync` receives; a missing label uses `RefTemplate`; a failed read is unresolved and does not compare the template refs. The handler test asserts the request host is the allowlisted registry and that a token value seeded in settings is absent from the range failure.

### S8. csproj and lock files. Held. No Code dispatch.

D-8 is the hold. No checkpoint row. No files.

### S9. Deployment notes. Medium. After S5 has landed. Not parallel with S1, S4, or S5.

Files: `ReviewShippedChanges.Section` and `DetectAsync`, init-only key lists on `ShippedBump`, `SoakEnvironment` on `ReviewShippedSource`, `ReviewShippedChangesTests`. Five notes, one slice, because they share `Section`. Red starts with the rollback sentence for `src/Orders/Migrations/20261101_AddOutbox.cs` on a hand-built resolved range. The other four notes are assertions in that method after the first, plus a scripted `Deployments` entry for the soak line. `IsSchemaOrMigration` and `NormalReason` are unchanged. SEED-0003 is not edited. `SoakEnvironment` empty performs no `ListDeploymentsAsync`.

### Dispatch waves

| Wave | Slices | Parallel | Lands without |
|---|---|---|---|
| A | S1, S2, S3 | Yes. Three source areas. | S4–S9 |
| B | S4 | Alone on `ReviewShippedChanges.cs` | S5, S6, S7, S9 |
| C | S5, then S9 | No. Same file. This order keeps the class Min counts stable. | S6, S7 |
| D | S6, then S7 | No. Both edit `ResolveAsync`. | — |

S8 is not in a wave. S2 and S3 do not depend on S1's subjects. S9's notes render when the commit block is absent, so the behavior does not depend on S1. The file conflict, and the class Min counts below, are why the order is S4, then S5, then S9, then S6, then S7, each branch from master after the previous slice has landed.

## Existing tests affected

No migration, public HTTP DTO, route, operation label, remote script, or statement budget. CARD-1782 has nothing to add for those kinds. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it.

`ReviewShippedChangesTests` has seven `[Test]` methods and no `[Arguments]`. S1 adds two. The seven stay green: a range with `Commits` null and `CommitListFailure` null gains no commit lines (`The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved`).

`ReviewEndToEndApiTests.ShippedChanges` is Integration. S1 does not edit it. The pack assertions are `ShouldContain` on the summary line and on `## Shipped changes`. The scripted host's `RangeCommits` is empty, so `ListCommitsAsync` returns null and the section gains no commit lines. S2 may detect during delta because that fixture has the values file. The test does not assert the delta summary. Do not edit the fixture to keep it green, and do not remove the migration from it.

`ReviewBaseMovedScopeTests` has six `[Test]` methods and no `[Arguments]`. S2's empty-list path appends nothing. The class is in CP-4 because `DeltaAsync` is the method those tests call.

`ReviewShippedRangeSelectionTests` (nine methods) is not edited by S1 or S2 and is not a checkpoint row here.

Neighbours not edited by S1 or S2: `GitHubCodeHostTests`, `ReviewPackageSources`, `ReviewDependencyGraph`, `ReviewService`, `ReviewThreadVerdicts`, `ReviewThreadSync`.

## Performance budget

Closed selection is the checkpoint table below. Project `tests/Antiphon.Tests` only. Category Unit. No sibling project, no AppHost, no container, no migration, no network, no process spawn. `ScriptedCodeHost` is in process. There is no per-test setup owner and no shared fixture. Data preparation, host startup, snapshot restore, and teardown beyond the test host do not apply. Each new test method carries `[Timeout(20_000)]` and a `CancellationToken` parameter (TUnit0015). No `[Timeout]` is added to a method that already exists. No `ParallelLimiter`.

TestDesign measured one cold analyzer-on build of `tests/Antiphon.Tests` at `6fc0692784107582ac989613012ed9a6b518a58c`: MSBuild 484.54 s, slot wait 0, slot held 486 s, exit 0, one-minute load 10.77. Checkpoint rows build with analyzers off, so 484.54 s is an upper bound on that compile, not a p95 (n=1, provisional, CARD-1563). The four closed filters then ran `--no-build` on that output. Host duration was 10.504 s (CP-1, 0 tests, exit 8), 8.749 s (CP-2, 7 passed), 5.866 s (CP-3, 0 tests, exit 8) and 9.253 s (CP-4, 6 passed). Slot waits of 30 s, 120 s, 0 s and 0 s stay outside EstimatedMinutes. EstimatedMinutes 9 on a row that builds is `ceil(484.54/60 + 9.253/60)`. A row that reuses that build is 1. The 2× allowance is `[Timeout(20_000)]` on each new method (2× the 9.253 s class host, the only duration observed, taken as an upper bound on one test) and the importer deadline `max(15, 3 × EstimatedMinutes)`: 27 minutes when the estimate is 9, 15 minutes when it is 1. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate. The desktop 217 s sample in `docs/investigations/2026-11-30-dev-loop-speed.md` is an earlier host, not this column.

Production cost, not the test budget. S1 adds at most one compare GET per resolved bump, and the cap stays `MaxResolvedBumps` 5. S2 adds one pull-request file list and the YAML reads `DetectAsync` already performs, moved earlier in the run, for a repository that has `ShippedSources`. It adds no compare. S6 adds at most two workflow GETs per such bump. S7 adds at most two registry reads per such bump, 10 seconds each. S9 soak adds one deployments list per bump only when `SoakEnvironment` is set.

Phases for CP-1 through CP-4: build is the row's compile, reported by the checkpoint tool outside the test body. Admission wait is slot time, outside EstimatedMinutes. The test body is the scripted host and the assertions. No container start, no migration, no snapshot.

Later slices S3 through S7 and S9 are the same Unit shape. Their rows are in the table below, at the same minutes: 9 when the row builds, 1 when it reuses that build. An OCI or GitHub handler test stays on a scripted `HttpMessageHandler`. It opens no socket. The handler test reads `HttpClient.Timeout` (10 seconds, one attempt). It does not wait on that timeout.

## Coverage

S1 and S2 are closed enough for TestDesign to keep these ids. TestDesign adds V and G rows for S3–S7 and S9 to this section, in place. It does not reopen D-1 through D-11.

- V-1: A resolved range's section lists the source repository's commit subjects, omits the message body and merge subjects, and counts merges. `The_section_lists_commit_subjects_from_the_source_repo`. First assertion `1111111 ship the outbox`. CP-1, then CP-2.
- V-2: More than 40 non-merge subjects list the newest 40 and say how many older ones were omitted. Same method, after V-1. CP-2.
- V-3: When the host returns fewer commits than `AheadBy`, the section says `Host listed {count} of {AheadBy} commits.` Same method. CP-2.
- V-4: A commit-list failure leaves the comparison resolved and says the subjects were not listed. `A_commit_list_failure_keeps_the_resolved_range`. CP-2.
- V-5: A null commit list adds no commit lines. Existing `The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved`. CP-2.
- V-6: Delta's summary names a detected bump, and delta performs no source compare. `Delta_detects_a_bump_without_resolving_it`. First assertion `Shipped bumps detected: 1.` CP-3, then CP-4.
- V-7: The same walk resolves when a later caller asks. Same method, after V-6. CP-4.
- V-8: No `ShippedSources` leaves the delta summary without that sentence. `Delta_with_no_shipped_sources_leaves_the_summary`. CP-4.
- V-9: Existing delta summaries stay on the moved-base path. `ReviewBaseMovedScopeTests`, six methods. CP-4.
- V-10: One three-dot `https://github.com/acme/orders/compare/v1.2.100...v1.2.150` link becomes the bump `File` `pull request body`, `Key` `release-notes`, refs `v1.2.100`..`v1.2.150`. `A_three_dot_github_compare_link_is_a_bump`. First assertion is that bump. CP-5, then CP-6.
- V-11: An `http://` link, a userinfo URL, and a sixth link yield an empty bump list. Same method, after V-10. CP-6.
- V-12: `TemplateBumpsAsync` returns that link bump and records no read of the URL. `Template_bumps_include_the_link_and_do_not_request_it`. CP-6.
- V-13: Both gitlink SHAs are the bump refs, and `RefTemplate` is not applied. `A_gitlink_with_both_shas_is_a_bump_without_a_ref_template`. CP-7, then CP-8.
- V-14: `ParseFile` fills the two SHAs from `Subproject commit {40 hex}` lines. `ParseFile_reads_subproject_commit_lines`. CP-9.
- V-15: A modified file with both SHAs null is not a gitlink bump. Same method as V-13, after it. CP-8.
- V-16: Chart `redis` `17.11.2` to `17.11.3` maps to `acme/redis` `v17.11.2`..`v17.11.3`. A name absent from `Repos` yields nothing. A kustomize `images` entry uses `newName` plus `newTag`. `A_mapped_chart_name_and_a_kustomize_pair_are_bumps`. CP-10, then CP-11.
- V-17: A workflow hit compares the scripted SHAs. A miss is unresolved, its failure contains `no workflow run named`, and the template refs are not compared. The section contains neither `Bearer` nor `Authorization`. `A_workflow_hit_compares_shas_and_a_miss_does_not_compare_the_template`. CP-14, then CP-15.
- V-18: One scripted runs page maps `display_title`, `name`, or `head_branch` to `head_sha`. `A_workflow_runs_page_maps_the_version_to_head_sha`. CP-16.
- V-19: A found OCI label pair is what `CompareAsync` receives. A missing label uses `RefTemplate`. A failed read is unresolved and does not compare the template refs. `An_oci_label_compares_shas_and_a_failed_read_does_not`. CP-17, then CP-18.
- V-20: The registry handler's request host is the allowlisted registry. A host outside `Review:Oci:AllowHosts` is not requested. The seeded token is absent from the failure string. `A_registry_read_stays_on_the_allowlist_and_omits_the_token`. CP-19.
- V-21: The rollback sentence names `src/Orders/Migrations/20261101_AddOutbox.cs`. Empty `SoakEnvironment` performs no `ListDeploymentsAsync`. The config-key, same-build, strategy, and soak lines are later assertions in the same method. `The_section_names_rollback_and_the_other_deployment_notes`. CP-12, then CP-13.

- G-1: D-1. Subjects come from `ListCommitsAsync` on the source refs. V-1. PC-1.
- G-2: D-1. Bodies and merge subjects stay out of the list. V-1. PC-2.
- G-3: D-1. Display cap 40, newest, with an older-count. V-2. PC-3.
- G-4: D-1. A short host list is visible against `AheadBy`. V-3. PC-4.
- G-5: D-1. A list failure is not a failed compare. V-4. PC-5.
- G-6: D-1. Callers that did not ask for commits see no new lines. V-5. PC-6.
- G-7: D-2. Delta detects and does not resolve. V-6, V-7. PC-7.
- G-8: D-2. An empty detect adds nothing, and a `CodeHostException` from that call still returns the delta result. V-8, V-9. PC-8.
- G-9: D-3. One three-dot `https://github.com` compare link becomes a bump. An `http` URL, a userinfo URL, and the sixth link yield nothing. V-10, V-11, V-12. PC-9.
- G-10: D-4. Both gitlink SHAs become the refs. A file with no SHAs is not a bump. V-13, V-14, V-15. PC-10.
- G-11: D-5. A mapped chart name and a kustomize `newName`/`newTag` pair each yield one bump. An unmapped name yields none. V-16. PC-11.
- G-12: D-6. A workflow hit compares SHAs. A miss is unresolved and does not compare the template refs. The section contains neither `Bearer` nor `Authorization`. V-17, V-18. PC-12.
- G-13: D-7. A found label compares SHAs. A missing label uses `RefTemplate`. A failed read is unresolved and does not compare the template refs. V-19. PC-13.
- G-14: D-9. The rollback sentence names the migration path. Empty `SoakEnvironment` performs no `ListDeploymentsAsync`. `IsSchemaOrMigration` stays the predicate it is today. V-21. PC-14.
- G-15: D-7 and D-10. A registry host outside `Review:Oci:AllowHosts` is not requested. The failure string does not contain the registry token. V-20. PC-15.

G-1 through G-15 each map to one PC in Verification design. The handler allowlist is G-15 because it is a different method from G-13's resolve branch, and one method-scoped control can turn only one of them red. Classification of every row is Unit. No control remains `binding-missing`.

## Checkpoints

Code runs each slice's red row on the red commit and its green rows on the green commit, through the checkpoint tool in the assigned worktree, `--expected-source-sha` set to that commit. Lane is Unit. One isolated build per build cell. The table below is the closed list: CP-1 through CP-4 stay the S1 and S2 rows, and S3, S4, S5, S6, S7, and S9 are in the same table. There is one `### Checkpoints` heading. S8 has no row.

`ReviewShippedChangesTests*` matches `ReviewShippedChangesTests` only. `ReviewShippedDeltaDetectionTests*` and `ReviewBaseMovedScopeTests*` match those classes only. No other class on this base has either prefix. The CP-4 operands are parenthesized and each ends with `*`. The pipe in that cell is escaped for the importer. `GitHubCodeHostTests` is not OR'd into a class filter. CP-9 and CP-16 each select one new method. CP-19 selects one method on the new reader class.

Class Min counts assume this land order, each branch from master after the previous slice has landed: Wave A (S1, S2, S3 in parallel), then S4, then S5, then S6, then S7, then S9. `ReviewShippedChangesTests` is 7 on this base. S1 adds 2 (green 9). S4 adds 1 (green 10). S5 adds 1 (green 11). S6 adds 1 (green 12). S7 adds 1 (green 13). S9 adds 1 (green 14). S3's class is independent and greens at 2. A slice that starts before that predecessor has landed will execute fewer methods than its green Min.

A reuse row names the earlier CP in Build and uses that row's After text, so the importer accepts the shared output. CP-9 reuses CP-8. CP-16 reuses CP-15. CP-19 reuses CP-18.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 red | `tests/Antiphon.Tests -> bin-c2418-s1-red/` | s1-red | `/*/*/ReviewShippedChangesTests/The_section_lists_commit_subjects_from_the_source_repo` | V-1, G-1 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `ShouldContain("1111111 ship the outbox")` and the section does not contain that subject. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-2 | S1 green | `tests/Antiphon.Tests -> bin-c2418-s1-green/` | s1-green | `/*/*/ReviewShippedChangesTests/*` | V-1, V-2, V-3, V-4, V-5, R-1, R-3, R-4, R-5, G-1, G-2, G-3, G-4, G-5, G-6 | 9 executed, 9 passed, 0 failed, 0 skipped, exit 0. 7 existing methods plus the subject method and the list-failure method. No `[Arguments]` rows | 9 | 9 |
| CP-3 | S2 red | `tests/Antiphon.Tests -> bin-c2418-s2-red/` | s2-red | `/*/*/ReviewShippedDeltaDetectionTests/Delta_detects_a_bump_without_resolving_it` | V-6, G-7 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `ShouldContain("Shipped bumps detected: 1.")`. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-4 | S2 green | `tests/Antiphon.Tests -> bin-c2418-s2-green/` | s2-green | `/*/*/(ReviewShippedDeltaDetectionTests*)\|(ReviewBaseMovedScopeTests*)/*` | V-6, V-7, V-8, V-9, R-2, G-7, G-8 | 8 executed, 8 passed, 0 failed, 0 skipped, exit 0. 2 on `ReviewShippedDeltaDetectionTests` and 6 on `ReviewBaseMovedScopeTests`. No `[Arguments]` rows. Classification Unit | 8 | 9 |
| CP-5 | S3 red | `tests/Antiphon.Tests -> bin-c2418-s3-red/` | s3-red | `/*/*/ReviewShippedLinksTests/A_three_dot_github_compare_link_is_a_bump` | V-10, G-9 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the bump equality: the stub returns an empty list. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-6 | S3 green | `tests/Antiphon.Tests -> bin-c2418-s3-green/` | s3-green | `/*/*/ReviewShippedLinksTests/*` | V-10, V-11, V-12, G-9 | 2 executed, 2 passed, 0 failed, 0 skipped, exit 0. The link method and the template-walk method. No `[Arguments]` rows | 2 | 9 |
| CP-7 | S4 red | `tests/Antiphon.Tests -> bin-c2418-s4-red/` | s4-red | `/*/*/ReviewShippedChangesTests/A_gitlink_with_both_shas_is_a_bump_without_a_ref_template` | V-13, G-10 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the bump equality: the refs are the two SHAs and RefTemplate is not applied. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-8 | S4 green | `tests/Antiphon.Tests -> bin-c2418-s4-green/` | s4-green | `/*/*/ReviewShippedChangesTests/*` | V-13, V-15, R-1, R-3, R-4, R-5, G-10 | 10 executed, 10 passed, 0 failed, 0 skipped, exit 0. 9 from S1 green plus the gitlink method. No `[Arguments]` rows | 10 | 9 |
| CP-9 | S4 green | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2418-s4-green-rw-cp-9/` | s4-parse | `/*/*/GitHubCodeHostTests/ParseFile_reads_subproject_commit_lines` | V-14, G-10 | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. ParseFile fills both SHAs from the subproject commit lines | 1 | 1 |
| CP-10 | S5 red | `tests/Antiphon.Tests -> bin-c2418-s5-red/` | s5-red | `/*/*/ReviewShippedChangesTests/A_mapped_chart_name_and_a_kustomize_pair_are_bumps` | V-16, G-11 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the mapped chart bump equality. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-11 | S5 green | `tests/Antiphon.Tests -> bin-c2418-s5-green/` | s5-green | `/*/*/ReviewShippedChangesTests/*` | V-16, R-1, R-3, R-4, R-5, G-11 | 11 executed, 11 passed, 0 failed, 0 skipped, exit 0. 10 from S4 green plus the chart and kustomize method. No `[Arguments]` rows | 11 | 9 |
| CP-12 | S9 red | `tests/Antiphon.Tests -> bin-c2418-s9-red/` | s9-red | `/*/*/ReviewShippedChangesTests/The_section_names_rollback_and_the_other_deployment_notes` | V-21, G-14 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the rollback sentence for src/Orders/Migrations/20261101_AddOutbox.cs. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-13 | S9 green | `tests/Antiphon.Tests -> bin-c2418-s9-green/` | s9-green | `/*/*/ReviewShippedChangesTests/*` | V-21, R-1, R-3, R-4, R-5, G-14 | 14 executed, 14 passed, 0 failed, 0 skipped, exit 0. 13 from S7 green plus the deployment-notes method. No `[Arguments]` rows | 14 | 9 |
| CP-14 | S6 red | `tests/Antiphon.Tests -> bin-c2418-s6-red/` | s6-red | `/*/*/ReviewShippedChangesTests/A_workflow_hit_compares_shas_and_a_miss_does_not_compare_the_template` | V-17, G-12 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the workflow-hit compare of the scripted SHAs. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-15 | S6 green | `tests/Antiphon.Tests -> bin-c2418-s6-green/` | s6-green | `/*/*/ReviewShippedChangesTests/*` | V-17, R-1, R-3, R-4, R-5, R-6, G-12 | 13 executed, 13 passed, 0 failed, 0 skipped, exit 0. 12 from S9 green plus the workflow method. No `[Arguments]` rows | 13 | 9 |
| CP-16 | S6 green | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2418-s6-green-rw-cp-16/` | s6-runs | `/*/*/GitHubCodeHostTests/A_workflow_runs_page_maps_the_version_to_head_sha` | V-18, G-12 | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. One scripted runs page maps the version to head_sha | 1 | 1 |
| CP-17 | S7 red | `tests/Antiphon.Tests -> bin-c2418-s7-red/` | s7-red | `/*/*/ReviewShippedChangesTests/An_oci_label_compares_shas_and_a_failed_read_does_not` | V-19, G-13 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the found-SHA compare. A pass, a compile error, or zero tests is not this witness | 1 | 9 |
| CP-18 | S7 green | `tests/Antiphon.Tests -> bin-c2418-s7-green/` | s7-green | `/*/*/ReviewShippedChangesTests/*` | V-19, R-1, R-3, R-4, R-5, G-13 | 13 executed, 13 passed, 0 failed, 0 skipped, exit 0. 12 from S6 green (S9 not yet landed) plus the OCI method. No `[Arguments]` rows | 13 | 9 |
| CP-19 | S7 green | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2418-s7-green-rw-cp-19/` | s7-reg | `/*/*/ReviewImageRevisionReaderTests/A_registry_read_stays_on_the_allowlist_and_omits_the_token` | V-20, G-15 | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. The handler requests only the allowlisted host and the failure omits the token | 1 | 1 |

Direct builds stay on native `bin/` and `obj/`. The paths above are the row outputs, each ending in a forward slash. None of those directory names contains the substring `ref`. Do not pass a row-timeout flag and do not set a total-timeout directive in this section. Head mode. Start a row only when the one-minute load is under 16. The tool takes its own build slot. Do not wrap it in `build-slot`. A green red-row (CP-1, CP-3, CP-5, CP-7, CP-10, CP-12, CP-14, CP-17) is a stub. Exit 2, 3, or 4 is not the red witness. Zero tests are not the red witness.

Red and green are different commits, so they are separate commands. A reuse row shares the green command with its class row.

S1 red, then S1 green:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md --rows CP-1 --expected-source-sha <S1 red sha>`

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md --rows CP-2 --expected-source-sha <S1 green sha>`

The same pair for each later slice, with `--rows` limited to that slice. S2 is CP-3 then CP-4. S3 is CP-5 then CP-6. S4 red is CP-7; S4 green is `--rows CP-8,CP-9`. S5 is CP-10 then CP-11. S9 is CP-12 then CP-13. S6 red is CP-14; S6 green is `--rows CP-15,CP-16`. S7 red is CP-17; S7 green is `--rows CP-18,CP-19`. Do not select the whole table in one command.

Ordinary floor is the sum of EstimatedMinutes: 16 building rows at 9 and 3 reuse rows at 1 = 147 minutes, plus slot wait. That sum is the whole table, not one sitting. Per slice, paid as the commands above: S1 18, S2 18, S3 18, S4 19, S5 18, S9 18, S6 19, S7 19. Each of those is under 30 minutes. A single building row derives a row deadline of 27 minutes (`max(15, 3 × 9)`), under the 45-minute advisory. A reuse row derives 15. The whole-table derived total is `max(30, 2 × 147 + 10)` = 304 minutes. Code never selects that set. Each command's own derived total is 30 minutes: the largest green command is 10 minutes of estimates, and `max(30, 2 × 10 + 10)` = 30. Wave A pays S1, S2, and S3 in separate worktrees.

## Verification design

### Inspection

Confirmed on this tree at `6fc0692784107582ac989613012ed9a6b518a58c`.

| Body or fixture | Boundary |
|---|---|
| `ReviewShippedChanges.DetectAsync` (line 32) reads YAML only. `ResolveAsync` (line 86) caps resolved bumps at 5, then compares and diffs. `Section` (line 124) prints the ahead count and the file count, not subjects. `IsSchemaOrMigration` (line 206) orders migration lines. | V-1 through V-5, V-13, V-15, V-16, V-17, V-19, V-21, R-1, R-3, R-4, R-5. S8 stays out. |
| `ReviewIntakeSteps.DeltaAsync` (line 48) returns the classification without calling `TemplateBumpsAsync`. | V-6 through V-9, R-2. |
| `ReviewWalk.PullRequestDescriptionAsync` (line 271) already has the body. `TemplateBumpsAsync` (line 641) is the detect concatenation point. `TemplateBumpRangesAsync` (line 652) is the later resolve. `TemplateCommitsAsync` (line 606) is the deployment-repository cache and is not the S1 source list. | V-10 through V-12. S1 does not call `TemplateCommitsAsync`. |
| `GitHubCodeHost.ListCommitsAsync` (line 301) returns at most 250 and does not page. `ListDeploymentsAsync` (line 343). `ParseFile` (line 1363) drops `patch`. `ICodeHost.ListCommitsAsync` (line 104) defaults to null. | V-14, V-18, and the soak call. |
| `ScriptedCodeHost.ListCommitsAsync` (line 209) answers `RangeCommits` when there is no pull-request number. `ListDeploymentsAsync` (line 345) returns `Deployments` and does not enqueue `SourceReads`. `SourceReads` (line 259) records compare and diff only. | S1 scripts the commit list. S9 counts deployments with a test wrapper, because `SourceReads` will not show that call. |
| `ReviewShippedChangesTests` has 7 `[Test]` methods and no `[Arguments]`. `ReviewBaseMovedScopeTests` has 6. `GitHubCodeHostTests` has 19. `World` in the base-moved class is private. | Class filters above. S2 copies the walk. Do not make `World` public. |
| `AntiphonComposition` registers `AddHttpClient<GitHubCodeHost>()` at line 1844. | S7 registers the reader beside that client. |
| Base witness, one analyzer-on build then four `--no-build` filters. CP-1: 0 tests, exit 8, host 10.504 s. CP-2: 7 passed, exit 0, host 8.749 s. CP-3: 0 tests, exit 8, host 5.866 s. CP-4: 6 passed, exit 0, host 9.253 s (the OR matched only `ReviewBaseMovedScopeTests`). | Exit 8 is the method or class missing. It is not the designed red. 7 and 6 are the base greens, not the planned 9 and 8. |

### Delivery inventory

No new queue, session, or UserPrompt. The producer is `Section`, `DeltaAsync`, `LinkBumps`, `DetectAsync`, or `ResolveAsync`. The destination is the in-process scripted host or a scripted `HttpMessageHandler`. Nothing is persisted as a new row. Recovery is the existing unresolved range, or a caught `CodeHostException` that still returns the delta or the resolved comparison.

Observable receipts, by the value the test holds: section text (7-character SHA plus subject), `SourceReads` compare tuples, bump equality, the handler request host, and a `ListDeploymentsAsync` call count on a test wrapper. A 202, a saved run, or a request that was only enqueued is not a receipt here, because this change does not deliver one.

Substitutes: `ScriptedCodeHost` and `HttpMessageHandler`. There is no busy case, no already-eligible case, and no enqueue-failure case, because there is no queue. The crash substitutes are a `CodeHostException` from the commit list, a missing workflow run, and a failed registry read. Classification of every row is Unit.

### Proves it works now

Each recipe is one `[Test]`. Later variants in the same method are further cases, not further tests, so they do not raise Min. Reachability is the scripted host or the handler. Classification is Unit. The red commit's first assertion is the one named in the red row. On this base, S1 and S2 red filters select nothing (exit 8). S3 through S7 and S9 are absent until their red commits.

| ID | Recipe | Oracle |
|---|---|---|
| V-1 | `The_section_lists_commit_subjects_from_the_source_repo`. `RangeCommits` for `acme/orders` `v1.2.100`..`v1.2.150`: subject `ship the outbox`, body line `secret body line`, plus a merge `merge me`. | `ShouldContain("1111111 ship the outbox")`. Then the body and `merge me` are absent and `Merge commits omitted: 1.` is present. CP-1, then CP-2. |
| V-2 | Same method, a 41-subject list. Newest literal `newest subject`, oldest `oldest subject`. | `ShouldContain("newest subject")` and `and 1 older commit subjects.` CP-2. |
| V-3 | Same method. `AheadBy` 300, two commits returned. | `ShouldContain("Host listed 2 of 300 commits.")` CP-2. |
| V-4 | `A_commit_list_failure_keeps_the_resolved_range`. `ListCommitsFailure` throws `CodeHostException`. | `Failure` is null, `CommitListFailure` is set, the section contains `Commit subjects were not listed:`, and the comparison file is still there. CP-2. |
| V-5 | Existing `The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved`, both commit fields null. | No commit lines. See R-1. CP-2. |
| V-6 | `Delta_detects_a_bump_without_resolving_it`. Walk copied from `ReviewBaseMovedScopeTests.World` (private; copy it, do not publish it). Values file present, `pr.Increments[base]` is only `README.md`. | `ShouldContain("Shipped bumps detected: 1.")`. `SourceReads` has no compare for `acme/orders`. CP-3, then CP-4. |
| V-7 | Same method, after V-6. Call `TemplateBumpRangesAsync`. | That call compares and returns one range. CP-4. |
| V-8 | `Delta_with_no_shipped_sources_leaves_the_summary`. Then a second walk in the same method where detect throws `CodeHostException`. | `ShouldNotContain("Shipped bumps detected")` on the empty list. The throwing walk still returns a delta and still has no sentence. The second walk is not a new `[Test]`, so CP-4 stays 8. CP-4. |
| V-9 | The six `ReviewBaseMovedScopeTests` methods, unchanged. | Their existing summary assertions. CP-4. |
| V-10 | `A_three_dot_github_compare_link_is_a_bump`. Body contains `https://github.com/acme/orders/compare/v1.2.100...v1.2.150`. Red commit stubs `LinkBumps` to return empty. | Bump equality: `File` `pull request body`, `Key` `release-notes`, refs `v1.2.100`..`v1.2.150`. CP-5, then CP-6. |
| V-11 | Same method, after V-10. An `http://` link, a userinfo URL, and a sixth link. | Each yields an empty bump list. CP-6. |
| V-12 | `Template_bumps_include_the_link_and_do_not_request_it`. Walk copied from `World`. | The link bump is in the template bumps, and `SourceReads` has no read of that URL. CP-6. |
| V-13 | `A_gitlink_with_both_shas_is_a_bump_without_a_ref_template`. Modified file, both SHAs set, matching `Files`. | Bump refs are the two SHAs. `RefTemplate` is not a prefix. CP-7, then CP-8. |
| V-14 | `ParseFile_reads_subproject_commit_lines` on `GitHubCodeHostTests`. Patch has a removed `Subproject commit {40 hex}` line and an added one. | `GitLinkFromSha` and `GitLinkToSha` are those hex strings. CP-9, same green commit as CP-8. |
| V-15 | Same method as V-13, a modified file with both SHAs null. | `ShouldBeEmpty`. CP-8. |
| V-16 | `A_mapped_chart_name_and_a_kustomize_pair_are_bumps`. Chart `redis` `17.11.2` to `17.11.3` mapped to `acme/redis`, template `v{version}`. A name absent from `Repos` (`acme/unmapped`). A kustomize `images` entry with `newName` and `newTag`. | Mapped refs `v17.11.2`..`v17.11.3`. Absent name yields nothing. The kustomize pair is one bump. No outbound call. CP-10, then CP-11. |
| V-17 | `A_workflow_hit_compares_shas_and_a_miss_does_not_compare_the_template`. `Workflow` `release.yml`. One scripted head SHA for `1.2.150`. A version with no run. `Workflow` null is a later case (R-6). | The hit's `SourceReads` compare uses the scripted SHAs. The miss is unresolved, failure contains `no workflow run named`, and there is no template-ref compare. The section contains neither `Bearer` nor `Authorization`. CP-14, then CP-15. |
| V-18 | `A_workflow_runs_page_maps_the_version_to_head_sha`. One scripted runs page, handler, no socket. | `display_title`, `name`, or `head_branch` maps to `head_sha`. CP-16, same green commit as CP-15. |
| V-19 | `An_oci_label_compares_shas_and_a_failed_read_does_not`. Fake `IImageRevisionReader`. Found SHA pair, missing label, failed read. | Found pair is what `CompareAsync` receives. Missing label uses `RefTemplate`. Failed read sets failure and does not compare the template refs. CP-17, then CP-18. |
| V-20 | `A_registry_read_stays_on_the_allowlist_and_omits_the_token` on `ReviewImageRevisionReaderTests`. Allowlisted host `registry.example`. Other host `other.example`. Seeded token literal `oci-token-value`. | A request host equals `registry.example`. No request host is `other.example`. The failure string does not contain `oci-token-value`. The test reads `HttpClient.Timeout` (10 seconds, one attempt) and does not wait on it. CP-19, same green commit as CP-18. |
| V-21 | `The_section_names_rollback_and_the_other_deployment_notes`. Hand-built resolved range whose comparison path includes `src/Orders/Migrations/20261101_AddOutbox.cs`. Empty `SoakEnvironment`, then a set environment with one scripted `Deployments` entry. Counting wrapper around `ListDeploymentsAsync`. | Rollback sentence names that path. Empty soak: call count `ShouldBe(0)`. Later assertions: config keys, same build, strategy, and the soak line. A set soak expects one call and the soak line. CP-12, then CP-13. |

### Guards the regression

These ride methods that already exist, or a case inside a new method. They do not add a `[Test]`, except R-2 which is the six existing base-moved methods already inside CP-4's Min of 8.

| ID | Where | Decisive assertion |
|---|---|---|
| R-1 | Existing section method. Both commit fields null. CP-2 and every later `ReviewShippedChangesTests` green. | `ShouldNotContain("Commit subjects")` and `ShouldNotContain("Commits:")`. Code adds both lines in the S1 red commit. They pass today, because the section has no commit lines. They do not add a `[Test]`. |
| R-2 | Six `ReviewBaseMovedScopeTests` methods. CP-4 only. | Their existing assertions. An empty detect appends nothing, so the summaries stay as they are. Baseline green: 6 passed. |
| R-3 | `Only_a_modified_readable_YAML_file_with_both_values_set_gives_a_bump`. Class greens from CP-2 on. | `bumps.ShouldBeEmpty` for a quoting-only change and a one-sided value. |
| R-4 | Existing section method. | Migration path is listed, and that line's index is before `M src/Orders/Publisher.cs`. `IsSchemaOrMigration` is unchanged. |
| R-5 | `At_most_five_bumps_are_resolved_and_the_rest_are_listed`. Class greens from CP-2 on. | `SourceReads` compare count `ShouldBe(5)` with 7 ranges. |
| R-6 | A case inside the S6 method, after the hit and the miss. `Workflow` null. CP-15. | `CompareAsync` still uses the `RefTemplate` refs. |

### Guard inventory

| ID | Guard | Control |
|---|---|---|
| G-1 | D-1. Subjects come from `ListCommitsAsync` on the source refs. | PC-1 |
| G-2 | D-1. Bodies and merge subjects stay out of the list. | PC-2 |
| G-3 | D-1. Display cap 40, newest, with an older-count. | PC-3 |
| G-4 | D-1. A short host list is visible against `AheadBy`. | PC-4 |
| G-5 | D-1. A list failure is not a failed compare. | PC-5 |
| G-6 | D-1. Callers that did not ask for commits see no new lines. | PC-6 |
| G-7 | D-2. Delta detects and does not resolve. | PC-7 |
| G-8 | D-2. An empty detect adds nothing, and a `CodeHostException` from that call still returns the delta. The throw is the second walk in V-8, not its own control. | PC-8 |
| G-9 | D-3. One three-dot `https://github.com` compare link becomes a bump. An `http` URL, a userinfo URL, and the sixth link yield nothing. | PC-9 |
| G-10 | D-4. Both gitlink SHAs become the refs. A file with no SHAs is not a bump. | PC-10 |
| G-11 | D-5. A mapped chart name and a kustomize `newName`/`newTag` pair each yield one bump. An unmapped name yields none. | PC-11 |
| G-12 | D-6. A workflow hit compares SHAs. A miss is unresolved and does not compare the template refs. The section contains neither `Bearer` nor `Authorization`. The header check is a later assertion in the same method, not a second control. | PC-12 |
| G-13 | D-7. A found label compares SHAs. A missing label uses `RefTemplate`. A failed read is unresolved and does not compare the template refs. | PC-13 |
| G-14 | D-9. The rollback sentence names the migration path. Empty `SoakEnvironment` performs no `ListDeploymentsAsync`. `IsSchemaOrMigration` stays today's predicate (R-4). | PC-14 |
| G-15 | D-7 and D-10. A registry host outside `Review:Oci:AllowHosts` is not requested. The failure string does not contain the registry token. This is its own control because the allowlist is a different method from G-13's resolve branch, and one method-scoped mutation can turn only one of them red. | PC-15 |

Fifteen guards, fifteen controls, missing = 0, no control mapped twice. No control is `binding-missing`.

### Positive controls

SourceLanding Mutation, after land. Not checkpoint rows. Each control is one method through the build slot, native output, no `-o`. A build error, a fixture error, or zero tests is not a red. The defect compiles. Earlier assertions in the same method still pass. Code runs V and R. Review judges the pre-land tests. Mutation runs the controls.

```text
scripts/antiphon build-slot --label c2418-pc -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewShippedChangesTests/The_section_lists_commit_subjects_from_the_source_repo'
```

Replace the class and method for the other controls. Run one cycle at a time. Restore the source between cycles. PC-9's class is `ReviewShippedLinksTests`. PC-15's class is `ReviewImageRevisionReaderTests`. PC-7 and PC-8 use `ReviewShippedDeltaDetectionTests`.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | In `ResolveAsync`, skip `ListCommitsAsync`. `Commits` stays null. | `The_section_lists_commit_subjects_from_the_source_repo`. `ShouldContain("1111111 ship the outbox")`. |
| PC-2 | Print `Message` instead of `Subject` for non-merges. Still skip merges. | Same method. `ShouldNotContain("secret body line")`. The `1111111 ship the outbox` assertion still passes. |
| PC-3 | `Take(40)` instead of `TakeLast(40)`. | Same method, the 41-list. `ShouldContain("newest subject")`. The two-commit case still passes. |
| PC-4 | Omit the host-listed line. | Same method. `ShouldContain("Host listed 2 of 300 commits.")`. |
| PC-5 | On a list `CodeHostException`, set `ShippedRange.Failure` and leave `CommitListFailure` null. | `A_commit_list_failure_keeps_the_resolved_range`. `Failure.ShouldBeNull()`. |
| PC-6 | When both commit fields are null, append `Commit subjects: none.` | `The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved`. The new `ShouldNotContain("Commit subjects")`. |
| PC-7 | `DeltaAsync` also calls `TemplateBumpRangesAsync` and still appends the summary. | `Delta_detects_a_bump_without_resolving_it`. `SourceReads` contains a compare for `acme/orders`. The summary assertion still passes. |
| PC-8 | Append `Shipped bumps detected: 0.` when the list is empty. | `Delta_with_no_shipped_sources_leaves_the_summary`. `ShouldNotContain("Shipped bumps detected")`. |
| PC-9 | Drop the `https` scheme check, so `http://` is accepted. | `A_three_dot_github_compare_link_is_a_bump`. The good-link equality passes. The `http` body was required to yield an empty list and does not. |
| PC-10 | Ignore the gitlink SHAs and keep the YAML read. The gitlink file has no YAML version, so no bump. | `A_gitlink_with_both_shas_is_a_bump_without_a_ref_template`. The bump equality (refs are the two SHAs, no `RefTemplate` prefix). The null-SHA `ShouldBeEmpty` is a later variant. |
| PC-11 | Emit a bump for a name absent from `Repos` (`acme/unmapped`). | `A_mapped_chart_name_and_a_kustomize_pair_are_bumps`. The mapped chart assertion passes. The absent name was required to yield nothing and does not. |
| PC-12 | On no workflow run, `CompareAsync` the `RefTemplate` refs. | `A_workflow_hit_compares_shas_and_a_miss_does_not_compare_the_template`. The hit assertion passes. The miss was required to stay unresolved (`no workflow run named`) with no template-ref compare. |
| PC-13 | A failed registry read falls through to `RefTemplate`. | `An_oci_label_compares_shas_and_a_failed_read_does_not`. The found-SHA and missing-label cases pass. The failed pair was required to set failure and not compare the template refs. |
| PC-14 | Call `ListDeploymentsAsync` even when `SoakEnvironment` is empty. | `The_section_names_rollback_and_the_other_deployment_notes`. The rollback sentence still passes. The call counter `ShouldBe(0)` fails. |
| PC-15 | Drop the allowlist and request `other.example`. | `A_registry_read_stays_on_the_allowlist_and_omits_the_token`. A request host is `other.example`. The next assertion, `ShouldNotContain("oci-token-value")`, is the token half of the same method. |

### Out of scope

- S8 and D-8. No checkpoint row. `*.csproj` and lock files stay with #222 and #232.
- `ReviewService` and `ReviewThreadVerdicts`. CARD-2154 has landed. No slice edits them.
- CARD-2184 ProxyAnchor files and the `ProxyAnchor` row in `getting-started.md`.
- `scripts/lib/Antiphon.Nightly/CodexImageQualification.cs`.
- `IShippedResolver` (D-11). `ResolveAsync` stays the only resolver.
- An enterprise host derived from the API root, two-dot compare links, and release-tag URLs (D-3).
- A contents API or `git ls-tree` for gitlinks. `LocalGitCodeHost` gitlink SHAs in this slice (D-4).
- The package-graph union, a new seed, and folding deployment notes into `NormalReason` (D-8, D-9).
- Session input, a queue, or a UserPrompt transcript. This change delivers none of them.
- A real socket. Handler tests assert the configured timeout. They do not sleep for 10 seconds.
- Edits to `ReviewEndToEndApiTests.ShippedChanges` or `ReviewShippedRangeSelectionTests`.
- G-16 or G-17. The workflow header and the registry token are later assertions inside PC-12 and PC-15.

### Existing tests affected

No migration, public HTTP DTO, route, operation label, remote script, or statement budget. `CodeHostChangedFile` is an application record; the CARD-1782 public-DTO row does not apply. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it.

`ReviewShippedChangesTests` gains the new methods named above. The seven existing methods stay. S1 adds two `ShouldNotContain` lines to `The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved` and does not add a `[Test]` for them. `ReviewEndToEndApiTests.ShippedChanges` is Integration and is not edited. Its `RangeCommits` is empty, so `ListCommitsAsync` returns null and the section gains no commit lines. Do not edit that fixture to keep it green. `ReviewBaseMovedScopeTests` is not edited; CP-4 runs its six methods. `ReviewShippedRangeSelectionTests` (nine methods) is not a row. S4 and S6 each add one method to `GitHubCodeHostTests` and do not select the other nineteen. Neighbours not edited: `ReviewPackageSources`, `ReviewDependencyGraph`, `ReviewService`, `ReviewThreadVerdicts`, `ReviewThreadSync`.

The closed checkpoint list is the table under the single checkpoints heading above. This section does not add another one.

### Cost

- Ordinary V/R floor (Code) = 147 minutes, the sum of EstimatedMinutes. Sixteen building rows at 9 and three reuse rows at 1. Per slice: S1 18, S2 18, S3 18, S4 19, S5 18, S9 18, S6 19, S7 19. Each slice is under 30 minutes, so the ordinary floor does not open a Debug task. Slot wait is outside the 147 (CARD-1531). The sample is n=1, provisional (CARD-1563): one cold analyzer-on build, MSBuild 484.54 s, plus the slowest closed host, 9.253 s. EstimatedMinutes 9 is `ceil(484.54/60 + 9.253/60)`. Checkpoint compiles run with analyzers off, so 484.54 s is an upper bound, not a p95.
- The 2× allowance is `[Timeout(20_000)]` on each new method (2× the 9.253 s host, taken as an upper bound on one test) and the importer row deadline `max(15, 3 × EstimatedMinutes)`: 27 minutes for a building row, 15 for a reuse row. Both are under the 45-minute advisory. No `[Timeout]` is added to a method that already exists. New methods take a `CancellationToken` (TUnit0015).
- Do not set a total-timeout directive. The whole-table derived total is `max(30, 2 × 147 + 10)` = 304 minutes, and selecting every row is the selection Code must not make. Each slice command derives 30 minutes.
- Mutation floor is 15 controls × (9 minute red build + 9 minute green build) = 270 minutes, provisional. The incremental compile was not measured, so this counts a cold build on each half. Run one cycle at a time (about 18 minutes). A sitting of all fifteen is past 30 minutes. Method scope does not save the compile when the mutant edits `ReviewShippedChanges.cs`. The saving is the other methods' body time.
- Code verification total is the slice the dispatch runs, 18 or 19 minutes. The post-land total for one slice plus its controls depends on how many of the 15 controls that slice owns. The plan total, ordinary plus every control, is 147 + 270 = 417 minutes, estimated, and it is not one sitting.
- R10. Each new test starts 0 child processes. `ScriptedCodeHost` and `HttpMessageHandler` are in process. No per-test git, dotnet, or CLI start. No `ParallelLimiter`. The handler test asserts `HttpClient.Timeout` and does not wait on the 10 second product timeout, so pass/fail does not depend on host speed. No seam is missing. No budget gap sends this back to Plan. Phase recording: the checkpoint row reports the compile; admission wait is slot time; the test body is the scripted host. Container, migration, and snapshot phases do not apply. Unattributed body time stays remainder until the row `report.json` records per-test durations. The base filters did not extract per-test durations (n=1).
- guards=15, mapped=15, missing=0, duplicate PC maps=0. All fifteen controls are specified above. Mutation runs them. Code runs V and R.
