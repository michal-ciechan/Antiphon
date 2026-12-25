# CARD-0374 · Route a resumed turn's answer to the chat the dead turn owed

Date: 2026-12-24. Stage: Plan (TestDesign folded in). Base: master `2bc253b72dfc67fa3de1eb4c7680472cc6d99f94`,
which carries the investigation `docs/investigations/2026-12-24-card-0374-resumed-turn-answers-never-route.md`.

## Outcome

When a turn that owed a chat reply dies on a retryable API error, `ApiErrorRecoveryService` queues a
`TransientPrompt` or `WallPrompt` resume. When that resume turn ends, the dispatcher sees a prompt
that matches no channel row, logs "matched NONE" and the real answer is lost to the TTL sweep. The fix
is server-only and adds no column or migration. A prompt that is an API-error resume, and directly follows
the turn its recovery row names, owns the channel rows that the dead turn's prompt owned. The link
lives inside the one ownership decision, `ChannelReplyDispatcher.MatchChannelRowsAsync`. Main dispatch,
late-confirm, discovery, debt give-up, action routing and machine gate 2 all read it there, so they
cannot disagree.

## Ground truth

| The card or brief assumes | The code on `2bc253b72d` does |
|---|---|
| "A resumed turn's real answer routes by the same stored prompt match" (`ChannelReplyDispatcher.cs:523`) | False. `ChannelPromptCorrelation.Matches` needs the row's marker plus complete body, or legacy containment, in the prompt (`ChannelPromptCorrelation.cs:86-128`). A resume prompt has neither, so `matches.Count == 0` and the rows stay owed (`ChannelReplyDispatcher.cs:547-562`). Reproduced by the investigation. |
| The resume carries a link to the dead turn | It does not. `FireOneAsync` enqueues the bare settings text, with an optional `[antiphon-task:xxxxxxxx] ` prefix, as `QueuedMessageOrigin.Supervision` (`ApiErrorRecoveryService.cs:316-330`). |
| A link needs new data | Existing data is enough. `ApiErrorRecovery.StubSequence` is the dead turn's TurnEnd, unique per session (`IX_ApiErrorRecoveries_AgentSessionId_StubSequence`, `AppDbContext.cs:1946`). `FindOwningPromptAsync(session, StubSequence)` returns the dead turn's prompt. `FindNextTurnOpeningPromptSeqAsync(session, deadPrompt.Sequence)` proves which prompt opened the next turn. |
| The machine-turn fallback could carry the answer | It cannot. The validator forbids `Supervision` in `MachineTurnTextOrigins` (`ChannelBridgeSettings.cs:70-95`). Machine gate 2 (`ChannelReplyDispatcher.cs:1440`) stops a double publish once the main path owns the turn. |
| A repeated API error, then a second resume | Each death adopts its own row. `EnsureAdoptedAsync` resolves older unresolved rows as `Replaced` but keeps them and their `StubSequence` (`ApiErrorRecoveryService.cs:100-118`). The dead turn of resume 2 is resume 1's turn, whose dead turn is the channel turn, so the chain stays readable. |
| A server restart in between | Every input is durable: the transcript, the recovery rows and the queue rows. The dispatcher singleton holds only a trailing follow-up cache, and the link reads none of it. |
| The withhold path keeps the rows owed | True for non-transport classes (`ChannelReplyDispatcher.cs:740-750`). Transport deaths are settled at withhold time with a notice (CARD-0360), so no owed row remains for a resume. That stays unchanged. |
| The relaunch auto-continue has the same shape | Only partly. `EnqueueResumeContinueAsync` enqueues `ResumeContinuePrompt` as `System` (`AgentSessionService.cs:4070-4079`). There is no recovery row, the interrupted turn may have no TurnEnd at all, and `System` takes part in machine matching (`MatchesMachineDelivery`, `MachineTurnTextOrigins`). See D-6. |

## Decisions

- **D-1 Link through existing recovery data, no migration.** The anchor is the latest `ApiErrorRecovery` row
  for the session with `StubSequence < prompt.Sequence`. Its dead prompt is `FindOwningPromptAsync(stub)`.
  The link holds only when the next turn-opening prompt after the dead prompt is this prompt.
  Rejected alternatives:
  (a) a causation column on `SessionQueuedMessages` or `ApiErrorRecoveries`. That needs a migration and
  a queue API change, and the dispatcher would still have to join prompt to queue row.
  (b) a marker inside the resume text, such as `[antiphon-resume:<seq>]`. That changes the prompt the agent
  sees and the settings-owned text, and resumes already in flight across the deploy would lack it.
  (c) pure transcript adjacency with no recovery row. The brief prefers recovery-row data, and a row also
  proves the server adopted the death and fired a resume.
