# Why the index command test missed SIGINT

In the 30a Linux Scripts run, the CLI took the normal build error exit 1
after the fake build ran to completion. The interrupt case expected exit 130.

## Introducing commit/card

`15393613edafbb5a3f516333601c24ab1e530cb5` added the interrupt and
termination cases to `AntiphonCliLauncherTests`. The launched process
inherited the driver's ignored SIGINT disposition.

## Approving reviews

I could not identify an approving Full or Interim Review or its actual
selection for that commit.

## Outside the selection

The Linux Integration test in
`tests/Antiphon.Tests.Scripts/Scripts/Nightly/AntiphonCliLauncherTests.cs`
assumed a foreground shell. The detached driver had both INT and QUIT
ignored. The test now gives the interrupted child a default SIGINT disposition
before exec, as in `CheckpointTerminalReceiptTests`. It still verifies the
exact exit, the end of the build step and removal of the temporary folder.

## Cheapest pre-land check

`scripts/lib/Antiphon.Scripts/BuildSlotCommands.cs` →
`/*/*/AntiphonCliLauncherTests/The_index_command_builds_with_its_own_temp_folder_and_removes_it`
with ignored SIGINT in the Linux parent.

## Exemption

None.
