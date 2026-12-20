# CARD-2643 – Let Grok try its own refresh after access expiry

Plan and verification design, 2026-12-20. Source inspected at `ee0a31b67298f20074e9e3bb21c6aad975f32494`.

**Allow the ordinary Grok launch when the expired credential object contains a property named `refresh_token`.** The runner decides whether Grok may try. Grok owns authentication, refresh, rotation and any subsequent sign-in challenge. No extra process or network request on the admission path.

## Ground truth

| Card premise or requirement | Evidence at the base | Consequence |
|---|---|---|
| CARD-0647 blocks a launch after six idle hours. | CARD-0647 introduced the file check. Commit `95d7189856f0b7bab37a622e329a016bba0ef61c` added expiry handling. [GrokAuthProbe.Measure and Decide](../../../src/Antiphon.SessionRunner/GrokAuthProbe.cs) walk objects and arrays, accept any future or unparseable expiry, and reject all parsed expiries at or before the clock. They ignore refresh metadata. | Reproduce with a fake clock. Six hours is the card's observation. There is no lifetime constant to tune. |
| A valid refresh will work on first use. | [CARD-0324 §2 and §3.4](2026-09-02-card-0324-grok-pool-auth-detection-plan.md#34-pre-launch-credential-probe-fast-path-saves-the-worktree-and-the-60-s) recorded a successful pre-request refresh of expired access on desktop Grok 1.0.13. The [image](../../../docker/session-runner-grok/Dockerfile) defaults to 1.0.41. The probe comment reports no status command on 1.0.67. Neither observation proves refresh on today's installed runner. | The card reports access expiry at 14:49Z on Dec 20 after the 08:49Z login. Planning predates that window. Live result pending. |
| A server 409 is the only gate. | [AgentTaskService.RefuseUnauthenticatedGrokAsync](../../../server/Application/Services/AgentTaskService.cs), [AgentTaskDispatcher.TryFailRunnerGrokCredentialProbeAsync](../../../server/Application/Services/AgentTaskDispatcher.cs) and [PhoneHomeCommandDispatcher.RejectSignedOutGrokAsync](../../../src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs) all act on explicit `LoggedIn == false`. The runner rechecks before start. | Fix the shared runner answer. A create override alone cannot attest CLI behavior. |
| An unreadable store should refuse. | I/O, denied access and over-limit reads currently return null with `unreadable`. Callers admit null. Invalid JSON currently shares the presence fallback with valid JSON lacking expiry. | This is an intentional tightening required by the brief. Distinguish failed reads/parsing from a valid legacy store. |
| The existing expired fixture represents no refresh. | [GrokAuthProbeTests.Store](../../../tests/Antiphon.SessionRunner.Tests/GrokAuthProbeTests.cs) always adds the marker, including in expiry and cache tests. [GrokA2AUnitTests.Auth](../../../tests/Antiphon.SessionRunner.Tests/A2A/GrokA2AUnitTests.cs) omits it. | Separate the two fixtures explicitly. Keep the existing expiry and cache assertions meaningful. |

## Decisions

- **D-1. Check the exact, case-sensitive property name in the same object.** In the existing recursive walk, collect a local due-expiry flag and a local refresh-name flag per object, independent of field order. Count that pair as eligible alongside a live expiry. Never pair data across array elements, scopes, parents or children. Skip the refresh property's value. A file-wide search would let an unrelated marker admit an expired scope.
- **D-2. Keep expiry semantics and the wire shape.** Retain `TryReadExpiry`, the existing `expires_at` and `expiresAt` spellings, fractional precision handling, strict future comparison and any-live rule. Valid JSON with no expiry or an unparseable expiry keeps its existing presence behavior. A marker only attests that a name exists. An empty, null, revoked or stale value could still lead to a failed launch. Checking the token's value or importing the desktop parser would violate the names-only constraint.
- **D-3. Fail closed on a configured store we cannot read.** Keep missing-file handling, including disappearance on read. Route both existing size guards, I/O and access errors and invalid JSON to false with the fixed `unreadable` error. Move the `JsonException` catch from `Decide` into the filtered read-error handler in `Measure`, after the specific missing-file catch. Keep unconfigured home and unavailable RPCs unknown. A blanket refusal of null would change other contracts.
- **D-4. Keep the check local.** A preliminary authenticated call introduces traffic, another failure path and possible interactive login within the dispatcher's five-second pre-claim budget. A keepalive spends quota while idle. API-key fallback changes billing. Reject all three. Preserve the bounded file read, never add reads or copies, and interpret only key names and existing expiry metadata. Never surface JSON, token values, exception text or identifiers from the store.

| Measured store, in decision order | LoggedIn | AuthMethod | Error |
|---|---|---|---|
| Home unconfigured | null | null | `unconfigured` |
| Missing file | false | null | null |
| Read failed, over cap or malformed JSON | false | null | `unreadable` |
| Any future expiry, or any due expiry with its own refresh marker | true | `auth_file` | null |
| Valid legacy presence or unparseable expiry | true | `auth_file` | null |
| All expiries parsed and due, no paired marker | false | null | `expired` |

## Blast radius

[RoutingProviderAuthProbe](../../../src/Antiphon.SessionRunner/RoutingProviderAuthProbe.cs) uses an uncached probe for phone-home. The existing provider-auth read, create/retry, queued dispatch and final launch see the same decision on a fresh measurement. A refusal keeps the existing 409 `provider_sign_in_required` or queued `AuthenticationRequired` handling. A transient read failure can now refuse a launch. Check readability and retry after repair. The probe never caches a refusal.

[Standalone A2A](../../../src/Antiphon.SessionRunner/GrokA2A/GrokTurnRunner.cs) shares this decision on a cache miss. Its five-minute positive cache, invalidation on recognized sign-in failure, turn deadline and sign-in remedy stay intact. A cached positive may mask a file change until invalidation or expiry. An unusable marker can admit another attempt if Grok leaves it behind. Interactive sign-in detection still fails startup without typing into the prompt. There is no new input wait or session lifecycle change.

The [desktop probe](../../../src/Antiphon.Agents.Pty/GrokCredentialStore.cs) already recognizes refreshable scopes under its own value, environment and unreadable-file rules. Leave it, other providers, switches, server logic, routing, secrets and billing unchanged. Activation requires a runner carrying the fix. An older runner keeps the old answer. Rolling back the runner restores the old policy without a data change.

## Slices

One slice **S1**, two separately pushed commits. Run the corresponding checkpoint after each committed HEAD.

1. **S1-red** — change only `tests/Antiphon.SessionRunner.Tests/GrokAuthProbeTests.cs` and `tests/Antiphon.SessionRunner.Tests/PhoneHomeCommandDispatcherTests.cs`. Make refresh an explicit fixture option, default absent. Replace both cannot-tell assertions for unreadable files. Add the witnesses below. Keep the source under test unchanged for CP-1.
2. **S1-green** — implement D-1–D-3 only in `src/Antiphon.SessionRunner/GrokAuthProbe.cs`. Correct stale comments in that file, `RoutingProviderAuthProbe.cs`, `PhoneHomeCommandDispatcher.cs` and `PhoneHomeSettings.cs` in the same directory. Update the runner OAuth paragraph in `docs/agent-credentials.md`, the provider-auth row in `docs/ops-http.md` and both the summary and troubleshooting table in `docs/session-runner-a2a.md`. Run CP-2 with the same tests.

## Operational witness pending

The caller can settle the CLI question separately at the first **actual expired** window after 2026-12-20 14:49Z. Use the affected runner and original OAuth home, no intervening login, no API key and no competing use. Record installed CLI version, runner revision and UTC. Use only a metadata projection of expiry and marker presence. If expiry already advanced, defer to the next natural expiry. Never open, print, copy, edit or attach the store or raw provider logs.

Once the updated probe is active, use one authorized cold Grok smoke task with a unique harmless reply, no tools and no retries. Cap observation at two minutes, record task/session identity, launch disposition, matching complete transcript UserPrompt, reply and whether expiry moved into the future. Confirm normal release or arrange ordinary owner cleanup. A matching reply plus expiry advance without another writer demonstrates refresh for that version and idle interval. A pre-launch 409, warm reuse, concurrent refresh or timeout is inconclusive. If Grok starts and demands sign-in, record that outcome and investigate refresh lifetime or revocation separately before attributing cause. One failure cannot establish a lifetime. This operational observation is outside Code's automated checkpoints.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). Both rows use the portable SessionRunner Grok Unit batch. `Antiphon.SessionRunner.Tests` directly references SessionRunner, CustodyTestChild and FakeLlmApi. Only the runner probe, contracts and in-process dispatcher are exercised. No graph change or slow component to extract. Wider runner dependents, including TUI, Codex integration, server tests and E2E, stay with rc selection.

- One build and test host per SHA. No build reuse across changed source. Allow 60 s build including native staging, 6 s discovery/startup, 1 s fixture prep, 4 s aggregate test body, 2 s cleanup and 14 s driver overhead, about 87 s per row and 174 s total before queueing. Expect under 0.5 s per case. No host-speed assertions.
- Each test owns its injected data or existing tiny temporary directory. One synthetic string over the cap, otherwise small objects. No shared mutable state, polling, sleeps, live provider, HTTP, database, migrations, clone, AppHost, Docker or readiness work. Zero child starts in setup, body and teardown on Linux and Windows. Build-time helpers are charged to build. No process limiter needed. Use `FakeTimeProvider` for expiry and cache TTL.
- [CARD-2616 measurements](2026-12-19-card-2616-plan.md#performance-budget) give a **provisional** same-project proxy. Debian 12, 24 cores, load 6.57–38.83, 18 green rows of 1–10 results, median 65 s, charged p95 242 s, admission p95 390 s. Witness `20261217-150630-f853` CP-2 at `4e7f025935004a4a8a30afd1673be2312d2a4bc7`. Use about twice those p95s, 8 min execution and 13 min admission headroom per run. Exact roster and Windows samples are absent. No new per-test timeout. Record both runs and the next three comparable rc samples per OS under CARD-2643, then recalibrate against measured p95 per CARD-1404.
- Keep TRX and reports under ignored `.antiphon/checkpoints/<run-id>/`. Set `ANTIPHON_TEST_TIMING_ROOT` to a fresh ignored timing folder per invocation. Retain membership, durations, timing references and unedited CHECKPOINT lines in the task report. Separate slot, build, fixture, local filesystem, body, teardown and wall time by SHA, host, load, platform and run. Mark missing spans unknown and leave unattributed remainder explicit. Refer any selection or run over 30 minutes to Debug with its evidence.

## Verification design

### Inspection

The probe, router, create/retry and pre-claim callers, launch backstop, A2A check and fixtures above were inspected at the base. Use actual `ProbeAsync` with injected `fileExists`, `readAllText`, fake UTC and `ListLogger`. Use only fabricated inert strings, never a real home. Review the parser diff for name-only refresh handling and no new raw logging. A negative output assertion alone cannot prove which fields were inspected.

### Delivery inventory

No new asynchronous delivery or persistence. The observable boundary is the provider-auth answer and whether the existing launcher receives the same request. The recording runtime stands in for process start. It makes no claim about model delivery or token validity.

### Proves it works now

Use `GrokAuthProbeTests` for V-1 through V-5. Each is one result. Fix the clock at 12:00Z and use synthetic ISO timestamps on the same date.

| ID | Method | Case and decisive outcome on green | Base red |
|---|---|---|---|
| V-1 | `C2643_Refresh_is_local_to_the_expired_object` | First put an 11:00Z expiry and a marker in different objects in an array. Require false and expired. Repeat with the expiry at noon and no marker to pin equality as due. Then put both on one credential, testing either field order, including the existing camel-case expiry alias. Require true, auth_file and no error. Exclude the synthetic sentinel from serialized DTOs and captured logs. | Paired case gives false |
| V-2 | `C2643_Existence_check_failure_refuses` | Replace An_unreadable_store_cannot_tell. Inject IOException during existence check. Require false, unreadable and no auth method. | null |
| V-3 | `C2643_Read_denied_refuses` | Replace A_file_that_cannot_be_read_cannot_tell. File exists, read throws UnauthorizedAccessException with an inert sentinel. Same refusal, no sentinel in logs or DTO. | null |
| V-4 | `C2643_Oversize_refuses` | Inject valid JSON padded with spaces to MaxAuthJsonChars + 1. Same refusal. | null |
| V-5 | `C2643_Malformed_json_refuses` | Inject truncated JSON. Same refusal. Keep valid no-expiry presence covered independently. | true |
| V-6 | `PhoneHomeCommandDispatcherTests.C2643_Grok_launch_follows_the_store` | Three argument rows named refresh, expired and denied. Use the real GrokAuthProbe through Dispatcher, ProviderAuth and Launch with Request for grok and RecordingRuntime. Refresh gives Result and one matching start. Both refusals give 409, ProviderSignInRequired and zero starts. Also check the returned provider DTO against D-2/D-3. | Refresh refused, denied admitted, expired already refused |

For V-6 inject a stable fake store into the real probe per case. Send both frames and assert the launch outcome first. An expired credential without a marker is a negative control that must pass on both revisions.

### Guards the regression

| ID | Existing GrokAuthProbeTests method | Preserved behavior |
|---|---|---|
| R-1 | `A_future_expires_at_is_signed_in_and_a_past_one_is_not_and_neither_leaks_the_file` | Omit refresh on the expired fixture. Keep expired error, future admission, nine-digit fractions and redaction checks. |
| R-2 | `A_signed_in_answer_is_cached_until_the_ttl_or_an_invalidation` | Omit refresh on the expired rewrite. Keep both TTL and invalidation transitions. |
| R-3 | `Missing_auth_json_is_signed_out_and_a_present_file_is_signed_in_without_its_contents` | Missing refuses, valid no-expiry file admits. |
| R-4 | `One_live_credential_keeps_the_store_signed_in` | One future credential still wins. |
| R-5 | `Another_provider_is_refused` | Unsupported provider stays 400. |

### Guard inventory

G-1 through G-3 cover scope and expiry, G-4 through G-6 cover unreadable stores, G-7 covers disclosure and G-8 covers launch refusal. Each row below pairs one guard with its detecting method.

### Positive controls

All eight PCs are **pending** for separately commissioned post-land Mutation only. Run one exact detecting method per break, verify the indicated assertion red, restore and run the same method green. Use synthetic fixtures only. Bind the edits to the landed code before execution.

| PC | Guard | Compiling change | Detecting filter | Expected red |
|---|---|---|---|---|
| PC-1 | G-1 Paired refresh admits | Ignore the paired flag | `/*/*/GrokAuthProbeTests/C2643_Refresh_is_local_to_the_expired_object` | Paired credential refused |
| PC-2 | G-2 Scope isolation | Let any marker in the walk qualify the entire store | `/*/*/GrokAuthProbeTests/C2643_Refresh_is_local_to_the_expired_object` | Split objects admitted |
| PC-3 | G-3 Due without refresh refuses | Accept every parsed due expiry | `/*/*/GrokAuthProbeTests/A_future_expires_at_is_signed_in_and_a_past_one_is_not_and_neither_leaks_the_file` | Past credential admitted |
| PC-4 | G-4 Read failure closes admission | Return unknown on read denial | `/*/*/GrokAuthProbeTests/C2643_Read_denied_refuses` | Null instead of false |
| PC-5 | G-5 Cap closes admission | Return unknown on over-limit text | `/*/*/GrokAuthProbeTests/C2643_Oversize_refuses` | Null instead of false |
| PC-6 | G-6 Invalid JSON refuses | Restore parse-error presence fallback | `/*/*/GrokAuthProbeTests/C2643_Malformed_json_refuses` | Malformed file admitted |
| PC-7 | G-7 Output excludes store data | Inject the literal fake sentinel into the formatted probe log without reading any field | `/*/*/GrokAuthProbeTests/C2643_Refresh_is_local_to_the_expired_object` | Log exclusion fails |
| PC-8 | G-8 Refusal precedes runtime start | Skip the Grok launch backstop | `/*/*/PhoneHomeCommandDispatcherTests/C2643_Grok_launch_follows_the_store` | Refused rows start |

### Out of scope

No CLI login, real auth store access, keepalive, token exchange, provider reroute, production smoke, deployment or mutation in Code. The live question has the separate operational witness above.

### Existing tests affected

The two changed classes are the entire ordinary scope. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) path lookup also selects `TestFixtureCleanupGuardTests` and `C0824WorkspaceSlotCustodyTests` through test paths and dispatcher comments. Leave these and derived readers to rc. Relevant existing callers include `GrokA2AUnitTests`, `CodexProviderAuthRoutingTests`, `PhoneHomeTaskCreateTests`, `RunnerGrokCredentialProbeDispatcherTests` and desktop `GrokCredentialStoreTests`. No migration, public DTO shape, route, operation label, remote script function or statement budget changes.

### Cost

Code floor 16 minutes across two committed revisions. One combined filter saves a second host start per revision. Pending Mutation floor 8 controls × 2 runs × 8 minutes = 128 budgeted minutes across independent method runs, about 23 minutes expected before queueing. Guards 8, mapped 8, missing 0, duplicate mappings 0.

### Checkpoints

Closed list on the portable **Any** lane. Runner defaults and inventory were read at planning time. Leave placement unpinned. The two class prefixes and five existing method prefixes match only the listed classes and methods together at the base. No C2643 prefix exists there. Bind the six planned methods to the final source and verify the roster after expansion. Require exactly ten probe results and three launch variants in each fresh TRX. CP-1 must fail V-1 through V-5 and the two specified V-6 variants. Build, fixture and discovery errors never qualify.

Run once per pushed HEAD with `CP-n` replaced by its row. The single-row execution cap overrides the derived 30-minute total to track the measured proxy. Wait on exit 75 with `scripts/antiphon checkpoints wait <run-id>` through settlement. Exit 4 means unrun.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2643-grok-sign-in-expiry-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m --total-timeout-override-reason "CARD-2643 single row at twice comparable p95"
```

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.SessionRunner.Tests -> bin-c2643-red/` | grok-red | `/*/Antiphon.SessionRunner.Tests/(GrokAuthProbeTests*)\|(PhoneHomeCommandDispatcherTests*)/(C2643_*)\|(A_future_expires_at_*)\|(A_signed_in_answer_*)\|(One_live_credential_*)\|(Missing_auth_json_is_signed_out_*)\|(Another_provider_is_refused*)` | V-1 to V-6, R-1 to R-5 | 13 executed, 7 named failures, 6 passed, 0 skipped | 13 | 8 |
| CP-2 | S1-green | `tests/Antiphon.SessionRunner.Tests -> bin-c2643-green/` | grok-green | `/*/Antiphon.SessionRunner.Tests/(GrokAuthProbeTests*)\|(PhoneHomeCommandDispatcherTests*)/(C2643_*)\|(A_future_expires_at_*)\|(A_signed_in_answer_*)\|(One_live_credential_*)\|(Missing_auth_json_is_signed_out_*)\|(Another_provider_is_refused*)` | V-1 to V-6, R-1 to R-5 | 13 passed, 0 failed or skipped | 13 | 8 |
