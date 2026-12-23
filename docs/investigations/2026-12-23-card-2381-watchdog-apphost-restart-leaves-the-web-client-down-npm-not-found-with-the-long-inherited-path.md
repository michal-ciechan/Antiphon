# CARD-2381 — Watchdog AppHost restart leaves the web client down

**Confirmed on rc24. Recommend closing as superseded by CARD-2379 on master**
`2568fee814df65c759a74197d8dcbaf70227ff3b`. CARD-2379 still shows Backlog on
the Antiphon board. Its native Node fix landed in
`f77ff018354c62bffb1d1b5c7c049dc0bae35160`, with readiness checks refined in
`cfc1f6672d16f651cc0ea506b87bcaffc97d0279` and the Windows fixture in
`9d0522340fe68f755838544aa33f9edc62e2133f`.

## Why rc24 reported success

The stored Windows report (`scripts/antiphon delegate status 77777fc2`,
2026-12-09) identifies rc24 `2657344218a2402456c7b37f0eb5fea6742b76a1`,
which lacks the fix. Both watchdog launches (04:26 and 04:44 UTC) logged
`'npm' is not recognized`. The delegate reproduced it with 18,144 PATH
characters. With 178, npm 11.5.1 resolved and both client and ingress returned
200 after restart. Report `8cb6891d` recorded 183 client “no endpoints
configured” errors with API health 200 on that same pin.

On rc24, `Antiphon.AppHost/Program.cs:92-96` delegated serving to npm.
`cmd.exe` discarded the oversized PATH before the serve script
could start. Dashboard, API health and a matching SHA sufficed for exit 0
(`scripts/lib/Antiphon.Nightly/AppHostRestart.cs:433-455,481-485` on rc24).

## What master does

The scheduled watchdog uses PowerShell to launch dotnet directly
(`scripts/lib/Antiphon.Nightly/AutostartInstall.cs:395-396,414-415,501-504`,
`scripts/lib/antiphon-cli.ps1:79-82,209`). Windows keeps the inherited PATH,
resolves an absolute `node.exe` and runs `scripts/serve.mjs` directly
(`Antiphon.AppHost/Program.cs:93-95`, `DesktopClientResource.cs:11-15`,
`ClientNodeExecutable.cs:5-18`). CARD-2379 explicitly allows this alternative
to PATH trimming. Dependency installation separately resolves npm before
invoking the shell (`scripts/lib/Antiphon.Nightly/DevAspire.cs:258-273`,
`ClientTools.cs:103-109`, `NightlyTestsPlan.cs:716-746`).

## Verification on the master SHA above

Linux TUnit ran nine cases in `tests/Antiphon.Tests.Scripts/Scripts/` via
`scripts/antiphon build-slot`. All passed, zero skipped. `DesktopAppHostIngressTests.cs:13-75`
covers resolution past 8,191 characters, missing Node and public ingress.
`AppHostRestartTests.cs:36-89` covers success, client 502 and lost API health.

I also ran `AppHostWatchdog.Run` with its production `CaptureRestart` callback
against two fresh `AppHostWorld` fixtures (`tests/Antiphon.Tests/Scripts/AppHostWorld.cs:115-128,245-275`).
Both began with three rounds of `health=200 client=502 ingress=200`.

| Client after launch | Logged restart result | Restart lock | Watchdog exit |
|---|---|---|---|
| Still 502 | `1=timeout/build` | Retained | 0 |
| Recovered to 200 | `0=healthy` | Removed | 0 |

Restart requires HTTP 200 on 17203. The watchdog records the restart result
and counts both attempts toward cooldown. Its own exit 0 means the observation
completed (`scripts/lib/Antiphon.Nightly/AppHostRestart.cs:488-514,542-554`,
`AppHostWatchdog.cs:113-143,442-458`).

## Limits and activation

The Windows-only cases in CARD-2379 [CP-3 and CP-6](../superpowers/plans/2026-12-09-card-2379-round-1-repair.md#checkpoints)
exercise a client PATH of at least 16,000 characters and the registered task
actions. I did not run those cases or inspect the live desktop from Linux.

Closure requires no server restart or runner rollout. An older desktop picks
up native Node on its next AppHost restart from updated source. Legacy
`antiphon.cmd` registrations need an idle AppHost-only refresh. Desktop
maintenance stays in place after cutover (`docs/apphost-runbook.md:357-361,371`).
