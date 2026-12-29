# 25 old Antiphon cards, CARD-0897 through CARD-1078

| Card | Verdict | Proof |
|---|---|---|
| CARD-0897 | CLOSE settled | `3937ffdb` deleted the separate PowerShell source reader. The launcher uses the same C# reader as the tool. |
| CARD-0898 | CLOSE not worth it | All six named V methods exist. Tracked-only source proof and the single validator supersede part of the old matrix. |
| CARD-0906 | CLOSE settled | `f6d8605b` replaced the PowerShell front door. Offline captures now drive all seven singles through their receipt validators. |
| CARD-0910 | REPAIR | The replacement verifier still reports a source SHA for a prebuilt image on the strength of its OCI revision label. |
| CARD-0916 | REPAIR | The offline probe explicitly selects 9.0.20 targeting packs. The October rollout incident demonstrated SDK default pack selection failing on an image with those same installed packs. |
| CARD-0917 | CLOSE settled | `1b30bbe1` excludes live owners before the sweeper can create the root lock. |
| CARD-0920 | REPAIR | An isolated host-path probe returned `CacheRecoveryInvalid` in PrunePreview and `CacheFullSeedRequired` in Prune for the same valid cold marker. |
| CARD-0921 | CLOSE not worth it | Marker and receipt refusal order is deliberate. A symlink is already included in the malformed-marker count. |
| CARD-0924 | REPAIR | Twelve divergent eligible tips need 132 pairwise ancestry calls against a 128-command budget, even before repository and checkout inspection. |
| CARD-0928 | CLOSE not worth it | The loops still test a single helper per context. The incorrect redeploy-old label is gone, and the current caller routes agree with the intended rule. |
| CARD-0929 | CLOSE not worth it | The marker belongs to the host deployment account. The runner mount list excludes the marker directory, and host operations already trust that account. |
| CARD-0930 | CLOSE not worth it | Current settlement deliberately retains unattributed local work. The clock-skew test asserts both retained checkout and unchanged target. |
| CARD-0932 | CLOSE not worth it | The exact controller produced zero loaded ordinals. The six-case clock class was changed to fake-time verification and its quiet fallback passed 180/180. |
| CARD-0935 | DECIDE | Old is reopened after host/cache checks, before the separate post-upgrade Plan canary. No independent promotion phase exists. |
| CARD-0936 | CLOSE not worth it | The historical 30-ordinal matrix is incomplete. Current resilience witnesses passed 180/180 in the prior audit at eight workers. |
| CARD-0941 | REPAIR | The routine rollout directs operators with nonempty caches to a maintenance route whose saved-donor path requires both runners drained. |
| CARD-0949 | CLOSE not worth it | Scratch self-checks and case-insensitive pins remain. Real policy-file deletion already made the actual short-copy pin fail. |
| CARD-0962 | CLOSE settled | The active, accepting runner build contains the Linux verbatim argv fix. Nine current native child cases passed. |
| CARD-0968 | REPAIR | The orchestrator bundle still has a whole-file hash assertion that maintainers have to update for unrelated edits. Repeat execution, receipt and timing witnesses now exist under other names. |
| CARD-0979 | WINDOWS | Four native half-reset methods remain the useful release lookup. The nine seam results and paused mutation work remain separate evidence gaps. |
| CARD-0982 | REPAIR | The old PowerShell matrix was deleted. The replacement Windows WSL probe reads both streams to EOF before it reaches its 30-second wait. |
| CARD-0990 | CLOSE settled | Both native alias rows already passed on Windows. The fixture reaches the same parent set that uses `OrdinalIgnoreCase` and asserts preserved owner bytes. |
| CARD-1000 | WINDOWS | `f465150f` corrects the separator mismatch. Look up the exact registration result on the December Windows run. |
| CARD-1050 | CLOSE settled | The card is already Done, with exact Windows audit and Linux execution receipts at closure. |
| CARD-1078 | CLOSE not worth it | CARD-1029 shipped 21 ordinary results. The matrix remains deferred, and CARD-1038 tracks the specific unproved crash/reattach case. |

