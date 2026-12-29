# CARD-1852 Linux Git hook cancellation

The Linux repair follows CARD-2023 at 8d0ff3fa8a8e3db85cc5ce5539b6b6b080a8ff00. The Code brief narrows the earlier CARD-1850 containment design to cancellation of Git commands. Keep the existing launch, inherited child lock and normal exit contract. The operation owns its journal and paths. Outside writes can invalidate the proof and are unsupported.

## Verification

- V-1 cancels a real commit after the intermediate hook process exits. Check a closed writer, a pipe holder and a SIGTERM-ignoring orphan before rescue. Check an unreadable survivor keeps a locked record through preview and execute and that the last child exit releases the lock.
- V-2 cancels a card commit and worktree add in real hooks. Both use the same ownership decision.
- V-3 withholds signals from a different user, reused PID, changed marker, unrelated process and shared helpers. A marked private control must die in the same sweep.
- V-4 keeps C1076 timeout, batch cancellation, outside holder, stranger, normal exit and job boundaries distinct.
- R-1 covers the Git start sites, card-file cleanup and repository lease. R-2 covers the policy, classification, mechanical, layering, platform and matched impact rows. R-3 checks the generated index, OS declarations, evidence history and merge preview.
- Windows owes the native Git job and lease cancellation cases and the Windows-only lease boundary. Linux skips cannot supply native credit.

## Performance budget

The real hook cases need one isolated repository and one short-lived hook tree each. Readiness is the publication of the exec'd orphan PID. Keep the existing Git and strict process lanes. Use one build per project per source group. The red group selects CP-1 and CP-2. Final uses the whole changed classes in CP-3, which include both red selections, plus the regression rows with analyzers enabled. Check per-case durations in the run's TRX and queue, build and execution times in report.json. The provisional 10 s readiness and 30 s test bounds include setup, cancellation and independent rescue. Revisit with the next rc sample under CARD-1404. The existing timeout witness took 13.38 s on Linux in the December 28 census.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Server.Git.Tests | hooks | `/*/*/LinuxOwnedGitProcessTests/(Cancelled_git_joins_the_double_forked_hook*)\|(Shared_helpers_survive_cancellation*)\|(A_readable_exact_marker_cannot_authorize_a_foreign_user*)` | V-1 V-2 V-3 | 10 cases, red before fix | 10 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | CP-1 | release | `/*/*/LandingGitTests/(C1076_BudgetKillsTheDetachedPipeHolderAndClearsTheJournal*)\|(C1076_UpdateRefsCancellationJoinsTheDetachedStdoutHolder*)\|(C1076_CancellationJoinsTheOwnedPipeHolderOutsideTheTree*)` | V-4 | 3 cases, red before fix | 3 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
