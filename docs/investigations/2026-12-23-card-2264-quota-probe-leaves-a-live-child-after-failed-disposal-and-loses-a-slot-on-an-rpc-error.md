# CARD-2264 — Quota probe leaves a live child after failed disposal and loses a slot on an RPC error

**Both defects reproduced on master `93e2e745aed1ba5e036fe4f31998ed21f9182329`. Keep open for Plan.**
Since CARD-0290 review `f78bf6c6` at `e0d0515ab9a51f607b152677a1ce6e34b1c4f4db`, only
`e44b10378f5ea092817ae0dbae554b0fb385249a` touched the probe. It moved the file and changed the interface and settings injection.

On 2026-12-23, `tests/Antiphon.SessionRunner.Tests` filter `/*/*/CodexSubscriptionUsageProbeTests/*` passed 34/34 in 84.81 s with zero skips.
A separate 21 s replay used the compiled probe and monitor, synthetic stdio children and a 25 s read budget.
Both builds and runs used `scripts/antiphon build-slot` on Linux x64, .NET 9.0.23.
Excerpts are from task `163cf89b`, gitignored `.antiphon/evidence/163cf89b/transcript.log`.
Probe lines refer to `src/Antiphon.SessionRunner.Codex/CodexSubscriptionUsageProbe.cs`.

## One binding fills all 24 entries

With two bindings configured, the replay rotated A through 24 generation directories and kept B fixed.
Each A child returned an initialization error and entered a 45 s sleep. The kill callback always threw `Win32Exception`.
Independent process handles supplied the live counts in transcript lines 12–19.

```text
SAME A1=Unavailable extraStarts=0 live=1
ROTATION A=2 AUnavailable=2 live=2 B=Observed Bstarts=1 Bremaining=73
ROTATION A=23 AUnavailable=23 live=23 B=Observed Bstarts=1 Bremaining=73
ROTATION A=24 AUnavailable=24 live=24 B=Unavailable Bstarts=0 Bremaining=null
REAPER beforeDispose failuresIn5.5s=24 live=24
DISPOSE returned attempts=24 live=24
DISPOSE after5.5s+secondDispose extraAttempts=0 live=24
CLEANUP owned=33 fixtureKilled=24 live=0
```

The probe reserves each physical directory separately (116–128, 376–385). Failed termination retains that entry after the request releases its concurrency permit (74–95, 135–170, 337–357).
At 24 entries, the global cap refuses B before launch (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:847–852`).

Disposal cancels and awaits the five-second cleanup loop **before** its final sweep (35, 208–233).
That sweep puts survivors back, but `_reaper ??=` keeps the completed task (175–205).
New reads and repeat disposal return immediately (76, 221–222). Only the fixture stopped the survivors.

## A late update followed by an error consumes the UTC slot

After matching account reads 2 and 3, the child received quota request 4, sent its first `account/updated`, then returned a result or
`{"id":4,"error":{"code":-32000,"message":"synthetic"}}`. It remained ready to answer.
Controls changed one identifier at read 5 or omitted the notification. Transcript lines 2–10 follow.

```text
RPC update-success ids=1,initialized,2,3,4,5,7,8,9 status=Observed remaining=73 ms=1220
RPC changed-user ids=1,initialized,2,3,4,5 status=AccountUnverified remaining=null ms=1005
RPC changed-workspace ids=1,initialized,2,3,4,5 status=AccountUnverified remaining=null ms=1004
RPC error-alone ids=1,initialized,2,3,4 status=Unavailable remaining=null ms=1127
RPC update-error ids=1,initialized,2,3,4 status=Unavailable remaining=null ms=1047
SWEEP 10:00 stored=1 calls=1 rows=10:00/Unavailable/null
SWEEP 10:01 stored=0 calls=1 rows=10:00/Unavailable/null
SWEEP 10:29 stored=0 calls=1 rows=10:00/Unavailable/null
SWEEP 10:30 stored=1 calls=2 rows=10:00/Unavailable/null,10:30/Observed/73
```

The notification sets the retry flag (628–639). On a matching error, `ReplyAsync` throws `InvalidDataException` (569–581) before read 5 and the retry decision (326–335, 288–300).
The catch returns `Unavailable` (152–157) with nearly 24 seconds left.

With a controlled clock and in-memory store, a healthy reply was available from 10:01.
`SweepStandingAsync` recorded the failure and excluded that generation until 10:30
(`server/Application/Services/SubscriptionUsageMonitorService.StandingQuota.cs:14–15,35–41,83–117`).
Production SQL also selects the latest slot regardless of outcome (`server/Infrastructure/Data/SubscriptionQuotaObservationStore.cs:13–32`).

## Coverage and activation

In `tests/Antiphon.SessionRunner.Tests/CodexSubscriptionUsageProbeTests.cs`, rotation and opt-out allow the second kill to succeed (107–165).
Persistent failure covers one retained home with fixture cleanup after disposal (206–231, 405–418).
Late updates during quota reads get successful replies (254–276, 484–525).

The runner owns the singleton (`src/Antiphon.SessionRunner.Codex/CodexRunnerComposition.cs:24–31`, `src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs:919–931`).
A change confined to the probe requires a rollout to the affected runners. No server restart is needed.
Both switches default off (`docs/agent-kinds.md:556–575`). Live settings and incidence remain unknown. No real account or PostgreSQL was used.

## Not done, noted

Reserve the binding and home until exit, require exit or a live cleanup owner at disposal, and reverify both IDs before one retry within the original deadline when the first late update precedes a matching error on request 4.
