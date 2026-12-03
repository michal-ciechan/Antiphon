# Why the queue clock guard missed the direct-resume fixture

## Introducing commit and card

CARD-0280 S1 introduced the guard in `f1b9495b9619d76035165397fbb9dfef85bb6549`. It reached master in the landing batch ending at `f8b06df900d6687762faa1f9664ea58d5cca2d84`. Windows rc run `a10509e6` reported three direct-resume setup failures in `antiphon/ordinary-all-group-29` at `0e239f211bb6e0cd616dd42119f7d1f680ab3597`. The same three methods reproduced the clock-registration exception on Linux at that pin.

## Approving reviews

The rc repair brief records S1 Code and Review coverage of `QueueTestClockGuardTests`, the C1259 ingress class, and 412 migrated-fixture cases. The approving Review task ID and Full or Interim scope are unverified. Under the direct-class rule, Review had no consumer-wide execution gate. Merge compiled the integration and reserved test execution for classes covering hand-resolved conflicts. A build accepts the service registration. The guard rejects it when fixture construction invokes the callback. [S1 plan](../superpowers/plans/2026-12-03-card-0280-provide-safe-queue-test-clock-factory-and-guard-plan.md) · [Standing verification rules](../orchestration-loop.md#standing-operating-rules)

## Outside the selection

`tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs` belongs to the ordinary `Antiphon.Tests` lane and carries `Integration` and `Slow` categories. The S1 fixture inventory missed `LaunchFixture`, which forwarded the three direct-resume tests' `extraServices` callback to `ConfigureServices`. The options initializer contained no clock assignment. Changing that callback contract affected every harness consumer, including fixtures that pass configuration through wrappers. No pre-land gate ran the full consumer set.

## Cheapest pre-land check

`tests/Antiphon.Tests/TestHelpers/BridgeQueueHarness.cs` → `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/*`

Executing this class when the harness contract changes would catch the missed callback. Running the complete harness consumer set would cover other wrappers that could escape fixture inventory. The current policy assigns that wider execution to rc qualification.

## Exemption

None.
