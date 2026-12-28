# 24 old cards on 2026-12-28

| Card | Verdict | Proof |
|---|---|---|
| CARD-0789 | REPAIR | The original CP-13 installs dependencies, and CP-14 can still run the bare npm build before that install finishes. |
| CARD-0790 | REPAIR | The distiller still reads “Write six” in its bundle and “at most 12 bullets” in its last instruction. |
| CARD-0792 | REPAIR | The moved GitServiceTests class still spawns real Git in owned repos without the current Git process limiter. |
| CARD-0794 | CLOSE (settled) | Controlled time and portable shell/teardown replaced the failing paths. Both exact methods passed 10/10. |
| CARD-0797 | CLOSE (not worth it) | Busy and stale still share a code after bounded server retries. Closing gives up machine-readable retry advice for a future caller. |
| CARD-0798 | CLOSE (settled) | `3fba88f9e4` gives the Vitest check the same content cache that CLI and nightly lint populate. |
| CARD-0799 | CLOSE (not worth it) | Board browser fixtures still start per test in an opt-in class. Closing gives up a measured case for wider fixture sharing. |
| CARD-0803 | REPAIR | An explicit project override controls the label that claims to show its inherited default. |
| CARD-0809 | CLOSE (settled) | CARD-1076 excludes a live tagged prep push from the journal fence and keeps the fence after root exit. |
| CARD-0812 | DECIDE | Per-repository admission landed. The motivating project's authenticated dispatch is still unverified. |
| CARD-0815 | CLOSE (settled) | The supplied Windows release run completed 410 groups and 38,182 green cases. The old byte-comparison verifier was retired. |
| CARD-0818 | REPAIR | The current fixture still abandons its gated append on a timeout, and disposal queues behind it. The exact test passed 10/10 on its successful path. |
| CARD-0825 | REPAIR | Both checkpoint paths inherit the production URL and runner settings unless a fixture overrides them. |
| CARD-0828 | REPAIR | A scripted guard replaced the spinning watch and the tests own cancellation and join. One of 10 late-settlement repetitions still failed before the fixture saw its cancellation receipt. |
| CARD-0829 | REPAIR | With the workspace gate absent, an absent socket takes the generic adoption failure path to a host kill without a matching process identity. |
| CARD-0830 | CLOSE (settled) | `3937ffdb7f` removed the entire retired usage verifier and its unbounded wait. |
| CARD-0831 | CLOSE (settled) | Temp retirement now refuses unpublished work at preview and apply. Its fixture proves the unpublished sentinel survives. |
| CARD-0832 | CLOSE (settled) | CARD-2449 added paired command and result ingestion to the runner's Codex normalizer. Six focused cases passed. |
| CARD-0834 | CLOSE (not worth it) | The original rewritten tip still fails the recorded ancestry test. Closing gives up changing a live task's base in place. |
| CARD-0836 | CLOSE (settled) | `678b5bcb31` adds build completion to the scheduler's wake set. Two related scheduler cases passed. |
| CARD-0837 | REPAIR | Normal settlement can still confirm a partial push without inspecting the ahead mirror, and detached or mid-rebase still maps to no pushed progress. |
| CARD-0838 | WINDOWS | The old C443 assertion changed. Match the two exact methods against Windows release receipts. |
| CARD-0839 | CLOSE (settled) | The PowerShell launcher now sets child cwd explicitly. The C# row uses one repo root for source capture and child cwd. |
| CARD-0840 | CLOSE (not worth it) | Empty baseline parents still accumulate. Closing gives up removing a small directory leak after the old usage gate was retired. |

Source pin `1c64da8a80d71e8d975619501270eadea36c3ba8`. Read the 24 public card descriptions with `scripts/antiphon card get CARD-nnnn --board Antiphon`. Windows aggregate results at `7501a3243271c5f54ef7e415ed87eef1f628a957` are from the brief. Exact Windows receipts were unavailable here. One slot-gated Linux Debug build of four selected projects, using their default outputs, took 114 s after a 94 s slot wait and ended with 465 warnings and zero errors. Slot-gated fresh `dotnet run --no-build` test hosts used `--treenode-filter`, `--maximum-parallel-tests 8`, and TRX at the source pin. The repeated selections contained one or three cases per host and retained their existing limiters. One-minute load at invocation ranged from 16.08 to 43.09. Results were 57 passed, one failed, zero skipped across 32 hosts. The batch continued after the fifth ownership host returned exit 2.

