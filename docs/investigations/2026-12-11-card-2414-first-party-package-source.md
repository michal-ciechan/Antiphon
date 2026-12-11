# CARD-2414: reviewers and verify still cannot read first-party package source (investigation, 2026-12-11)

Investigate stage, task a2fb6936. Read-only against fetched `origin/master`
`faa3f3c86d876397bf82ee0749671d26d1629788` (the brief named
`8682a5129e4af9c3f72847bf07b6458f398c0d34`, which is an ancestor, 51 commits
behind this tip). GitHub issue #232 is open, labelled `enhancement` and
`status:backlog`, and its body matches the card. No comment was posted.

## Verdict

**The gap is still open. The card cannot close Done.** All three asks are unmet
on this tip. Next stage is plan.

The mechanism is the same one the issue records. A reviewer and the facts
verifier can read the reviewed repository, plus a text section of resolved
package versions (GitHub #222, landed). They are never given the source of a
first-party package at that version, so a finding about that package's behaviour
still has nothing the verifier can score as fact.

## Acceptance

| Ask | On `faa3f3c86d` | Evidence |
|---|---|---|
| 1. `Review:PackageSources:<n>:{IdPrefix,Repo,TagPattern}`, resolved with the #222 graph | **Open** | `ReviewSettings` ends at `Providers`. No package-id mapping exists. #222 stores id and version only. |
| 2. Read-only checkout or on-demand read of that repo at the resolved version, for reviewers whose checks mention the package or whose pack references its types, and the same files as verify context units (like #211 producers) | **Open** | The checkout, the CLI tools, and the API tools are the reviewed repo only. Verify units and producer units are files of that same repo. #222 adds a version section, not files. |
| 3. When no tag matches, the package's release notes or the commit log from the resolved version to the newest | **Open** | The graph renderer emits versions, ranges, diamond splits and framework gaps. A #95 ref miss is one failure sentence. Nothing reads release notes or a version-to-newest log. |

## 1. Mapping (open)

`ReviewSettings` (`server/Application/Settings/ReviewDecisionSettings.cs:527-723`)
has no `PackageSources` list. Its last property is `Providers` (line 722), added
by `b89606af286b60b7092ef3a60609101dcdb1f97a` (GitHub #152). A repo-wide search
for `PackageSources`, `IdPrefix` and `TagPattern` in review settings finds nothing
of this shape.

Two neighbours are a different mapping:

- `ReviewSourceSettings` (`ReviewDecisionSettings.cs:747-773`, GitHub #67 / #119)
  pins an external repo as checks or reviewer instructions. Modes are `checks`,
  `instructions` and `watch`. It is not keyed by package id and it is not read
  at a resolved package version.
- `ReviewShippedSource` (`server/Application/Settings/ReviewPolicySettings.cs:932-948`,
  GitHub #95) maps a changed YAML key in a deployment file to `SourceRepo` plus
  a `RefTemplate`. It does not match a NuGet package id.

`ResolvedPackage` is `Id`, `Version`, `Direct`, `Requested`, `Dependencies` and
`UncoveredAsset` (`server/Application/Review/ReviewDependencyGraph.cs:9-16`).
There is no repo and no tag. `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b` ("put the
resolved dependency graph in the pack and the verifier (#222)") is the commit
that closed that issue, and it is on this master.

## 2. Checkout and verify units (open)

The one-shot checkout is one repository at the reviewed head.
`IReviewCheckout.AddAsync` cuts a detached worktree of `repoPath` at `headSha`
(`server/Application/Interfaces/IClaudeCli.cs:153-167`). `GitReviewCheckout`
does `git worktree add --detach <directory> <headSha>` after fetching that PR
(`server/Infrastructure/Review/ClaudeCliProcess.cs:488-544`).

CLI reviewers get `Read`, `Grep` and `Glob` and that directory
(`server/Application/Review/CliReviewAgentRunner.cs:19-22`, `:46-47`). API
reviewers are refused anything outside that checkout: absolute paths, `..` and
`.git` (`server/Application/Review/ReviewApiTools.cs:9-16`, `Resolve` at
`:84-105`), from `c19fad89c85a3c4668b7159b6dd52ad04245f511` (GitHub #173).

Verify context is the same repo. `ReviewVerifyUnits.BuildAsync` reads each
changed or related path with `host.ReadFileAsync(target, range.HeadSha, path)`
(`server/Application/Review/ReviewVerifyUnits.cs:93-101`,
`583ca31c34ee4da5aa88677603128b3b459d6dbd`, GitHub #107). `ICodeHost.ReadFileAsync`
is a file of that target at that SHA (`server/Application/Interfaces/ICodeHost.cs:64-65`).

GitHub #211's producer units are writers inside that tree, not package source.
The facts verifier attaches them as `producers.{candidate}` and, when a manifest
changed, the #222 text as `dependency-graph`
(`server/Application/Review/Execution/ReviewReviewSteps.cs:980-982` and
`:998-1033`; producers from `4ad8481ffb02ec827bbc912cabbacc5a4528ba85`). There
is no package-source input.

The pack receives the graph as text, not as files. `BuildPacks` appends
`dependency.Section` to the shared prefix
(`server/Application/Review/Execution/ReviewSelectionSteps.cs:429-435`, same
`d08f69d9bf5` commit). The section is titled "Dependency graph" and says
"Resolved package versions" (`ReviewDependencyGraph.cs:129-132`), then version
diffs, shared ranges, diamond splits and target-framework gaps (`:184-265`).

The sandboxed restore that produces those versions keeps only `project.assets.json`
and deletes the temp directory, including the package cache
(`server/Application/Review/NuGetSandboxRestore.cs:126-143`, same commit). The
reviewer is not pointed at it.

GitHub #95 does not fill this ask. It runs only when a configured deployment key
changes, and it pastes a bounded compare diff into the pack
(`ReviewShippedChanges.cs:24-29`, `:123-158`, introduced by
`057b95b8a1055debf54cac208ad26f83025df217`). The incident on the card is a
package already referenced from `Program.cs` outside the diff. That is not a
deployment-key bump, so #95 does not fire, and even when it does the reviewer
never gets a checkout and verify never gets those files as context units.

## 3. No-tag fallback (open)

`ReviewDependencyGraph.Render` has no release-notes or commit-log branch. A
search of `server/Application/Review` for release notes and changelogs hits
only the nuspec comment on a dependency range (`ReviewDependencyGraph.cs:17`).

When #95 cannot resolve a ref it writes `Source range not resolved: {message}`
and continues (`ReviewShippedChanges.cs:138-141`). That sentence is not the
package's release notes and not the log from the resolved version to the newest.

## Why the verifier drops the finding

Reconstructed from the issue's stored eval (engine `3e309545f3d332a69e986adc21e48a98eb844896`)
and from this tip, which still has the same binding.

The facts question is "probability that the described behaviour and trigger
exist at the reviewed head", scored from the diff, ranked head units, #211
producer units and, when a manifest changed, the version graph
(`ReviewReviewSteps.cs:1004-1033`). None of those inputs contain the package's
`OnTokenValidated` body. A finding that says the package rejects the token is
therefore outside the evidence, which is the drop the issue quotes ("the
rejection itself rests on unverified behaviour in [the package]"). The issue's
table is the stored reproduction: live checks raised it 0 of 3; a new check
raised it and verify kept it 0 of 1, then 1 of 3. This pass did not re-run that
eval.

## Adjacent work that does not close the card

- GitHub #222, closed by `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b`: resolved
  versions in the pack and the verifier. The issue itself says this is versions,
  not source.
- GitHub #211, `4ad8481ffb02ec827bbc912cabbacc5a4528ba85`: in-repo producers of
  parsed data. The ask wants the same *shape* of verify unit for package files.
  The producer search does not look outside the reviewed tree.
- GitHub #95, `057b95b8a1055debf54cac208ad26f83025df217`: a deployment-file bump
  reviewed as the source range it ships. Different trigger, pack text only, no
  release-notes fallback.

The 51 commits after `8682a512` are on this tip. The tree at `faa3f3c86d` still
has no package-source mapping, checkout or fallback, so those commits did not
land this card.

## Remaining gap, slice, overlap

Remaining gap: all three asks. Files a plan would touch, none of which are the
in-flight set named in the brief:

- `server/Application/Settings/ReviewDecisionSettings.cs` for the new list.
- `server/Application/Review/ReviewDependencyGraph.cs` for the versions to match.
- `IReviewCheckout` / `GitReviewCheckout` (`IClaudeCli.cs`, `ClaudeCliProcess.cs`)
  or a reader beside them, plus `CliReviewAgentRunner.cs` and `ReviewApiTools.cs`
  so a reviewer can open the files.
- `ReviewSelectionSteps.cs` for the pack, and `ReviewReviewSteps.cs` with
  `ReviewVerifyUnits.cs` for the verify units.

Recommended slice: **one plan, medium.** The three asks are one feature. A
mapping with nothing to read does not answer the card, and tag matching, which
reviewers see the files, and the no-tag fallback are choices to pin before code.

Overlap with the named in-flight files:

- `ICodeHost.cs` is adjacent only. Verify and the graph already read the
  reviewed repo through `ReadFileAsync`. The package repo is a second target.
  A reader beside `IReviewCheckout` leaves `ICodeHost` alone.
- `ReviewService.cs` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` /
  `SyncThreadsAsync` do not build packs or verify context. That is
  `ReviewSelectionSteps` and `ReviewReviewSteps`.
- `ReviewFixVerifier` is the GitHub #115 fix check, not the facts verifier.
- `ReviewThreadSync`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs` and
  `ReviewIdentity*` are not on this path.
- `ReviewCheck`, `ReviewCheckParser`, `FileConventions` and `ReviewCatalogue`
  stay as they are. The issue says the check text is not the limit.
- `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`,
  `PhoneHome*` and `HostStats*` are not how a one-shot reviewer gets its tree.
  That path is `IReviewCheckout` and the CLI runner.

## Uncertainties

- The private gRPC eval was not replayed. The issue's table is the stored
  reproduction; this pass only confirms the engine on `faa3f3c86d` still has
  the binding those runs described.
- A CLI reviewer is given `Read`/`Grep`/`Glob` with the worktree as its
  directory (`CliReviewAgentRunner.cs:46-47`). This code does not also jail
  absolute paths the way `ReviewApiTools.Resolve` does. A package cache that
  already existed on the review host could be readable. The engine never
  creates one for the reviewer, never names one in the prompt, and deletes the
  restore sandbox. The issue's runs already reported that no cache was there.
  That accident would still not be the configured checkout the ask describes.
- `gh` is not installed here. Issue #232 was read as the public page only.

## Not done, noted

A mapping from package-id prefix to repo and tag, a read-only checkout at the
resolved version, and those files as verify units, with release notes or the
commit log when the tag misses.
