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

CARD-2154 is in review on `ReviewService` / `ReviewThreadVerdicts` (`ReviewService.cs` around the `ApplyAsync` call, `ReviewThreadVerdicts.cs`). No slice here edits those files. Do not dispatch a slice into thread verdicts while that merge is in flight.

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

### S5. Chart.yaml and kustomize names. Medium. After S4, or after S1 if S4 is not in flight. Not parallel with S4.

Files: `ReviewPolicySettings.cs` (`ReviewShippedNamedSource`), `ReviewShippedChanges.DetectAsync`, new fixtures in `ReviewShippedChangesTests`. Red: a `Chart.yaml` with `redis` `17.11.2` to `17.11.3` mapped to `acme/redis` and `RefTemplate` `v{version}` yields `v17.11.2`..`v17.11.3`, and a second dependency whose name is absent from `Repos` yields nothing. A kustomize `images` entry uses `newName` plus `newTag`. No outbound call in the test. The red commit adds the settings type and a detect call that returns empty until the parser exists.

### S6. CI build lookup. Medium. After S1. Not parallel with S1 or S7.

Files: `ICodeHost.WorkflowHeadShaAsync` with a null default, `GitHubCodeHost`, `ScriptedCodeHost`, `ReviewShippedSource.Workflow`, `ResolveAsync`, `GitHubCodeHostTests` for one scripted runs page (handler, no network), `ReviewShippedChangesTests` for the resolve branch. Red: `Workflow` `release.yml` and a scripted head SHA for `1.2.150` make `CompareAsync` use the SHAs, and a version with no run is an unresolved range whose failure contains `no workflow run named`. The section does not contain `Bearer` or `Authorization`. Default hosts still compare `RefTemplate` refs.

### S7. OCI revision label. Medium-large. After S1. Not parallel with S6.

Files: `IImageRevisionReader` in Application, implementation in `server/Infrastructure/Review`, registration beside `AddHttpClient<GitHubCodeHost>` in `server/Composition/AntiphonComposition.cs` (line 1843), `Review:Oci` settings, a branch in `ResolveAsync`, tests with a fake reader and a handler test for allowlist, timeout, and token absence from the failure string. Red: a found pair of SHAs is what `CompareAsync` receives; a missing label uses `RefTemplate`; a failed read is unresolved and does not compare the template refs. The handler test asserts the request host is the allowlisted registry and that a token value seeded in settings is absent from the range failure.

### S8. csproj and lock files. Held. No Code dispatch.

D-8 is the hold. No checkpoint row. No files.

### S9. Deployment notes. Medium. After S1. Not parallel with S1, S4, or S5.

Files: `ReviewShippedChanges.Section` and `DetectAsync`, init-only key lists on `ShippedBump`, `SoakEnvironment` on `ReviewShippedSource`, `ReviewShippedChangesTests`. Five notes, one slice, because they share `Section`. Red starts with the rollback sentence for `src/Orders/Migrations/20261101_AddOutbox.cs` on a hand-built resolved range. The other four notes are assertions in that method after the first, plus a scripted `Deployments` entry for the soak line. `IsSchemaOrMigration` and `NormalReason` are unchanged. SEED-0003 is not edited. `SoakEnvironment` empty performs no `ListDeploymentsAsync`.

### Dispatch waves

| Wave | Slices | Parallel | Lands without |
|---|---|---|---|
| A | S1, S2, S3 | Yes. Three source areas. | S4–S9 |
| B | S4 | Alone on `ReviewShippedChanges.cs` | S5, S6, S7, S9 |
| C | S5 and S9, one at a time | No. Same file. | S6, S7 |
| D | S6, then S7 | No. Both edit `ResolveAsync`. | — |

S8 is not in a wave. S2 and S3 do not depend on S1's subjects. S9's notes render when the commit block is absent, so the behavior does not depend on S1. The file conflict is why S9 waits until S1 has landed.

## Existing tests affected

No migration, public HTTP DTO, route, operation label, remote script, or statement budget. CARD-1782 has nothing to add for those kinds. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it.

`ReviewShippedChangesTests` has seven `[Test]` methods and no `[Arguments]`. S1 adds two. The seven stay green: a range with `Commits` null and `CommitListFailure` null gains no commit lines (`The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved`).

