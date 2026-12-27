# Stuck-agent backlog cards against master (2026-12-27)

Task 25ba704b. Read-only against `e2d75dab8fc092f93ca38960da91423434b71393` on `feat/card-task-25ba704b`. No product change, no card write, no land.

All twelve are still Backlog, Normal, not archived. History is the 2026-11-26 label sweep, plus one 2026-09-24 wording edit on CARD-0648. No close.

SOLVED would need a path that prevents the failure and a test that proves it. None of the twelve meets that for the whole ask. The 2026-12-26 census left these UNSURE or OPEN; this pass re-read the current tree.

Covering-card searches used `scripts/antiphon card search '<phrase>' --board Antiphon --all`. A Done card is named only when its slice is in the tree. An open card is a cover only when its ask is the remainder.

## Verdicts

| Card | Verdict | Stops or loses work today | Covering open card |
|---|---|---|---|
| CARD-0591 | PARTLY | Annoys and burns runner CPU while an exit watcher is still attached | none |
| CARD-0635 | OPEN | Stops a land of a repair whose only red row was inherited | none |
| CARD-0648 | PARTLY | Stops every worktree dispatch for the life of a dead journal | CARD-0809 is adjacent, not this recovery |
| CARD-0668 | OPEN | A recover run can drop the fence of a live Linux child | none |
| CARD-0683 | PARTLY | The drop-on-reconnect path is not in this tree; the missing test only annoys | none |
| CARD-0686 | OPEN | Silent 17–22 min on a working session; unpushed work can be lost when the session is killed | none |
| CARD-0695 | OPEN | That task cannot be prepared again after a restart mid worktree prep | none |
| CARD-0731 | PARTLY | Annoys; a caller that ignores the warning can dispatch `next=` on a stale brief | none |
| CARD-0743 | PARTLY | A land that already holds the lease still blocks other worktree dispatch | none |
| CARD-0744 | PARTLY | Identical with one runner; mis-fires once two runners differ | none |
| CARD-0746 | OPEN | A register/drop loop passes the deploy gate | none |
| CARD-0750 | PARTLY | A non-drain runner-unavailable warning can stall the serial dispatch tick | none |

## CARD-0591 — PARTLY

The server kept asking the runner about four session ids the runner did not have, at about 130 lines a minute, and never stopped.

Reconciliation closes a database row the runner does not list. The sweep runs every 15s (`SessionReconciliationSettings.IntervalMs` default 15000). Pass 1 marks the row Failed with `RunnerUnknownSessionReason` after one refresh GET that is missing, failed, or not Running (`SessionReconciliationService.cs:279-322`). It skips that close when the runner directory is Unavailable (`:281-286`) or the row is Starting inside the grace or still owned by this process (`:276-277`, `:312-315`).

The exit watcher does not stop on a 404. `WaitForExitAsync` treats every failed GET as a streak, logs "polling continues", and backs off to 4 seconds forever (`RunnerTerminalSession.cs:467-511`, `:586-605`). A 404 is that failure: the runner maps `KeyNotFoundException` to HTTP 404 (`SessionReadLaunchRoutes.cs:99-118`). `StopWatching` runs only when the adapter is disposed (`RunnerClaudeAdapter.cs:301-305` and the same comment on the other runner adapters). CARD-2400 (Done) requires this: `C2400_Read_fault_does_not_complete_the_exit_watcher` keeps `Exited` incomplete across a failed GET. Four watchers at the 4-second cap are about 60 GETs a minute, still forever. The four historical ids were not re-read.

How bad: while a watcher is attached it burns CPU and log space. It does not by itself lose git work. Smallest repair: stop that watcher after a persistent not-found, and change the CARD-2400 test so a not-found is terminal while other read faults still continue. Size small. Files: `RunnerTerminalSession.cs`, `RunnerTerminalSessionGenerationTests.cs`. No other open card covers that stop.

## CARD-0635 — OPEN

A Code task that failed only because a checkpoint was already red at its base cannot be landed, and a Review worktree left on a detached HEAD is refused even when that HEAD is the commit the land expected.

