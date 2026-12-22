# Agents, delegations, attention and cards

Judged from story screenshots on 2026-12-22 by one agent. Scores are its opinion, not user testing. Start with [the summary](README.md).

111 stories, all in new files; no product code or existing stories changed. In the last run no story threw, logged a stubApi "no route" or a console error. tsc and eslint are clean for my 33 files.
I looked at a screenshot of every story. After the last small fixture edits I re-ran all of them, but looked again only at the ones those edits touched most.

## The short version

1. The same question reaches a person in up to seven places, with different names and different buttons. This is the main thing to fix (see "Where a human is asked").
2. The best ask in the app is the blocked question card: the question, a box, Send. Every other ask should look like it.
3. "What is this agent doing?" has a good answer, the transcript, but it is hidden behind a terminal icon. The Agents page never says it.
4. Internal words, raw GUIDs, raw ISO dates and enum names show on almost every screen.

## Where a human is asked for something

"Seen" means I looked at a screenshot. "Code" means I read the source only.

| # | Place | Name on screen | How you answer | Basis |
|---|---|---|---|---|
| 1 | Home `/` and header badge | "Needs me", "N things need you"; kinds Architecture, UI, Code review, Decision, Question, Promote, Rollback... | Approve, Take, Decide, Answer, Reply | code |
| 2 | Home, folded group | "Fleet" (attention rows again) | row actions | code |
| 3 | `/inbox` | "Inbox": gates to decide, questions to answer | Accept, Reject, Answer, Explain, Defer, or a typed command | code |
| 4 | `/attention` and Orchestrator "Attention" tab | "Needs attention": Needs you now, Broken, Suspect, Recent failures | Answer it, Read it first, Cancel task, Open card | seen |
| 5 | Orchestrator "Decisions" tab and "Decisions (N)" badge | "Decisions" | "Decide...", which opens a move-card dialog | seen |
| 6 | Cockpit | chips "Blocked", "Broken", "Review" | link only | seen |
| 7 | Delegations board and task drawer | "Blocked", "Run cost ceiling", "Routing exhausted", "Reroute" | Send answer, Continue with authority, Cannot answer, Escalate, Cancel | seen |
| 8 | Task drawer | "Ceiling reached: held for a decision, still working" | Continue, Extend, Cancel | seen |
| 9 | Agents page | "Conversation recovery needs a decision" | Retry after repair, Select (GUID), Start fresh | seen |
| 10 | Card, Sessions tab | "Claude session was not found" | Continue from context, Start new session | seen |
| 11 | Card banner and board column | "Waiting on a decision", "Needs decision" | "Decide..." | seen |
| 12 | Card "Thread" tab and `/thread/:id` | plan "Approve", "Answer it", "Hand back" | approving a plan is a card move | code |
| 13 | Card "Grill" tab and the separate grill page | "Settle as", "Proposed card changes" | option buttons; Accept, Edit, Reject | tab seen |
| 14 | Card "Review" diff | "Mark reviewed", "Open PR" | buttons | seen |
| 15 | `/plans` | "Review this plan" | comments sent to the agent | code |
| 16 | `/changes` | "Approve architecture", "Request changes" | buttons | code |
| 17 | `/review-queue` and review run | "Review queue", "Decide gate" | Take; Approve, Another round, Close | code |
| 18 | Workflow detail | gate bar | Approve, Reject | code |
| 19 | Message queue | "Unconfirmed input - operator decision", "Parked", "Modal blocked" | row actions | seen |
| 20 | Board card chip | "review" (outside issue waiting for a rating) | open the card | seen |

Push, Telegram and Slack messages also carry asks; I did not look at them.

Overlaps
- **A blocked question** is in 1, 2, 4, 6, 7 and 12, and an agent question can also be in 3.
- **A card decision** is in 1, 2, 4, 5, 6 and 11. Attention offers only "Open card". Decisions and the card open the move dialog. Needs me has a real answer endpoint (`POST /api/needs-me/cards/{id}/decide`) that records who decided and puts the card back where it was. The same decision is therefore stored differently depending on where you click.
- **A review gate** is in 1, 3 and 17.
- **A lost conversation** is in 4 (filed under "Broken", though only a person can fix it), 9 and 10, with three wordings.
- **"Review"** means a code review, a suspect attention row, an outside issue to rate, a card column and a plan to read.
- **"Blocked"** means "this agent asked me something" and "this card waits for another card".

Recommendation: one list, "Needs me", with one row shape: who asks, the question, the options as buttons, a reply box. Use that same row inside the task drawer, card and thread. Remove Decisions as a tab and Inbox as a separate list. Keep the machine problems (Broken, Suspect, leftover processes) in one operator page called "Fleet health" that never holds a question.

## Critique per screen (5 = simple and obvious)