- **D-2 The link lives in `MatchChannelRowsAsync`.** That method is documented as the single ownership
  decision ("so main routing, TTL and machine gate 2 cannot disagree"). A link applied only in `DispatchAsync`
  would leave discovery unable to find the resumed answer. It would also send the resumed turn's route
  actions and attachments (`ResolveActionRouteAsync`) to the machine/newest chat, and leave gate 2 free to
  publish the turn a second time. Rejected: a special case in `DispatchAsync` only.
- **D-3 Recognise the resume by its text, using a helper beside its producer.** Add
  `internal static bool IsResumePrompt(string? text, ApiErrorRecoverySettings settings)` to
  `ApiErrorRecoveryService`. It is true when the trimmed prompt, after an optional leading
  `[antiphon-task:…]` marker and its space, equals `TransientPrompt` or `WallPrompt` under
  `PromptSubmissionMatch.Normalize` with ordinal equality and a non-empty setting. The dispatcher reads
  `(_supervision?.Value ?? new SupervisionSettings()).ApiErrorRecovery`, the options object it already holds.
  The check is pure and runs before any database read. Ordinary prompts therefore pay zero extra statements.
  The text check, not the classification, decides: a Wall row's resume and a Transient row's resume both link.
  Rejected: queue-row evidence (`Supervision` rows are not machine candidates, so that needs a new query and
  attempt-window rules), and accepting any prompt that follows a death (an operator or machine turn would
  then answer the owed chat).
- **D-4 Repeated deaths chain by recursion.** When the prompt is a linked resume,
  `MatchChannelRowsAsync(store, prompt)` returns `MatchChannelRowsAsync(store, deadPrompt)`. Resume 2 → resume 1
  → channel prompt. The dead prompt's sequence is strictly smaller each hop, so the recursion terminates
  without a hop cap. Each hop costs four indexed reads and runs only for resume-text prompts.
- **D-5 Adjacency is required (conservative).** If another prompt opened a turn between the dead turn and the
  resume, the resume links nothing and the owed rows keep today's TTL outcome. This rules out a reply to the
  wrong chat. The cost is a known gap (Known issues 1).
- **D-6 Relaunch auto-continue gets its own later card, not this slice.** It was reconstructed, not reproduced.
  It has no recovery row to anchor on, and the interrupted turn can lack a TurnEnd, so `FindOwningPromptAsync`
  of the resumed TurnEnd already returns the continue prompt. It also needs a different anchor (the restart
  boundary and generation). `System` rows are machine-match candidates, so linking them interacts with
  `MatchesMachineDelivery` and `MachineTurnTextOrigins`. That would double the test surface for an unproven
  shape. The orchestrator files the follow-up card: "relaunch `ResumeContinuePrompt` answer never routes to the owed
  chat; reproduce first".
- **D-7 Transport deaths stay as they are.** CARD-0360 settles the rows and sends the notice at withhold time. A later
  resumed answer finds no open row, so the main path's open filter publishes nothing. That is exactly one message
  per owed row: the notice.
- **D-8 The historical withhold branch uses the same ownership decision (Review round 1, task bfbb3625).** Production
  dispatch always passes a `historicalPrompt` (`OnTranscriptActionAsync`, late-confirm, discovery). That branch now
  chooses `withheld` as the open rows that `MatchChannelRowsAsync` returns for the prompt, the main path's own
  decision, instead of `ChannelPromptCorrelation.Matches`. A resume that itself dies therefore withholds the rows its
  dead turn owed. A retryable death keeps them owed for the next resume. A transport or terminal death sends the
  owed chat one accurate notice at once and settles the rows (CARD-0360). `HandleApiErrorWithholdAsync` still adopts
  the recovery row, then returns before any notice when the turn owed no row, because `ReportLostAsync` cannot take an
  empty list. Before this repair the empty list threw, the failed action became reply debt, the next resume's answer
  waited behind it, and the debt give-up later sent a false "could not be published" notice. The `OnTurnEndAsync` path
  (no historical prompt) keeps withholding every open row, unchanged.