`AgentTaskLandService.cs:134-141` still throws "must have succeeded before it can land" when recovery mode is None and the task is not Succeeded (a Blocked resume of the same land request is the only extra allowance). Failed or Blocked Code is told to start a fresh Review (`LandApproval.ReviewedOwnerRecoveryGuidance`), not marked Succeeded for an inherited red. `LandingGit.cs:1424-1425` returns `detached_head` when `symbolic-ref -q HEAD` exits 1, before the SHA is compared. Search for `detached_head` hits only this card. CARD-0613 (Done) is the sibling-attribution half, not this land gate.

How bad: stops landing that repair until someone checks the branch out and pushes by hand. Smallest repair: treat an inherited-only red as landable, and accept a detached HEAD whose SHA is the expected source. Size medium. Files: `AgentTaskLandService.cs`, `LandingGit.cs`. No open card covers it.

## CARD-0648 — PARTLY

A dead repository-child journal fenced every worktree dispatch for about five hours, and nothing recovered it.

The fence sentence is still unconditional. `RepositoryMutationLease.DescribeUnavailableAsync` (`RepositoryMutationLease.cs:129-142`) always appends "; run scripts/antiphon recover-repository-children", including when the child is alive. `DispatchHoldDetails.LeaseFenced` wraps that text. The inspector (`RepositoryChildJournalInspector`) classifies Alive, Dead, Completed, Unknown, Malformed and does not delete. `scripts/restart-apphost.ps1` does not call the recover command. Recovery remains `scripts/antiphon recover-repository-children` with `--execute` and `--confirm-descendants-exited`.

What did land: CARD-0726 (Done) raises `AttentionKind.RepositoryChildJournalStale` at Error and names the manual command (`AttentionService.Alarms.cs:81-115`). CARD-0650 (Done) turns an all-fence queue into an expectation episode whose action text is "journal recovery stays a human decision" (`ExpectationWatchdogPolicy.cs:134-142`). The policy type itself does not send and does not recover (`:7`). CARD-0448 (Done) is the manual script. CARD-0809 (Backlog) is a different cause: an unleased remote-prep push writes a fencing journal. It does not auto-recover a dead one.

How bad: a dead journal still stops all worktree dispatch until a person runs the script. Smallest repair: on boot and on a timer, recover only Dead or reused records that have no live descendants, and make the hold say "wait" for a live child. Size medium. Files: a boot or periodic caller, `restart-apphost.ps1`, `RepositoryMutationLease.DescribeUnavailableAsync`. Do not do that until CARD-0668, because the recover script's identity is the one that can call a live child reused.

## CARD-0668 — OPEN

On Linux the same live process reports different .NET start times to different readers, so a recover run can classify that child as reused and delete its journal while git is still running.

`RepositoryChildJournal.TryStartTicks` still stores `child.StartTime.ToUniversalTime().Ticks` (`RepositoryChildJournal.cs:70-74`). `LandingGit.IsProcessAliveAsync` compares the same ticks (`LandingGit.cs:129-136`). `RepositoryChildRecovery.Identify` returns "reused" when the live process's `StartTime` ticks differ (`RepositoryChildRecovery.cs:157-173`). `/proc/<pid>/stat` field 22 plus the boot id exists only on the checkpoint platform (`LinuxCheckpointNativePlatform.cs` `StartToken` and `BootId`), not on this journal. Search for `ChildProcessStartTicks` hits only this card. CARD-0661 is the fast-exit read, not this identity.

How bad: can drop a live child's fence (git safety, can lose or corrupt a mutation in progress) if someone runs recovery, which the hold text tells them to do. Smallest repair: identify Linux children by `/proc` starttime plus boot id, in the journal, the alive check, and the recover script. Size medium, Linux. Files: `RepositoryChildJournal.cs`, `LandingGit.cs`, `RepositoryChildRecovery.cs`. No open card covers it.

## CARD-0683 — PARTLY

