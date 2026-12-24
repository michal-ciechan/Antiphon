# CARD-0374: resumed-turn answers never reach the owed channel correlation

Date: 2026-12-24. Tree: master `826028d22ad846c54204c3895787c33219a0fa58`. Stage: Investigate.

## Verdict

**Confirmed, still open, and not fixed on master.** No landed card supersedes it. A board search for
"resumed turn", "owed correlation" and "resume row" finds only CARD-0374, plus the Done cards
CARD-0071 and CARD-0584, which fixed other shapes. A scratch test reproduces the bug on this tree.

## Mechanism (current code)

1. A channel message is typed. Its `SessionQueuedMessages` row (Origin `Channel`) is the owed
   correlation. The turn dies on an API error. `ChannelReplyDispatcher.DispatchAsync` sees
   `containsApiErrorStub` and withholds the turn. For non-transport classes the rows "stay owed for a
   resumed turn" (`server/Application/Services/ChannelReplyDispatcher.cs:516-534`, `:740-750`).
2. The resume is a new turn with an unrelated prompt:
   - API-error rung: `ApiErrorRecoveryService` enqueues `TransientPrompt` or `WallPrompt`, with an
     optional task marker, as `QueuedMessageOrigin.Supervision`
     (`server/Application/Services/ApiErrorRecoveryService.cs:302-330`; the text is at
     `server/Application/Settings/SupervisionSettings.cs:269-281`). The enqueue carries no link to
     the dead turn, its stub sequence or its correlations.
   - Relaunch auto-continue: `AgentSessionService.EnqueueResumeContinueAsync` enqueues
     `ResumeContinuePrompt` as `QueuedMessageOrigin.System`
     (`server/Application/Services/AgentSessionService.cs:4070-4079`). This has the same shape. It was
     reconstructed from the code, not reproduced.
3. When the resumed turn ends, `DispatchAsync` takes that turn's owning prompt, which is the
   resume prompt. It then calls `MatchChannelRowsAsync` → `ChannelPromptCorrelation.Matches`. That
   check needs the row's opening marker plus its complete body inside the prompt text, or for legacy
   rows body containment (`server/Application/Services/ChannelPromptCorrelation.cs:86-128`). The
   resume prompt contains neither, so `matches.Count == 0`. The code logs "matched NONE … They stay
   owed" and returns (`ChannelReplyDispatcher.cs:547-562`).
4. The machine-turn fallback cannot carry it either. `DispatchMachineTurnFollowUpAsync` admits text
   only for `MachineTurnTextOrigins` (`ChannelReplyDispatcher.cs:1683-1689`). The validator forbids
   `Supervision` there, and the default list excludes `System`
   (`server/Application/Settings/ChannelBridgeSettings.cs:70-95`).
5. Outcome: the real answer is never published. The owed rows age into the TTL sweep's Critical
   `ChannelReplyLost` (the comment at `ChannelReplyDispatcher.cs:523-526`). For transport-class
   deaths, CARD-0360 settles the rows at withhold time with a notice, so a later resumed answer has
   no owed row left. That is by design today, but it is the same loss of real content.

The comment at `ChannelReplyDispatcher.cs:523` ("a resumed turn's real answer routes by the same
stored prompt match") is false for every provider. The prompt match is provider-neutral, so Claude,
Codex and Grok are all affected.

## Reproduction

The repro was a scratch class in `tests/Antiphon.Tests/Application/`. It was not committed and was
deleted after the run. It uses the `ChannelReplyDurabilityTests` harness: `ClaudeDialogFixture.CreateBridgeAsync`
with UnifiedRecovery on and AlwaysOn.

- Control: seed a channel correlation, then `InsertTurnAsync(prompt, "Dinner is at seven.")`, then
  `OnTurnEndAsync`. Result: **passed**, the reply was published.
- Bug: seed the correlation, add a UserPrompt and the default 429 stub, then `OnTurnEndAsync`. The
  first dispatch is withheld, as expected. Then add
  `InsertTurnAsync(new SupervisionSettings().ApiErrorRecovery.TransientPrompt, "Dinner is at seven.")`
  and call `OnTurnEndAsync` again. Result: **failed**, with `sent=0 settledAt=null`.

Build: `scripts/antiphon build-slot -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false`, exit 0
in 5m47s. Run: `--treenode-filter "/*/*/Card0374ScratchReproTests/*"`, total 2, 1 failed, 1 passed.

## Remaining uncertainties

- The relaunch `System`-origin auto-continue path is reconstructed from the code, not run.
- There are no production DB or transcript rows for a live instance. On the next occurrence, the
  "matched NONE" warning followed by a `ChannelReplyLost` would confirm it in the logs.
- A resumed turn whose answer is split across several further turns is out of scope here.

## Fix size, verification and activation

- The change is server-only: `ChannelReplyDispatcher`, `ApiErrorRecoveryService` and possibly the
  queue enqueue. Nothing changes in SessionRunner or pty.
- Activation needs a server restart on the current rc (AppHost or server2 per the hosts in force).
  No runner rollout is needed.
- Verification rows for the Plan stage: the scratch test above turned into a committed red-then-green
  class. It should cover (a) a transient/wall API-error resume publishing to the owed conversation
  and settling the row, and (b) an operator-typed or unrelated turn still matching nothing. Run it
  next to the existing `ChannelReplyDurabilityTests` (the `A_turn_killed_by_an_api_error_*` and
  TTL cases) and `ChannelMachineTurnMatchTests`.

## Not done, noted

- Fix idea, one line, not designed: link the resume enqueue to the dead turn, for example through
  the `ApiErrorRecovery` row's `StubSequence` → owning prompt. Then let `DispatchAsync`, when the
  owning prompt is that resume row, match the owed correlations that the dead turn's prompt matched.
