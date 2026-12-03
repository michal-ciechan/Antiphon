# CARD-0280 — Provide safe queue-test clock factory and guard

CARD-0279 is an exact duplicate of CARD-0280 and was already archived for that reason. Keep CARD-0280 as the canonical card. Master has a reusable advancing clock and fixed the original hanging fixtures. The queue-host guard required by CARD-0254 S4 is still missing, and the polling mechanism can still hang if a frozen provider reaches it.

## Board evidence

The Antiphon board ID is `8988ca03-7414-47ad-b0b6-51556c701703`. Board-scoped GETs of both full cards and both revision histories returned HTTP 200 on 2026-12-03. The titles and all 667 bytes of the descriptions match.

| Card | Board row | Status and history |
| --- | --- | --- |
| CARD-0279 | `95b831ce-5a97-4cff-bd75-94e64f301a96` | Archived from Backlog at `2026-08-31T08:53:23.231138Z`. Archive revision 1, `01a05705-f49f-7f9f-a33a-8c3e786d455d`, records that the CARD-0254 build task filed both cards and its report referenced CARD-0280. |
| CARD-0280 | `567de71c-70db-443c-a3eb-078c4aea56d8` | Unarchived Backlog. Content revision 1 recorded the legacy priority migration on September 2. Content revision 2 added `client` and `bug` on November 26. The current description matches CARD-0279 in full. |

The card and revision reads used the CLI's board-scoped HTTP routes directly because the checkout had no published CLI cache and the launcher would bootstrap a build. See `scripts/antiphon:41`, `scripts/antiphon:55`, and `scripts/lib/Antiphon.Nightly/CardCli.cs:719`, `:1108`, and `:1115`. The investigation used Git and read-only HTTP. There were no builds, test runs, code changes, or board writes.

## Evidence on master

Source pin is `origin/master` at `eba132b2eab8495eff189bf543a873c657234ced`. CARD-0254 S4 calls for both an approved clock and a repository contract limited to queue-host tests. See `docs/superpowers/plans/2026-08-31-card-0254-agents-md-size-optimization-plan.md:250` at `552132be9cd795970fc6fc3527b974e7712fc334`.

**Confirmed mechanism.** CARD-0222 recorded four hung runs of the old Herdr parity fixture. The Herdr and PtyHost dumps both showed `Task+DelayPromise` under `SettlePostEvidenceAsync` during channel delivery. Three patched class runs each passed 5/5. See `docs/investigations/2026-08-28-card-0222-antiphon-tests-hang.md:74` and `:93`, introduced in `7a8ee9e464e72da5be6010f2bcf025b445d43445`.

The same mechanism is present in the pinned queue. Verified delivery calls `SettlePostEvidenceAsync` before sending Enter. Once live metadata exists, polling ends when the sequence has been stable for the configured interval or the provider's UTC time reaches the three-second deadline. With a constant provider time `t` and the default 500 ms settle interval, both `t - t >= 500 ms` and `t >= t + 3 s` stay false. A provider that inherits real timers wakes the loop while UTC stays fixed. The delay can still be canceled, and missing live metadata is an early exit. See `server/Application/Services/SessionMessageQueueService.cs:4543`, `:5147`, and `:6490` and `server/Application/Settings/SupervisionSettings.cs:339`.

**Shipped coverage.** `cf1029b20cd5c167e016ea0a86782b0ca2cfc1de` moved the two original fixture clocks to real UTC plus an offset in `tests/Antiphon.Tests/Application/HerdrAlwaysOnChannelParityTests.cs:1081` and `tests/Antiphon.Tests/Application/AgentSupervisionTests.cs:782`. CARD-0735 added `ScaledTimeProvider` and `BridgeQueueHarness.HarnessOptions.ClockSpeed` in `79c68358a8986a2da534acb666fe0c63abfcb616`. `6cff76eae6326654794ed68d6da8564adabcd9f2` later added an injectable source while retaining the system-clock default. At speed 1 it provides the shared advancing offset clock. See `tests/Antiphon.Tests/TestHelpers/ScaledTimeProvider.cs:16`, `:26`, and `:47` and `tests/Antiphon.Tests/TestHelpers/ScaledTimeProviderTests.cs:26` and `:78`. Those tests exercise clock and timer behavior.

## Structural findings

- The shared harness accepts any `TimeProvider`, registers it for the real queue, and permits custom service registrations before building the provider. Its sole clock validation is mutual exclusion with `ClockSpeed`. A repository search for clock/provider references and invariant tests found no queue-host admission contract. See `tests/Antiphon.Tests/TestHelpers/BridgeQueueHarness.cs:64`, `:137`, `:159`, `:205`, and `:291`. `tests/Antiphon.Tests/Invariants/EfLambdaClockGuardTests.cs:18` checks EF query lambdas.
- Hand-built queue graphs bypass the shared harness. The dead-session reconciliation fixture registers a manually advanced `FakeTimeProvider` and the real queue in the same graph. Its fake runner explicitly throws from the snapshot path and documents that early exit as its protection. See `tests/Antiphon.Tests/Application/AgentTaskDeadSessionReconciliationTests.cs:914` and `:1298`, with the CARD-0228 note from `64764a9c2cc1c47988ca234b0e87c8ddc6583b9e`.
- Some queue-host tests need exact logical time for receipt backoff. The standing-resume receipt fixture advances to one second before each boundary and then exactly onto it while asserting zero adapter input. Phone-home outage tests already keep a frozen directory clock and a separate advancing queue clock. See `tests/Antiphon.Tests/Application/StandingResumeReceiptReadinessTests.Pages.cs:93` and `tests/Antiphon.Tests/TestHelpers/PhoneHomeOutageHarness.cs:49`.

The historical hang and current failure mechanism are confirmed. The reviewed fixtures establish that frozen providers still enter queue graphs and that some callers deliberately exercise paths that avoid delivery waits. A current failing test run and a complete inventory of which callers can reach timed delivery remain unverified.

## Not done, noted

- M, test-only. Reuse `ScaledTimeProvider` through `BridgeQueueHarness` and direct timed-delivery fixtures, with a focused `QueueTestClockGuardTests` repository contract. Cover unsafe injection and deliberate receipt-only clocks, whose exact-time assertions would be at risk from a broad clock conversion.
