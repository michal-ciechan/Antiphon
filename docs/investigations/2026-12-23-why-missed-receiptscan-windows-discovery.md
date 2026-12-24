# Why Windows ReceiptScan discovery failed after listing all 153 tests

## Introducing commit/card

Code task `4faa8da0` had no linked card. Its change landed as
`daee0b8e4a2eda2ac3e66ecc455de2788ae61389`. To stay under the former
10,000-file ceiling it staged only top-level ReceiptScan files. The ceiling
later rose to 15,000 in `97e819f2a5d09cecbd19de73d0b6b3e9ec033c4d`.

## Approving reviews

The caller exempted this test build configuration change from Review.
No Full or Interim Review ran. Code ran 146 cases on Linux, including all
six `PlanCheckpointClassSelectionGuardTests`, 16 `BuildOutputNestingTests`
and 34 `ReceiptScanDestinationTests` from the isolated copy.

## Outside the selection

The missing coverage was Windows execution of the staged host. Linux ran
the same C2082 method and could load the top-level assembly. On Windows
the staged `.deps.json` selects
`runtimes/win/lib/net9.0/System.Text.Encodings.Web.dll`. The producer
had that file, but the top-level glob omitted it from the isolated copy.

In Impact run `d86fc0f0`, Windows logged .NET Runtime event 1026 at
14:45:54 UTC. At pin `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5` the
same method reproduced the failure. The child listed 153 tests, then
Microsoft Testing Platform threw `FileNotFoundException` while serializing
telemetry and exited with code `-532462766`. Checking the list alone misses
the crash. Recursive staging keeps the runtime assets beside the test host.

## Cheapest pre-land check

Proposed CARD-1782 mapping for Windows in `tests/Antiphon.Tests` with a fresh
staging directory, since an older recursive copy can mask missing files.

`tests/Antiphon.Tests/Antiphon.Tests.csproj` -> `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace`

At the pin, `scripts/antiphon impacted-classes --path tests/Antiphon.Tests/Antiphon.Tests.csproj --json`
omitted that class. Check the test result and the child exit code.

## Exemption

None. The earlier file-count failure concerned the size of the staged output.
This failure concerns a missing Windows runtime dependency.