`ReviewEndToEndApiTests.ShippedChanges` is Integration. S1 does not edit it. The pack assertions are `ShouldContain` on the summary line and on `## Shipped changes`. The scripted host's `RangeCommits` is empty, so `ListCommitsAsync` returns null and the section gains no commit lines. S2 may detect during delta because that fixture has the values file. The test does not assert the delta summary. Do not edit the fixture to keep it green, and do not remove the migration from it.

`ReviewBaseMovedScopeTests` has six `[Test]` methods and no `[Arguments]`. S2's empty-list path appends nothing. The class is in CP-4 because `DeltaAsync` is the method those tests call.

`ReviewShippedRangeSelectionTests` (nine methods) is not edited by S1 or S2 and is not a checkpoint row here.

Neighbours not edited by S1 or S2: `GitHubCodeHostTests`, `ReviewPackageSources`, `ReviewDependencyGraph`, `ReviewService`, `ReviewThreadVerdicts`, `ReviewThreadSync`.

## Performance budget

Closed selection for this plan stage is CP-1 through CP-4 below. Project `tests/Antiphon.Tests` only. Category Unit. No sibling project, no AppHost, no container, no migration, no network, no process spawn. `ScriptedCodeHost` is in process. There is no per-test setup owner and no shared fixture. Data preparation, host startup, snapshot restore, and teardown beyond the test host do not apply. No new `[Timeout]`. No `ParallelLimiter`.

This dispatch did not remeasure the compile. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: 217 seconds after a one-line test edit on that investigation's desktop, not a p95 of this host. Checkpoint inner-loop builds print analyzers off. Execution of these in-memory cases is treated as under a minute on top of the compile. EstimatedMinutes 8 on a red row is about twice that 217-second sample. EstimatedMinutes 10 on a green row is that compile plus the class. Provisional until CP-1 records a receipt. Slot wait and BUILD SLOT time stay outside those minutes. The importer's derived row timeout is `max(15, 3 * EstimatedMinutes)`: 24, 30, 24, and 30 minutes. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Production cost, not the test budget. S1 adds at most one compare GET per resolved bump, and the cap stays `MaxResolvedBumps` 5. S2 adds one pull-request file list and the YAML reads `DetectAsync` already performs, moved earlier in the run, for a repository that has `ShippedSources`. It adds no compare. S6 adds at most two workflow GETs per such bump. S7 adds at most two registry reads per such bump, 10 seconds each. S9 soak adds one deployments list per bump only when `SoakEnvironment` is set.

Phases for CP-1 through CP-4: build is the row's compile, reported by the checkpoint tool outside the test body. Admission wait is slot time, outside EstimatedMinutes. The test body is the scripted host and the assertions. No container start, no migration, no snapshot.

Later slices S3 through S7 and S9 are the same Unit shape. TestDesign adds their rows to the table below and sets their minutes from the same rule. An OCI or GitHub handler test stays on a scripted `HttpMessageHandler`. It opens no socket.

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

- G-1: D-1. Subjects come from `ListCommitsAsync` on the source refs. V-1.
- G-2: D-1. Bodies and merge subjects stay out of the list. V-1.
- G-3: D-1. Display cap 40, newest, with an older-count. V-2.
- G-4: D-1. A short host list is visible against `AheadBy`. V-3.
- G-5: D-1. A list failure is not a failed compare. V-4.
- G-6: D-1. Callers that did not ask for commits see no new lines. V-5.
- G-7: D-2. Delta detects and does not resolve. V-6, V-7.
- G-8: D-2. An empty detect adds nothing. V-8, V-9.

Guards for later slices, assertion named, row added by TestDesign:

- G-9: D-3. One three-dot `https://github.com` compare link becomes a bump. A `http` URL, a userinfo URL, and the sixth link do not. `ReviewShippedLinksTests`.
- G-10: D-4. Both gitlink SHAs become the refs. A file with no SHAs is not a bump. `ReviewShippedChangesTests` gitlink method.
- G-11: D-5. A mapped chart name and a kustomize `newName`/`newTag` pair each yield one bump. An unmapped name yields none. `ReviewShippedChangesTests` named-source method.
- G-12: D-6. A workflow hit compares SHAs. A miss is unresolved and does not compare the template refs. The failure text has no token. `ReviewShippedChangesTests` workflow method.
- G-13: D-7. A found label compares SHAs. A missing label uses `RefTemplate`. A failed read is unresolved. The request host is allowlisted. `ReviewShippedChangesTests` plus the handler test.
- G-14: D-9. The rollback sentence names the migration path. Empty `SoakEnvironment` does not call `ListDeploymentsAsync`. `IsSchemaOrMigration` is still the predicate it is today. `ReviewShippedChangesTests` notes method.

