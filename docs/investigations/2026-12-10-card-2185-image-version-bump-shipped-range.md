# CARD-2185: image and version bump PRs versus origin/master

Date: 2026-12-10. Stage: Investigate (read-only comparison with master). Compared ref: `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`origin/master` after `git fetch origin master`). Card: CARD-2185, InProgress, external GitHub issue #95 (still open, label `status:review`). No code change, no test run.

## Verdict: partly met, do not close Done

A first slice landed on 2026-11-30 and follow-ups through 2026-12-01 are ancestors of master. With `ShippedSources` configured, a changed YAML value becomes a bump, a ref template maps it to another repo, and the packs step adds that compare range to every pack and to the packs summary. The issue's own 2026-11-30 note of what was not built is still accurate on this master: the docs at `docs/features/012-review-engine/getting-started.md:2467-2469` still say OCI and CI resolvers, a separate check selection for the range, and deployment-specific checks are not built.

The original incident (a one-line image bump, categorise and select ran, the source range was invisible) is only covered when the repo configures `ShippedSources` and the PR takes the normal path. An unconfigured repo, a non-YAML bump, and a bump that simple-change accepts still review the one line.

## What landed

| Commit | Date | What |
|---|---|---|
| `057b95b8a1055debf54cac208ad26f83025df217` | 2026-11-30 | First slice: detect, resolve, pack section, summary note |
| `9fd0deaad7fd4c2c9166c976f09c54fa500743d8` | 2026-12-01 | Tests for BuildPacks, ResolveAsync, and the cap |
| `ccdf540b5fd136f2797f11994ae549b7dd17ce69` | 2026-12-01 | Cap of five, skip same-text changes, diff at the compare path |
| `1490fabfe9ebe7f0e5554c60fae58c999da9b180` | 2026-12-01 | Summary newlines |
| `2058869605065ba6e38646dec0f66f6ea4ab66f6` | 2026-12-01 | Docs: cap, and simple-change versus shipped |
| `3e83d8bf52f9a04f958ef8701076f7b78e0cb363` | 2026-12-01 | YAML past the depth or node cap is skipped |

`git merge-base --is-ancestor` holds for `057b95b8` against `8682a512`. No later commit on master changes `server/Application/Review/ReviewShippedChanges.cs` (last touch `1490fabfe9`).

Adjacent, not this card: GitHub #222 (`d08f69d9bf`, `server/Application/Review/ReviewDependencyGraph.cs`) puts a dependency graph of `.csproj` and lock files into the pack. It does not map a package version to a source-repo compare range.

## Acceptance points

### 1. Detect version bumps — partial

Met for a configured YAML key on a modified file. `ReviewShippedSource` (`server/Application/Settings/ReviewPolicySettings.cs:932-948`) is files, dotted YAML keys, source repo, and a ref template. `ReviewShippedChanges.DetectAsync` (`server/Application/Review/ReviewShippedChanges.cs:32-70`) reads modified files that match, parses both sides with `ReviewSimpleChange.ChangedValues` (YAML only, `ReviewSimpleChange.cs:283-290`), and keeps a key whose text changed. Helm `image.tag` is the tested case (`tests/Antiphon.Tests/Review/ReviewShippedChangesTests.cs:27-40`). Chart.yaml and a kustomize `images:` list are YAML, so the same walker sees them only when that file and key are listed. There is no built-in chart or kustomize recognizer.

Open:

- Detection is not in the delta step. `ReviewIntakeSteps.DeltaAsync` (`server/Application/Review/Execution/ReviewIntakeSteps.cs:47-114`) records scope and rechecks findings. Bumps are read when packs are built (`ReviewSelectionSteps.ShippedRangesAsync`, `server/Application/Review/Execution/ReviewSelectionSteps.cs:705-717`) and when a state template asks `bump.detected()` (`ReviewStateTemplate.cs:192-193`).
- Nothing is detected when `ShippedSources` is empty (`ReviewSelectionSteps.cs:708-710`). The property is optional (`ReviewPolicySettings.cs:194`).
- `*.csproj`, lock files, and submodule gitlinks are not read. Non-YAML throws and the file is skipped (`ReviewShippedChanges.cs:51-53`; test at `ReviewShippedChangesTests.cs:93-116`).
- A key present on only one side is not a bump (`ReviewShippedChanges.cs:59`).

### 2. Resolve the source range — partial

Met for one resolver: `RefTemplate` replaces `{version}` (`ReviewShippedChanges.cs:63-65`), then `ResolveAsync` (`ReviewShippedChanges.cs:86-121`) calls the code host `CompareAsync` and `GetDiffAsync` on `SourceRepo`. A missing route or a missing ref is `source range not resolved` plus the host message (`ReviewShippedChanges.cs:19-21`). At most five bumps are resolved (`MaxResolvedBumps`, line 77).

Open: no OCI label resolver (`org.opencontainers.image.revision`), no CI build lookup, and no release-notes link in the PR body. Those strings do not appear in the review shipped-changes path. The getting-started note at lines 2467-2469 still says the OCI and CI resolvers are not built.

### 3. Review the range as context — partial

Met on the normal path, when sources are configured. `BuildPacksAsync` appends `ReviewShippedChanges.Section` to every pack (`ReviewSelectionSteps.cs:414-418`). The section (`ReviewShippedChanges.cs:123-176`) has the commit count (`AheadBy`), files with migration and schema paths first (`IsSchemaOrMigration`, lines 186-189: `/migrations/`, `.sql`, `.proto`, or a path containing `schema`), and the diff inside a share of `DiffWindowChars`. It tells the reviewer to anchor on the bumped line and put the real repo, file, and line in the body (lines 129-130). The end-to-end witness is `ReviewEndToEndApiTests.ShippedChanges.cs:58-74`. Proxy threads for a finding outside the deployment PR's own diff are GitHub #93 (`ReviewProxyAnchor`, `getting-started.md` ProxyAnchor row), a separate mechanism.

Open:

- There is no commit list. `CodeHostComparison` (`server/Application/Interfaces/ICodeHost.cs:369-375`) carries counts and files, not commits, and the section never calls `ListCommitsAsync`.
- Config keys added or removed are not called out. They appear only if they fall inside the diff window.
- Checks are selected from the PR's own files and diff (`SelectChecksAsync`, `ReviewSelectionSteps.cs:117-144`) before the section is appended. The range's files are not trigger inputs. `SEED-0003` (`server/Application/Review/Checks/Seed/data/SEED-0003.md:7`) matches the PR's migration globs or the `persistent-data` tag, not files that exist only in the source repo.
- A simple-change acceptance never reaches packs. The default graph sends `simple-change[simple]` to `needs-human-approval` (`server/Application/Review/Workflows/pr-review.yaml:45-50`). Docs tell operators to keep `ShippedSources` keys out of simple-change rules (`getting-started.md:2465-2467`). The owner's 2026-11-30 comment on #95 says the opposite: a bump is simple only when the resolved range shows nothing risky.

### 4. Deployment-specific checks — open

No check covers migrations and rollback compatibility of a shipped range, config keys added or removed, other services pinned to the same build, deployment strategy and downtime, or a soak in a lower environment. The seed set is the seven general checks. `IsSchemaOrMigration` only orders file lines in the pack. The getting-started note at line 2469 still says deployment-specific checks are not built.

### 5. Show it on the run — met

`ShippedRange.Note` (`ReviewShippedChanges.cs:19-21`) is `reviewed bump 1.2.100 -> 1.2.150 = acme/orders v1.2.100..v1.2.150 (12 commits, 2 files)`, or `bump <from> -> <to> in <file>: source range not resolved (<failure>)`. `Notes` (`ReviewShippedChanges.cs:179-184`) is appended to the packs summary (`ReviewSelectionSteps.cs:511`). The same text is the `bump.source_range()` template slot (`ReviewStateTemplate.cs:194-195`). The arrow is `->`, and the line adds the repo, the refs, and the file count. Bumps past the cap of five are a separate "not resolved (over the cap)" line, not a resolver failure.

## In-flight overlap

The remaining work is `ReviewShippedChanges`, `ReviewSelectionSteps.SelectChecksAsync` and `BuildPacksAsync`, the simple-change edge in `pr-review.yaml` / `ReviewIntakeSteps.SimpleChangeAsync`, and `ReviewShippedSource`. A new deployment check is a seed markdown under `server/Application/Review/Checks/Seed/`; the server project already embeds `Seed\**\*.md` (`server/Antiphon.Server.csproj:53-55`), so `ReviewCheckCatalogue` and `ReviewCheckParser` stay as they are unless a check needs new front matter.

No overlap with `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, or `FileConventions`. `ICodeHost` already has compare, diff, file read, and commit list. The open resolvers can use those.

## Recommended slice

One plan, then a first code slice that uses the resolver already on master: feed the resolved range's files and diff into check selection, and do not take the simple edge when that range contains a migration or schema path. That is the incident (select ran on the one line) and the owner's #95 comment. Size: one Code task. Leave OCI, CI, and release-notes resolvers, `csproj` / lock / submodule detection, and the deployment-check set as later slices in that plan.

## Not done, noted

Select and the simple fast path still ignore the resolved range; OCI, CI, and release-notes resolvers, non-YAML detection, and deployment checks are unbuilt.

## Uncertainties

- No live deploy PR was re-run. The comparison is the source and tests at `8682a512`.
- Whether any production repo sets `ShippedSources` is outside this tree. The code default detects nothing.
- Chart.yaml and kustomize detection via a hand-written `ShippedSources` entry is inferred from the YAML walker. No test names those files.
