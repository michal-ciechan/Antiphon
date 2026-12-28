# Why a missed version probe looked like a missing land capability

Windows run `8d38f36d` at `7501a3243271c5f54ef7e415ed87eef1f628a957` failed
one of 437 cases in `operator-cli/all`. C603 saw an unavailable SHA after
6.4 seconds. The output cannot tell whether the stub received the GET.
The land stub already closes its listener and awaits its pump. It does
not call Stop before Close as the separate Kind stub did.

## Introducing commit/card

CARD-0495 introduced the generic capability refusal in
`25c81dcf75c316ad9625505c40af9481769d52e9`. CARD-0603 added the recovery
case in `17fe003cfdc0a0344501c6371ced6797bbdae479`. The C# port
`57acbee0ff82883fae48ee6b3a005f3857d24273` kept the refusal and moved
the synchronous CLI into the test process alongside the loopback stub.
The probe and the stub pump compete for worker time. Delaying a compatible
reply past the one-second override and the five-second default reproduced
the exact refusal on Linux. Both requests reached the stub. Neither sent
a POST. This establishes a sufficient cause, not the historical Windows timing.

## Approving reviews

No approving Review ID, scope or executed filter was verifiable in the
checkout. [Unit 28](../superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md)
records the port and the loopback tests. It provides no per-review result.

## Outside the selection

The Integration test in
`tests/Antiphon.OperatorCli.Tests/Application/DelegateScriptAdoptTests.cs`
exercised owner identity over a real listener and passed on Linux with a
prompt reply. The Integration and Slow cases in
`DelegateScriptLandCompatibilityTests.cs` forced late replies but checked
refusal, time bounds and the absence of a POST without checking the reason.
Even running both classes could miss the misleading diagnostic.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/DelegateCli.cs` → `/*/*/(DelegateScriptAdoptTests*)|(DelegateScriptLandCompatibilityTests*)/*`

At the pin, `scripts/antiphon impacted-classes --path` with `--json` omitted
both classes for the CLI and selected both for
`tests/Antiphon.Tests.Support.Scripts/TestHelpers/LandApiStub.cs`.
The recovery identity case now uses the recording transport. The real
HTTP compatibility cases still enforce the deadlines and the POST gate.

## Exemption

None.