Base `d6350f4ff85475ab8e465ce429e460b05334b286`. All 25 public descriptions returned exit 0 from `scripts/antiphon card get CARD-nnnn --board Antiphon`. The dated filename comes from the brief. Source citations refer to the base unless a historical revision is named.

Linux evidence used one slot-gated native Debug build of six test projects (`UseAppHost=false`, 61.82 s, 758 warnings, zero errors) and 20 slot-gated `dotnet run --no-build` invocations at TUnit max parallelism 8. TRX recorded 136 passes, zero failures and zero skips, including the broader source and image selections that ran before their filter syntax was narrowed. The separate Bash refusal probe succeeded. Logs and TRX were written under the ignored `.antiphon/card-audit-0e36e1c4/` directory. Individual Windows outcomes remain for the caller to look up at the supplied release pin.

**0897.** Commit `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55` removes `scripts/lib/checkpoint-source.ps1` and replaces the PowerShell row body. The surviving launcher forwards to the row verb and the shared reader. See `docs/testing-and-build.md:1030–1032` and `tools/Antiphon.Checkpoints/Execution/RowCommand.cs:149–159`. The old script-only unknown matrix has no remaining reader to exercise.

**0898.** V-4 has Git/read/capture failure tests and unmerged/gitlink fallback, while `936a8d126bc68c272d675ca5612a54bfcdc47083` removed worktree file-content hashing. V-9 uses an in-process driver, and the legacy envelope now reaches the tool validator. V-12 has admission/slot/row/rerun drift and a separate post-build refusal. V-13 asserts SHA refusal for run/start/row and the tool persists `ExpectedSourceSha`. V-14 still lacks the original combined cancel/timeout source assertion. V-23 checks true/false/omitted on the request wire and only false in status output. All six named methods passed. Closing gives up the combined cancel/timeout, live-driver/baseline, request-persistence and status display assertions. See `CheckpointHeadSourceInProcessTests.cs:85–92`, `RunCheckpointSourceScriptTests.cs:252–288`, `CheckpointSourceExecutionTests.cs:210–422`, `RunSchedulerTests.cs:569–594`, `CheckpointApp.cs:274` and `DelegateScriptLandApprovalTests.cs:75–112`.

**0906.** `f6d8605bc81a596a1016ae0bdfd730ffd514abc8` replaced the script with `C849CacheFrontDoor.cs:203–240`, using typed arrays for the cases and runners. `C849FrontDoorCaptures.cs:72–279` contains valid single-case witnesses for Inventory, Fixture, Seed, Reset, Retired, PrunePreview and Prune, with refusal fixtures in the same roster. `C849FrontDoorCaptureTests.cs:22–42` passed 1/1 across 138 capture scenarios, comparing exit, output, call order and filesystem effects.

**0910.** `45df952b1000af34309803ae936c6480d08b5ec8` ports the script. `CodexImageQualification.cs:235–268` checks the current checkout and both tag and immutable image labels. The Dockerfile label is supplied by the build argument (`docker/session-runner-grok/Dockerfile:88,106`). The existing mismatch test expects exit 2 before any volume or probe (`VerifyCodexImageCommandTests.cs:265–287`). A passing result still cannot establish the prebuilt image's build context.

**0916.** The shell probe still exists. `verify-codex-image.sh:242–272` has no repository `global.json`, demands SDK 10.0.401, pins runtime and targeting packs, and only builds net9. `96443baf855973a7c8f5d3a776a155c80b20d7db` added explicit targeting-pack pins after the interrupted rollout. `2026-10-19-rollout-fixture-gate.md:3,50–69,93–106` records the default 9.0.21 reference-pack miss and the pinned 9.0.20 success. Those were controlled comparisons, with no latest-image run in this audit.

