# CARD-2593 — Avoid Git starts for the landing fixture's own branch names

**Keep the card open for a small test-only change.** On `9e4996ee8e2c7fc22e9681c70e0bc5f1ddb09541`, five Windows cases across the three highest-cost classes used 70 Git starts. Ten were format checks, two per case. The existing memo and fixture setup point to the first source and target checks. Answer just those questions in the harness and strengthen the publication and recovery assertions. Leave production Git and the review gate alone.

## Ground truth

| Card assumption | What is on fetched master | Consequence |
|---|---|---|
| CARD-2597 or CARD-2604 may have solved this. | The last 40 commits include GitHub approval history and eligibility (2597) and incremental reviewer usage accounting (2604). Their range changes no landing runner, in-process reader or land fixture. CARD-2593 on the Antiphon board concerns landing **tests**. | No approval, pricing, endpoint or migration work. |
| 77 classes consume 39% of Antiphon.Tests time. | In `scripts/lib/nightly-class-costs.json`, filter `Antiphon.Tests.` and match the final class name against `^(AgentTaskLand\|PostLandMutation\|Land(?!ing))`. That reproduces 40,554 / 104,836 summed seconds. 64 measured rows contribute 22,842 s, 10 observed bounds 10,812 s and 3 pace rows 6,900 s. Including the nine additional `Landing*` classes gives 86 and 42,142 s. | Use this for ranking. Parallel cases overlap and the file supplies neither current wall time nor Git's share. |
| Only setup got faster. Every land command starts Git at `server/Infrastructure/Git/LandingGit.cs:327`. | `LandingGitFixture.InitializeAsync` clones a shared graph for default branches. `RequiredAsync` can also use `LandingFixtureGitInProcess`. Their comments about product commands are stale. In `LandingGit.ExecuteAsync` (163–204), eligibility, URL handling, selected writes, in-process answers and the branch verdict memo all precede `ExecuteProcessAsync`. `Open` already gives eligible callers `GitRepository`. See `src/Antiphon.GitInProcess/InProcessGitReads.cs`, `InProcessGitStatus.cs` and `Git/GitRepository.cs`. | Reuse the real implementation for refs, objects, ancestry, local remotes, worktree listings and supported status. A second libgit2 adapter would duplicate it. |
| The 82 command assertions across 11 files block in-process reads. | In `tests/Antiphon.Tests/TestHelpers/LandingGitFixture.cs`, `FixtureGit.RunAsync` records requests and runs fault hooks **before** calling base. Even setup can record a synthetic command. `Application/AgentTaskLandHalfResetTests.cs:59` prohibits an attempted target push, a write. In the trace, 150 fixture waits for `check-ref-format` correspond to 10 starts. | The quoted count is not a migration list. Replace the fragile assertions on the measured paths. Keep negative attempt, ordering, diagnostic and fault-boundary coverage. |
| All remaining reads are interchangeable. | `InProcessGitReads.TryAnswer` knows internal land and progress names. Branch checks go to Git on a cold instance. `LandingGit.ValidateBranchAsync` distinguishes exit 128 from invalid syntax. `GitTreeVerdict.RequiresStandardError` deliberately routes source inspections through Git because a silent listing can hide an unreadable directory (CARD-1714). | Keep those real failure paths. A `git -c` span alone cannot distinguish status from an owned rebase or merge. |

## Measured baseline

Diagnostic `c2593-diag-1`, attempt 1, group `land-slice`, 2026-12-18, same SHA as above. Windows x64, Debug net9.0, SDK 10.0.300, 8 logical CPUs, 73% CPU and about 10.4 GiB free at launch. Default in-process path, local disposable repositories and isolated PostgreSQL. TUnit ran 5, passed 5, skipped 0. This is a slice of each class. No original full-class run IDs or traces accompanied the card.

| Class and method under `Antiphon.Tests.Application` | Cases | Ledger seconds and basis for entire class | Summed TRX seconds for slice | Landing spans marked in process / started | Branch checks started / summed seconds |
|---|---:|---|---:|---:|---:|
| `AgentTaskLandPublicationTests.C448_V22_ConfirmedPublicationUsesSavedReceipt` | 2 | 3,780 pace | 26.825 | 366 / 18 | 4 / 0.447 |
| `LandNonCodeSkipTests.C1380_DocsOnlyRebasedLandRecordsNonCodeSkip` | 1 | 2,088 observed bound | 21.809 | 194 / 22 | 2 / 0.884 |
| `AgentTaskLandPersistenceFailureTests.C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup` | 2 | 1,980 measured | 39.757 | 447 / 30 | 4 / 0.476 |

Reproduction selector for `tests/Antiphon.Tests` (diagnostic only, both boolean values of each parameterized method). Source search found only these methods and classes, including the publication partial. The fresh TRX confirmed the exact five identities.

```text
/*/Antiphon.Tests.Application/(AgentTaskLandPublicationTests*)|(LandNonCodeSkipTests*)|(AgentTaskLandPersistenceFailureTests*)/(C448_V22_ConfirmedPublicationUsesSavedReceipt*)|(C1380_DocsOnlyRebasedLandRecordsNonCodeSkip*)|(C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup*)
```

Evidence in the Plan worktree under ignored `.antiphon/test-tracing/card-2593/diag-1/` includes `run.trx`, `test-trace-18080-639331769514422563.jsonl` and phase shards. Follow [test tracing](../../test-tracing.md) with a fresh local directory each time. Join by trace ID to test case and TRX identity. Count `git.runner=landing` by `git.spawned` and reconcile with fixture `process-start git` spans. The 1,007 false spans include 47 update-ref answers. The 70 true spans agree with 70 fixture starts. A server span begins before start, and false spans can be emitted after the work. Use the enclosing wait for elapsed cost and never add nested span times.

