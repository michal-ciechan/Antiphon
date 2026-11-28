# Git intent interface across the repository (operator, 2026-11-27)

Operator: "Move the resolver's remaining git calls onto IGitRepository: resolving a commit, ancestor
checks, branch tips, checkout status and the worktree list. Do this, but do it across all places we use
git in the repo." Standing rule: [R10](../../test-performance-standards.md#r10-cheap-seams).

## Shape

- `Antiphon.GitInProcess` (namespace `Antiphon.GitApi`) owns the shared seam, so the server, the session
  runner, HostCleanup and Checkpoints all use one interface:
  - `IGitCommandRunner`: `RunAsync(path, args, ct)`. `ILandingGit` and `ITaskProgressGit` extend it.
  - `IGitRepository`: intent methods, the same for every caller. Each runner's `Open(path)` returns it.
  - `GitCommandRepository`: answers with git commands through the runner. Fakes get this by default.
  - `GitRepository`: libgit2 first (`InProcessGitInspection`, `InProcessGitReads`), with
    `GitCommandRepository` as the fallback.
- The answers need to be correct for the caller's decision, not byte-identical to git.
- A command error throws `GitCommandException` (exit code and diagnostic); "absent" is a null or false
  answer.
- Writes (update-ref, push, fetch, commit, worktree add/remove) become intent methods too, but stay git
  in the implementation: reference-transaction hooks, reflogs and credential helpers are git's.
- Tests that inject faults or trace command text move to a decorator on `IGitRepository`
  (`RecordingGitRepository`), not a `RunAsync` override.

## Intents (first set)

| Intent | Replaces |
|---|---|
| `ResolveCommitAsync(reference)` -> sha or null | `rev-parse --verify --quiet X^{commit}` |
| `IsAncestorAsync(ancestor, descendant)` | `merge-base --is-ancestor` |
| `RefTipsAsync(fullRefs, mergedInto?)` | `for-each-ref --format=%(objectname) %(refname) [--merged=]` |
| `StatusAsync(untracked, ignoreSubmodules)` -> porcelain entries; `IsCleanAsync` | `status --porcelain ...` |
| `WorktreesAsync()` -> path, head, branch, flags | `worktree list --porcelain` |
| `CommonDirectoryAsync()` | `rev-parse --path-format=absolute --git-common-dir` |
| `ContainsUnmergedAsync`, `OperationInProgressAsync` | landed in 6d33baf3b |

## Phases (each: build every linker, tests for the touched classes, review, impact index, push)

1. Move the seam to the shared library; add the first-set intents with libgit2 and git implementations,
   plus shared contract tests that run against both.
2. The worktree-base resolver (`WorktreeBaseInspection`): every git call through `IGitRepository`.
3. Server Application and Infrastructure call sites, grouped by intent (commit resolution, ancestry,
   status, worktree list, ref tips first), then the rest (diff, log, show, ls-tree, writes).
4. The session runner (`RunnerWorkspaceService`, slot pool) and `GitWorkspaceService`.
5. HostCleanup, Checkpoints, LandGraphAudit.
6. scripts/lib: decide per project. Some are self-contained by design (no references), so they keep
   git behind a local seam, with the reason recorded here.
7. Split the contract tests: one shared contract library and two top-level test projects (libgit2, real
   git), per R10.

## Progress

- 2026-11-27: `ContainsUnmergedAsync` and `OperationInProgressAsync` landed (6d33baf3b). The resolver
  tests fit the 5 s budget.
- Phases 1-2: the seam moved to `Antiphon.GitApi` and the first-set intents were added. Every
  `WorktreeBaseInspection` question is now an intent. `CardSiblingInspectionService` still calls
  `inspection.RunAsync` for object format, `rev-list --count` and the log subject.
  - Operator-visible change: a resolver warning for a git failure now names `GitCommandException`, not
    `IOException`. It is still an `IOException`, so no catch and no decision changes.
- Phase 3, first pass: about 50 read sites in 24 server files moved to the first-set intents. Classes that
  start git themselves got a private `IGitCommandRunner` adapter over their own run method, which keeps
  their environment, timeouts, journal and in-process path.

## Next intents (from the Phase 3 "not migrated" lists)

| Intent | Sites waiting |
|---|---|
| `LockReason` on `GitWorktree`; `-z` worktree listing with head | WorktreeManager scan and recovery, GuardedWorktreeRemoval, RollbackFailedAdd |
| `RefsUnderAsync(prefix)` (name, sha, symref) | `branch --list feat/card-*`, prefix `for-each-ref` (maintenance, ref retention, progress refs) |
| `RefExistsAsync` / `ObjectExistsAsync` / `HasCommitAsync` | `show-ref --verify --quiet`, `show-ref --exists`, `cat-file -e X^{commit}`, `rev-parse X^{object}` |
| `CountAsync(range)` and `SubjectAsync(commit)` | `rev-list --count`, `log -1 --format=%s` |
| `StatusAsync(options)` -> entries (porcelain v1 -z, untracked mode, ignored) | protocol, legacy release, dispatcher, workspace, verification removal |
| `IsWorkTreeAsync`, `GitDirectoryAsync`, `TopLevelAsync`, `ShowPrefixAsync` | `--is-inside-work-tree`, `--absolute-git-dir`, `--show-toplevel`, `--show-prefix` |
| `CurrentBranchAsync` / `HeadAsync` (unborn aware) | `symbolic-ref -q HEAD`, `branch --show-current`, `rev-parse HEAD` |
| `UpstreamAsync(branch)` | `for-each-ref --format=%(upstream)` |
| `SequencerStateAsync` (all seven states) | RemoteWorkspaceService park-resume probe |

Blockers to clear first:
- `ControlledLandingGit.ValidateCommand` accepts only `rev-parse --verify X` (no `--quiet`) and no
  `for-each-ref` ref listing. Update it to accept the intents' commands, so the land path can move.
- `C1708ReflogSalvageTests.SourceCalls` asserts exact command order.
- `InProcessGitCommandsTests` counts `git show-ref` spans.
- `ITaskProgressGit` has no `Open` (LocalTaskParkPublisher, the dispatcher).
- `GitWorkspaceService.ParseWorktreeList` is now used only by `WorkspaceInfoTests`.