**0917.** CARD-0892 Review task `f0e10c86` recorded an empty lock as the only surviving entry. `1b30bbe15220a93b9cf68ebfa33384112ae35d82` added the owner/grace preflight, now in `src/Antiphon.HostCleanup/Checkpoints/CheckpointTempRootSweep.cs:162–175`. `CheckpointProcessIdentityTests` passed 70/70 in ten fresh hosts at up to eight workers. `CheckpointTempRootSweepTests.live_roots_are_skipped_without_taking_the_root_lock` passed 1/1. The historical lock's writer is inferred from the shared sweeper and teardown sequence.

**0920.** `scripts/c590-remote.sh:2777–2794` reads `recovery=` from every nonempty marker. The cold writer at `:2389–2397` never emits it. An isolated probe used the checked-in functions through the refusal boundaries, one fixture marker and fake host-volume observations. The transcript was `c849_preview false CacheRecoveryInvalid exit=2` and `c849_prune false CacheFullSeedRequired exit=2` (`:3013–3016,2673`). The operator sees a recovery-integrity diagnosis for a healthy cold cache.

**0921.** `c590-remote.sh:2612–2618,2945–2952,3013–3019` distinguishes absence, invalid empty/link state and the first on-host receipt read. Reset still refuses an empty legacy marker as already ready. The front door preserves the generic refusal and evidence path (`C849CacheFrontDoor.cs:220–224`). Closing leaves no isolated empty/dangling and no-marker-versus-missing-receipt order assertion. The symlink in `RemoteScriptContractTests.cs:8075–8088` already contributes to the invalid-marker count.

**0924.** `GitSettings.cs:48–54` retains 5 seconds, 16 distinct candidates and 128 logical Git commands. `AgentTaskWorktreeBaseResolver.cs:210–216,347–363` charges pairwise ancestry after grouping distinct tips, and `WorktreeBaseInspection.cs:104–108,163–166` meters every comparison. `AgentTaskDispatchBaseGuardTests.C788_ReviewWithIncompleteInspectionBlocks` and `C788_ExplicitBaseOverridesIncompleteAutoGuard` pin the refusal and explicit-base escape. Current desktop p95 and frequency of affected reviews were unmeasured.

**0928.** The loops in `tests/Antiphon.ServerStack.Tests/Scripts/RemoteScriptContractTests.cs:8060–8088` pass fixed arguments to the helper. Saved-donor, Reset and Prune reach its full-marker form (`c590-remote.sh:2429–2431,2945–2950,3013–3016`). Deploy-parent, deploy-temp and both runner-cache verification modes permit cold (`:5971,6065,10121,10431`). Closing gives up automated caller-to-mode proof and retains the helper checks. PrunePreview's different diagnosis is CARD-0920.

**0929.** `c590-remote.sh:2389–2396,2603–2605` writes 0600 host-owned markers. `docker-compose.server2-runner.yml:119–160` mounts named cache volumes and nested Docker inputs without the host marker directory. `docs/docker-stack.md:173,183` confirms that the same host account inspects Docker and applies rollouts. Closing leaves the marker within that account's existing trust boundary.

**0930.** `AgentTaskReplyService.cs:1545–1563` chooses review retention or cleanup-only when evidence does not authorize merge-back. `AgentTaskReplyIntegrationTests.C788ClockSkew.cs:52–65` asserts that the pre-dispatch-dated commit stays in its worktree and off the target. Closing keeps the deliberate review handoff, so callers still need explicit land or follow-up for unattributed work.

**0932.** CARD-0932's public report cites `cab6a109`, zero loaded ordinal receipts and quiet 180/180. The controller was never checked in. `c345371e2aa0ed5c127b27f71d3199a29421122f` changed the timing tests, and `f73e9ea7cc1afc4d5b45bc07ff41c2faa75c14f3` moved `ScaledTimeProviderTests` to the test-harness assembly. `ScaledTimeProviderTests.cs:13–94` drives timing from `FakeTimeProvider`. Closing loses the stopped controller's specific stall diagnosis and the obsolete burner receipt.

