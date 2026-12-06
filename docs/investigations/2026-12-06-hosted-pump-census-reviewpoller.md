# Why the hosted-pump census flagged ReviewPoller

The Linux census failed on master at `c219cf3b100d21bb5b24c6698fcbcec84cc0f3c9`. The only finding was the shutdown catch in `ReviewPoller.RunPendingRefreshAsync`. The fix records the catch in the guard’s fingerprinted allowance list. Server behavior and deployment are unaffected.

## What the guard saw

[CARD-0277](2026-12-03-card-0277-guard-hosted-pumps-against-timeout-oce-catches.md) protects the [owning-token cancellation rule](../session-runtime-invariants.md) after a live-token HTTP timeout silently ended Telegram ingress. `HostedPumpCancellationGuardTests` scans tracked production C# for loops in directly hosted types, including their partial declarations, and the receive boundary in channel adapters. It flags typed cancellation catches that can end a loop while the inferred owning token is live. For a helper it looks for ownership in the loop condition, an enumerator or a recognized wait. A helper’s token parameter alone could be an operation deadline, so the guard requires stronger evidence.

[ReviewPoller.TriggerEvents.cs](../../server/Application/Review/ReviewPoller.TriggerEvents.cs) queues one debounce worker per review run. New events can move the due time while the worker waits on `Task.Delay(delay, time, ct)` with the injected clock. Once due, the worker takes the pending entry and runs one refresh. The only caller passes `_refreshLifetime.Token`, canceled by `Dispose`. The typed catch swallows cancellation only when that token has been canceled. A live-token failure during refresh reaches the warning handler, and the independent polling loop can reconcile the run. The worker catches its own failures and the debounce loop observes disposal during its wait.

The syntax scan cannot trace the caller’s token into this helper, and `while (true)` gives it no token to bind. It treats the filtered catch outside the loop as a possible fallthrough. The allowance records the path, type, method, exact protected-block and catch fingerprint, owner, and reason. A changed fingerprint or unused allowance fails the census. The historical Telegram and deadline-token fixtures still exercise the general rule.

## Why the landing escaped detection

Git blame and `git log -S RunPendingRefreshAsync` put the first offending construct on master in `479d6d3345ef8c6c087af72066b6f6b548ee2198` (GitHub #100 phase 1b, 2026-12-05 23:00:04 UTC). The parent already carried the census introduced in `7f09e881d4e4d1bc92c7aeb1ec1df73c4915c35b`, the helper-token refinement in `5fe4d150b670930baff388546cf94f29e7e504f5` and the earlier Review-pump allowances in `99f7a68a741aa7afdd0b3a7ed369179bc7e493a2`. Phase 1b added the debounce helper and catch together. The guard’s source was identical across that commit.

The phase 1b commit records focused fake-host and Postgres coverage. [The standing November 30 rules](../orchestration-loop.md#standing-operating-rules) scoped Review to direct classes and Merge to compilation plus any manually resolved conflict coverage. A successful compile cannot exercise a source census. [The hand-maintained impact table](../../tests/impacted-classes.json) had no hosted-pump selection. Phase 1b’s [derived index](../../tests/derived-impact-index.json) already linked the census to the main `ReviewPoller.cs`, but the new `ReviewPoller.TriggerEvents.cs` edge linked only Review behavior tests. The phase 1b diff touched both files, so a full impact lookup could have surfaced the census. The verification gap was that the direct-class and compile-only scope gave that lookup no execution role. Exact historical Review and Merge receipts were unavailable.

For production diffs that add or change a hosted service’s pump loop or cancellation handling, select `HostedPumpCancellationGuardTests`. Add a narrow verification trigger for those edits that resolves partial types across files and requests this one class under the existing direct-class rule. The trigger would catch changes confined to a new partial as well as changes to the main declaration.

## Windows qualification membership

The [rc policy](../../tests/test-execution-policy.json) requires the native `invariants` suite, backed by `Antiphon.Tests.Invariants.csproj`, with no exclusion for the census. The failing case belongs to that suite’s `repository-invariant` prefix chunk whose class filter includes `Antiphon.Tests.Invariants.HostedPumpCancellationGuardTests`. [The Windows planner](../../scripts/lib/Antiphon.Nightly/NightlyTestsPlan.cs) derives the packed group from the candidate’s admitted discovery and class costs. Its numbered ID is in `groups-planned-invariants.json` for that Windows run. [The incremental selector](../../scripts/lib/Antiphon.Nightly/RcChunkSelection.cs) requires fresh execution for repository-invariant chunks. This is a source-based membership trace from Linux.

## Linux reproduction

The host build slot built `tests/Antiphon.Tests.Invariants` at the pinned master SHA. The exact filter `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/Repository_has_no_unexplained_pump_exit` executed one test and failed its assertion with the following finding.

```text
server/Application/Review/ReviewPoller.TriggerEvents.cs:384: ReviewPoller.RunPendingRefreshAsync: fallthrough past pump loop with owning token live (0AD1569734A27B06B77BA5673A2D3059951E04305D5B144633BF51D4DE7118ED)
```