**Agents page: 2**
- Badges squeeze out the agent's name: "pay...", or no name at all. With the bundle and refresh badges they run over the terminal icon and out of the card.
- A card shows a path and "0 queued", never what the agent is doing.
- "Ready to dispatch" and its delegation-root text sit above the content on every agent.
- Phone: the detail is under all 8 cards, and the page is 131px too wide.
- Improve: name on its own line, then one sentence ("Opening the pull request, 2 min") and one state. Show the transcript in the detail pane.

**Status badges: 2**
- "Working", "Working...", "Idle" and "Idle / waiting" are used for two states. "Idle" is green when live and grey when never started.
- "62%" has no label. "awaiting next turn", "cleared" and "unknown" do not say they are about context.
- Improve: four words everywhere (Working, Waiting for you, Idle, Stopped), and "Context 62%".

**Message queue: 2**
- "UNCONFIRMED INPUT - OPERATOR DECISION", "PARKED" and "MODAL BLOCKED" do not say what happened or what to do. "1 messages".
- Improve: "We could not confirm the agent got this. Send again / It arrived / Delete". Merge into the transcript as pending messages at its foot.

**Composer: 3**
- Three unlabelled icons choose between typing, sending now and queueing.
- On the phone "Send now" is cut to "Send no" and the third icon is cut off.
- Improve: one Send button with a small "when idle" choice.

**Transcript: 4, the clearest view of what an agent is doing**
- A running turn ends with "idle 1m 00s", which reads as "idle now". It is the wait before the prompt.
- Token counters ("3x 4.6k 1.5k 281.0k+6.3k"), "done (end_turn)" and "UNBOUND" are for developers.
- A failed tool is a solid red block that outweighs everything else.
- Improve: move the idle time above the prompt and put tokens in a tooltip. The trace view (3) can stay a developer tab.

**Terminal dialog: 3**
- It opens on the terminal, with Transcript as the third tab. Improve: open on Transcript.

**Conversation recovery: 2**
- Conversations are listed as GUIDs, repeated in every button, with no date or first message. A person cannot choose.
- `native_session_missing` is shown as is. "Start fresh" puts its confirmation at the bottom of the same list.
- Improve: list by first message and time, and recommend one. Merge with the card's "Claude session was not found".

**Specialist routing: 1**
- "Unprovisioned since -; last refusal -; next eligibility unknown", raw dates, models typed as a comma list, no colour on Healthy or Degraded.
- Improve: one line, "Working on Opus. Falls back to Codex.", with the rest in an operator page.

**Create and settings dialogs: 2**
- About 20 controls in one column with Save far below. Help text mentions `StartAgentRequest.prompt` and CLAUDE.md.
- "Add Card" opens a dialog titled "Add work".
- Improve: ask what it should do, its name and its folder; put the rest under "Advanced".

**Schedules: 3**
- The new-schedule form is always open, and a failed schedule gives no reason. Improve: an "Add schedule" button, and the error on the row.

**Rendered markdown review: 4**
- Reads well. Tick and comment icons have no labels, and tables are cramped. Improve: label the two buttons.

**Blocked question card: 4, the pattern to copy**
- The placeholder is always "e.g. yes, accept negatives", whatever the question.
- When the question has options there are no buttons for them.
- "Run cost ceiling / Governed by Delegation:MaxCostUsdPerRoot" offers "Escalate", which does not raise a cost limit.
- Improve: option buttons, a neutral placeholder, and "This run has spent its $25. Allow more / Stop".

**Ceiling hold card: 1**
- "Ceiling reached: held for a decision, still working", "Next bound 240 min; last transcript ToolCall", "Phase LocalExecution".
- It does not say what the task has done, which is what you need to decide. The last limit sends you to a command line.
- Improve: "Running for 4 h, longer than planned. Last did: ... Let it run / Give it N more minutes / Stop". Merge into the question card.

**Task drawer: 3**
- For a blocked task the question comes first, which is right.
- Five or six badges sit on top (Fable, worker, code, any - server2, worktree).
- "Land: Not requested; legacy receipt evidence is unverified. Publication: Unconfirmed; cleanup: NotStarted" shows on every task that has no land.
- A running task does not say what it is doing now. For a failed one, Retry is at the very bottom, far from the reason.
- Improve: state, one sentence and the matching button at the top; everything else under "Details".

**Task chip and tree: 2**
- A chip has 4-5 badges ("unscoped", "worktree") and no status word, only a coloured edge. The tree uses only coloured dots.
- Improve: title, status word, time.

**Attention panel: 3**
- Groups with a plain hint ("Nothing moves these but a person") work well.
- "Answer it" prints the question twice.
- Labels like "Session disagreement", "Orphan slot" and "Idle past estimate" need a glossary. Ages read "22M00". The orphan-slot row has no action.
- Phone: titles are cut to "Write th...", in one case to "L".
- Improve: only questions here, as rows of "Needs me"; the rest goes to fleet health. The kill dialog (3) should drop "the database row is the other side of the disagreement".

**Inspection drawer: 2**
- "Census inspection", PIDs and raw dates. Fine for an operator, and it belongs only in fleet health.

