# Why the Grok input disconnect failure escaped review before group 76

Windows Impact run `23091e6c` on `rc/2026-12-22` at
`48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` passed 334 of 335 cases in
`antiphon-ordinary-all-group-76`. The only failure was
`GrokRulesReadyOrderingTests.Ambiguous_input_preserves_launch_and_waits_for_transcript(disconnect)`
after 14.3 s. The leading explanation is a load-sensitive test timeout.
The desktop TRX was unavailable on server2, so the exception type and the slow
operation remain unconfirmed.

## What the assertion establishes

In [the test](../../tests/Antiphon.Tests/Application/GrokRulesReadyOrderingTests.cs#L62-L92),
`ShouldAssertException: error` identifies line 91. The preceding assertions established that
the peer saw the Input frame and the adapter had not been killed. The later checks for a
single attempt, a pending verdict and late transcript confirmation had yet to run.

The fixture starts a 15 s cancellation timer and separately waits up to 8 s for launch.
That wait includes the asynchronous work before the Input frame, socket abort handling and
database work after the lost reply. The fake transport clock stays still for `disconnect`.
On expiry, `WaitAsync` throws, the test stores the exception in `error`, then cancels and
drains launch while discarding its eventual result. A launch fault also sets `error`.
The entire 14.3 s case finished before the 15 s timer would normally fire. That
duration includes setup and disposal and cannot identify which path ran.

The expected disconnect faults the outstanding waiter with `ConnectionClosedInFlight`
in `PhoneHomeLiveConnection.DisposeAsync`. The queue preserves the charged attempt,
`GrokRulesRefreshService.InitializeAsync` detects the missing verdict, and
`AgentSessionService.LaunchInteractiveProcessAsync` retains the running session.
An ordinary launch failure for this local harness would normally set `Killed` during
cleanup and fail the preceding assertion. No evidence points to disk exhaustion.

## One Linux run at the pin

Debug `f42fd108` used separate build slots with zero admission wait, native Debug outputs
and `-p:UseAppHost=false`. The build took 402.28 s with 2,614 warnings and zero errors. One exact class run
on server2 under .NET 9.0.23 took 60.497 s including discovery and fixtures.
All five cases passed, with zero skips. The other two readiness cases took 1.080 s
and 4.712 s. The three ambiguous Input cases ran in the order below.

| Fault | TRX total | Harness creation | End of creation to start of disposal |
| --- | ---: | ---: | ---: |
| timeout | 12.767 s | 5.152 s | 5.744 s |
| cancellation | 1.669 s | 0.295 s | 0.736 s |
| disconnect | 1.396 s | 0.227 s | 0.662 s |

The last column bounds launch from above and includes setup of the session row and
verification after launch. It comes from the `harness create` and `harness dispose` spans.
The timing spread illustrates why total case time is a poor estimate of the 8 s wait.
One class run cannot establish a Windows p95 or reproduce contention from the full group.

## Introducing commit/card

CARD-1892 commit `edaa607c86054fdf8c34a73136282ef7245fde84` introduced both timers
and the `error` assertion. The test, queue, launch and phone-home paths match master
at `e3426205f6b0a3b2a2a9a0a0e17bef610a1c9b67`. Board searches including archived
cards for `GrokRulesReadyOrdering` and `Ambiguous_input` returned no results.
`ambiguous input` found CARD-1892, the original destructive-cleanup incident.

## Approving reviews

The [CARD-1892 review history](2026-11-10-why-missed-g83-grokrulesreadyordering.md#approving-reviews)
records two Full reviews. Both selected CP-4 `/*/*/GrokRulesReadyOrderingTests/*`
on server2. Review `d552541f` passed 5/5. Review `caeec914` first lost all five
to Testcontainers startup cancellations and then passed 5/5 in a serial rerun.

## Outside the selection

Both reviews included this Integration test in
`tests/Antiphon.Tests/Application/GrokRulesReadyOrderingTests.cs`.
Neither exercised the concurrent Windows workload of group 76. The exact timing of
the abort and the launch wait under that load remains unknown.

## Cheapest pre-land check

`server/Application/Services/GrokRulesRefreshService.cs` →
`/*/Antiphon.Tests.Application/GrokRulesReadyOrderingTests/*`

`scripts/antiphon impacted-classes --path server/Application/Services/GrokRulesRefreshService.cs --json`
already selects this class via `input-delivery-uncertainty`. The test file alone also
selects the class. A wider selection would add cost without controlling the timing.

## Exemption

None. [Group 83](2026-11-10-why-missed-g83-grokrulesreadyordering.md) failed
at `written` before Input arrived. Commit `5918cb3d0fa9b3e8403645327c44635285cb87c3`
already moved the rules deadline to 30 s on this pin. The 8 s launch wait is separate.

## Native follow-up

Read the complete exception and stack from the finished group with
`scripts\antiphon.cmd trx-failures` against
`C:\Antiphon\releases\candidates\rc-2026-12-22-48fcd5ec169a\logs\2026-12-22-0916-23091e6c\antiphon-ordinary-all-group-76.trx`.
A `TimeoutException` at the test's line 85 without an inner launch frame would support
the wait hypothesis. A fault inside launch needs investigation at its throwing frame.

After the native lock releases, use a separate Windows worktree at the pin and run
the class once with no competing builds. Keep the case enabled for the next Impact run.

```powershell
scripts\antiphon.cmd build-slot --label g76-build -- dotnet build tests/Antiphon.Tests '-p:UseAppHost=false' --nologo
scripts\antiphon.cmd build-slot --label g76-class -- dotnet run --project tests/Antiphon.Tests --no-build '-p:UseAppHost=false' -- --treenode-filter '/*/Antiphon.Tests.Application/GrokRulesReadyOrderingTests/*' --report-trx --report-trx-filename g76.trx --results-directory .antiphon/g76-native/
```

If the wait recurs, capture the elapsed time at peer receipt, socket abort, waiter
completion and launch return before changing any deadline. Preserve the disconnect
and late-confirmation assertions. A diagnostic pass does not qualify the failed Impact run.