The server2 runner answered 404 for sessions it had reported as running. The suspected cause was a registry keyed by phone-home connection.

Sessions live in one process-wide dictionary (`SessionRunnerRuntime.cs:29`). The comment at `:38-39` says the runner process is what knows which sessions are live. Removals are a failed launch (`:804`), slot release after the session has exited (`:1691`), and runtime dispose (`:2204`). The phone-home connection-end path logs and closes the socket (`PhoneHomeConnectionService.cs:351-363`) and does not touch `_sessions`. `AdoptOrphanedHostsAsync` re-adopts hosts after a runner process restart, not after a socket drop. No test reconnects the socket and then GETs the session. CARD-0679 (Done) is the launch-on-a-closing-socket retry, not this lookup. The original three session ids were not re-read.

How bad: the mechanism the card guessed is not in this tree, so this is an unproved incident, not a live drop. Smallest repair: one test that drops the phone-home socket, reconnects, and GETs the same session. Size small. Files: a runner test. No open card covers it.

## CARD-0686 — OPEN

Two delegate sessions went silent for 17 and 22 minutes right after a `<task-notification>` was queued, while the session still read as working, and the work was never pushed.

`DelegationSettings.ModelWaitDeadlineMinutes` is still 20 (`DelegationSettings.cs:535`). CARD-0292 (Done) added `QueuedInputWatchdogService`, which raises `QueuedInputNeverConverted` only when the latest enqueue has no later prompt and the session reads idle (`QueuedInputWatchdogService.cs:12-29`). `EvaluateSessionAsync` returns false while `IsWorkingAsync` (`:123-124`). It never types and never re-delivers. Subagent pairing of `<task-notification>` by tool-use id is settlement accounting, not a stall detector. CARD-0682 (Done) is mid-turn refine delivery, not this wedge. CARD-0064 (Done) is transcript binding. Search for `task-notification` also hits CARD-0512 (Review), which is a Bash tool_use with no tool_result, not this enqueue.

How bad: that task sits silent until the 20-minute model wait, and killing it can lose unpushed work. Smallest repair: an incident when a task-notification enqueue has no later turn while the session is working, well under 20 minutes. A re-deliver or Enter nudge is a second step. Size medium. Files: a working-session detector beside `QueuedInputWatchdogService`. No open card covers it.

## CARD-0695 — OPEN

An AppHost restart during remote worktree preparation left the task failing with "worktree exists but its directory is gone", and the branch already existed, so the same task could not be prepared again.

`DelegationWorktreeService.cs:479-500` still throws that sentence when `CreateAsync` conflicts and no registered worktree for the task has a directory. CARD-1448 (Done) refuses `CreationIncomplete` (`:487-493`) instead of adopting it. `WorktreeManager.TryHealStaleRegistrationAsync` (`WorktreeManager.cs:1101-1120`) can remove a leftover registration only with schema-2 creation metadata, an unlocked row, and a matching gitdir; otherwise it throws "nothing removed". The branch is not deleted there. `C0824RefOnlyProvisionTests.cs:187` still expects the "directory is gone" failure. CARD-0220 (Done) is that heal. CARD-0340 (Done) resumes an interrupted launch, not a missing worktree directory. Park resume recreates a missing mirror only for a parked continuation at the parked SHA.

How bad: stops that task until someone dispatches a new one and leaves the orphan branch. Smallest repair: on the missing-directory conflict, drop the half-made registration and recreate from the branch at StartRef, or discard the empty branch and create again. Size medium. Files: `DelegationWorktreeService.cs`, `WorktreeManager.cs`. No open card covers it.

## CARD-0731 — PARTLY

A refine sent during a long turn is delivered only after that turn, and if the delegate reports in the same turn the task used to settle Succeeded with no sign the refine was unread.

