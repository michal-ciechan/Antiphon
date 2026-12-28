# Why the pooled dispatch test accepted a compact as a brief

Windows run `8d38f36d` at `7501a3243271c5f54ef7e415ed87eef1f628a957` failed one
of 88 cases in `server-dispatch-concurrency/all`. Linux reproduced the same
`path-busy` command at the `path-fault` assertion on that pin. With the
CARD-2817 witness the failure moved to the missing manual compact boundary.

## Introducing commit/card

CARD-0505 introduced the matrix in `af6bc6b926a40f4c52c6c35f22f4ee8de96181dc`.
It accepted the goal in a command as proof of delivery. CARD-1529 required
a manual boundary in `44a7fbc6b47f67b1cfe3087e80788f59e1d08210` and retained
unconfirmed compacts in `f06f7ebcc141289c74e704802e80f1d101fed60f`. The fake
echoed every submission as a user prompt. It never emitted that boundary.
Master already had the witness and fixture repair in
`9989f14a84291c4cce041d7cd6c42cf11540dbcf` and
`c1d697c5f63a9c0c0e42b8fc47a9db0d7857218f`. Neither was in the release pin.

## Approving reviews

No approving Review ID, Full or Interim scope or executed Review filter
could be verified in the checkout. The [CARD-1529 repair record](../../.antiphon/task-25f708ea.md)
lists 1,334 passing Linux cases across identity, recovery, invariants, queue,
compaction and provider tests. It requests a second review.

## Outside the selection

The repair record omits the Integration class in
`tests/Antiphon.Server.DispatchConcurrency.Tests/Application/DispatchConcurrencyDispatchTests.cs`.
Its fake is in the shared dispatch host, outside the queue test project.
Only the pooled path reuses the session after a previous unrelated root
and then attempts recovery on the same session.

## Cheapest pre-land check

`server/Application/Services/SessionMessageQueueService.cs` → `/*/*/DispatchConcurrencyDispatchTests/*`

At the pin, `scripts/antiphon impacted-classes --path` with `--json`
omitted this class for the queue service. It selected it for
`tests/Antiphon.Tests.Support/TestHelpers/DispatchConcurrencyTestHost.cs`.
The narrow reproduction is `All_launch_paths_obey_role_cap`.

## Exemption

None.