**0789.** The original plan `2026-09-07-card-0417-channel-reply-conciseness-plan.md:1097–1098` still pairs test-client with bare npm build. `ClientChecks.cs:301–313` installs on missing dependencies, `client/package.json:9` runs tsc and Vite directly, and `RunScheduler.cs:875–906` will run both ordinary command rows at width two. Review 8b5bba6f recorded build exit 127 during the install and exit 0 on rerun. The failure costs a fresh-worktree verification rerun.

**0790.** Contract v5 `server/Bundles/output-distiller.md:15–18,35–39` asks for six and retains a 12-bullet ceiling. `OutputDistillation.cs:43–47,80–89` repeats only the ceiling after the raw report. `OutputDistillationService.cs:123–135` falls back when the gate rejects the digest, so the caller sees the full report. The instruction mismatch is current. Its effect on rejection rate is unmeasured.

**0792.** `a78f13d0dd` moved the class to `tests/Antiphon.Server.Git.Tests/Infrastructure/GitServiceTests.cs:12–14,233–263`. The fixture creates repos and starts Git without a limiter. The current Git-only lane is documented at `docs/testing-and-build.md:369`; the assembly floor at `ServerGitProcessSpawnLimitTests.cs:13–46` omits the class. On a loaded Git selection this class can spawn outside the concurrency budget. The card recorded no attributable failure.

**0794.** `c345371e2a` replaces the 20 ms assertion race with controlled time at `RunnerCodexAdapterReadyTests.cs:43–87`. `d37f2da955` switches the live PTY test from cmd.exe on Linux to the portable shell, and `412a7bc4ac` adds owned-host exit cleanup at `RunnerMultilinePromptDeliveryTests.cs:82–106`. Each exact method passed in 10 fresh Linux hosts. The PTY case took at most 6.26 s and observed host exit.

**0797.** `AgentTaskDecisionQuestionStore.cs:14–23` uses NOWAIT and `AgentTaskDecisionQuestionService.cs:28–43,54–78` returns the same code after 50 attempts as on stale binding. The 96/100 transient refusals were historical. The server already retries and the remaining ambiguity fails safe. Closing leaves callers using the response text or a fresh check to distinguish exhaustion.

**0798.** `client/src/lint.gate.test.ts:19–30` still fails on errors and warnings and shares `node_modules/.tmp/eslintcache` with `ClientChecks.cs:73–75,126` and `NightlyTests.cs:459–465`. The initial scan and cache invalidation still cost lint time. The three entry points reuse cached results as of `3fba88f9e4`. Current warm and cold wall times were unmeasured.

**0799.** `BoardE2ETests.cs:23–50` still creates a fresh fixture per opt-in case. `AntiphonAppFixture.cs:107–148,295` traces setup and disposal and starts the isolated runner and Postgres together. `SharedApp.cs:20–37` still serves the snapshot path. The cited 944.6 s was between case bodies in a run with 109 failures. It can't establish current savings on a green supported lane. Closing defers quantifying and reducing per-case setup paid by opt-in runs.

**0803.** `ProjectService.cs:545–546` projects the override if one exists. `ProjectConfig.tsx:550–558` uses that effective bit for the Inherit option, and `:233` submits the selected mode. A project explicitly off under a global on default is shown “Inherit (off)” even though saving Inherit enables it. The symmetric case is also mislabeled.

**0809.** `9cf95dfd56` adds the live exception, and `69161698c6` requires proof of the recorded root's liveness even when its writer lock remains held. Both checkout push paths carry the tag at `RemoteWorkspaceService.cs:142–148,171–177`. `RepositoryChildJournal.cs:241–245,313–321` skips the live tagged record. `RepositoryMutationLeaseTests.C1076_LiveTaggedPrepPushChildDoesNotFenceButDeadReusedOrUnknownStillDoes` at line 840 covers both sides.

