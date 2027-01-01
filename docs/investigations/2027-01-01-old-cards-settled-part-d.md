# Eight old Antiphon cards, read against master on 2027-01-01

Base `ef6641006d8b7ea77f2f4a2022f0cbe03f4ac853` (`origin/master` at the read). No builds and no tests. Each public card and its history came back from `scripts/antiphon card get` and `scripts/antiphon card history` on board Antiphon. All eight are still Backlog. Histories after the original text are label sweeps, plus CARD-0924's 2026-10-02 measurement addendum and CARD-0638's September 2026 notes. Nothing in those histories records a close.

| Card | Still true | Proof | Recommendation |
|---|---|---|---|
| CARD-0576 | yes | One claim still stands in for two. | repair medium: `tests/Antiphon.E2E/DispatchBaseWarningDeliveryE2ETests.cs` |
| CARD-0583 | yes | No Hindsight pin, skill, or drift watch. | decision: adopt Hindsight, or close the card? |
| CARD-0638 | partly | Token replace still does not recreate the runner. The other nine rows are settled, obsolete, or not proven. | repair small: `scripts/lib/Antiphon.Nightly/C590Bridge.cs` and `scripts/c590-remote.sh` |
| CARD-0703 | no | The named steal is refused before the launch script is typed. The calibration zip is not on master. | close: see the two sentences below |
| CARD-0704 | partly | Three named methods are absent. The drawer no longer polls; hold does emit `AgentTaskChanged`. | decision: port those three methods, or retire both worktrees? |
| CARD-0724 | yes | No land path checks every published commit for an opted-out card export. | repair medium: `server/Application/Services/AgentTaskLandingProtocol.cs` before push. Decision: a `docs/cards/**` ruleset while `syncCardFiles` is false? |
| CARD-0924 | yes | Pairwise ancestry still spends the 5 s / 128-command budget, and an incomplete inspection still blocks Auto Review. | repair medium: `AgentTaskWorktreeBaseResolver.cs` and `WorktreeBaseInspection.cs` |
| CARD-1429 | yes | Push and cleanup run after the lease is taken back. Verification already sits outside it. | repair medium: `AgentTaskLandService.cs` and `AgentTaskLandingProtocol.cs` |

## CARD-0576

The wish is one native arrangement: two real claims, Attempt unchanged, the owned delegate quiesced, then re-queued, four distinct warning or notification ids, and one complete UserPrompt per note. Or amend the plan and drop that row.

`C540_CollapsedWarningsReachIdleCaller` is still one claim (`tests/Antiphon.E2E/DispatchBaseWarningDeliveryE2ETests.cs:18-24`). Amendment D still says that row is unproven and names this card (`docs/superpowers/plans/2026-09-14-card-0508-worktree-base-selection-plan.md:2736-2739`). Amendments E and F do not drop it. No later test method performs the second claim.

## CARD-0583

The wish is an evaluation, then either a pinned Hindsight skill plus a drift notice, or a decision not to adopt. No skill, package, or pin names Hindsight. The `/reflect` and `/reflect-session` skills the card compares it with are not under `.claude/skills`. The only history row is the 2026-11-26 label sweep. The legitimacy check of the upstream repository was not done in this read.

## CARD-0638

Ten rows from the September 2026 rounds.

