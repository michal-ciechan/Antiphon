# CARD-2295 S1 owned holder mutation candidates

Binding required after Code. Original Code and landing owner `d874abc7`.
All 18 variants are pending for SourceLanding Mutation. The binder resolves
each candidate against the landed source. Keep each variant method-scoped
and restore before the next variant.

The owner and protocol edits are in `tests/Shared/OwnedFixtureProcess.cs` and
`tests/Shared/FixtureHolderProtocol.cs`. The native witness is in
`tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs`.

For PC-1 through PC-9 select
`/*/*/OwnedFixtureProcessTests/Spawn_and_cleanup_follow_the_owned_generation`.
Every restored run must recover all six G cases. For PC-10 use
`/*/*/LandingGitTests/C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal`
on pidfd-capable Linux with the CP-3 backend oracle.

| ID and variant | Source edit at the Code SHA | Required observation |
|---|---|---|
| PC-1 | In `FixtureProcessOwner.BindAsync`, snapshot `_closed && _owned is null` under `_gate` instead of returning in that state. In that closed-and-unowned case, outside the lock, use `using var target = open(hello.Identity.Pid); if (target is not null) await target.RequestStopAsync(ct); return null;` to simulate trusting the stale numeric hint. Keep the closed-and-owned refusal. | G1's signal ledger contains start 200. |
| PC-2 | In `FixtureProcessOwner`, add `private int _missedPid;` and assign `_missedPid = hello.Identity.Pid` in the `candidate is null` branch. In `StopAsync()` under the lock, before returning the cached task, add `if (_stopping is not null && _missedPid > 0) { using var retry = open(_missedPid); }`. | G2's open ledger gains a second lookup after replacement appears. |
| PC-3 no reply | In `BindAsync`, remove the reply comparison from the rejection expression while still invoking the exchange. | G3's missing-reply arm admits an otherwise valid candidate. |
| PC-3 replay | Compare the reply against `new FixtureHolderProtocol.Reply(nonce, "prior-challenge", hello.Identity)`. | G3 admits the replay reply. |
| PC-3 nonce | Compare `(reply is null ? null : reply with { Nonce = nonce })` against the existing expected reply. | G3 admits the wrong nonce. |
| PC-3 generation | Compare `(reply is null ? null : reply with { Identity = hello.Identity })` against the existing expected reply. | G3 admits the wrong generation. |
| PC-4 | In `StopAsync()` replace `StopAsync(_owned)` with `StopAsync(open(_owned.Identity.Pid) ?? _owned)`. | G4 attributes exit to the replacement, or opens/signals it. |
| PC-5 | Replace `_stopping ??=` with `_stopping =` in `StopAsync()`. | G5's second caller gets a different task or repeats a wait. |
| PC-6 | In the promotion lock in `BindAsync`, remove the `_closed` operand from `if (_closed || _owned is not null)`. | G6 publishes the late candidate after cleanup closed admission. |
| PC-7 | In that promotion lock remove the `_owned is not null` operand. | G6 publishes the duplicate and replaces the original handle. |
| PC-8 abort | In `FixtureHolderProtocol.HoldAsync`, after reading `decision`, add `if (decision == Abort) await Task.Delay(Timeout.InfiniteTimeSpan, startup);`. | G6's explicit-abort arm fails its bounded exit assertion. |
| PC-8 EOF | After the admitted read, if its result is null, await `Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token)` before the existing switch. | G6's EOF arm fails its bounded exit assertion. |
| PC-8 startup deadline | Pass `CancellationToken.None` to the challenge read instead of `startup`. | G6's pending startup-expiry arm fails its bounded exit assertion. |
| PC-8 lifetime cap | Pass `CancellationToken.None` to the admitted read instead of `lifetime.Token`. | G6's admitted lifetime-expiry arm fails its bounded exit assertion. |
| PC-9 caller token | Save the bind token in `private CancellationToken _bindToken;` when promoting the candidate. Pass `_bindToken` to `RequestStopAsync` in the private cleanup method. | G5 fails the explicit assertion that cleanup reaches the original join after caller cancellation. |
| PC-9 deadline | Pass `CancellationToken.None` to `WaitForExitAsync` in the private cleanup method. | G5 fails the bounded shared failure assertion for the deadline arm. |
| PC-9 failure reporting | In the private cleanup method replace the catch body with `return process.Identity;` and remove the unused exception binding. | G5 expects the original-identity cleanup error and receives success. |
| PC-10 | In the exact C1076 method replace the installed hook body with `"#!/bin/sh\nsleep 30\nexit 0\n"`. Keep the real push, elapsed bound and journal checks. | The test fails at `the real pre-push pipe holder must complete admission` while the real push can still reach its two-second timeout. |
