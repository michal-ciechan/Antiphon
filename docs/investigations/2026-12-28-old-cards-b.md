# Old cards 0844–0896, second look

| Card | Verdict | Proof |
|---|---|---|
| CARD-0844 | REPAIR | CARD-1995 persists and delivers the last 40 lines. The build exit code is still dropped, and the tail reaches the refusal path without a redaction step. |
| CARD-0848 | CLOSE settled | The fixed marker poll was replaced with an actual executor exit witness. 10/10 on Linux, eight concurrent in the first batch. |
| CARD-0850 | REPAIR | Standard outputs ended the false deletion claim. A green command-only fixture still has one `unused` build in the count, with zero build calls. |
| CARD-0853 | CLOSE settled | CARD-1285 reissues missing Worker credentials at the launch boundary and persists the matching hash before enqueue. Token-boundary tests 5/5. |
| CARD-0854 | CLOSE not worth it | Time-only input still takes the six-hour estimate. No real time-only provider diagnostic was found in the card evidence or tracked captures. |
| CARD-0857 | REPAIR | Grok 1.0.41 listed a synthetic project MCP outside its isolated home. The stored Windows startup capture saw two additional MCPs with unknown provenance. |
| CARD-0862 | CLOSE not worth it | The quota recovery row still uses `xmin`. The stale-sweep ownership check still preserves the quota refusal. |
| CARD-0864 | CLOSE settled | The documented Windows-only disposal policy still holds. A Unix process census is incomplete and produces a typed refusal before close. |
| CARD-0865 | CLOSE not worth it | All eight history cases and the added Grok Herdr reply case passed. Five Linux exclusions remain. |
| CARD-0867 | CLOSE settled | The two tests now assert refusal wording by session state. 14/14 cases passed. |
| CARD-0868 | CLOSE settled | Current Linux selections covered the read, ordering, native apphost and formerly stalling classes. The Windows-only premises are gated. |
| CARD-0869 | CLOSE not worth it | The footer heuristic and stale historical note remain. No captured incident ties either to a current readiness failure. |
| CARD-0871 | CLOSE settled | A native Linux replay kept the same child alive after corrupting its rules file and withheld the receipt. The repository test still skips that case. |
| CARD-0872 | REPAIR | A local silent peer kept the RPC pending beyond a 100 ms connect timeout. The Unix identity still uses PID only and permits a temp fallback. |
| CARD-0874 | REPAIR | The production live/main predicates refused unknown counters with real jq. The main-runner contract still derives its verdict from a body label. |
| CARD-0875 | REPAIR | A post-copy refusal and SIGTERM each left one owned stage and no marker. The ordinary copy-failure control removed the stage. |
| CARD-0877 | REPAIR | The five-attempt busy retry landed. Four Windows tests can still report green without assertions and the collision witness is in-process. |
| CARD-0878 | REPAIR | Stored end-to-end evidence failed 4/20. The Linux test still skips that case. A narrower native runner replay saw the diagnostic 10/10. |
| CARD-0879 | WINDOWS | The exact `DetectTimeout` assertion remains. Check the native result, then repeat the exact method ten times for the historical flake. |
| CARD-0887 | CLOSE settled | The raw fixture now normalizes CRLF to LF before `Presented()`. The exact trio passed 3/3 on Linux. |
| CARD-0893 | CLOSE settled | Script and tool now use the same validator. Both historic disagreement shapes are refused by the current tests. |
| CARD-0894 | DECIDE | The PowerShell implementation changed to a C# launcher. Some server targets remain and their historical first-failure labels still differ. |
| CARD-0895 | REPAIR | The old script validator is gone. The active report validator still lacks isolated partial-selection and source-token checks in its owning test. |
| CARD-0896 | CLOSE not worth it | The tracked-only reader replaced the old file walk. The C# row now exercises fingerprint-only and source-state-only rejection and failed-build invalidation. |

Base `c20824aaa2c215ca6d79f02d431a95eedb8ae78b`. All 24 public descriptions were read with `scripts/antiphon card get CARD-nnnn --board Antiphon`. Slot-gated native Debug selections ran 148 passing cases, 38 skips and zero failed cases. One project-graph build took 3m35s with 1,804 warnings and zero errors. Two invalid filter invocations stopped before discovery and passed after correction. A separate scratch native replay used the existing runner binaries after two PowerShell assembly-load failures. The supplied Windows release summary is at `7501a3243271c5f54ef7e415ed87eef1f628a957` (410 groups, 38,182 green). Individual Windows receipts are outside this checkout.

