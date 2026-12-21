# The migration filter acquired a separate AgentTui project

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`1d7976791416c840634b89141e6b99e40d33056f` moved AgentTuiSecretMigrationPolicyTests into its own project.

## Approving reviews

No approving review or executed selection could be verified for the split.

## Outside the selection

`antiphon-ordinary-all-group-134` saw ten project filters. The textual output test in Antiphon.Tests still counted that class within its previous project. It now checks ten rows, requires exactly one in Antiphon.Server.AgentTui.Tests and compares each printed filter with JSON.

## Cheapest pre-land check

`tests/Antiphon.Server.AgentTui.Tests/AgentTui/AgentTuiSecretMigrationPolicyTests.cs` → `/*/*/MergeHighRadiusSubsetTests/*`

## Exemption

None.