Default delivery is still WhenIdle (`AgentTaskReplyService.cs:825-827`, `deliverIfIdle: !sendNow`). Send-now is only when an interrupt request id is set. CARD-2719 (Done) item 3 adds the warning: `DelegationReportFormatter.UnreadRefinementWarning` (`DelegationReportFormatter.cs:756-767`) says a refinement sent at the listed time was not read, and to act before `next=`. It is wired into the completion note (`AgentTaskReplyService.cs:3155-3159`). `C2719_settling_with_an_unread_refinement_says_so_in_the_completion` asserts `Status` is Succeeded and that the note contains the sentence (`AgentTaskReplyIntegrationTests.C2719UnreadRefinement.cs:20-70`). The tokens `refines=N undelivered`, `refine=delivered-after-report`, and `blocked: refine_undelivered` are not in the tree. CARD-0682 (Done) did not change this default. Search for "refine undelivered" hits nothing.

How bad: only annoys if the caller reads the warning; a caller that dispatches `next=` anyway acts on the stale brief. Smallest repair: do not settle Succeeded when unread refinement times are non-empty. Size small. Files: `AgentTaskReplyService.cs`, the C2719 test. No open card covers the hold.

## CARD-0743 — PARTLY

A docs-only land held the one repository mutation lease for about 17 minutes, and three worktree dispatches waited behind it. The hold did not say whether the gap was fetch, rebase, or verify.

Two slices landed. CARD-1380 (Done) skips the verification build for a docs-only candidate on `refs/heads/master` when the diff is only ordinary documentation and the build graph matches (`LandVerificationPolicy.cs:11-48`). `C1380_DocsOnlyRebasedLandRecordsNonCodeSkip` expects zero verifier calls and `VerificationSkipReason` `non-code`. A non-master target, a test filter, or an unrecognized graph still builds (`:15-16`, `:22`). CARD-1427 (Done) yields before acquire, for at most `LandYieldToDispatchMaxSeconds` (default 90, `DelegationSettings.cs:853`). After the budget the land acquires anyway (`AgentTaskLandService.cs:564-582`, `:1842-1892`). Once acquired, dispatch waits for the whole hold. `DispatchHoldDetails.LeaseHeldByLand` (`DispatchHoldDetails.cs:37-41`) names the land task, request, and admitted time, not the git step. The phase seconds are a server log line (`AgentTaskLandService.cs:598-608`). The fast-track FT-2 convention still builds (`docs/orchestration-loop.md:748`); that is a different lane from the CARD-1380 server skip. Search for "docs-only land" hits this card plus Done cards 1380, 1537, and 1390.

How bad: a qualifying docs-only land should no longer spend the 17 minutes inside the verifier. It still blocks other worktree dispatch for however long fetch, rebase, and push take, and the hold still does not name the step. Smallest useful remainder: put the current phase in the hold text. Splitting the lease so dispatch can run during a docs-only land is the larger half. Size small for the hold text, medium for the lease split. Files: `DispatchHoldDetails.cs`, `AgentTaskLandService.cs`. No open card covers the remainder.

## CARD-0744 — PARTLY

After the per-runner phone-home map, a few auth probes and error homes still read the top-level keys, so two runners with different flags do not get their own settings.

The pre-claim Claude probe uses `ClaudeAuthProbeEnabledFor(task.RunnerId)` (`AgentTaskDispatcher.cs:4721`). Claude failure text and the episode key use `ChildClaudeHomeFor(claimed.RunnerId)` (`:4757-4764`). The Grok probe home in the dispatcher uses `ChildGrokHomeFor(claimed.RunnerId)` (`:4678`). `MultiRunnerProjectionTests.cs:100-101` proves runner-a true and runner-b false on the policy.

Still on the default entry: the post-claim Claude fail gate is `_phoneHome?.ClaudeAuthProbeEnabled == true` (`AgentTaskDispatcher.cs:6073-6074`); Codex create checks `RunnerAuthProbeEnabled(_phoneHome.DefaultRunnerEntry)` (`AgentTaskService.cs:5410-5421`); the Grok sign-in exception uses `_phoneHome?.ChildGrokHome` (`AgentTaskService.cs:5360`). Search for `ClaudeAuthProbeEnabled` hits only this card.