1. CP-5 for Claude Code 2.1.280 on Docker Desktop is obsolete. The image pin is `CLAUDE_CODE_VERSION=2.1.354` (`Dockerfile:74`, `docker/session-runner-grok/Dockerfile:126`). The harness is now `scripts/lib/Antiphon.Nightly/DindRunnerHarness.cs:13-14,109` and grades `2.1.354` plus a signed-out store. It was not run here.
2. The inheritance test is cross-platform and uses the inbox backend (`tests/Antiphon.SessionRunner.Tests/RunnerChildClaudeTokenInheritanceTests.cs:41,56-60`). server2 pins that same backend (`docker-compose.server2-runner.yml:109`). `MergeEnvironment` remains the Windows ConPTY helper (`src/Antiphon.Agents.Pty/ModernConPtyConnection.cs:161,528`). The test was not run here.
3. The token file is a read-only bind at `/run/antiphon/claude-oauth-token` (`docker-compose.server2-runner.yml:148`). A live `stat` on server2 was not taken.
4. Settled. A locked vault keeps the previous file (`tests/Antiphon.ServerStack.Tests/Scripts/ClaudeTokenRefreshOptInTests.cs:45-52`). The operator decision of 2026-09-23 is the test's subject.
5. An unknown provider is refused by the probe (`tests/Antiphon.SessionRunner.Tests/ClaudeAuthProbeTests.cs:173-178`; `src/Antiphon.SessionRunner/RoutingProviderAuthProbe.cs:22-25`). A dispatcher round-trip of that arm was not found as its own test.
6. Not proven. The "rerun Unit and CP-2/CP-3 after rounds C/D" note has no receipt in this read, and no current red is cited.
7. Not proven. No mutation report here closes PC-1..PC-12.
8. Not proven. Dispatch-warning delivery E2E exists for a different producer. A runner-bound brief through the real queue to a matching UserPrompt, including crash and enqueue-failure cuts, was not identified.
9. The projection now answers `PhoneHomeOperation.ProviderAuth` (`tests/Antiphon.Server.PhoneHome.Tests/Application/PhoneHomeTaskDispatchProjectionTests.cs:49`). A mutation control for that dependency was not found.
10. Still true. A requested refresh writes a temp file and `mv -f`s it onto the token path (`scripts/lib/Antiphon.Nightly/C590Bridge.cs:385`), which is a new inode. `deploy-parent` does that before the remote script (`:530`) and the runner comes up with `compose_host up -d --no-build` (`scripts/c590-remote.sh:10149`), not `--force-recreate`. An unchanged compose file does not recreate a container whose bind-mounted file was replaced.

## CARD-0703

The wish is to reproduce or rule out a Herdr rules-ownership race, port it if real, decide the calibration zip, then retire `C:\Antiphon\worktrees\card-task-dfc6f878`. That desktop path is not reachable from this runner.

The resolved Grok argv is checked before a card session is claimed (`server/Application/Services/CardService.cs:1707-1712`) and again in the runner (`src/Antiphon.SessionRunner/SessionRunnerRuntime.cs:756`). The rules file is still written to the session store before Herdr launch (`:800`, launch at `:860`). The launch script is typed only after pane resolution, and a foreign occupant is refused (`src/Antiphon.SessionRunner.Herdr/HerdrPaneChild.cs:719-726`, send at `:914`). That is not a live reproduction. It is the current order, and it does not type one session's rules into another pane.

`f94aa256ece250ddb7d2c3511f7cbfc6627bb823` is not an ancestor of master. Its zip `docs/investigations/2026-09-06-card-0395-native-calibration-evidence.zip` is absent. The companion markdown is on master. The uncommitted September diff is not in git.

Close text: The Grok argv check runs before a card session is claimed, and a foreign Herdr pane is refused before any launch script is typed into it. The calibration zip from f94aa256 was not kept; the desktop worktree can be retired.

## CARD-0704

The wish is to see which unlanded CARD-0467 tests master already covers, decide the drawer, then retire two desktop worktrees. Those paths are not reachable here. The six commits are in this object store and are not ancestors of master: `987be533f4`, `d8e89f0a57`, `ac977a159f`, `8116a9a772`, `eaf7a53c5e`, `d0a26a5689`.

On master now:

- `C467_V05_OutcomeObligationMatrix` is in `tests/Antiphon.Server.LandDelivery.Tests/Application/AgentTaskLandNotificationPersistenceTests.cs:97`.
- `C467_V29_RealOutcomeProducerMatrix` is in `tests/Antiphon.E2E/AgentTaskLandDeliveryE2ETests.cs:188`.
- A held or non-progress land is one attention item (`tests/Antiphon.Server.LandDelivery.Tests/Application/AgentTaskLandMonitoringTests.cs:70`; `server/Application/Services/AttentionService.cs:1598`).
- A persisted refusal must not contain `synthetic-private-marker` (`tests/Antiphon.Server.LandPublication.Tests/Application/AgentTaskLandPublicationTests.cs:652-655`), which is the assertion added by `d0a26a5689`.
- `useAgentTask` does not poll (`client/src/api/agentTasks.ts:909-914`). `AgentTaskChanged` invalidates the open drawer (`client/src/hooks/useSignalRInvalidation.ts:150-153`; `client/src/features/delegations/TaskDrawer.test.tsx:26-33`). Hold and the terminal land publish that event (`server/Application/Services/AgentTaskLandService.cs:2028,1724`).

