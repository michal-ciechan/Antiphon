# CARD-2445: limiter-refused launch reads - checkpoints

Code task 950850b3. The brief named the read paths and asked for one isolated build and one exact filter per row, covering only the new or changed test classes. No separate plan was written; this file is the closed checkpoint list and the record of what the fix does.

## Change

- `SessionRunnerHttpClient.ProbeCapabilitiesAsync()`: a capability read that fails without a definite answer (limiter, circuit, deadline, transport) is retried after 0.25, 0.5, 1 and 2 s, inside the existing 5 s probe deadline. A definite answer (HTTP status, bad body, nothing listening, a null body) is final, as before. A refused refresh keeps the last snapshot and resets the probe time, so the next caller probes again instead of reading "no snapshot" for the 5 minute TTL.
- `GetSessionGenerationCapabilityMismatchAsync`, `GetNamedTabPlacementCapabilityMismatchAsync` and `GetSessionBackendCapabilityMismatchAsync`: with no snapshot and a refused probe, they throw `RunnerLaunchDeferredException` (503, `runner_read_refused`) before any POST. They no longer say "does not advertise" or "cannot host" for a probe that never got an answer. The transcript gate keeps treating no answer as no evidence.
- `RunnerTerminalSession` snapshot, text and sequence reads retry a limiter or circuit refusal with the same 3.75 s backoff, then throw `RunnerReadRefusedException`. That type is an `HttpRequestException`, so `RestartFailurePolicy` still classifies it as infrastructure, and its message names the refusal. Claude's startup readiness (`ClaudeStartupReadiness.RunAsync`, which reads through `SnapshotScreenAsync`) and the quiet/visible waits get the retry through these reads.
- `AgentSessionService.LaunchInteractiveProcessAsync` releases the adapter without a kill for `RunnerLaunchDeferredException` while the row is still Starting. `LaunchInteractiveAsync` leaves the session untouched for it, as it does for `WorkspaceAdmissionBusyException`. `AgentSessionLaunchQueue` retries it under the same Starting generation and marks the launch deferred, which also keeps the never-started delivery watchdog off the session.
- `ISessionRunnerClient.ReadLaunchCapabilitiesAsync` is the launch-path capability read. `SessionRunnerHttpClient` runs it through the same retrying probe (0.25/0.5/1/2 s inside the 5 s deadline) and returns a cached snapshot when a refresh is refused. With no snapshot, a non-definite refusal throws `RunnerLaunchDeferredException` before any POST. `RoutingSessionRunnerClient` and `RunnerScopedSessionRunnerClient` forward the method; the interface default probes once and defers only a classified non-definite refusal that is not `NoAnswer`, so a fake that returns null stays a conflict. `GetCapabilitiesAsync` itself is unchanged.
- `GrokRulesRefreshService.PrepareLaunchAsync`, `RunnerGrokAdapter.StartAsync` and the grokRulesFileV1 check in `SessionRunnerHttpClient.StartAsync` use that read. A limiter refusal defers before Encode, before `_started`, and before POST. A definite answer that lacks grokRulesFileV1 stays `grok_rules_transport_unsupported`. The queue already retries `RunnerLaunchDeferredException`.
- `HerdrLane.PreflightNamedPlacementAsync` and `HerdrLane.InspectPaneAsync` use the same read. Preflight has no queue: the deferral is the 503 returned to Start, and a definite miss stays `herdr_refused`. Inspect keeps a cached herdr-attach snapshot when a later refresh is refused.

Not changed, and why:
- A read that stays refused after the session has started still ends the launch. The process exists, and the release invariant says it must be killed, pooled or owned. The failure now names the refused read and is classified as infrastructure.
- The card `StartAsync` path and the direct `ResumeAsync` path have no retry loop. A deferral there fails the session with the deferral message, and the kill is a no-op on an adapter that never started.
- Giving launch reads their own limiter or a small queue is the card's separate design question. It is not part of this change.

### Checkpoints