How bad: with one runner, behaviour matches. With two runners whose flags differ, a per-entry false is ignored and an error can name the wrong home. Smallest repair: those three reads go through the task's runner entry, with a two-runner test. Size small. Files: `AgentTaskDispatcher.cs:6074`, `AgentTaskService.cs:5360` and `:5421`. No open card covers it.

## CARD-0746 — OPEN

The server2 deploy gate counts the old log line "Phone-home connection ended; reconnecting" and does not count the line the runner logs now, so a register-then-drop loop leaves no failure marks.

The runner logs "Phone-home connection ended:" (`PhoneHomeConnectionService.cs:351-360`). Both deploy greps still match only the old semicolon form (`scripts/c590-remote.sh:10087` and `:10387`), plus registration failed, `UnauthorizedAccessException`, and `PhoneHomeSecretUnreadable`. Refusal is two or more marks (`-ge 2`). `RemoteScriptContractTests.cs:5308-5315` pins the old string and still says the window is "long enough for the 15s backoff (capped at 5s)". CARD-0716 (Done) is the handshake-close stall, not this grep.

How bad: a looping runner can pass the gate. One cold reconnect is already excused by the threshold of 2. Smallest repair: count "Phone-home connection ended:" in both greps and pin that template in the contract test. Size small. Files: `scripts/c590-remote.sh`, `RemoteScriptContractTests.cs`. No open card covers it.

## CARD-0750 — PARTLY

The runner-unavailable warning was inserted while the claim still held the task row, so the insert waited on that lock and the serial tick stalled. A Linux connection-end test also failed once with `socketError` null.

Drain and retire are fixed. `PrepareRemoteWorkspaceAsync` rethrows those two codes (`AgentTaskDispatcher.cs:7690-7693`) and the caller records the warning after `AbandonClaimAsync` (`:6314-6328`, CARD-0727 D-7, Done). Any other ineligible runner still calls `RemoteWarnAsync` inside the method (`:7694-7696`) while the claim transaction is open, which is the wait the comment at `:7690-7691` describes. The successful-prep handoff correctly returns null instead of warning (`:7720-7723`).

The flake is solved. CARD-0996 (Done) pins `Accept_and_end_lines_carry_the_connection_id_and_transport_codes`: `socketError` is `ConnectionReset` or `"none"`, never empty (`PhoneHomeConnectionTests.cs:609-639`). Search for "claim still holds the task row" hits only this card.

How bad: the remaining warning can stall the serial tick until the command times out. The historical null flake is not an open defect on this test. Smallest repair: rethrow the other ineligible case the same way as drain and retire, and warn after the claim drops. Size small. Files: `AgentTaskDispatcher.PrepareRemoteWorkspaceAsync`. No open card covers that rethrow.

## Repair next

1. CARD-0668. The recover script can already call a live Linux child reused and remove its fence. Any auto-recovery for CARD-0648 would use that same identity.
2. CARD-0648. A dead journal still fences every worktree dispatch until a person runs the script. The alarm and the expectation episode exist and both say recovery is human.
3. CARD-0635. A Code task whose only failure is inherited still cannot land, and a detached HEAD at the expected SHA is still `detached_head`.

CARD-0695 is the next single-task dead end (the task cannot be prepared again). CARD-0746 is the smallest clear edit (two greps and one test) and matters only when a bad deploy would otherwise ship.

## Not done, noted

No product change. The one-line repairs above are notes for a later Code task, not a design.

## Uncertainties

- The four CARD-0591 session ids, the CARD-0635 tasks, the CARD-0648 journal, and the CARD-0743 land timing were not re-read in production. Verdicts are from this tree.
- Reconciliation marks an unknown session Failed. This pass did not find that write disposing the in-memory runner adapter. If something else disposes the adapter when the row becomes Failed, the exit watcher stops as a side effect. The watcher itself still has no not-found stop.
- CARD-0650's job is Done and the fence decision exists. This pass did not re-read the send path that turns that decision into a caller prompt.