**0844.** `c6a1e23c7a73abd5a09262cc916931af9e8d3bb1` adds the 40-line tail. The current path is `AgentTaskLandService.cs:2159–2162,2319` → `LandingVerifier.cs:59` → `AgentTaskLandingProtocol.cs:405–408,1530–1538` → `LandRequestStatusDto.cs:69` and refused outcome `AgentTaskLandService.cs:881–891`. The candidate SHA is saved at protocol line 350. Two C1995 checks passed. Plain stdout/stderr still crosses that path, and `ProcessResult.ExitCode` does not. No actual secret exposure was observed.

**0848.** `0186fd431e59a533acdc856b0f2644a9c017ece2` replaced the short marker wait. `c9dbf5c3abfd7e10bc91e8292e0eb0d654e82242` and `c6f1394107` replaced polling with joined exit custody. `DetachedLauncherTests.cs:17–57` checks a distinct session ID, exit 0 and the exact marker after sending the starter group its signal. Ten fresh processes passed, at one-minute host loads 16.82–17.13 and walls 8.85–10.33 s.

**0850.** `936a8d126bc68c272d675ca5612a54bfcdc47083` switched to retained native outputs. `CheckpointApp.cs:453–455` leaves nothing to delete. `RunScheduler.cs:87–95` retains unselected builds as `unused`, `CheckpointApp.cs:842–857` copies them, and `ReportWriter.cs:67` counts them. `CheckpointSourceExecutionTests.command_only_selection_beside_built_row_receipt_passes_both_validators` passed with one unused build record, zero build calls and `outputs: none`.