The ten candidate checks totalled 1.806 s inclusive, with one 818 ms outlier. The possible wall saving on this run is 0–1.81 s before overhead and overlap. The trace omits arguments. Require the S1 witness and matched rerun to establish attribution. The 19 `git -c` spans (6.71 s) mix operations, and a single `write-tree` (3.30 s) belongs to a different question. Neither supports bypassing status trust or writes. Do not project 39% savings.

## Decisions

**D-1. Use the existing fixture as the fake for two syntax answers.** On successful ordinary `LandingSafetyHarness.InitializeAsync`, opt in only its own default `Fixture.Git` with the initialized canonical repository and the fixture's generated `SourceRef` and `TargetRef`. Both are known valid from construction (`refs/heads/feat/card-task-<32 hex>`, `refs/heads/master`). Derive them from the fixture once. No new branch parser, process-wide cache, production switch or fake repository. A production allowlist could turn a broken-config error into success. Seeding the production memo through reflection would couple tests to its internals.

**D-2. Keep the boundary narrow.** In the plain three-argument fixture `RunAsync`, at the existing call to base, answer only the two-argument format question on that repository with ordinal equality to an admitted name, default in-process mode enabled and `Observed` false. Honour cancellation before returning Git's successful empty result. Keep trace, directory, evidence and callback ordering exactly once. Do not use `BeforeCommand` as the accelerator because it marks the fixture observed and disables setup acceleration. Keep custom sources, attached worlds, independent readers, overrides, subclasses, observed calls, evidence runs, other roots, names and shapes on their existing paths. Leave options, input, owned calls, journals, registration freshness and mutations untouched. No shared interface is required.

**D-3. Assert the requested observation and attempted effect.** A source-only read cannot prove target reconciliation. A failed or redundant push can leave the same final SHA. Preserve both attempt evidence and durable state. Use the virtual target observation and the existing fixture trace for their respective questions. Avoid a generic command model, a mechanical rewrite of unrelated assertions or a changed product protocol. Keep the explicit pre-cleanup source inventory in `C688_LandNeverRunsGitInTheSourceWorktree` and the half-reset no-push guarantee. Neither prevents an answer below the recording boundary.

**D-4. Stay in the current lanes.** No worker, launcher (CARD-2594), test policy, chunking, roster, ledger, schema or runtime budget changes. The default and runner catalogue reads showed eligible Windows and Linux lanes. Use Any for functional checkpoints and Windows for the comparable performance sample, with no host pin.

## Implementation slices

All paths below are under `tests/Antiphon.Tests/`. TestDesign owns the executable checkpoint manifest, minimum counts and controls. Keep the red commit separate from its fix.

### S1 — Prove and remove the two starts

1. In `TestHelpers/LandingFixtureGitInProcessTests.cs` add `C2593_Default_land_branch_checks_need_no_child`. Use an initialized default `LandingSafetyHarness`, its actual Git instance before the first land and a fresh `BeginOperationScope()`. Ask the two format questions once each. Check both results (success, empty output, no stderr), logical requests with the right working directory and **zero** scoped processes. On the base, two cold checks start children. That specific assertion must fail. Do not let warm memo hits prove the shortcut. Compare the same questions with an independent unaccelerated fixture reader outside the measured scope.
2. Add `C2593_Nonfixture_checks_and_faults_still_reach_git` in the same class. On a fresh instance show an unrelated valid ref reaches the existing runner, an invalid sibling returns 1, and a hooked cold fixture can still inject 128 for a generated name and observe the original diagnostic. Include cancellation and a different repository with a generated name. The accelerated path is opt-in only in the harness. A bare `LandingGitFixture` is the CLI control for these names. Use independent cold instances where the per-instance memo would mask fallback. These preservation checks can pass on base. No sleeps, empty tests or compile failures as red.
3. In `TestHelpers/LandingSafetyHarness.cs` and `TestHelpers/LandingGitFixture.cs` implement D-1/D-2 with one optional per-instance value. Fix the misleading comments here and in `TestHelpers/LandingFixtureGitInProcess.cs` about setup versus product calls. Keep the linked fixture independent of `LandingSafetyHarness` types. Re-run the witnesses and the measured selector. Confirm that the removed starts really are the fixture branch checks. Investigate any residual or displaced starts before claiming the saving.

### S2 — Preserve stronger publication evidence

- In `Application/AgentTaskLandPersistenceFailureTests.cs`, strengthen `C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup` for both commit cuts. Replace “any ls-remote” after restart with evidence that the **saved target** was observed for the **verified payload** on that attempt. In `TestHelpers/LandingGitFixture.cs`, capture the destination, requested SHA and result of the real virtual `ObserveAsync` call, delegating once to base. A single optional test callback set after restart suffices. Do not add it to `Observed` or change the command hooks. Require success, containment, the independent remote tip and the same value in `ObservedRemoteTargetSha`. Keep the operation ID, pre-restart unconfirmed state, acknowledgement boundary, source retention, eventual cleanup and zero push attempts. A source lookup or earlier observation alone must fail this witness. `AgentTaskLandingProtocol` resumes `PushStarted` through this exact intent.
- In `Application/AgentTaskLandPublicationTests.cs`, keep both branches of `C448_V22_ConfirmedPublicationUsesSavedReceipt`. Classify attempted pushes with the existing `TestHelpers/GitSubcommand.Of` in both tests, including global options. Require zero attempts on already-present and on recovery, exactly one on fresh publication, and bind that one to the verified SHA and target. Keep the saved receipt, recovery pin, remote source, deletion and independent remote checks. Do not filter out wrong-target or failed attempts before counting.
- These are assertion improvements to passing scenarios. Demonstrate sensitivity with isolated test controls for source-only evidence and a redundant push attempt, then restore. Keep the process regression in S1 as the red-first witness. Do not introduce an extra product failure to justify a test rewrite.

## Existing tests affected

