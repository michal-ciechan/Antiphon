# The line-ending contract retained the former XML limit

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`89e75583a8d8b4105edb4138a5d90df58660d809` (CARD-2586) moved the TRX bound to 64 MiB.

## Approving reviews

`222843aa` approved Final/Full on server2. [CP-1](../superpowers/plans/2026-12-19-card-2586-trx-character-cap.md) covered XmlInputSecurityTests and TrxReportTests (14 passes), and CP-2 covered 30 guard cases.

## Outside the selection

`checkpoints-all-group-2` still expected a document just beyond 16 MiB to fail. The old limit was embedded in a separate conditional-skip contract under the literal line-ending test. The fixture now appends the current limit in spaces to nonempty XML, preserving the refusal assertion.

## Cheapest pre-land check

`tools/Antiphon.Checkpoints/SecureXml.cs` → `/*/*/C1217ConditionalSkipContractTests/*`

## Exemption

None.