**0935.** `c0c33d51edba5e98e03b3462669410d00c68b24f` replaced the rolling PowerShell wrapper. `Server2RollingDeploy.cs:668,1335–1349` confirms the phase list and the coupled drain/redirect. It clears the old runner's drain at `:1404–1413` after host verification. The separate canary follows that change in `docs/docker-stack.md:174–179`. Temp already gets its canary before draining old.

**0936.** `2026-10-02-flaky-test-fixes-plan.md:394–416` names the original burden. `RunnerCodexAdapterReadyTests` and `RunnerCodexAdapterSubmitConfirmTests` moved into `Antiphon.Agents.Codex.Tests`, and the budget/registration classes moved into `Antiphon.Resilience.Tests`. The audit at `8a418b313aacdb9b96ce88864372a70f2f06ab96` records 18 resilience cases per execution, ten executions at eight workers. Closing loses the full two-OS burner matrix, pre-fix baseline repetitions and historical Windows row receipts.

**0941.** `docs/docker-stack.md:94–98` sends the nonempty-cache path to legacy Seed. Its own cold-cache section says a valid cold marker remains usable after normal builds populate the volumes (`:2085–2092`). Saved-donor maintenance needs both runners drained and the build broker idle (`:2133–2138`), while routine rollout protects the accepting runner (`:7–11`; `docs/orchestration-loop.md:24–25`). The guards make this a refused or delayed rollout for a caller following the wrong link.

**0949.** `InstructionBundleTests.cs:641–643` and `StandingPipelinePolicyDocumentationTests.cs:190–198` still compare scratch copies after removal and use default case-insensitive comparisons. CARD-0949 records task `4bbc24bd` taking the real AGENTS.md sentence out and getting 1/1 red. Closing leaves redundant assertions and allows case-only policy changes to pass those pins.

**0962.** `52c90ccaa37826731e114dd56d0e0bd6fd607ffd` limits CRT pre-escaping to Windows and is an ancestor of server2's live `746d22b4e9ce137f221df0728e0d6b0e5e4abde9` (`runner-drain status --runner-id server2`, dispatch eligible and accepting). `UnixPtyArgvTests.Native_argv_is_verbatim` (`UnixPtyArgvTests.cs:20–58`) passed all nine real child cases, including spaces, quotes, empty and multiline values. The original rollout's provider-side receipt remained unavailable.

**0968.** The three frozen class names never appeared. `RunCheckpointRepeatScriptTests.cs:20–94` passed 4/4, and `CheckpointRepeatHostTests.cs:17` and `CheckpointRepeatBuildIsolationTests.cs:15` cover major repeat/custody paths. `CheckpointRepeatDocumentationTests.cs:29,31–58` still requires an exact whole-bundle hash and documents its unrelated updates. The mixed benchmark remains unqualified, `TrxReport.cs:138,168` still captures stdout unconditionally, and the absent-state end-marker behavior was unmeasured. The optional Windows lookup is `DelegateLaunchArgvIntegrityTests.Every_codex_launch_fits_both_launcher_hops_at_production_budget`.

**0979.** `LandRequestWriteDiagnosticTests.cs:23–28,77–79` still omits the requested Merge and other-entity arguments. The specific Windows lookup in `AgentTaskLandHalfResetWindowsTests.cs:19,58,82,136` is `C883_LinkedWorktreeWithSpacesRecovers`, `C883_StagedBlobSurvivesNativeIndex`, `C883_BuiltinCrLfRecoveryPreservesRealEdits` and `C883_CaseAliasCannotChangeRegisteredIdentity`. An ordinary native receipt would cover V-5 only. The unbound ancestry/caller-delivery seams and 81 paused controls remain unqualified.

**0982.** `c0c33d51edba5e98e03b3462669410d00c68b24f` removed both PowerShell harnesses. `Server2RollingDriverTests.cs:465–489` retains the real WSL probe with synchronously drained output and unbounded path conversion. If WSL holds a redirected stream open, the timed wait is unreachable. `Server2RollingDriverTests.T20_cold_marker_survives_parent_image_cleanup` passed 1/1 on Linux. The equivalent Windows result exercises only that machine's installed WSL state.