- **D-9 The witnesses go in a partial of the existing `ChannelReplyDurabilityTests`.** It already owns the
  harness, `Restarted(h)` and `RowAsync`, and `PlanCheckpointClassSelectionGuardTests` resolves the class before
  and after Code. Changing `public class` to `public partial class` is the only edit to the existing file.
- **D-10 One information log line** marks each use of the link: session, resume prompt sequence and dead prompt
  sequence. It is the activation evidence (see Activation), and appears only on resume prompts.

## Slices

### S1 — red witnesses (test only)

- `tests/Antiphon.Tests/Application/ChannelReplyDurabilityTests.cs`: change `public class ChannelReplyDurabilityTests`
  to `public partial class ChannelReplyDurabilityTests`. Nothing else changes.
- New file `tests/Antiphon.Tests/Application/ChannelReplyDurabilityTests.C0374.cs`, a `partial` class in the same
  namespace, with the witnesses under Verification design. Commit and push, then run CP-1 red.

### S2 — the link (server only)

- `server/Application/Interfaces/IChannelReplyStore.cs` and `server/Infrastructure/Data/ChannelReplyStore.cs`:
  `Task<long?> FindLatestApiErrorRecoveryStubAsync(Guid sessionId, long beforeSequence, CancellationToken ct)`, an
  untracked `db.ApiErrorRecoveries.Where(r => r.AgentSessionId == sessionId && r.StubSequence < beforeSequence)
  .MaxAsync(r => (long?)r.StubSequence)`, served by the existing unique index. It reads resolved rows too, since
  `Replaced` and `Superseded` rows still name their dead turn.
- `server/Application/Services/ApiErrorRecoveryService.cs`: `IsResumePrompt` (D-3), placed next to the
  `FireOneAsync` composition it mirrors.
- `server/Application/Services/ChannelReplyDispatcher.cs`:
  - `private async Task<TranscriptEntry?> FindResumedDeadPromptAsync(IChannelReplyStore store, TranscriptEntry prompt,
    CancellationToken ct)`. It returns null unless `IsResumePrompt`. It then reads the stub with
    `FindLatestApiErrorRecoveryStubAsync(prompt.AgentSessionId, prompt.Sequence)` and the dead prompt with
    `FindOwningPromptAsync(stub)`, which must have text. Finally it requires
    `FindNextTurnOpeningPromptSeqAsync(dead.Sequence) == prompt.Sequence`, logs once (D-10) and returns the dead prompt.
  - At the top of `MatchChannelRowsAsync`:
    `if (await FindResumedDeadPromptAsync(store, prompt, ct) is { } dead) return await MatchChannelRowsAsync(store, dead, ct);`
  - Correct the false comment in the CARD-0071 block (`:516-525`) to name the resume link. Correct the
    `HandleApiErrorWithholdAsync` summary wording the same way.
- Commit and push, then run CP-2 green.

### S3 — Review round 1 repair witnesses (test only)

- `ChannelReplyDurabilityTests.C0374.cs`: W-4 below. Commit and push, then run CP-3 red.

### S4 — the historical withhold branch (server only)

- `ChannelReplyDispatcher.DispatchAsync`: the historical branch picks `withheld` with `MatchChannelRowsAsync` (D-8).
- `HandleApiErrorWithholdAsync`: return after the adoption when the turn owed no row.
- W-4's unowned case (the guard for that return).
- Commit and push, then run CP-4 and CP-5 green.

### S5 — Review round 2 repair: the Claude witnesses (test only)

- `ChannelReplyDurabilityTests.C0374.cs`: W-4's `claude-answer` and `claude-auth` cases. The production code is unchanged,
  so they pass at once; PC-7 is their red. Commit and push, then run CP-4 and CP-5 again.

Nothing changes in SessionRunner, pty, the client, the queue, settings shape or migrations.

## Known issues

1. **A resume delivered after another turn links nothing (D-5).** A queued message that was older than the resume
   can open a turn first. The owed rows then keep today's outcome: the TTL sweep's Critical `ChannelReplyLost`.
2. **A prompt-text change in flight.** If an operator edits `TransientPrompt` or `WallPrompt` between the enqueue and
   the resumed turn's end, the old text is not recognised and the same TTL outcome follows.