**Decisions panel: 3**
- The question reads well, but "Decide..." opens "Move #418 to Backlog" with a column picker, and the question is no longer visible.
- Options A and B are plain text. Phone: the badge is "NE..." and the age "4...".
- Improve: answer in place with A, B or a sentence, through the needs-me endpoint. Merge into "Needs me".

**Counts: 2**
- "Decisions 2" next to "Blocked 3 / Broken 3 / Review 3", where the blocked 3 include the decisions. Improve: one number, "Needs me".

**Card: 2**
- The decision banner is clear, then "Decide..." has the same move-dialog problem.
- The card opens on "Sessions: No sessions". The description is in a narrow side column under card-file export text and "Open private notes".
- "INPROGRESS" and "NeedsDecision" are raw enum names. "Spawn" is the main button.
- New Card starts with export status and private notes, before Title.
- Phone: status and labels are cut to "N...", "DEFA...", "L.".
- Improve: open on the description and thread, one primary button for the current state, and export settings under "Advanced".

**Grill tab: 3**
- "Settle as A / B" on a disputed question is excellent, and so is Accept / Edit / Reject on a proposal.
- Your own open question cannot be answered here, only on the separate grill page.
- Decisions are shown as raw markdown ("- **q2 Do we...**"), even when empty. The new-grill form is above the current one. "Replay queued sends" is jargon.
- Improve: answer here, and render the decisions.

**Diff review: 4**
- Clear. "Open PR" is off until the card is Done, with no reason given. Improve: say why.

**Card sessions, history, discussion, blockers: 3**
- History says "(self-reported)" on every line and "Card-file visibility was unknown". The add-blocker form is always open and asks for a "card GUID".
- History dates are ISO and discussion dates are dd/mm/yyyy.
- Improve: merge history and discussion into Thread.

**Card badges: 3**
- An overdue card says only "due". The "review" chip does not say it is an outside issue. Improve: "overdue 2d" and "outside issue".

## Product bugs

Paths are under client/src/features. "Seen" was visible in a story; "code" is from reading and was not reproduced.

1. agents/AgentsPage.tsx:493-512: the badge group cannot shrink, so names vanish and badges cover the icons and leave the card. Phone page is 131px too wide. Seen.
2. agents/SessionTranscriptPanel.tsx:411 links to `/agents/{id}?tab=incidents`; App.tsx has only `agents` and `agents/:id/files`. Code.
3. agents/StandingSessionRecovery.tsx:49 links to `/sessions/{id}`; I found no such route in App.tsx or the server's endpoints. So a person cannot open a conversation before choosing it. Code.
4. Server error text is lost, leaving "API Error 503:": agents/AgentsPage.tsx:143 and 178, attention/AttentionPanel.tsx:109, attention/DecisionsPanel.tsx:46 (seen); attention/AttentionInspectionDrawer.tsx:70, delegations/DelegationsBoard.tsx:109, delegations/DelegationsHistory.tsx:107, board/DiffReview.tsx:519 and 531 (code). They print `error.message`, built in api/client.ts:21.
5. Buttons that fail silently, with no onError: delegations/BlockedQuestionCard.tsx:239 (Cancel), 247 (Escalate), 265 (Retry); delegations/CeilingHoldCard.tsx:104 (Cancel, also with no confirmation). Code.
6. Typed text is lost when a decision fails: board/MoveMenu.tsx:122 and thread/CardThreadPanel.tsx:372 close and clear the dialog before the server replies. Code.
7. Everyone is recorded as "operator": board/CardDiscussionPanel.tsx:21, board/MoveMenu.tsx:63, board/CardEditModal.tsx:107, board/SortableCardList.tsx:71 and 100. "Author: operator" is seen; the rest is code.
8. attention/attentionVisuals.ts:597: only SessionUnowned and SessionStopStuck rows can be inspected. A SessionDisagreement row with no agent says "Read it before killing it" but offers only the kill. Code.
9. agents/AgentsPage.tsx:78 reads `?agent=` once, so a second link to another agent while the page is open changes nothing. Code.
10. board/boardVisuals.ts:65 returns "due" for an overdue card. Seen.
11. agents/SmartComposer.tsx:283: the footer does not wrap and is cut at 390px. The compaction line in the transcript also overflows there. Seen.
12. board/CardFilePrivacy.tsx:19 always joins paths with backslashes, giving "/srv/work/payments-api\docs\cards" for a Linux repository. Seen.

## Not covered or not checked

- Trace viewer: nothing added; existing stories already cover normal, wide, loading, error and none.
- Rows marked "code" in the asks table: I did not open those screens, so names come from the source. I did not examine the approval controls on the People pages or the promote and publish dialogs.
- No real server or live session. Successful and failed submits were not exercised, except where a story opens a dialog.
- Dark theme only. Desktop and one phone size (390px). No keyboard or screen-reader check.
- Live updates (SignalR) do not run in Storybook.
- The terminal shows fixed sample output.
- Scores are my judgement from screenshots, not user testing.