G-1 through G-8 are the S1 and S2 set. G-9 through G-14 have no checkpoint row until TestDesign adds one. Positive controls for all fourteen stay unbound until that design. Binding is required after Code. Classification of an unbound control is `higher-tier-required` with reason `binding-missing`.

## Checkpoints

Code runs each slice's red row on the red commit and its green row on the green commit, through the checkpoint tool in the assigned worktree, `--expected-source-sha` set to that commit. Lane is Unit. One isolated build per build cell. S1 and S2 are the closed rows. TestDesign adds S3, S4, S5, S6, S7, and S9 rows to this same table and does not add a second `### Checkpoints` heading. S8 has no row.

`ReviewShippedChangesTests*` matches `ReviewShippedChangesTests` only. `ReviewShippedDeltaDetectionTests*` and `ReviewBaseMovedScopeTests*` match those classes only. No other class on this base has either prefix. The CP-4 operands are parenthesized and each ends with `*`. The pipe in that cell is escaped for the importer.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 red | `tests/Antiphon.Tests -> bin-c2418-s1-red/` | s1-red | `/*/*/ReviewShippedChangesTests/The_section_lists_commit_subjects_from_the_source_repo` | V-1, G-1 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `ShouldContain("1111111 ship the outbox")` and the section does not contain that subject. A pass, a compile error, or zero tests is not this witness | 1 | 8 |
| CP-2 | S1 green | `tests/Antiphon.Tests -> bin-c2418-s1-green/` | s1-green | `/*/*/ReviewShippedChangesTests/*` | V-1, V-2, V-3, V-4, V-5, G-1, G-2, G-3, G-4, G-5, G-6 | 9 executed, 9 passed, 0 failed, 0 skipped, exit 0. 7 existing methods plus the subject method and the list-failure method. No `[Arguments]` rows | 9 | 10 |
| CP-3 | S2 red | `tests/Antiphon.Tests -> bin-c2418-s2-red/` | s2-red | `/*/*/ReviewShippedDeltaDetectionTests/Delta_detects_a_bump_without_resolving_it` | V-6, G-7 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `ShouldContain("Shipped bumps detected: 1.")`. A pass, a compile error, or zero tests is not this witness | 1 | 8 |
| CP-4 | S2 green | `tests/Antiphon.Tests -> bin-c2418-s2-green/` | s2-green | `/*/*/(ReviewShippedDeltaDetectionTests*)\|(ReviewBaseMovedScopeTests*)/*` | V-6, V-7, V-8, V-9, G-7, G-8 | 8 executed, 8 passed, 0 failed, 0 skipped, exit 0. 2 on `ReviewShippedDeltaDetectionTests` and 6 on `ReviewBaseMovedScopeTests`. No `[Arguments]` rows. Classification Unit | 8 | 10 |

Direct builds stay on native `bin/` and `obj/`. The paths above are the row outputs, each ending in a forward slash. Do not pass `--row-timeout` or `totalTimeoutMinutes`. Head mode. Start a row only when the one-minute load is under 16. The tool takes its own build slot. Do not wrap it in `build-slot`. A green CP-1 or CP-3 is a stub.

Code runs:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md --rows CP-1 --expected-source-sha <S1 red sha>`

and the matching command for CP-2, CP-3, and CP-4 on their commits. CP-1 and CP-3 exit 1 because the named assertion fails. Exit 2, 3, or 4 is not that witness.

Ordinary floor for the closed rows is 8 + 10 + 8 + 10 = 36 minutes estimated, plus slot wait. Each row is under 30 minutes. S1's two rows are 18 minutes. S2's two rows are 18 minutes. A parallel Wave A dispatch pays those separately, one worktree each, one build at a time inside the worktree.
