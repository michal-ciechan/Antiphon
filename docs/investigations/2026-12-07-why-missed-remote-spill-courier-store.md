# Why rc.23 missed the Grok brief spill store registration

## Introducing commit and card

CARD-1729 Phase 9 batch z05 introduced
`8bb6a95a3b303c830dccf9452233d7d8c2fd17f5`. It changed
`RemoteSpillCourier.FindDurableAsync` to resolve `IRemoteSpillCourierStore`
and `IUnitOfWork` from its scope and registered the store in production.
The projection fixture's `CreateDispatcher` still supplied the courier,
its own EF context and `IUnitOfWork` without the scoped store. A fresh
courier using that provider threw on the queued brief's inbox pointer.
The introducing commit is on both rc.23 and master.

## Approving reviews

The z05 review follow-up `69d1dba3feb85805e846feed4de650e896c12a91`
records a review finding and adds the store to `PhoneHomeTestHost` and
`TaskInputSpillFixture`. The available task records do not identify a z05
approval with a Full or Interim scope or an executed Review filter.
The [z05 batch result](../superpowers/plans/2026-12-01-card-1729-phase5-6.md)
lists `RemoteSpillCourierUnitTests` (4), `Phase9RemoteSpillCourierStoreTests`
(1), `DurableRunnerSpillReceiptTests` (11), `PhoneHomeSpillTests` (4), and
`RemoteCompletionSpillTests` (9) among its executed classes. The projection
class is absent from that record.

## Outside the selection

`PhoneHomeTaskDispatchProjectionTests` is an ordinary Integration class under
`tests/Antiphon.Tests/Application`. Its Grok spill method gives the courier
the fixture's own provider. The pre-cut Linux sweep selected invariants and
gate rows. Windows qualification run `eec4ac16` reached this method in
`antiphon-ordinary-all-group-81` at pin
`45a97f99ef4438523e20cafa1e1e716235cf133a` and reported 1 failure in 470 tests.
The exact Linux checkpoint at that pin reproduced the same missing-service
exception (1 executed, 1 failed).

## Cheapest pre-land check

Candidate CARD-1782 mapping for changes to the courier's service dependencies.

`server/Application/Services/RemoteSpillCourier.cs` →
`/*/Antiphon.Tests.Application/PhoneHomeTaskDispatchProjectionTests/*`

The shortest witness is the existing
`Runner_bound_grok_brief_spills_under_the_runner_cwd` method.

## Exemption

None.