[Impacted classes (CARD-1782)](../../testing-and-build.md#impacted-classes-card-1782) and `tests/impacted-classes.json` resolve the six proposed files to `test-fixture-cleanup` and `test-lane-category`. These are impact information for rc. There are no migration, public DTO/route, operation-label, remote-script or statement-budget changes.

- Direct witnesses are S1, S2 and the measured docs-only caller. No widening to the family or full assembly. `LandingGitFixture.cs` and `LandingFixtureGitInProcess.cs` also compile by link in `Antiphon.GitInProcess.Tests` and `Antiphon.Server.Git.Tests`. Those projects never opt in. Preserve their existing real CLI comparisons in `LibGit2VsGitDifferentialTests`, `LandingGitProcessSavingTests` and `GitPushUrlCacheTests`.
- Standalone `Infrastructure/LandingGitTests` still proves broken-config exit 128, untrusted stderr and the per-instance memo in `C498_RealStderrStaysSuppressed`, `C1714_Clean_status_that_wrote_stderr_is_untrusted` and `C975_InspectAsyncAlwaysReadsCurrentRegistrations`. Preserve `LandRequestWriteDiagnosticTests` injection and `AgentTaskLandHalfResetTests` refusal semantics. These unchanged contracts belong to normal qualification, not additional task rows.

## Performance budget

- **Selection and accounting.** Server integration tests with Git and PostgreSQL, one native `Antiphon.Tests` build per distinct committed input. Use the host slot and SHA-bound checkpoints, reusing verified output within the same input. `Antiphon.Tests` references `server/Antiphon.Server.csproj`, which references `src/Antiphon.Server.GitOperations` (assembly `Antiphon.Server.Git`) and `src/Antiphon.GitInProcess`. Only test consumers and the two linked test projects above are affected. Preserve the assembly-local strict limiter (width 1) on publication and docs-only, and the current Git-only limiter on persistence and fixture checks (width 4 at 8 CPUs by default). No Pty co-run. Preserve case isolation. No product deadline is under test.
- **Observed phases.** Cold build 1,468.21 s, admission 0 s for each of build and diagnostics, test driver lease 74 s, host lifetime 69.80 s, TUnit 68.56 s. Session DB initialization 11.30 s including overlapping model work, DB disposal 1.44 s. Separate container readiness and migration times unknown. Keep one lazy test container and migrated template per session, one template graph build (4.43 s), one isolated clone and private working tree per harness. Five Git clones here mean template copies (median 0.622 s, sample p95 0.760 s). Harness initialization including shared waits took 0.29–8.97 s per case and teardown 0.71 s sample p95. Case bodies including helpers took 8.88–21.81 s, nearest-rank p95 21.81 s across five mixed cases. These small-sample percentiles describe this trace only.
- **Starts and costs.** The fixture traced eight initial Git starts in the shared setup, charged once to the first persistence case. Warm template copy and teardown should add zero. Count the separate template-version probe and any launcher descendants outside that counter. Remaining starts including case preparation, land and independent oracles were 7/11 for publication, 11/11 persistence and 22 docs-only. Target two fewer per eligible case, 10 fewer over an otherwise identical cold roster. The check spans had median 118 ms and sample p95 818 ms (10 starts). The [R11 planning allowance](../../test-performance-standards.md#r11-stage-checklists) on slow Windows is about 0.6 s per call with up to three launcher processes per Git invocation in its example. Do not multiply measured waits by that factor. Linux should save the same starts, with elapsed benefit unmeasured. S1 adds zero eligible starts on green, two real reference calls and a few cold fallback calls. Budget at most six deliberate CLI calls beyond shared setup across those two tests. S2 adds no Git child for assertion bookkeeping.
- **Provisional planning bounds (CARD-2593).** Allow 15 s for shared DB readiness/model and migrations together, 5 s for template creation, 1 s per warm repository copy, 2 s per isolated database and seed, 2 s per disposal. Allocate up to 25 s per measured case including its own setup and teardown, 15 s per new fixture witness, about 75 s for the measured row and 45 s for the two new witnesses. Expect about 120 s of test execution if run separately, about 26.5 minutes including one comparable cold build, excluding admission. Track actual admission, discovery, build, container, clone, seed, body, per-call Git/DB waits, cleanup and unaccounted wall separately. Keep existing finite slot, process, DB and cancellation bounds. No new timeout in this plan. Do not turn one cold build or one mixed run into a class p95.
- **Calibration and comparison.** TestDesign should use comparable retained samples first. Collect one matched before/after pair on Windows and up to two more warm pairs if needed, with the same configuration, cache state, concurrency and load recorded. Use existing trace and phase exporters in fresh ignored directories under `.antiphon/test-tracing/card-2593/`, no OTLP or argument dumps. Verify TRX identities, drops, failures and skips. Derive any new per-test and row timeouts near 2× measured p95 of comparable samples (e.g. 22 s confirmed for one method would mean about 44 s), documenting provisional exceptions and sample size under this card. Keep admission separate from execution and respect CARD-1720. Any selection, batch or run expected or observed above 30 minutes requires a Debug handoff with timing evidence. Do not run the three historical full-class estimates as routine checkpoints.
- **Completion evidence.** Report before/after by class with SHA, host OS/load, filter, expanded counts, configuration, wall, summed case seconds, p95, starts by phase and wait time. Show the fixed five-case slice separately. Recover full-class baselines and post-change totals from matched qualification TRX, or commission bounded Debug measurements if unavailable or over threshold. Compare identical rosters, separating new tests. Missing class evidence stays outstanding. Require fewer eligible starts, preserved outcomes and no compensating increase elsewhere. Report noisy or negligible elapsed deltas honestly. Leave the cost ledger to its regular refresh.

## Known issues

A concurrent outside writer replacing fixture files or configuration after setup is unsupported under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29). A transient change healed by an existing retry can go unobserved. Neither warrants a second filesystem check, hash, watcher or retry. An intentional change to a remote between supported land operations is part of the protocol and still needs fresh observation.

## Verification design

### Inspection

Read at `0fd3b2c3f39de4c5979343fa4e90ba6dbbde32cc`. Only the two plan files differ from the diagnostic SHA. Test paths here are relative to `tests/Antiphon.Tests/`.

| Bodies inspected | Boundary and coverage |
|---|---|
| `TestHelpers/LandingFixtureGitInProcessTests.cs` (setup differential, seed and watched/refused cases), `LandingFixtureGitInProcess.TryRun`, `LandingGitFixture` construction, initialization, `RequiredAsync`, `FixtureGit` recording, hooks, process start, input, owned and unregister paths | V-1/2, R-1/2. Setup can synthesize a trace. Only the ordinary three-argument call reaches the new answer. The other entry points retain their current implementation. |
| `LandingSafetyHarness.InitializeAsync`, `Attach`, `BuildServices`, seed, restart, run, request, queue claim, operation read and save/transaction interceptors. `LandingEvidence.Enabled`, `GitTreeTemplate.CloneTo`, `TestDbFixture` and lifecycle | V-1–5. The harness assigns Evidence even when recording is off. Restart keeps the Git instance and rebuilds services. A new scope resets counters, while a new reader resets the branch memo. |
| `server/Infrastructure/Git/LandingGit.cs` execution, scope, validation, observation and owned push, `InProcessGitReads.TryAnswer`, `LandingGitProfile.Record` and `SubcommandIndex`, `GitSubcommand.Of` | V-1/2, R-1/2/4. The memo keys on the ref alone, caching exits 0 and 1. Process accounting wraps execution in a finally block. Cross-check actual starts in the trace. |
| `Application/AgentTaskLandPersistenceFailureTests.cs` F04 and `AgentTaskLandPublicationTests.cs` V22, `AssertRemoteSourceAsync`, `AgentTaskLandingProtocol` push, resume, observation and confirmation, `AgentTaskLandingState.HasPublication` | V-3/4, R-3/4. A saved PushStarted operation reaches the virtual target observation. Ordinary pre-push can use a combined read. Neither a source read nor the push exit establishes publication. |
| `Application/LandNonCodeSkipTests.cs` C1380 docs-only rebase, graph seed, blob batch and `PushIndependentAsync` | V-5, R-5. The independently advanced target makes original and rebased payloads distinguishable. |
| C688 source inventory, half-reset refusal, standalone C498, C1714 and C975, linked differential and memo tests | Preserve these boundaries by inspection and rc. No ordinary expansion to those methods. |

### Delivery inventory

No new or changed asynchronous delivery. The optional observation callback runs inline on the awaiting test path. It records the completed base call and returns its result unchanged. There is no new producer, recipient, durable queue, retry or session input. The harness uses a controlled verifier, mock event bus and `ReplyTo.None`. C1380 still exercises the existing real land queue. F04 recovers a database operation and a local bare remote by task and operation ID. Neither scenario claims notification delivery. No busy/eligible/enqueue crash matrix or UserPrompt substitute applies.

### Proves it works now

All five methods are server integration tests. Each V-number below identifies one exact method and its argument cases throughout this section.

V-1 · `LandingFixtureGitInProcessTests.C2593_Default_land_branch_checks_need_no_child` (one new result). Initialize one ordinary harness.

- Before any land or validation, wrap only the existing Evidence delegate to count calls and forward them. Check Observed remains false. Take trace and command offsets and a fresh operation scope on its own Git. Call plain RunAsync at Repository with check-ref-format and one full ref, once for SourceRef and once for TargetRef. Save results and profile, then dispose the scope.
- On a cold unregistered FixtureGit using the same home, task and directory, repeat the pair in its own scope. Require two reference processes. For each reader assert both successful results against explicit values (exit 0, empty output and diagnostic, WroteStandardError false) and compare them. Require exactly the two logical format requests, once each with the correct directory, in both recorder views where applicable. Require two harness evidence callbacks and zero RefFormatHits on first use.
- Check the harness process count last. In the ordinary environment it must be **0**. On the pre-fix commit only this assertion fails with **2**. Preserve the two-process expectation in a host explicitly started with in-process Git off or C448 evidence enabled. Check the host inputs independently of the new decision. Neither mode is allowed for the ordinary proof.

V-2 · `LandingFixtureGitInProcessTests.C2593_Nonfixture_checks_and_faults_still_reach_git` (one new result). Use a second initialized default harness. For each of the next three format probes use a distinct scope and require zero memo hits and one process. Check a valid case-only sibling `refs/heads/Master` (exit 0), an invalid sibling ending in ..bad (exit 1, git_exit_1), then the exact source in Observer (exit 0). Outside those scopes, resolve TargetRef in the canonical repository with the two arguments rev-parse and TargetRef. Require success and trimmed output equal to SeedSha. This different verb does not warm a format verdict.

- For the still-cold canonical target, inject a sentinel exit 128 and diagnostic through BeforeCommand. Require the exact injected result and one recorded request, no process and no later hooks on that short circuit. Next let the hook return null on that same name. Require one scoped process, no memo hit, success and once-only ordering of token hook, injection hook, before-observation, evidence and after-result callbacks. Delegate to the existing evidence writer. An injection alone would mask removal of the Observed veto.
- Remove the test hooks and restore the evidence delegate. Pass an already-cancelled token for that target and require OperationCanceledException. The observed pass warmed the base memo so the old path also cancels deterministically without a launch. This cancellation probe supplies no cold-start evidence. Use awaited completions throughout.

V-3 · `AgentTaskLandPersistenceFailureTests.C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup` (afterCommit false and true). Retain the real save fault and thrown exception at PushStarted with a push result. Read the active row in a fresh context. Require PushStarted and check PushExitCode.HasValue against afterCommit, then check the saved exit is zero when present. Require unconfirmed publication, null confirmation, no removal attempt, intact source and an independent read of the bare target equal to the added source. Save that tip and the non-null verified payload. Clear the attempt trace, restart services, then install an empty, per-attempt observation collector. Require Observed still false. Run recovery and read a fresh row for the same ID. Apply R-3 and R-4, require confirmation, complete cleanup and the independent remote-source check.

V-4 · `AgentTaskLandPublicationTests.C448_V22_ConfirmedPublicationUsesSavedReceipt` (alreadyPresent false and true). Run the added commit and seed-only cases. Require Complete, HasPublication, Landed and AlreadyPresent respectively, complete cleanup, correct verified SHA, receipt matching the independently read remote target, exact recovery source pin, deleted local source and preserved fetchable remote source. Apply R-4 to all attempted pushes.

V-5 · `LandNonCodeSkipTests.C1380_DocsOnlyRebasedLandRecordsNonCodeSkip` (one result). The additional verification path beyond the six listed above is Application/LandNonCodeSkipTests.cs. Reuse the existing bare target read in a local and require **ObservedRemoteTargetSha equals that tip**. Retain its comparison to RebasedSourceSha, divergence from OriginalSourceSha, advanced TargetBeforeSha, Landed, zero verifier calls, VerificationPassed false and the persisted Verify skip with detail non-code. This directly checks the receipt where the original SHA would be wrong. No additional Git or database call.

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | V-1 must expose the 2 → 0 change on the same two cold questions with an independent 2-start control. A missing logical call, a warmed memo, silent stderr drift or a missing directory record fails even with zero starts. |
| R-2 | V-2 checks both the decision and the fallback path. A successful fabricated answer on the wrong root, differently cased name or watched invocation fails the individual process count. Invalid, injected and cancelled outcomes must survive. |
| R-3 | V-3 requires a completed observation from **this restart** whose destination equals the saved triple (RemoteName, DestinationFullRef, RemoteFingerprint) and whose input equals before.VerifiedSourceSha. For that same observation require Reason to be null, ContainsSource true and Sha equal to the independent target tip. Require after.ObservedRemoteTargetSha equal to that tip. Match all fields on one record. Retain the operation ID. A prior read, source-only read or a successful read for a different payload cannot satisfy this. |
| R-4 | V-3 and V-4 count every attempt classified by GitSubcommand.Of before inspecting operands or success. Recovery and already-present require zero. Fresh publication requires exactly one with the verified SHA targeting the saved full target ref. Inspect the refspec as an operand without pinning global switches, the full command text or position zero. Keep the effect checks even if all attempts were counted. |
| R-5 | V-5 distinguishes a receipt carrying the original commit from one carrying the actual rebased remote tip. Keep the fixed five results of V-3 through V-5 separate from the two fixture tests for timing and attribution. |

### Guard inventory

One control per changed decision or protected assertion. The paths in G-1 that cannot opt in also need source inspection. Confirm the single assignment follows successful ordinary initialization, the source is default, no Git override is in use and Attach, workers, subclasses and independent readers cannot acquire that registration. Check the exact arity and unchanged overloads in G-8. V-1 and V-2 probe these boundaries through representative callers without initializing extra custom worlds or changing global settings mid-test.

| Guard | Plan reference and invariant | Control |
|---|---|---|
| G-1 | D-1. Registration belongs only to that initialized harness instance. | PC-1 |
| G-2 | S1. Both eligible cold questions avoid a child. | PC-2 |
| G-3 | D-2. The full successful syntax result agrees with Git. | PC-3 |
| G-4 | D-2. Requests remain visible once with their working directory. | PC-4 |
| G-5 | D-2. Valid names outside the ordinal pair still reach Git. | PC-5 |
| G-6 | D-2. An invalid sibling remains invalid. | PC-6 |
| G-7 | D-2. The registered root is mandatory. | PC-7 |
| G-8 | D-2. Only a plain two-argument syntax check can be answered. | PC-8 |
| G-9 | D-2. Watched pass-through calls retain the real runner and callbacks. | PC-9 |
| G-10 | D-2. Injected failures take precedence with the original diagnostic. | PC-10 |
| G-11 | D-2. A cancelled caller receives cancellation. | PC-11 |
| G-12 | D-2. The host's in-process opt-out wins. | PC-12 |
| G-13 | D-2. Evidence runs retain their original execution path. | PC-13 |
| G-14 | S2. The push-result cut distinguishes failure before commit from lost acknowledgement after commit. | PC-14 |
| G-15 | S2. An unconfirmed push cannot authorize source removal. | PC-15 |
| G-16 | S2. Capturing the completed observation is passive. | PC-16 |
| G-17 | D-3. Recovery needs this attempt's saved destination. | PC-17 |
| G-18 | D-3. The observation asks about the saved verified payload. | PC-18 |
| G-19 | S2. The successful target result must show containment at the independent tip. | PC-19 |
| G-20 | S2. The same operation stores that confirmed target before successful cleanup. | PC-20 |
| G-21 | D-3. Recovery makes no push attempt. | PC-21 |
| G-22 | D-3. Already-present and fresh publication permit zero and one attempt respectively. | PC-22 |
| G-23 | S2. The one fresh attempt binds the verified payload to the target. | PC-23 |
| G-24 | D-3. The rebased docs-only receipt names the actual published tip. | PC-24 |

### Positive controls

**24 guards, 24 mapped, 0 missing, 0 duplicate PC maps.** Pending, one compiling variant per ID. Every row is `higher-tier-required` with reason `binding-missing`, **binding required after Code**. No mutation pass in TestDesign, Code or Review. Review judges coverage and ordinary evidence. Only a separately commissioned post-land SourceLanding Mutation runs all 24. Bind the [mechanical contract](../../mechanical-pc-contract.md) at the confirmed operation and landed SHA, including exact files, unique preimages, hashes, patch, commands, environment, failure sites and case identities. No eligibility from this prose.

Use these method-scoped filters in `tests/Antiphon.Tests` for every phase. V-3 and V-4 use the pinned runner's parameter suffix wildcard. Check both actual arguments in fresh TRX.

| Method | Detecting filter | Baseline and restored cases |
|---|---|---|
| V-1 | `/*/*/LandingFixtureGitInProcessTests/C2593_Default_land_branch_checks_need_no_child` | 1 |
| V-2 | `/*/*/LandingFixtureGitInProcessTests/C2593_Nonfixture_checks_and_faults_still_reach_git` | 1 |
| V-3 | `/*/*/AgentTaskLandPersistenceFailureTests/C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup*` | 2, false and true |
| V-4 | `/*/*/AgentTaskLandPublicationTests/C448_V22_ConfirmedPublicationUsesSavedReceipt*` | 2, false and true |
| V-5 | `/*/*/LandNonCodeSkipTests/C1380_DocsOnlyRebasedLandRecordsNonCodeSkip` | 1 |

Start each phase in the ordinary environment below except where specified. Variants 1–13 target the fixture or harness. For S2 perturb only the indicated test input, recorded observation, trace or detached result, keeping the real Git and database effects and assertions intact. Never make an extra real push or delete a source to simulate an attempt. The last column gives the sole acceptable failure per named case. Check invalid exit before process count, injected diagnostic before callback totals, and attempt counts before inspecting a refspec.

| PC | Variant and reachability | Red cases and decisive assertion (expected → defect) |
|---|---|---|
| PC-1 | Leak the target answer to unregistered fixture readers. The control reader has identical coordinates but its own cold memo. | V-1, reference processes 2 → 1. |
| PC-2 | Suppress the harness opt-in. Both names are cold and otherwise valid. | V-1, scoped processes 0 → 2. |
| PC-3 | Set WroteStandardError on the source shortcut's successful result. The CLI control stays clean. | V-1, source stderr flag false → true. |
| PC-4 | On an eligible target record the wrong directory in Commands only. Trace and answer still succeed. | V-1, recorded target directory Repository → Observer (use the sibling observer path). |
| PC-5 | Use ordinal-ignore-case for the target comparison. No earlier check used the case variant. | V-2, Master processes 1 → 0. |
| PC-6 | Also accept the invalid sibling ending in ..bad. The legitimate case variant still reaches Git. | V-2, invalid exit 1 → 0. |
| PC-7 | Drop the repository comparison. The source is first asked in the observer clone. | V-2, other-root processes 1 → 0. |
| PC-8 | Accept any two-argument verb ending in an admitted name. The seed ref resolves in the canonical repository. | V-2, resolved target SeedSha → empty. |
| PC-9 | Ignore Observed at the shortcut. The previous injected answer never reached base or populated its memo. | V-2, watched target processes 1 → 0. |
| PC-10 | Erase the diagnostic when returning an injected 128. Keep the exit and short circuit. | V-2, injected diagnostic sentinel → empty. |
| PC-11 | Remove the cancellation throw on a hit. After hooks are cleared the shortcut precedes the warm base memo. | V-2, expected cancellation → normal success. |
| PC-12 | Start V-1 with `ANTIPHON_GIT_INPROCESS=off` for all phases. Ignore only this veto in the shortcut. The mode is read at process start. | V-1, opted-out processes 2 → 0. |
| PC-13 | Start V-1 with `ANTIPHON_C448_EVIDENCE` set to a fresh private phase directory, in-process mode on. Ignore only the evidence veto. Capture traffic is outside the probe. | V-1, evidence-mode processes 2 → 0. |
| PC-14 | In V-3 always arm the after-commit cut. The exception still occurs and the true case is unchanged. | V-3 false, saved PushExitCode.HasValue false → true. The true case passes. |
| PC-15 | After the injected failure append an attempted source worktree removal to the first trace before inspection. The source is still on disk. | V-3 both, attempted removal absent → present. |
| PC-16 | Count the new callback in Observed. It is the only test observer installed after restart. | V-3 both, Observed false → true at installation. |
| PC-17 | In the restarted collector replace each destination's FullRef with the saved SourceFullRef. Leave the real result alone. The refs differ even when a source lookup succeeds. | V-3 both, matching saved-target observation present → absent. |
| PC-18 | Record SeedSha as the requested SHA. The added source is distinct, while the target and response remain correct. | V-3 both, observation for before.VerifiedSourceSha present → absent. |
| PC-19 | Record the real response with ContainsSource false. Keep Sha and null Reason and return the untouched response to the protocol. | V-3 both, matching successful containment true → false. |
| PC-20 | Substitute SeedSha for ObservedRemoteTargetSha in the detached recovered row. The callback and remote still show the added commit. | V-3 both, stored target independent tip → seed. |
| PC-21 | After restart append one redundant push attempt prefixed by `-c` and a key=value option to the recovery trace. No ref moves. | V-3 both, recovery attempts 0 → 1. |
| PC-22 | Add one option-prefixed wrong-target push to the publication trace after publication. It must count regardless of destination or outcome. | V-4 false, attempts 1 → 2. V-4 true, 0 → 1. |
| PC-23 | In the fresh publication case replace only the sole recorded push refspec's destination with SourceRef. The count, verified SHA and durable receipt still agree. | V-4 false, verified-to-target refspec absent instead of present. The true case passes. |
| PC-24 | In the docs-only case copy OriginalSourceSha into the detached receipt's ObservedRemoteTargetSha. The existing rebase assertion proves the values differ. | V-5, saved target rebased tip → original SHA. |

For every [cycle](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451), force a clean baseline build and green, break and rebuild for red, restore exact bytes even on failure, rebuild and run the same filter green. Use local inherited children, separate external evidence and fresh isolated outputs per phase. Require exits 0/1/0, the full listed count each time, zero skips, only the named reds and every companion green. Reject missing, duplicate or extra cases, build, fixture or earlier failures, and stale binaries. Verify restored output identity, source and index. Keep all evidence outside the snapshot.

### Out of scope

No changes to production syntax policy, process or journal ownership, registration reads, status trust, fault or cleanup protocol, remote deletion, delivery, lane policy or cost ledger. No redundant checks for outside writers to owned paths. No full-class timing runs in ordinary Code, no new CLI suite and no general assertion migration.

### Existing tests affected

The five selected methods belong to LandingFixtureGitInProcessTests, AgentTaskLandPersistenceFailureTests, AgentTaskLandPublicationTests and LandNonCodeSkipTests. The docs-only change is confined to the rebased receipt assertion. CARD-1782 maps these paths to `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests` for rc. Retain the linked projects and unchanged tests named in the plan for normal qualification. No migrations, public DTOs/routes, operation labels, remote script functions, statement budgets, production OS branches or limiter changes.

### Measurement and acceptance

Use the [recorded Windows run](#measured-baseline) as the before sample when its raw evidence and settings match. CP-2 is the exact after selector. Run it first on the fixed build so a fixture probe cannot warm its template. Preserve a fresh absolute `ANTIPHON_TEST_TRACE_DIR` under ignored `.antiphon/test-tracing/card-2593/<attempt>/` per invocation. Leave OTLP, stack/argument capture, legacy trace file, C448 evidence and both Git opt-outs unset. Use the checkpoint driver's per-row `phase/` journal. Check for exporter drops and incomplete records. Join each test trace by trace ID and argument identity, and phase rows by native ID in TRX StdOut. Keep private artifacts local.

| Fixed Windows slice | Before cases / summed TRX s | Before fixture starts | Target starts with identical cold setup | Format starts before → after |
|---|---:|---:|---:|---:|
| V-4, publication | 2 / 26.825 | 18 | 14 | 4 → 0 |
| V-5, docs-only rebase | 1 / 21.809 | 22 | 20 | 2 → 0 |
| V-3, push-result recovery | 2 / 39.757 | 30 including 8 shared | 26 including 8 shared | 4 → 0 |
| Fixed slice | 5 / 88.391 | 70 | 60 | 10 → 0 |

Charge cold template work once, moving those eight starts out of the initiating case before comparing callers. Normalized publication/docs/recovery totals are 18/22/22 → 14/20/18. Check each case loses its own two starts. Reconcile landing spans marked spawned with fixture process-start spans and enclosing waits, including starts outside the format checks. A shortcut before base may emit no server span. Keep logical fixture evidence and check for displaced work. Require all five outcomes, no extra starts elsewhere and attribution of any difference. Never gate a test on faster wall time. Compare measured wall, summed case time, per-case distribution and inclusive waits separately. The observed candidate cost was 1.806 s across five cases, with **zero guaranteed wall saving**.

Record both SHAs, run IDs, attempts, filters, exact TRX identities, passes/failures/skips, SDK, configuration, platform, CPU/load, limiter widths, tool versions and cache warmth. Match the original Windows conditions including the roster. Separate queue wait, build, discovery, container/readiness, model/migrations, clone, seed, body, teardown, external calls (Git, DB, HTTP, filesystem, other), overlapping spans and unattributed wall. Keep unavailable measurements unknown. Report nearest-rank p95 with sample size. No comparison of Linux wall with Windows wall.

If the original raw artifacts cannot be recovered or the pair is unmatched, retain that limitation and obtain a matched Windows pair through the bounded measurement work in the performance budget. Use the CP-2 filter only at the pre-fix and fixed inputs, one pair and at most two more warm pairs if needed. Reuse a matching CP-2 result. Keep the fixed slice and **full-class** evidence distinct. Recover full before/after totals for all three measured classes from matched qualification TRX and traces, joining split groups by unique case identity. Report missing cases or traces as outstanding. The retained Linux reports reviewed here have no matching full TRX pair. For missing or over-budget class measurements hand off bounded Debug work with the exact missing roster. The cost ledger and a five-case run cannot establish full-class savings.

### Cost

- **Code floor 59 minutes** = 28 + 26 + 5. Two distinct committed inputs require two builds. CP-3 reuses CP-2 and saves one cold build (Linux median 523.90 s, about 8.7 min). Expected work at the proxy medians is about 23 min across two invocations. Using the plan's single Windows cold build plus test allowances gives about 25.2 min red and 26.5 min green. Slot wait is separate. If Code runs on Linux, a separately placed Windows CP-2 costs about 25.7 min with a cold build. Each additional matched pair costs up to two such invocations, recorded separately.
- **Calibration.** Retained scheduled reports under `/work/retained`, unique run IDs from `20261216-000100-f644` through `20261218-174555-6253`, Debian 12, 24 logical CPUs, one-minute loads 2.92–61.81. Select successful granted analyzer-off `tests/Antiphon.Tests` builds (312, execution p95 743.27 s). Pair each granted green, zero-skip row with that build by ID, adding executedSeconds only. Nearest-rank median/p95 for 1–2 cases (92) was 620.30/818.03 s, p95 run `20261216-023429-7c20`. Five cases (20) gave 680.06/776.54 s, p95 run `20261216-042937-f4e1`. The 1–2 case driver alone gave 86.24/130.25 s. Round twice those p95s up to whole minutes. Admission p95 was 180 s for builds, 210/225 s for the two row sizes. These are size proxies. Exact-filter and Windows p95s remain provisional under CARD-2593. Recalibrate with the ordinary receipts and bounded matched samples above. Keep current finite deadlines and report CARD-1720's importer headroom separately.
- **Mutation floor 888 minutes** estimated separately if commissioned. V-1 × 6, V-2 × 7, V-3 × 8, V-4 × 2 and V-5 × 1 exact filters above. Budget 12 min per forced build plus host, setup, method and teardown from the small-row medians, with 1 min per control for restoration checks. Baseline 288 + red 288 + restore 24 + green 288. **Combined floors 947 minutes** before admission, authoring, binding, diagnostics and reporting. A Windows-only estimate at 26 min per phase is 1,896 min for Mutation. These are independent phases, never one scheduled batch. No control is charged to Code. Any selection, batch or run forecast or observed over 30 min requires Debug with SHA, roster, run ID, host/load and phase evidence.

**[R10/R11](../../test-performance-standards.md#r10-cheap-seams) per-case budget.** Count direct Git invocations below on the default path. The three application totals come from the Windows trace. Their internal phase splits are estimates from the bodies. Reconcile against the new trace. Add the shared setup and platform costs below.

| Case | Private setup | Code under test, before → after | Independent checks | Teardown | Estimated direct starts after |
|---|---:|---:|---:|---:|---:|
| V-1 | 0 | 2 → 0 | 2 cold CLI | 0 | 2 |
| V-2 | 0 | 4 → 4 | 0 | 0 | 4 |
| V-4 seed / added commit | 0 | 6 / 10 → 4 / 8 | 1 observer fetch each | 0 | 5 / 9 |
| V-3 each cut | 0 | 10 → 8 across both attempts | 1 observer fetch | 0 | 9 |
| V-5 | about 10 fixture calls plus 1 cold blob batch | about 12 → 10 | 0 expected | 0 | 20 fixture + 1 batch |

- One test host per row. Share database startup and migrated template once per session and the Git template once per cold cache key (8 fixture starts plus one version probe per host using the template, only the probe on cache hit). Give each case its own clone, home, refs, memo, trace and cloned database. Restart services over the same database in V-3. Windows clone adds 0 Git starts. Linux `GitTreeTemplate.RefreshIndexes` adds about 3 unprofiled starts per default clone (canonical, source, observer). V-5 also starts one direct cat-file batch on a cold blob cache. Count these outside the 70/60. No per-case shell, dotnet worker, browser or fake agent. Record driver, container helpers, launcher and Git descendants separately where visible.
- Six deliberate S1 calls on green cost about 3.6 s at 0.6 s per Windows invocation. The ten removed calls represent about 6 s at that planning rate. At three processes per launcher the respective projections are 18 and 30 processes, without multiplying elapsed waits again. Expect the same ten fewer invocations on Linux, with elapsed benefit unknown. Real processes here distinguish the actual CLI fallback from the fixture answer and preserve real publication, independent fetch and crash-boundary evidence in the harness's owning assembly. All new S2 bookkeeping is in memory.
- Use the minimum seeded graph, one added file for fresh publication and recovery, one independent target advance for V-5. Resolve unchanged setup directly or in process. Keep one bounded pair of names and linear scans of each attempt's trace. No nested history scan, sleep, clock threshold or product budget change. Only independent worlds overlap within the existing strict width 1 and Git-only width 2–4 limiters. Run the rows serially, without Pty. No missing seam or blocking budget gap.

### Checkpoints

Closed ordinary scope. Commit and push both S1 tests first with the original fixture implementation. Run only `S1-red`. Expect exit 1, V-2 green and V-1 red specifically at Processes (actual 2, expected 0). Commit and push the S1 fix and the S2 witnesses including the docs-only assertion, then run `S2` once at their final HEAD. CP-3 is the green replay of CP-1. CP-2 keeps the exact five-case sample uncontaminated by the new methods. All functional rows are portable (Any). Use Windows for the comparable sample without pinning a host. A Linux run proves functionality only. If needed, commission just CP-2 on Windows for measurement.

Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-18-card-2593-land-git-reads-plan.md --after S1-red --expected-source-sha "$(git rev-parse HEAD)"` and use `--after S2` at the fixed commit. Wait through exit 75 with `scripts/antiphon checkpoints wait --run <run-id>`. The tool takes the slots. Exit 4 means unrun. Keep the original CHECKPOINT lines, admission, clean SHA, verified build, report and fresh per-row TRX. Check exact expanded rosters including both booleans. Reject discovery, build or fixture errors, skips, extra or missing identities. Green requires exit 0. No routine repeats after green. Run `scripts/antiphon evidence-diff --base <full-Code-task-base-SHA>`.

Derived execution allowance `max(30, 2 × sum + 10)` is 66 min for S1-red, 72 min for S2, 128 min for the full table arithmetic. Never run both groups at one SHA. No total override. The importer derives 84/78/15 min row limits and warns above 45 min. Each of the first two rows includes an indivisible cold build. Further splitting would duplicate setup. Compare actual execution with the 28/26/5 min estimates and apply the 30 min Debug rule even when the tool would keep running. Admission is bounded separately at 45 min per acquisition, default hard walls 111/117 min.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2593-red/` | cold-before | `/*/Antiphon.Tests.TestHelpers/LandingFixtureGitInProcessTests/(C2593_Default_land_branch_checks_need_no_child*)\|(C2593_Nonfixture_checks_and_faults_still_reach_git*)` | V-1, V-2, R-1, R-2 | 2 executed, 1 pass, 1 fail at V-1 Processes, 0 skipped | 2 | 28 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2593-green/` | land-slice | `/*/Antiphon.Tests.Application/(AgentTaskLandPublicationTests*)\|(LandNonCodeSkipTests*)\|(AgentTaskLandPersistenceFailureTests*)/(C448_V22_ConfirmedPublicationUsesSavedReceipt*)\|(C1380_DocsOnlyRebasedLandRecordsNonCodeSkip*)\|(C448_F04_PushResultAcknowledgementCannotAuthorizeCleanup*)` | V-3, V-4, V-5, R-3, R-4, R-5 | 5 executed, 5 pass, 0 failed or skipped | 5 | 26 | true |
| CP-3 | S2 | CP-2 | cold-after | `/*/Antiphon.Tests.TestHelpers/LandingFixtureGitInProcessTests/(C2593_Default_land_branch_checks_need_no_child*)\|(C2593_Nonfixture_checks_and_faults_still_reach_git*)` | V-1, V-2, R-1, R-2 | 2 executed, 2 pass, 0 failed or skipped | 2 | 5 | true |