Absent under the names in those commits:

- `C467_V05_NotificationWaitsForRepositoryLeaseRelease`
- `C467_V17_BackfilledRequestUsesCurrentGuardAndAtomicOutcome` (no `C467_V17` method remains)
- `C467_V29_OneShotCleanupIoFailureKeepsPublicationAndDeliversRetry`

`8116a9a772` added a 15-second refetch while the land was Queued, Held, Running, NeedsResolution, or had an unconfirmed receipt. That poll is not on master. Receipt confirmation does not publish from `AgentTaskLandNotificationService`. A receipt that confirms without `AgentTaskChanged` can leave the open drawer stale. That case was not executed.

## CARD-0724

The wish is that no land publishes an added or modified file under an opted-out board's card directory in any commit of the published range, that deletion-only and ordinary lands still pass, and that the tests fail when the guard is removed. A GitHub ruleset on `docs/cards/**` is a separate decision.

`54248ad4c2` dropped `OptedOutLandRefusalAsync` while landing CARD-0700. No C# symbol of that name remains. `AgentTaskLandingProtocol` pushes the verified source (`:438-439`) and then cleans up (`:456`) with no card-directory walk of `origin..source`. Boards default to `syncCardFiles=false` (`docs/card-file-privacy.md:11`). That default stops the sweep from writing card files. It does not stop a land from pushing a commit that already contains them. No land test was found that registers `CardTaskFileService` for this refusal.

## CARD-0924

The wish is the thin 5-second desktop margin, a batched ancestry call, and gate wait kept out of the deadline. `candidate_limit` also fail-closes Auto Review.

Defaults are unchanged: 5 seconds, 16 candidates, 128 git commands (`server/Application/Settings/GitSettings.cs:48-54`). Distinct uncontained tips over 16 throw `candidate_limit` (`server/Application/Services/AgentTaskWorktreeBaseResolver.cs:213-216`). Incomplete means `inspection_timeout` or `candidate_limit` (`server/Application/Core/CardWorktreeBaseSelection.cs:23`). An Auto Review with an incomplete inspection is blocked (`tests/Antiphon.Server.DispatchBase.Tests/Application/AgentTaskDispatchBaseGuardTests.cs:599-600`).

The maximal-tip loop still asks `AncestorAsync` once per ordered pair (`AgentTaskWorktreeBaseResolver.cs:349-363`). Each call admits one git command (`server/Application/Services/WorktreeBaseInspection.cs:163-166`). Twelve distinct tips are 132 ancestry calls before inventory and identity, over the 128 cap. The clock starts when the inspection is constructed (`:60-63`) and includes time spent waiting on `GitProcessGate` (`:82-83`). No desktop sample was taken. `merge-base --independent` is not used.

## CARD-1429

The wish is to move post-publication cleanup, and the push if that is safe, outside the repository lease.

The land acquires the lease and holds it across `RunLeasedAsync` and ref release (`server/Application/Services/AgentTaskLandService.cs:582-590`). On the verification-window path the lease is released for the build and tests (`:776-782`) and taken back before resume (`:786-799`). Resume pushes (`server/Application/Services/AgentTaskLandingProtocol.cs:438-441`) and then calls `CleanupAsync` (`:456`) while that lease is held. The October queue times and the November 95-second median cleanup were not remeasured.

## Not done, noted

- CARD-0576. A new two-claim arrangement in `DispatchBaseWarningDeliveryE2ETests`, or an explicit plan amendment that drops V-14.
- CARD-0638. Recreate the runner after a delivered token file replace so the bind mount sees the new inode.
- CARD-0724. Refuse an added or modified opted-out card path in every commit about to be published, and test that refusal on the land path.
- CARD-0924. One batched ancestry read, and do not charge `GitProcessGate` wait against the 5-second deadline.
- CARD-1429. Run cleanup after the lease is released; decide the push separately.

## Decisions

- CARD-0583. Adopt Hindsight, pinned to one commit with a drift notice, or close the card?
- CARD-0704. Port the three absent methods and a SignalR refresh for a receipt that confirms without `AgentTaskChanged`, or retire both worktrees?
- CARD-0724. Card-file publication is off. Do you still want a GitHub ruleset that restricts `docs/cards/**`?