One isolated build and one exact filter per row. CP-2 reuses CP-1: same project, same After group. `Min` is the TUnit executed count, including `[Arguments]` rows.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.Runners.Tests -> bin-c2445-runners/` | refusal | `/*/*/RunnerLaunchReadRefusalTests/*` | V-1, V-2, V-3, V-4 | 0 failed | 12 | 3 | false |
| CP-2 | S1 | CP-1 | runner-regress | `/*/*/(SessionRunnerGenerationWireTests*)\|(SessionRunnerCapabilityGateTests*)\|(SessionRunnerHttpClientHerdrWireTests*)\|(RunnerTerminalSessionGenerationTests*)/*` | R-1 | 0 failed | 36 | 1 | false |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2445-tests/` | deferral | `/*/*/AgentStartRecoveryTests/C2445_A_launch_deferred_by_a_refused_runner_read_retries_without_kill_or_failure` | V-5 | 0 failed | 1 | 12 | false |
| CP-4 | G | `tests/Antiphon.Tests -> bin-c2445-lanecat/` | lane-category | `/*/*/TestLaneCategoryGuardTests/*` | R-2 | 0 failed | 2 | 14 | false |
| CP-5 | G | `tests/Antiphon.Tests.Invariants -> bin-c2445-cleanup/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 0 failed | 1 | 4 | false |
| CP-6 | GR | `tests/Antiphon.Tests -> bin-c2445-readpoll/` | read-poll | `/*/*/Card1761RunnerReadPollTests/*` | R-2 | 0 failed except the two inherited methods below | 20 | 14 | false |
| CP-7 | S3 | `tests/Antiphon.Tests -> bin-c2445-grokread/` | grok-read | `/*/*/(GrokRulesPrepareLaunchReadRefusalTests*)\|(RunnerGrokAdapterReadRefusalTests*)\|(SessionRunnerHttpGrokRulesReadRefusalTests*)\|(HerdrLaunchReadRefusalTests*)/*` | V-6 | 0 failed | 9 | 15 | false |

- V-1: a capability probe refused once, then allowed, still launches. This holds for the sessionGenerationV1, named-tab and herdr-backend gates (3 rows).
- V-2: a probe that is always refused throws `RunnerLaunchDeferredException` with reason `limiter`. Nothing is POSTed, neither "does not advertise" nor "cannot host" appears, and the next launch probes again (3 rows). A definite 404 still refuses after one read (1 row).
- V-3: a started-session screen, text or sequence read refused twice, then allowed, returns the answer (3 rows). A read that is always refused throws `RunnerReadRefusedException`, which names the refusal (1 row).
- V-4: Claude startup readiness reaches Ready across one refused snapshot (1 row).
- V-5: a launch deferred by a refused runner read is not killed or failed. The queue retries it, and the session ends Running.
- V-6: a launch whose spec carries GrokRulesPayload, and whose capability read is limiter-refused, throws RunnerLaunchDeferredException before any POST. Nothing is killed, no failure is written, and the queue retries the same Starting generation. This holds at PrepareLaunchAsync, RunnerGrokAdapter.StartAsync, and SessionRunnerHttpClient.StartAsync (3 rows). A definite answer that lacks grokRulesFileV1 stays grok_rules_transport_unsupported (3 rows). Herdr named-tab preflight uses the same read: a limiter refusal defers, and a definite miss stays herdr_refused (2 rows). A cached herdr-attach snapshot is not discarded when a later one-shot read is limiter-refused (1 row). The refused rows are red before that read goes through the retrying probe; the definite-missing rows are green by design. Preflight has no queue: the deferral is the 503 returned to Start.
- R-1: the existing wire, capability-gate, herdr-wire and terminal-generation classes stay green (36 today).
- R-2: the `tests/impacted-classes.json` rows whose globs match this diff (`scripts/antiphon impacted-classes --range e732e40f1b..HEAD`): `runner-read-poll` (`Card1761RunnerReadPollTests`, 20), `test-lane-category` (`TestLaneCategoryGuardTests`, 8), `test-fixture-cleanup` (`TestFixtureCleanupGuardTests`, 1). `runner-read-poll` is `"windows": "required"`: the Linux row runs here, and its `windowsFilters` entry is owed on the native Windows lane, not passed. Group G is post-fix guards on the tip; it has its own builds, so it does not reuse the S2 output. CP-6 is alone in group GR because it carries an inherited red, and a red row makes the tool refuse to validate the whole run.

Inherited red in CP-6: `Card1761_Pty_output_wait_refreshes_the_frame_when_the_sequence_moves` fails every time, and `Card1761_Pty_output_wait_snapshots_only_when_the_sequence_moves` fails some of the time. Proof: the same class run against a copy of the tip test output with `Antiphon.Server.Runners.dll` swapped for one built at base e732e40f1b gave the same failures in 2 of 2 runs. The swapped dll has no `RefusalTolerantReadAsync` (md5 6e72c175 vs tip a2225d4a). Cause: CARD-2400 (06d0378ad, already in base) moved the exit-watcher delay onto the injected `TimeProvider`. These two tests leave the exit watcher running under `PollStepTimeProvider`, which fires every timer at once and advances the clock by its due time. The watcher spins and uses up the 400 ms (and 250 ms) fake-time windows of `WaitForOutputAsync`. The sibling test that calls `StopWatching()` stays green. This is a test-only fix outside this card.

All CP-1 rows and the V-5 row were red before the fix: commits 8159815277 (11 of 12 red; the definite-404 guard is green by design) and e5fd83aa0a (`refused.Killed`). The V-6 refused rows were red at 0001f88a6e97c9ff64a2c27656fdcbf0078b5428 (5 failed, 4 definite-missing rows green) before this read went through the retrying probe.

Code runs `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-14-card-2445-launch-read-refusal-checkpoints.md --after S1 --expected-source-sha <HEAD>`, then the same with `--after S2`, `--after G` and `--after GR`. An earlier G run (20261214-075931-4147) used a combined CP-4 with Min 28. That Min was wrong: `TestLaneCategoryGuardTests` has 2 tests, and the grep that gave 8 also counted `[Test]` inside its fixture text. That run is superseded.

Mutation (pending, method-scoped):
- PC-1: drop the `ThrowIfCapabilityProbeRefused` call in the generation gate; V-2(generation) goes red.
- PC-2: make the probe loop break after one attempt; V-1 goes red.
- PC-3: remove the `_capabilitiesProbedAt` reset; the re-probe half of V-2 goes red.
- PC-4: make `RefusalReason` return null; V-3 and V-4 go red.
- PC-5: delete the `RunnerLaunchDeferredException` catch in `LaunchInteractiveProcessAsync`; V-5 goes red (Killed).
- PC-6: delete the queue's `RunnerLaunchDeferredException` catch; V-5 goes red (no retry).