**0853.** CARD-1285 reconstructs the missing raw in-memory token from four later Worker incidents held across server restarts. The assigned Review in the public card had the same symptom, with its exact trigger unrecorded. `b602eac16a150d2acfe05d472aff500524168195` covers the common fresh-launch path in `AgentTaskDispatcher.cs:7053–7077`. The current task credential was present and all five `TaskLaunchTokenBoundaryTests` passed. `TaskOwnerGuard.cs:214–218` still reports the generic missing-field message for malformed callers. [CARD-1285 evidence](2026-10-15-card-1285-task-token-loss.md#live-evidence-read-only)

**0854.** `UsageLimitWallParser.cs:262–286` recognizes the dated fixture and treats time-only text as malformed. `ApiErrorRecoveryService.cs:511–513` falls back to the six-hour default. There is no captured provider input that justifies adding a grammar. Closing drops the time-only capture follow-up.

**0857.** In an empty synthetic HOME with a separate `GROK_HOME`, `grok mcp list` on `1.0.41 (4220f3b224a6)` listed both `isolated_marker` and the cwd config's `project_marker`, with default and trusted settings. The fixture used `/bin/true` markers and no model request. The synthetic Claude/Cursor entries did not appear in this listing. The historical Windows startup went from two configured MCPs to a denominator of four, so the source of the extra two remains open. [Stored Windows capture at e5d21583622efa3c03869626f69431886d90fb51, lines 67–93](https://github.com/michal-ciechan/Antiphon/blob/e5d21583622efa3c03869626f69431886d90fb51/tests/Antiphon.Tests/Agents/Fixtures/card0778/provenance.md#L67-L93)

**0862.** `AppDbContext.cs:1945` still maps the quota row's `xmin`, and `ApiErrorRecoveryService.cs:541–569` resolves an owned quota refusal before retry logic. The card's stored removal control left five ownership tests green across three runs. `ProviderQuotaRefusalAcceptanceTests.cs:345` covers a stale block under its domain rule. Closing drops the direct two-writer concurrency witness.

**0864.** `HerdrDisposalLocatorStore.cs:66–83` still uses Windows handles for conditional deletion. `HerdrDisposalProcessInspector.cs:23–24` returns incomplete on Unix, and `HerdrDisposalIdentity.cs:19–26` refuses that evidence before the close. The documented deployment keeps it Windows-only, with Linux Herdr disabled in `docker-compose.server2-runner.yml:111`. The named Linux locator cases remain skipped at `HerdrPaneDisposalGuardTests.cs:12–15`. [Platform decision](2026-11-07-decide-card-1221-linux-docker-production-contract.md#section-2-features)

**0865.** The current parity selection passed nine and skipped five CARD-0865 arms, plus the separate CARD-0878 skip. `27ee0874089133a5b8eb6ab85ba6de120ea6e0fe` makes the two Herdr Claude history cases prove the queued row remains pending under unknown input custody (`StandingRecovery.cs:142–157`). The other six history cases still check native receipts. The additional Grok Herdr reply case passed. Closing drops the open Linux coverage for the two Claude reply, two unavailable-store and one unsafe named-seat cases.

**0867.** `dbcfcf40f82e9952f7fcc967216b62e68cf281b0` changes the tests to expect liveness rejection for Created/Stopped/Failed and startup rejection for Starting/Stopping. `CodexStartupDeliveryTests.cs:629–669,703–725,882` still checks no input or queue mutation before readiness. Seven cases passed for each named method.

**0868.** `c1e1461836f41bb35593962efc46d152dc163a0f` pins distinct stale mtimes and orders ties. The exact test passed 10/10. The held-open rollout passed with its Windows-only share denial guard, the DTO case passed, and the native runner group had 36 passes and two explicit skips. Codex classes had 25 passes and 26 skips. `8d4f863380640eac1b319aae2462bde8564f9fab` split the native Windows argv and Grok probes. Pty tests had 20 passes and four native Windows skips.

**0869.** `CodexStartupReadiness.cs:192–210,735–743` retains the permissive path check, model and effort list, and positive diagnostic. No test of the Information log level was found. The September CARD-0796 report still references local patches and already marks its action superseded at line 106. Closing drops log-level coverage, tighter path matching and historical doc cleanup until an affected screen is captured.

**0871.** `GrokRulesAdoptionTests.cs:18–25,65–74` passed its three controls and skipped Linux PtyHost/corrupt. A separate owned native replay started two PtyHost sessions and adopted each after detaching its first runtime. The unchanged control logged `adopted=1 status=Running sameChild=True receiptPresent=True`; after changing the file it logged `adopted=1 status=Running sameChild=True receiptPresent=False`. Both owned hosts exited after cleanup. This matches `SessionRunnerRuntime.RunnerSession.cs:957–984`. The historical kill exception is unknown, and the Linux regression case remains gated in the suite.

**0872.** The same-UID fixture used a private Unix socket that accepted the production client's ping and stayed silent. It was still pending at 922 ms with a 100 ms connect timeout and ended on caller cancellation. `HerdrTransport.cs:18–46,113–122` bounds connect and resolves the temp fallback. `HerdrPeerIdentity.cs:46–59,82–83` returns PID only, and `HerdrClient.cs:601–622` reads with caller cancellation alone.

**0874.** With real jq 1.7.1, both `c849_status_zero` and main `c849_prune_idle` admitted zero and rejected null, omitted, string and nonzero `runnerSessions` (`c590-remote.sh:1739–1748,2917–2921`). The retired-and-absent branch intentionally admits null/omitted `runnerSessions`. `RetiredTempContainerScriptTests.cs:132–164` already checks live null/zero through the real predicate. The main gate still uses the body-label stub at `RemoteScriptContractTests.cs:6736–6759`.

**0875.** The probe ran the current `c849_seed`, stage cleanup and outer EXIT trap with Docker and saved-copy operations stubbed under an owned directory. A refusal at the second idle check gave `CacheConsumersBusy`, exit 2 and one stage. SIGTERM there gave exit 143 and one stage. The copy-error control yielded exit 2 and zero stages. See `c590-remote.sh:1947–1956,2482–2490,2548–2549,11102`. The old unreadable-metadata step now has a named failure arm at lines 2532–2547.

**0877.** `b5c146952c4cd6c2cd0e7f54923ec8e3954748c2` settles the busy-pipe question. `FakeHerdrServerListenerTests.cs:58–88` asserts retries and exhaustion. Lines 317–319, 396–398, 414–416 and 469–471 return before assertions on Windows. The in-process contender at lines 178–192 is refused through `FakeHerdrTransport.cs:289`; the native constructor at line 336 still allows four instances. Windows lookup for the settled part is `FakeHerdrServerListenerTests.C801_AllPipeInstancesBusyRetriesWithinBound`.

**0878.** CARD-1273 split the exact case into `HerdrAlwaysOnChannelParityTests.Standing_claude_ptyhost_native_wire_missing_target_never_creates`, which skipped on Linux. The current FakeClaude in an empty native store exited 1 and the runner's first post-exit snapshot held its diagnostic on all ten launches. `PtyAgentRunner.cs:265–277` completes on exit independently of output, and the server classifier takes one snapshot before teardown (`AgentSessionService.cs:897–914,4309–4324`). The replay stopped at the runner boundary, so the stored 4/20 continuity failures still need an end-to-end witness.

**0879.** Look up `HerdrAlwaysOnChannelParityTests.Named_AlwaysOn_herdr_agent_holds_after_three_failures_keeps_its_timeout_shell_and_resumes_only_on_explicit_retry` at the supplied Windows cut. `SupervisionHold.cs:79–84` still asserts `DetectTimeout` after two pane-close rounds. The stored one-off `PaneClosed` and green reruns prove intermittency at the old ref. A single cut receipt cannot measure present flake frequency.

**0887.** `d4dea863bc91d66519b6f32d95a39ed452e31c96` normalizes `C544World.ReviewReport` at `C544World.cs:402–416`, upstream of the `\n\n` search in `ReviewEvidenceSettlementTests.cs:24–35`. All three named cases passed. The fix is at string construction and also applies when the source literal has CRLF.

**0893.** `47922be5c7c85061a78ecb9113f74b55109184b2` and `49b4cb27153b9fa380dc2d2e2061e15687e0e804` establish the current boundary. `validate-checkpoint-receipt.ps1:32–37` invokes the C# validator. `ReportValidator.cs:83–89,113–120` requires verified TUnit provenance and agreement on all four counts. `C2103_project_row_requires_verified_build_source` and `validators_refuse_changed_count_tokens` passed.

**0894.** The eight historical controls are still listed in the plan at lines 535–561. PC-5 targets the replaced framing and PC-7A/7B/8/9A target replaced PowerShell code (`49b4cb2715`, `936a8d126b`). For PC-21/22/23, `CheckpointSourceApprovalTests.cs:29–36,69–71,129–151` still has earlier assertions or a throw boundary before the named label. No product or test mutation was made.

**0895.** The dual-validator target was replaced by `49b4cb2715`. `CheckpointSourceExecutionTests.cs:780–793` covers the `source` token and fully missing/empty selections. The current `ReportValidator.cs:62–66,85–103` still requires partial-selection and separate receipt coordinate agreement. Existing tests passed. The listed equivalent publication conjunct remains at `AgentTaskLandingProtocol.cs:865–871`, after the already-published route at line 170.

**0896.** `936a8d126bc68c272d675ca5612a54bfcdc47083` removed the old file walk, untracked byte hashing and per-file race checks. The current reader checks repeated tracked status (`SourceSnapshot.cs:66–104`), and the Git adapter owns root, HEAD and exit handling. The four C# row contract selections and three source-state tests passed, including the binding rejection and invalidation cases at `RunCheckpointSourceScriptTests.cs:197–223`. Closing drops exhaustive coordinate and sticky-unknown branch coverage for the rewritten implementation.

## Decisions

- CARD-0894. Should the old CARD-0835 SourceLanding label gate remain open after the C# rewrite? Recommend retiring the eight-label obligation and keeping the ordinary acceptance coverage on the current paths.

## Not done, noted

- CARD-0875. About 35–60 lines in `scripts/c590-remote.sh` and the saved-donor contract. A rejected seed can retain a full stage, historically about 3 GB, and repeated attempts consume rollout disk headroom.
- CARD-0844. About 35–65 lines in `AgentTaskLandService.cs`, `LandingVerifier.cs` and the failed-land receipt tests. A failed command can persist sensitive output and still omit its exit status.
- CARD-0872. About 70–120 lines across `HerdrTransport.cs`, `HerdrPeerIdentity.cs`, `HerdrClient.cs` and the transport tests. An enabled runner can wait until caller cancellation after a successful connection, and can send pane requests to an unverified local peer.
- CARD-0878. About 35–70 lines in the runner launch/output handoff, `AgentSessionService.cs` and the existing continuity witness, provisional until the native early edge is captured. A missed hold can leave a standing session eligible to retry a missing conversation.
- CARD-0857. About 45–90 lines around the Grok launch configuration and an isolated startup witness. Disposable capture and test runs can inherit externally configured tool behavior. The number covers isolation witnesses, with wider provider policy for separate planning.
- CARD-0850. About 10–20 lines in `ReportWriter.cs` and its selection receipt test. Partial reports still overstate the number of builds a reviewer needs to account for.
- CARD-0874. About 25–50 lines in `RemoteScriptContractTests.cs` or its native host fixture. A later main-gate regression can admit unknown cache consumers without turning the owning row red.
- CARD-0877. About 40–75 lines in `FakeHerdrServerListenerTests.cs` and the owned named-pipe fixture. A Windows green run can conceal four test bodies that never ran and the owner-preservation check stops before the OS bind.
- CARD-0895. About 30–60 lines in `CheckpointSourceExecutionTests.cs` and the historical coverage map. Missing selected rows or conflicting receipt coordinates can lose their independent regression protection.
