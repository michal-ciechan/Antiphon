# CARD-2858 owned child completion

Base `78cface3b582e1ac51b5928e41a4357b2c01faa2`. The repository mutation lease must be available again once the exact child and its owned output holders are joined. Keep the durable fence when the join cannot be proven. Outside writes to owned paths are unsupported.

## Verification

- V-1 lets a real verifier child exit before the observer reads its start time. Preserve both the passing result and the nonzero build verdict, then acquire the next mutation lease.
- V-2 and V-3 let the Git root exit while its hook still holds redirected output, then cancel the caller or expire the Git budget. Assert the original cancellation or timeout verdict and the journal outcome.
- V-4 verifies that a live or unconfirmed holder preserves the journal.
- R-1 runs the named landing, worktree, Git and journal callers. R-2 runs affected-file and repository guard selections. R-3 verifies the analyzer-on build, source evidence and merge-tree.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Server.LandProtocol.Tests | verifier-red | `/*/*/AgentTaskLandVerifierTests/Already_exited_build_child_keeps_its_result_and_releases_the_fence*` | V-1 | 2 assertions fail at the pre-fix verifier | 2 | 12 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | tests/Antiphon.Server.Git.Tests | worktree-base | `/*/*/WorktreeManagerFilterChildTests/Finished_git_root_joins_its_pipe_holder_on_cancel_or_timeout*` | V-2 V-3 | Linux already joins the marked holder. Windows must keep the fence if the holder survives. | 2 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
