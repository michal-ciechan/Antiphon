# Why the test-linux broker fixture failed in Windows qualification

Run `8d38f36d` on `rc/2026-12-28` failed three cases of `LinuxTestsRunTests` in
`antiphon-scripts/ordinary-all-group-1`. The fixture applied Linux executable lookup to the
test host's Windows PATH. The lookup missed `dotnet.exe` and returned exit 1 before the fake
child could write a result. On Linux, giving the pinned test process a PATH containing only
`dotnet.exe` reproduced all three failures, with six immediate group exits in each case.

## Introducing commit and card

`d5a846fec4f3aeb84d2e804936db37b4c313101c` introduced the broker fixture for CARD-2810.

## Approving reviews

The CARD-2810 stage-outcome history showed no approval for this fixture. Full Review
`fc51a3b8-9cd7-4574-987b-5a44eaab9587` covered a separate repair on a descendant commit.
It reported 13 touched classes, `ScriptHarnessLinuxOwnershipTests`, the invariants project,
and the `Antiphon.Tests` invariants namespace. It reported no Windows execution.

## Coverage gap

`LinuxTestsRunTests` belongs to the ordinary `antiphon-scripts` Unit lane. It was outside
that repair's selection. A regular Linux run also masks the fixture dependency because
the ambient PATH supplies the extensionless command.

## Cheapest pre-land check

`tests/Antiphon.Tests.Scripts/Scripts/LinuxTestsRunTests.cs` → `/*/*/LinuxTestsRunTests/*`.
Run the class on Windows or give the Linux test process a PATH containing only a
`dotnet.exe` fixture. The latter exercises the failing lookup without a Windows build.

## Exemption

None. This is the first note for this fixture.