**0812.** `2cad7db724` and `a8b4e9e5a0` replace the single-repo routing with separate admitted checkouts and a secondary push probe at `RunnerWorkspaceService.cs:161–199,488–502`. `PhoneHomeSettings.cs:38–48` ships the owner allowlist and enables the push probe. Windows lookup `RepositoryCloneSourceTests.Derives_the_last_segment_of_a_local_path`, and `RunnerWorkspaceServiceTests.Mirror_of_a_second_repository_clones_beside_the_primary_and_removes_through_its_own_checkout`. The card's parked live acceptance remains open. Confirm it only from an authenticated markdown-package Worktree dispatch that records the intended repo and reaches a session, or produces a typed refusal.

**0815.** Historical run `20260929-132603-15d5` timed out at 190 min with 932 red and 2,400 cases unexecuted. The supplied complete Windows cut addresses the broad failure and timeout. The Windows CP-11/12 disk-byte comparison was waived on the card and its observer deleted in `3937ffdb7f`. The release run provides no fresh disk-byte comparison.

**0818.** `CheckpointExecutorLogTests.cs:24–45,258–261` still opens its gate only after the cancellable wait and assertions. The rewrite in `ExecutorLogWriter.cs:64–95,127–161` queues disposal behind the blocked sink await. Both gated paths can still strand the test on early failure, despite the longer guard. Review 953ac836 captured a 30-minute Windows checkpoint timeout. The named test passed 10/10 in the current Linux selection (max 0.13 s). Those passes exercise the open-gate path. The early-failure wedge is established by the unopened gate and unbounded disposal queue.

**0825.** `RowCommand.cs:234–256` only requests phase-variable stripping, `RowRunner.cs:310–313,562–564` hands those launch settings through, and `ProcessDriver.cs:72–91` removes only configured prefixes and storage variables. The build-slot child policy in `BuildDriverEnvironment.cs:391–412` has no runner-config scrub. Linux Final Review d9b74136 saw a test bind the container's 8080; the inherited inputs can still reach a child outside fixture-level guards.

**0828.** `b0957643d1` removed the real watch from the two timeout reproducers. `CheckpointTaskOwnershipTests.cs:406–457,462–502` uses a scripted guard and `CheckpointTimingHarness.cs:164–198` cancels, releases and joins execution before cleanup. That removes the historical busy loop and the unowned late receipt writer. The uncertainty test passed 10/10. The late-settlement test failed once in 10, after 1.217 s with `driver-canceled: execution finished before receipt`; the same log recorded `C820 JOIN completed=True status=RanToCompletion` (pass 5, `owner-log-5.trx`). The cancellable delay may unwind and dispose its separate callback registration at `:472–474` before the callback fires. Callback order was unmeasured.

**0829.** The runner still keeps manifests on the mounted temp volume (`docs/docker-stack.md:2334`). `ProcessLivenessProbe.cs:29–46` accepts a same-window PID. An absent socket can time out before the peer check (`PtyHostClient.cs:65–92`). For an unbound manifest with no workspace gate, `SessionRunnerRuntime.cs:2164–2177,2279–2298` kills the PID's tree without Linux host identity proof. Peer-identity refusal is guarded separately. Source reconstruction only. No signal sent and current production incidence is unknown.

**0830.** `ec059b8b45` replaced the literal census before `3937ffdb7f` deleted `verify-checkpoint-temp-usage.ps1` and its supporting scripts. `docs/testing-and-build.md:2650–2654` records why and identifies the retained compiled roster. The old full allocated-byte observer would require a port to run again.

**0831.** The old `compose_temp down -v` path is now `c590-remote.sh:10876–10884` calling protected recycle, with fresh audit before effect at `:10019–10042`. `RollingVolumeRecycleScriptTests.cs:948–974` asserts both preview and apply refuse an unpublished commit while preserving its file. `c45f826ea7` adds the separate runner-mirror retention witness. The operator-only listed-loss path requires separate explicit acceptance (`c1008-retirement.sh:468–492`).

**0832.** `bf0fe0bc64` adds runner command pairs at `CodexTranscriptNormalizer.cs:302–331`, reached through `CodexTranscriptTailer.cs:389–397`. The six C2449 methods at `CodexTranscriptNormalizerTests.cs:618–707` cover command text, output, error status, capping and delivery separation. They replay a captured shell command. The same CommandExecution handler matches git push. The transcript retains an error flag and capped prefix. Exact numeric exit code, a guaranteed tail, and legacy flat events remain outside the mapping.

