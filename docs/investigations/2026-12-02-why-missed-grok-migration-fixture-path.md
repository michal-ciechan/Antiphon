# Why the Grok migration fixture depended on PATH

Windows qualification run `74e1a80b` at `9aa8b1d25d0ecc307d888a44287ea0f3fbaf35b8`
failed all six cases of `GrokRulesResumeMigrationTests` in `antiphon-ordinary-all-group-98`.
The fixture selected a fake protocol adapter but configured a bare `grok` executable.
Standing start ran executable preflight before the adapter or the migration checks.
On server2, the same baseline assembly passed all six cases with Grok on `PATH` and
reproduced all six Windows failures with Grok absent from `PATH`.

## Introducing commit/card

CARD-0395 added the fixture's bare executable in `d0c50c2e555aebfcecac7773640c041f60fd0d7b`.
Standing start already checked the executable, a safeguard introduced in
`8687e20928902e0b0c4af8446014ef5675490161`. The prior qualification pin
`1732062b9db6cf33b3421e1e7ea5115f6fb3d4b2` has the same fixture and preflight.
The earlier qualification process's `PATH` is unverified.

## Approving reviews

CARD-0395 has one recorded Review, `ab6a73ae-13f6-48c0-9d87-ecd424bc6558`, with
outcome `Found` and no typed Full or Interim scope. Its report records 147 passing
`GrokRules*` cases in `Antiphon.Tests` and a successful live Grok dispatch. The exact
filter and any later approving review are unverified. The implementation continuation
records six passing migration cases. [CARD-0395 verification and live acceptance](2026-09-06-card-0395-rules-transport-acceptance.md)

## Outside the selection

The class is an Integration test under `tests/Antiphon.Tests/Application` and falls within
the reported Grok rules selection. The missed condition was executable preflight on a host
without Grok on `PATH`. The fixture now uses the existing executable path from
`AgentControlServiceFixture` and keeps the fake adapter for the launch.

## Cheapest pre-land check

`tests/Antiphon.Tests/Application/GrokRulesResumeMigrationTests.cs` -> `/*/Antiphon.Tests.Application/GrokRulesResumeMigrationTests/*`

Run that class with Grok absent from `PATH` to exercise the fixture on the same footing as the
Windows qualification host.

## Exemption

None.
