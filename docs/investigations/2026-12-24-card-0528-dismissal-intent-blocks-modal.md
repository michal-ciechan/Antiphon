# CARD-0528: a stale DismissalIntentAt keeps a Remote Control modal episode open forever

Date: 2026-12-24. Tree: master `826028d22a`. Stage: Investigate (task 3fb4bf7c).

## Verdict

**Confirmed and still live on master. Nothing has fixed or replaced it.** The early return that
CARD-0514 added in `87129e804c` (2026-09-14) is unchanged. `git log -S"DismissalIntentAt is not null"`
finds only that commit. A card search for `DismissalIntentAt` finds only CARD-0528 and its parent,
CARD-0514 (Done).

## Mechanism

1. `TryDismissIdleUnderLockAsync` returns early once an Esc intent exists:
   `server/Application/Services/RemoteControlRecoveryService.cs:435-436` returns the stored
   `DismissalResult` (`EscSentUnverified`) before it observes the screen.
2. An Esc that did not take effect ends at `:580-584` (deadline) or `:510-515` (write not confirmed)
   with `Resolution = DismissUnverified` and **`ResolvedAt` still null**. A crash between the intent
   commit (`:491-493`) and the write leaves the same state.
3. Only three writers set `ResolvedAt` on an episode:
   - `ObservedClear` at `:473`, which comes after the early return
   - `DismissedVerified` at `:570`
   - `GenerationEnded` at `:178`, which runs only on a session restart or replacement
4. On the next tick, the modal watch (`RemoteControlModalWatchService.cs:104-115`) calls
   `DetectAsync`. With an existing open episode and a clear screen, `DetectAsync` returns that
   episode unchanged (`RemoteControlRecoveryService.cs:382-383`). The watch then calls
   `TryDismissIdleUnderLockAsync`, which takes the early return again.
5. The D-7 barrier is `ModalEpisodeOpenAsync`, which tests `ResolvedAt == null`
   (`server/Infrastructure/Data/SessionMessageQueueStore.Parts.cs:48-50`). It is read in
   `SessionMessageQueueService.DialogAdmission.cs:24`. While it holds, all queued delivery to that
   session is withheld until the generation ends. The attention feed also keeps the
   "Esc attempted" row (`AttentionService.cs:2313`).

## Reproduction (master 826028d22a, server2)

The scratch TUnit test below is not committed. It lived in `tests/Antiphon.Server.SessionQueue.Tests`
and used `RemoteControlRecoveryHarness`, which advertises conditional input.

Steps:

1. Open the menu, then run `DetectAsync`.
2. Set `SwallowEsc = 1`, then call `TryDismissIdleUnderLockAsync`.
3. Close the menu, which stands for the operator clearing it by hand.
4. Run `ObserveAsync` and `DetectAsync`, then call `TryDismissIdleUnderLockAsync` again.

Both commands ran through `scripts/antiphon build-slot`: a build of
`tests/Antiphon.Server.SessionQueue.Tests` with `-p:UseAppHost=false`, then a run with
`--treenode-filter "/*/*/Card0528ScratchReproTests/*"`. Result: 1 total, 1 failed (the expected red).

```
C528 first=EscSentUnverified inputs=1
C528 screenClear=True proven=True
C528 detectReturned=2b686ddd-... sameEpisode=True
C528 second=EscSentUnverified blocked=True resolvedAt=null resolution=DismissUnverified intent=True inputs=1
```

The screen is clear and the generation is proven. Even so, the episode stays open and
`IsModalBlockedAsync` stays true.

## Constraints a fix must keep

- **At most one Esc per episode.** `C514_Possibly_sent_Esc_is_not_repeated_after_restart`
  (`tests/Antiphon.Tests/Application/RemoteControlRecoveryTests.cs:129-142`) asserts that a second
  call never sends another Esc while the menu is still present. This is the real purpose of the
  early return. It must not be removed outright.
- **A remnant still blocks.** `C514_Remnant_after_Esc_keeps_barrier_unverified` (`:45-68`).
- **No input is ever sent while the session is Working or the transcript is unbound.**

## Smallest correct fix

Move the intent check later instead of returning at the top: keep the existing gates (bound
transcript, not working, proven generation, no partial screen) and the `!Menu.IsPresent` →
`ObservedClear` resolution at `:471-479`. Put the `DismissalIntentAt is not null` return just before
the capability probe and Esc intent at `:482`. A clear screen then resolves a stale-intent episode
without sending another Esc. A menu that is still present keeps returning the stored result with no
second Esc.

Open point for Plan: while an intent exists, the `Withheld*` branches overwrite `DismissalResult`.
The plan should keep the stored `EscSentUnverified` in that case. The other option is to accept the
overwrite, since attention reads `DismissalIntentAt` and not the result.

## Verification rows

- **New test:** `C528_Operator_cleared_menu_after_swallowed_Esc_resolves_episode` in
  `tests/Antiphon.Tests/Application/RemoteControlRecoveryTests.cs`. It is the scratch test above.
  It fails before the fix and passes after: `ObservedClear`, barrier released, exactly one Esc.
- **Class row:** `--treenode-filter "/*/*/RemoteControlRecoveryTests/*"`. It covers the at-most-once
  Esc, remnant and working-gate pins.

## Rollout

The change is server-only (`server/Application`). It needs no migration and no change to the runner
or its contracts. It takes effect on the normal AppHost/server2 restart when the rc that carries it
activates. No session runner rollout is needed.

## Remaining uncertainty

- No production rows were checked. The live API (`$ANTIPHON_API/api/attention`) timed out from
  server2, so how often a stuck episode occurs is unmeasured. The mechanism is fully reproduced.

## Not done, noted

- Fix idea: move the intent check below the `ObservedClear` branch, as described above. It is not
  implemented here.