3. **An operator who types the exact resume text** directly after a dead channel turn is treated as the resume. That
   continues the same work for the same chat, which is acceptable.
4. **A death of a prompt that owns no row** (for example an operator turn that dies while a chat is owed) adopts its
   recovery row and sends nothing (D-8). The owed rows keep today's outcome: the next linked resume, or the TTL sweep.
5. **An answer split across several further turns.** Only the resumed turn itself owns the rows. Trailing text uses
   the existing follow-up path. This is out of scope, as in the investigation.
6. **Concurrency.** The link adds no writer and no new race. A resumed turn dispatched by both `OnTurnEndAsync` and
   discovery is deduplicated by the existing capture and settle path, exactly like an ordinary turn. Under CARD-2590
   and the threat model, no re-check per write is added.

## Existing tests affected

- `ChannelReplyDurabilityTests` becomes `partial`. Its 25 existing tests are unchanged and run in CP-2.
- `IChannelReplyStore` gains one method, and `ChannelReplyStore` is its only implementation. No test fake implements
  the interface (checked with `grep ": IChannelReplyStore"`).
- Migrations: none. Public DTOs and routes: none. Operation labels: none. Remote script functions: none.
- Statement budgets: `server/**/*Dispatch*.cs` selects the impacted-classes statement-budget row
  (`scripts/antiphon impacted-classes --range <base>..<tip> --json`, docs/testing-and-build.md#impacted-classes-card-1782).
  The link adds no statement for a prompt that is not resume text, because the text check runs first. Under the
  2026-11-30 rule, Code and Review do not run those rows; rc qualification covers them.
- `scripts/antiphon impacted-classes --path <the five S1/S2 files> --json` on the base selects the kinds `layering-guard`, `persistence-model-checks`,
  `statement-budgets`, `test-fixture-cleanup` and `test-lane-category` (30 classes, among them `Phase9ChannelReplyStoreTests`, `C1729LayeringGuardTests`,
  `ChannelReplyDispatcherUnitTests` and `ChannelPromptCorrelationTests`). They are for impact analysis only: Code and Review run CP-1/CP-2, and rc qualification runs the rest.
  No test reflects over `IChannelReplyStore`.

## Verification design

The test-design stage is folded into this plan. All witnesses use the `ChannelReplyDurabilityTests` harness:
`ClaudeDialogFixture.CreateBridgeAsync` with UnifiedRecovery and AlwaysOn on, `ApiErrorRecoveryService` registered,
`h.Messaging.SentReplies` as the publication sink and `h.DrainOutboundAsync()` after each dispatch.
Transient stub: `InsertApiErrorStubAsync("API Error: 529 Overloaded", "server_error", 529)` classifies Transient
(`ApiErrorClassifier.cs:44`). The default 429 stub is a Wall and may resolve terminally, which would settle the row.
Each witness first asserts the precondition: the dead turn's withhold sent nothing, the row is unsettled and a recovery row
exists. A fixture change therefore cannot turn a witness green by accident.

### Red-first witnesses (fail on S1, pass on S2)

| Id | Method | Scenario | Asserts |
|---|---|---|---|
| W-1 | `C0374_An_api_error_resume_publishes_the_dead_turns_answer_once` with `[Arguments("transient")]`, `[Arguments("task-marker")]` and `[Arguments("wall")]` | Seed a correlation in chat X. Add a UserPrompt, the 529 stub and `OnTurnEndAsync` (withheld). Then `InsertTurnAsync(resume, "Dinner is at seven.")`, where resume is `TransientPrompt`, `"[antiphon-task:<8hex>] " + TransientPrompt`, or `WallPrompt` for the three cases. Then `OnTurnEndAsync`. | Exactly one reply to X, containing "Dinner is at seven.". The row is settled and `PendingCountAsync` is 0. A further `Restarted(h).OnTurnEndAsync` and drain still leaves exactly one reply. No `ChannelReplyLost` incident. |
| W-2 | `C0374_A_second_resume_after_a_repeated_api_error_and_a_restart_still_publishes_once` | As W-1 up to the first resume. The resume prompt dies on its own 529 stub, and `Restarted(h).OnTurnEndAsync` runs. Then a second `InsertTurnAsync(TransientPrompt, answer)` and a fresh `Restarted(h).OnTurnEndAsync`. | After the second death: nothing is sent, the row is still owed, and there are two `ApiErrorRecoveries` rows for the session. After the second resume: exactly one reply to X with the answer, and the row is settled. |
| W-3 | `C0374_A_resume_answers_only_the_chat_its_dead_turn_owed` | Bind chats X and Y. Seed an open Y correlation whose body appears in no prompt. Then run the W-1 flow for chat X. | Exactly one reply in total, and it goes to X. No reply to Y. The Y row is still unsettled. |
| W-4 | `C0374_A_fired_resume_through_the_coordinator_settles_the_owed_chat_once` with `[Arguments("answer")]`, `[Arguments("transport")]`, `[Arguments("auth")]`, `[Arguments("unowned")]`, `[Arguments("claude-answer")]` and `[Arguments("claude-auth")]` | The first four cases use a Grok session, whose `stop_reason: error` API-error TurnEnd is a coordinator turn boundary (CARD-0281). The two `claude-` cases use a Claude session. A Claude death is one record: an `AssistantText` and a `stop_sequence` `TurnEnd` that share one uuid and message id. That TurnEnd is not a boundary, but the coordinator also routes every `AssistantText` action (`AgentSessionRuntime.RoutesReplies`), and `TranscriptTurnWindow.FindActionBoundaryAsync` finds the TurnEnd by the message id, so Claude reaches the same historical branch. The production path throughout: `AgentSessionRuntime.PersistTranscriptAsync` then `SessionRuntimeActionCoordinator.DrainPageAsync` and the outbound drain. The X channel turn dies on a 529. Each resume is fired by `ApiErrorRecoveryService.SweepAsync` (`FireOneAsync`) through the real queue; the fake agent answers the typed text. The first resume dies on a 529 (answer), a transport error (transport) or `authentication_failed` (auth). answer: a second fired resume answers. transport: a second fired resume answers after the notice. auth: the ladder has ended, so a hand-typed resume prompt is answered after the notice. unowned: no resume; an operator turn dies on a transport error. | Precondition: the typed resume is `IsResumePrompt`, and the channel death sent nothing. answer: nothing after the second death, then exactly one reply to X with the answer, row settled, no `ChannelReplyLost`. transport and auth: exactly one message to X at the resume's death, not the answer; row settled; one `ChannelReplyLost` (`ProviderTransport` / `ProviderCapacity`). transport and auth: still exactly one message after the later answer. claude-answer and claude-auth: as answer and auth. unowned: nothing sent, X still owed, no runtime action retained as failed. |

### Guards (pass on S1 and S2)

| Id | Method | Scenario | Asserts |
|---|---|---|---|
| G-1 | `C0374_A_turn_that_is_not_the_linked_resume_answers_nothing` with `[Arguments("operator")]`, `[Arguments("supervision")]`, `[Arguments("not-adjacent")]` and `[Arguments("settled")]` | The X correlation dies as in W-1. Then one of: **operator**, a `InsertTurnAsync("what's the weather like", …)` turn. **supervision**, a non-resume supervision text turn (`"Status check: report your progress."`). **not-adjacent**, an operator turn answered normally and then a `TransientPrompt` turn. **settled**: the session is stamped Grok (`StampGrokAsync`), an unrelated chat Y correlation is seeded and stays open (so `open.Count > 0`), and X dies on the existing transport TurnEnd (`TransportPrompt` / `TransportText`, class `transport`). CARD-0360 sends the notice and settles X, and a recovery row is adopted. Then a `TransientPrompt` turn follows. The link resolves to X, which is settled, so the main open filter and gate 2 must both publish nothing. | operator, supervision and not-adjacent: no reply to X, and the row stays owed. settled: exactly one message to X in total (the transport notice), and nothing to Y; Y stays owed. |

W-4 (Review round 1 repair): on S2 the transport and auth cases fail on the one-notice assertion (the action throws
and no notice is sent); the answer case passes on S2 and S4. The unowned case was added after the S4 fix as the
guard for the empty-list return; its red is PC-6. The class totaled 38. The two Claude cases (Review round 2, task 12fb2e50)
were added after S4 too; their red is PC-7. The class totals 40.

Results: W-1 has 3 cases, W-2 and W-3 one each, and G-1 has 4. That is 9 new results, and the class totals 34. On S1 the 5 W
results fail on their reply assertion, not in setup, and the 4 G results pass. A W failure in setup, compile or the
precondition earns no red credit.

### Positive controls (design only, executed only by a separately requested Mutation)

| PC | Mutation in S2 | Filter | Expected red |
|---|---|---|---|
| PC-1 | `IsResumePrompt` returns true for any text | `/*/*/ChannelReplyDurabilityTests/C0374_A_turn_that_is_not_the_linked_resume_answers_nothing` | The operator and supervision cases: reply to X expected none, got one. |
| PC-2 | Drop the adjacency comparison | same | The not-adjacent case: reply expected none, got one. |
| PC-3 | Recursion replaced by one hop (match the dead prompt with `ChannelPromptCorrelation` only for a non-resume dead prompt) | `/*/*/ChannelReplyDurabilityTests/C0374_A_second_resume_after_a_repeated_api_error_and_a_restart_still_publishes_once` | Reply expected 1, got 0. |
| PC-4 | Strip no task marker in `IsResumePrompt` | `/*/*/ChannelReplyDurabilityTests/C0374_An_api_error_resume_publishes_the_dead_turns_answer_once` | The task-marker case: reply expected 1, got 0. |
| PC-5 | The historical withhold branch picks rows with `ChannelPromptCorrelation.Matches` again (S2) | `/*/*/ChannelReplyDurabilityTests/C0374_A_fired_resume_through_the_coordinator_settles_the_owed_chat_once` | The transport and auth cases: single notice expected, got 0 (CP-3 is this red at the S3 commit). |
| PC-6 | Remove the `open.Count == 0` return in `HandleApiErrorWithholdAsync` | same | The unowned case: failed runtime actions expected 0, got 1. |
| PC-7 | Remove the `AssistantText` arm of `AgentSessionRuntime.RoutesReplies` | same | The claude-answer and claude-auth cases: the coordinator adopts no recovery row for the dead turn, expected 1, got 0. The four Grok cases stay green. |

### Checkpoints

Lane: **Any**. This is Linux server2 by default (`GET /api/runner-defaults`: `globalRunnerId=server2`). Nothing here needs
Windows, so there is no `--runner` and no `--platform`. Each row has one leased build in native output and one filter.
The rows are in different After groups, so each has its own build. Code runs CP-1 at the S1 commit and CP-2 at the S2 commit.
Review runs at most CP-2. The Review round 2 repair (S5) runs CP-4 and CP-5 again at the S5 commit.

totalTimeoutMinutes: 36
totalTimeoutOverrideReason: CARD-0374 one Antiphon.Tests row per run, cold build plus class run, at 2x the measured loaded row of about 18 minutes.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c0374-red/` | c0374-red | `/*/*/ChannelReplyDurabilityTests/C0374_*` | W-1, W-2, W-3, G-1 | red: 9 executed, 5 failed (W-1 ×3, W-2, W-3), 4 passed (G-1 ×4) | 9 | 18 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c0374-green/` | c0374-green | `/*/*/ChannelReplyDurabilityTests/*` | W-1, W-2, W-3, G-1, existing 25 | 34 passed, 0 failed or skipped | 34 | 18 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c0374-r1-red/` | c0374-r1-red | `/*/*/ChannelReplyDurabilityTests/C0374_A_fired_resume_through_the_coordinator_settles_the_owed_chat_once` | W-4 | red: 3 executed, 2 failed (transport, auth), 1 passed (answer) | 3 | 18 |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c0374-r1-green/` | c0374-r1-green | `/*/*/ChannelReplyDurabilityTests/*` | W-1..W-4, G-1, existing 25 | 40 passed, 0 failed or skipped | 40 | 18 |
| CP-5 | S4 | CP-4 | c0374-r1-unit | `/*/*/ChannelReplyDispatcherUnitTests/*` | dispatcher unit fake | 5 passed, 0 failed or skipped | 5 | 2 |

```sh
plan=docs/superpowers/plans/2026-12-24-card-0374-resumed-turn-answer-routing-plan.md
scripts/antiphon checkpoints import --plan "$plan" --out .antiphon/card0374-plan-import.yaml
# S1 (expected red)
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 36m --total-timeout 36m \
  --total-timeout-override-reason "CARD-0374 one Antiphon.Tests row at 2x measured loaded row"
# S2 (green)
scripts/antiphon checkpoints run --plan "$plan" --rows CP-2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 36m --total-timeout 36m \
  --total-timeout-override-reason "CARD-0374 one Antiphon.Tests row at 2x measured loaded row"
```

A red CP-1 does not validate as green. Report its counts per W/G name from the TRX. On exit 75, run
`scripts/antiphon checkpoints wait <run-id>`. Exit 4 means there was no slot and nothing executed: report it, never retry unleased.
Code and Review also run `scripts/antiphon evidence-diff --base 2bc253b72dfc67fa3de1eb4c7680472cc6d99f94` and
`git merge-tree --write-tree origin/master HEAD`, which must be clean.

## Performance budget

Measured on this plan's base `2bc253b72d`, on server2 (Linux, 24 cores, load average 35-38 at the time, 2026-12-24):

- **Build.** `dotnet build tests/Antiphon.Tests -p:UseAppHost=false` under a build slot took 14 min 17 s, cold (857 s held, about 88 s
  admission and launcher). The investigation measured 5 min 47 s for the same build on a quieter host. There are only two
  samples, so the p95 is provisional: take 14.3 min. Checkpoint rows build with analyzers off, which is cheaper.
- **Class run.** `--treenode-filter "/*/*/ChannelReplyDurabilityTests/*"`, `--no-build`: 25 passed in 2 min 39 s (167 s held). That is about
  6.4 s per test, serial under `[NotInParallel("MessageQueue")]`. The wait for the slot itself was about 5 min, reported separately. The nine new
  results use the same per-test harness, so they add about 1 min: CP-1 driver ≈ 1 min, CP-2 driver ≈ 3.7 min.
- **Per row.** About 18 min loaded (14.3 build + 3.7 run), or about 9 min quiet. Each row runs alone in its own run, at a different
  commit. `EstimatedMinutes` is 18, and the row and total timeout are 36 min (2 × 18). No selection, row or run is expected over 30 min. If one
  is observed over 30 min, the Code stage reports it with timings for a Debug task, and does not retry.
- **Phases.** There is no container start: the harness uses the shared test Postgres through `TestDbFixture`, with migrations once
  per assembly, owned by the fixture. Each test does its own data preparation (session, bind, seeded rows and transcript inserts) in
  well under a second, plus the dispatcher calls and `DrainOutboundAsync`. Teardown is the harness `DisposeAsync`. Host startup is in-process DI,
  with no web host and no runner.
- **Process starts.** Zero per test in setup, product and teardown, on both Linux and Windows. The harness fakes the runner and the
  worktree manager, and the dispatcher, the recovery service and the outbound path run in process.
- **Deadlines.** The witnesses do not exercise a product deadline. The TTL and recovery schedules are not reached: each witness
  calls `OnTurnEndAsync` directly and never ticks `SweepAsync` or `FireOneAsync`. Wall-clock time cannot change an outcome.
- **Recording.** TRX and the per-row `console.log` under the gitignored checkpoint run folder. Membership is the 9 C0374 results (CP-1),
  or 34 results (CP-2). There are no external calls: the messaging producer is the harness fake.
- **Import checked** (this stage). `scripts/antiphon checkpoints import --plan <this plan>` imported 2 rows, exit 0. It warned that the derived row timeout
  is 54 min (3 × 18) and gave `checkpoint-total-below-derived` (36 below 82). The run commands therefore pass explicit 36 min row and total timeouts with the reason.
- **Timeouts set.** The row and total timeout are 36 min, which is 2 × the measured loaded row of about 18 min. The sample is
  provisional, n=2 builds and n=1 class run. No test-level timeout is added.

## Activation

- The change is server-only. Land it on master, then port it to the current `rc/YYYY-MM-DD` (it should apply clean; the
  plan doc is master-only). It activates with the production server restart in force under AGENTS.md: after the
  CARD-1744 window that is `scripts/antiphon restart-linux-server`, otherwise `scripts/antiphon restart-apphost`. Verify
  that `GET /api/version` reports the rc SHA that carries the change. There is no runner rollout, no migration, no
  setting and no client build.
- Live evidence on the next occurrence: the D-10 information line ("resumes the API-error turn"), followed by a
  `Published`/`Captured` reply line for the owed conversation. There is no "matched NONE" warning for that prompt and no
  `ChannelReplyLost` for its row.

## Checklist: sessions that wait for input

Not applicable. The plan adds or changes no session that waits for input, and parking is untouched (CARD-1083).