**0834.** Git returned exit 1 for `merge-base --is-ancestor 77c738a1 8baf1499` using the full hashes from task be011a4c. `RemoteWorkspaceService.cs:1110–1115,1154–1166` still refuses a rewritten tip. `docs/orchestration-loop.md:1911–1914` expressly assigns the target rebase to landing and offers fresh dispatch for a changed base. No current task loss was identified. Closing gives up preserving live task context while switching bases.

**0836.** The historic run `20260930-031734-a7a1` spent 30 min waiting on a running row while a completed build had dependents. `RunScheduler.cs:293–305` now includes the build task in `WhenAny` and returns to admission on completion. The two executed scheduler cases confirm overlap and width two. The wake mechanism is established by the code path.

**0837.** Ordinary sync passes `inspectMirror:false` at `RemoteWorkspaceService.cs:673–675`. When origin is ahead of baseline, `:1003–1028` can skip a still-ahead mirror and confirm only origin. For missing or unchanged origin, `RunnerWorkspaceService.cs:643–655` returns unknown for detached/sequencer, and `RemoteWorkspaceService.cs:1075–1079` or `TaskCompletionProgressService.cs:216–235` can classify no progress. Removal can retain the omitted commit (`RunnerWorkspaceService.cs:581–603`), and the fallback publication SHA is still the dispatch baseline (`RemoteWorkspaceService.cs:1588–1593`). No new production row was sampled.

**0838.** `de13507f7e` updates the exact C443 check at `AgentTaskWorktreeLockOutcomeTests.cs:31–33,154`. Look up `AgentTaskWorktreeLockOutcomeTests.C443_BusyRecipientGetsUnlandedSiblingWarning` (four cases) and `AgentTaskScopeOverlapCreateTests.a_shared_task_is_told_it_will_wait_behind_the_running_one` (one). Neither test file changed from the Windows cut to this pin. The T8 case is addressed in the prior old-test-card report. The old 989-failure run used the retired temp observer.

**0839.** `3937ffdb7f` makes the script a launcher. `scripts/lib/antiphon-cli.ps1:79–86,224` sends PowerShell's filesystem location as the child process cwd. `RowCommand.cs:147–152,227–244` reads the source in the same repo it gives the build/run child. That closes the relative-project mismatch in Review 272701b6.

**0840.** `BaselineComparer.cs:160–179,189–208` removes the per-build checkout and leaves the run-id parent. The historical host count was 64 entries at 260 KB. The V-8 observer that reported zero for registered roots despite those directories was deleted in `3937ffdb7f`. Closing leaves empty temp directories outside that retired accounting.

## Not done, noted

- CARD-0825. About 30–60 lines across the checkpoint child and build-slot launchers and their existing environment tests. A child may inherit a production bind or connection setting.
- CARD-0829. About 45–90 lines in the pty manifest, runner adoption and its witnesses. A reused PID can cost the runner or an unrelated service its process tree.
- CARD-0837. About 70–130 lines in `RemoteWorkspaceService.cs`, the settlement projection and its existing tests. A successful land can omit a delegate's last local slice.
- CARD-0792. About 3–8 lines in `GitServiceTests.cs` and the assembly limiter roster. The class can add unbudgeted Git subprocesses to loaded verification.
- CARD-0828. About 10–25 lines in the late-settlement fixture and its cancellation ownership witness. The replacement test still makes verification red intermittently.
- CARD-0818. About 15–35 lines in `CheckpointExecutorLogTests.cs` and the writer's existing contracts. An early failure can hold a test host until its outer deadline.
- CARD-0789. About 10–25 lines in the affected checkpoint row or client entry point. A clean-worktree gate can fail and consume a rerun.
- CARD-0803. About 15–35 lines across `ProjectService.cs`, its DTO and `ProjectConfig.tsx`. The operator can select a commit policy opposite to the one the label advertises.
- CARD-0790. About 15–30 lines across the two distiller prompt producers, the bundle and their contract witnesses. Raw-report fallback is visible to callers when the digest exceeds the gate. The share attributable to this prompt mismatch is unknown.

## Decision

**0812.** Should we unpark one authenticated markdown-package Worktree dispatch on server2 with the landed repository-admission defaults? I recommend one owner-authorized dispatch using its existing credentials, then closing the architectural card if it reaches a session under the secondary repo.
