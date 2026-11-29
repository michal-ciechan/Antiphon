# CARD-2137 inherited custody hazards

## Worktree rollback can remove a checkout created by another Git process

- The create operation writes an intent before `git worktree add`. The rollback infers ownership from the registration, branch, starting commit and clean status.
- In a disposable repository, stop the Antiphon create after `show-ref` reports a missing branch and before its `worktree add -b` runs.
- Run `git worktree add -b <same-branch> <same-path> <same-base>` independently, then resume the first add.
- The first add fails. The independent checkout meets every rollback check, so rollback can remove the checkout and compare-and-delete its branch.
- Require invocation-specific proof before either destructive action.
- Pre-slice `1fc6a0b47` uses the precheck/add/catch at `server/Infrastructure/Git/WorktreeManager.cs:110–140` and rollback at `:1238`. Round-2 `dd475dba` uses `:112–142` and `:1246`.

## Card-file writes can enter a repository that the board operation never leased

- Lease discovery reads the configured project path. Board inspection later resolves the actual destination, including a pinned path.
- Start a board sync with an existing project directory below a plain parent. Pause after `GetRepoToplevelAsync` returns null while entering the project lease.
- Initialize Git in the parent, enable the relevant card-file path policy in that repository, and resume board inspection.
- Inspection can resolve the new root and allow card-file writes or cleanup while the sync holds only its project lease.
- Bind the actual write target to the acquired repository lease and refuse or retry if the root differs.
- Pre-slice and round-2 lease acquisition are at `server/Application/Services/CardTaskFilePolicy.cs:26–51`. Inspection and mutation are at `server/Application/Services/CardTaskFileService.cs:85–127` in both versions.