**0990.** CARD-0990's public addendum records native `GEN` and `Gen` passes at `bf58e534` in task `4620bc0c`. `LandRecoveryIgnoredObstructionTests.cs:122–142` uses `gen/a.txt` and asserts refusal plus retained ignored-file bytes for both aliases. `LandingGit.cs:1206–1228,1309–1316` puts `gen` in a Windows case-insensitive set and rejects the aliases at the obstruction boundary. The original scratch mutation remains unrun.

**1000.** `f465150fbe21ef383da1107a0faa22a1e8dccbfe` normalized Git porcelain coordinates and is an ancestor of the December cut `7501a3243271c5f54ef7e415ed87eef1f628a957`. `AgentTaskLandHalfResetTests.cs:168–174,792–827` preserves the moved registration assertion. Look up `AgentTaskLandHalfResetTests.C883_IdentityChangesBeforeResetRefuse(registration)`. The original 55-case count predates later additions, and the mutation half was unrun.

**1050.** CARD-1050's Done entry stores Windows CP-1 4/4, CP-3 2/2 and CP-5 4/4, plus Linux CP-2 14/14, CP-4 8/8 and CP-6 14/14 at the landed S1/S2 fixes `97296d7f99ec4e5448836a5f2cb8406aca2c748a` and `67e91ed212bd110941479503d1aa475eee075f6c`. Current Windows witnesses are `C1008PlatformContractTests.C1050_Windows_remote_outcomes_are_exact` and `C1050_Windows_rolling_outcomes_are_exact` (`:104–117`). The source audit still checks per-method placement. The separate Linux scheduling census remains with CARD-2810.

**1078.** The card records 21 accepted checks at `bee6089`. `2026-10-04-card-1029-inert-observation-verification-gaps-plan.md:863–867,1017–1020,1038` retains the deferred families, two native rows and the matrix. Closing drops tracking of 114 observation vectors, 211 primary and 21 remote mutation controls and the uncommissioned Windows rows. The specific Grok ACK-withheld/recovery risk remains on CARD-1038, corroborated by `2026-12-23-card-1038-grok-init-cleanup-pc-274-crash-reattach.md:3–14,29`.

## Not done, noted

- CARD-0941. About 6–12 lines in `docs/docker-stack.md` and `DockerStackDocumentationTests.cs`. Avoid sending routine rollout operators to a maintenance gate that stops dispatch.
- CARD-0910. About 8–20 lines in `CodexImageQualification.cs` and its command test/help. Mark a reused image's matching label as an image observation whose build context was unverified, so it cannot be mistaken for a source-bound qualification.
- CARD-0920. About 10–25 lines in `c590-remote.sh` and `RemoteScriptContractTests.cs`. Put the correct refusal on an operator's healthy cold-cache preview.
- CARD-0982. About 20–45 lines in `Server2RollingDriverTests.cs` and its process fixture or existing bounded process helper. A Windows T-20 invocation can consume its outer qualification budget if WSL stalls.
- CARD-0916. About 30–65 lines in `verify-codex-image.sh` and `scripts/fixtures/c913-image-contract.sh`. The frozen pack probe leaves normal offline restore drift to be detected after image qualification.
- CARD-0968. About 15–30 lines in `CheckpointRepeatDocumentationTests.cs`. Replace the whole-bundle pin with targeted assertions so routine policy edits do not require manual digest updates.
- CARD-0924. About 60–120 lines across `AgentTaskWorktreeBaseResolver.cs`, `WorktreeBaseInspection.cs`, Git API and resolver witnesses. Divergent same-card tips can prevent Auto Review or a previewed continuation and force the caller to pass an explicit base.

## Decision

CARD-0935. Should upgraded server2 resume accepting unpinned tasks only after its separate Plan canary? I recommend retaining the current host/cache gate unless there is a concrete need for the stronger canary gate, since temp already passes its canary before old is drained.
