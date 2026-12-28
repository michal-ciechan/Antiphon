# CARD-2833: why the attention list takes 40 to 65 seconds and never gets shorter (2026-12-28)

Task eb545933, Investigate. Read at `6537b6bd728c34ca5a38315dcf6b87ec1ce305e6`. No product change.

**Root cause of the time: `AttentionService.BuildLandItemsAsync` runs three database reads, one after the other, for each unconfirmed caller note (about 1,308 notes). One of the three re-reads the caller session's transcript to see whether it is busy, although nearly all notes go to the same two sessions.** In the seeded reproduction this loop is 78 to 97 % of the time. The same facts read once for all notes take 0.15 to 0.5 s.

**Root cause of the growth: the list asks "was this note confirmed?" and not "does anybody still need it?".** 1,665 of 2,072 rows are note rows, and 1,604 of those belong to two standing callers. The largest caller has no overdue unread report, yet 536 of its rows say that a completion report is unconfirmed.

## How it was measured

- One `GET /api/attention` on the real server (2026-12-28 10:15 UTC, of the two allowed), one `GET /api/agent-tasks`, one `GET /api/agents`. Everything about live rows is counted from those three answers.
- A temporary TUnit probe (deleted, not committed) seeded an isolated Postgres and timed every `IAttentionStore` call through a proxy. Seeded: 15,400 tasks, 100,000 to 230,000 task events, 1,308 notes over 746 tasks with their queue rows, 872 unkeyed caller rows, 3,500 Review findings, 1,000 historical land groups, one long caller transcript.
- Not seeded: cards and publications, parked messages, sync debts, incidents, a runner. These are batched reads in the code, but their live cost is **not measured**.

## 1. Time

Live: first byte after 65.1 s, complete after 66.3 s, 6.68 MB (2.95 MB compressed). So about 65 s is server work and about 1.2 s is transfer.

Seeded, by part:

| Part | Calls | Run A: 84.1 s | Run B: 29.4 s |
|---|---|---|---|
| Notes: is the caller busy (`IsWorkingBatchAsync`, one session per call) | 1,309 | 73.7 s | 12.5 s |
| Notes: whole task row with its result (`FindTaskAsync`) | 1,309 | 4.7 s | 5.7 s |
| Notes: whole queue row with its body (`FindQueuedMessageAsync`) | 1,308 | 3.1 s | 4.8 s |
| Historical land groups (`FindTaskOrDefaultAsync`, `LegacyReceiptConfirmedAsync`) | 2,002 | 2.0 s | 5.7 s |
| Everything else seeded | 54 | about 0.4 s | about 0.5 s |
| Turn the answer into JSON and compress it | | 0.24 s | 0.41 s |

The runs differ in the database plan for the busy read. In A one session held nearly the whole transcript table, and Postgres scanned all 150,000 rows per call (55 ms, plan captured). In B there were 200 other sessions, and a call took 9.5 ms. The live 65 s lies between them. Which plan the live server uses is not known.

**Same data, repaired shape (measured):** without notes and historical groups the sweep takes 0.29 s (A) and 0.79 s (B). The four reads for all 1,308 notes, each done once, take 0.15 to 0.51 s.

- **Quadratic?** The number of calls is linear: 1,308 notes 84.1 s, 654 notes 32.5 s, none 3.1 s. The cost is a product, though: notes times the part of the caller's transcript that each busy read scans. Both grow.
- **Runner:** one call per sweep (`TryListRunnerSessionsAsync`, `AttentionService.cs:3234`). Not measured live.
- **Git:** only the progress probe (`AttentionService.cs:1319-1330`), for desktop tasks past the stall time, and not for the badge. Not measured live.
- **Consistency:** because the busy state is read again per note, one answer called the same session busy in 346 rows and idle in 316.
- **`minSeverity`** filters after everything has been computed, so it saves no time.

Historical groups: their number live is not known. Land requests got their id on 2026-09-10 (`ef722231e6`), and 137 tasks that went to land are older. If that is the size, they cost under 1 s live, not the 2 to 6 s of the probe.

### Size

| | KB | Share |
|---|---|---|
| LandOutcomeUnconfirmed | 5,294 | 81 % |
| of which evidence text | 4,750 | 73 % |
| CallerNoteUndelivered | 802 | 12 % |
| All others | about 430 | 7 % |

The note loop puts the **whole note body** into the evidence (`note.Body`, `BuildLandItemsAsync`). Other kinds cut at 400 characters (`EvidenceChars`, line 132). The median here is 6,750 characters. The list shows six lines; only the inspection drawer shows all of it.

### Who asks, and how often

- `useAttention` asks every 15 s (`client/src/api/attention.ts:364`) on the attention page, Home, the orchestrator page, the overview, the card dialog and others. Four groups of server events also invalidate it (`useSignalRInvalidation.ts:87,109,156,192`).
- **A slow answer makes the page stand still.** An invalidation drops the request that is running and starts another; the server keeps working on the dropped one, because `apiGet` passes no abort signal. Reproduced with the installed TanStack Query 5.90.20 over 10 simulated minutes:

| Answer takes | Event every | Requests | At once | Page updates |
|---|---|---|---|---|
| 40 s | none | 11 | 1 | 11 |
| 40 s | 30 s | 20 | 3 | **1** |
| 40 s | 10 s | 57 | 5 | **1** |
| 1 s | 10 s | 60 | 1 | 60 |

- `GET /api/needs-me/count` runs **every 30 s on every page** (`Layout.tsx:30`) and computes the same full list for operators and fleet viewers (`NeedsMeService.cs:120`), only to keep blocked questions and decisions.
- Three server notifiers, the digest and the diagnostics bundle also compute the full list. Only the summary has a cache (10 s).

## 2. The kinds with more than ten rows

2,072 rows: 1 Critical, 861 Error, 1,208 Warning, 2 Info. "Can a person act" means with what the product offers today.

| Kind | Rows | Age by month | What creates it | What ends it today | Why old ones stay | Can a person act |
|---|---|---|---|---|---|---|
| CallerNoteUndelivered | 877 | Aug 2, Sep 5, Oct 1, Nov 25, Dec 844 | A note for a caller waits over 10 min (840: 733 Delegation, 107 Check); 32 late reports; 3 unread-report rows; 2 provider questions | Typed and confirmed, cancelled, or 7 days after the task ended | Nobody asks whether the caller already read the report or the task has ended | Cancel one by one in the queue |
| LandOutcomeUnconfirmed | 746 (from 1,266 notes) | Sep 10, Oct 10, Dec 726 | Completion or land note without a matching prompt in the caller's transcript | Matching prompt, or 7 days | As above. 21 are past 7 days because the expiry skips `Canceled` notes and notes already typed once | No |
| CardPublicationReview | 184 | No date in the feed. By last finished task: Sep 5, Oct 30, Nov 99, Dec 50 | A card in Review with unconfirmed publication (103), a reason not to close (60), or ready for Done (21) | The card moves, or the publication is confirmed | Nobody moves the cards | Yes: land it, or move the card |
| ParkedMessage | 150 (50 shown) | Of the 50: Sep 6, Oct 29, Dec 15 | A message was typed and not confirmed (44 of 50), or parked after 3 tries | Confirmed, abandoned or cancelled | No rule for a session that has ended | Yes: Abandon, Send now, Cancel |
| ReviewEvidenceUnbound | 58 | Sep 1, Oct 7, Nov 45, Dec 5 | A clean Review without a reviewed commit | Commit bound, or card closed | A later Review of the same card does not count: 31 cards have a later finished one | Yes: bind it, or review again |
| DispatchWarningUnconfirmed | 42 | Sep 1, Dec 41 | A warning about the starting commit was not confirmed | Matching prompt, or 7 days | The task has ended in all 42, so the warning is pointless | No |
| SessionDisagreement | 41 | Oct 2, Nov 26, Dec 13 | The desktop folder did not get the settled commit (all 41 are sync debts on Held) | Fast-forward, or a person abandons it | Held is only looked at again hourly; the product itself says of 18 that they will not be followed | Yes: abandon, by API only |
| OrchestratorInvestigation | 40 | Dec 40 | An orchestrator read source files itself, one row per run | 24 hours | They do end; there are 40 from only **2** sessions | No, for information only |

### Evidence that the two large kinds are mostly settled

- Caller `550246fe` is running and always on. The feed has a row for running callers with unread reports older than 10 minutes (`CallerWakeStore.OwedReports`), and this caller has none. So it has received its reports, by note or by reading the status. It still has **536** "completion unconfirmed" rows and 582 Delegation notes written after their task ended.
- Caller `4f71db42` does have 111 unread reports, and 47 completion rows. Those must stay until they are read.
- All 131 "Land aged" rows belong to tasks without a land that is shown as held or stuck. A Held note already ends with its request (`AgentTaskLandNotificationService.cs:141,254`); an Aged note has no such rule.

### A defect that hides rows

`ListLateFailedNoticesAsync` (`AttentionStore.cs:33`) takes the **oldest 32** late reports, waiting and superseded together. All 32 places are taken by superseded ones (3 November to 6 December), which never leave. **A newer late report of a failed task is not shown today.** The 32 are not rubbish either: each was superseded because the caller's session had restarted, so nobody was told. All 32 tasks are still Failed; 10 of them have a later successful task on the same card.

## 3. When each kind may end

| Kind | It ends when |
|---|---|
| Completion note (LandOutcomeUnconfirmed) and Delegation completion note (CallerNoteUndelivered) | the caller received **this** report: `ReceivedReportCompletedAt == CompletedAt` and `ReceivedReportSessionId == ParentSessionId` |
| Check note | its task has ended and the pending message has never been typed. An attempted message stays visible until delivery is settled |
| Land aged | its land request is no longer pending |
| Dispatch warning | its task has ended |
| Late report | the notice is `Told`, a later attempt of that task succeeds, or a task created after the failure on the same card succeeds and names the failed task as its follow-up or repair source or uses the same nonblank branch. That later task must have the same role as the failed task, or be Code or Debug; a follow-up Review or Investigate of other failed work does not count. Supersession alone leaves it open |
| ReviewEvidenceUnbound | a later successful Review on the same card has an active Clean or Found verdict on a commit for a compatible subject. Use `ReviewSubjectTaskId`, then the finding's subject, then the follow-up target. Different known subjects keep the warning open. A missing subject allows a match |
| SessionDisagreement | the settled commit is on `origin/master`, or a person abandons it |
| OrchestratorInvestigation | 24 hours, as today, but one row per session with a count |
| CardPublicationReview, ParkedMessage | no new rule: only by the deed itself or a person |

**Must never end by itself**

- a report that the caller received by neither route, and an untold late report without a linked success
- a refused land without a later success
- a message that was typed but not confirmed, or parked: it may be lost
- Code or Merge work on a Review card that is not confirmed on master. 37 of 103 have later work on the same card, but that does not prove the first was included
- a clean Review without a commit when no later Review exists
- a sync debt whose commit is not on master
- blocked questions, decisions, and questions from a provider

## 4. Slices, by gain

Line counts are estimates of product lines. No slice needs a new setting.

| # | Slice | Lines | Gain |
|---|---|---|---|
| 1 | `BuildLandItemsAsync`: read queue rows, tasks and busy state once for all notes, only the needed columns | about 70 | 78 to 97 % of the time in the probe |
| 2 | Cut the note body in the evidence to 400 characters like the other kinds | about 10 | 6.5 MB to about 2.2 MB |
| 3 | An invalidation does not replace a running attention request; `needs-me/count` builds only the two kinds it uses | about 60 | The page updates again; the 30 s load from every open page goes away |
| 4 | Historical land groups in one query instead of 2 to 4 per group | about 70 | 2 to 6 s at 1,000 groups; probably under 1 s live |
| 5 | Completion notes end when the report was received | about 60 | At least 536 rows, and most of the 582 Delegation notes |
| 6 | Late reports: the limit no longer hides new ones, plus the rule above | about 40 | Shows what is hidden today |
| 7 | Aged land notes, dispatch warnings and Check notes end with their request or task | about 60 | 131 + 42 + 91 rows |
| 8 | Investigations: one row per session | about 30 | 40 rows become 2 |
| 9 | Unbound Reviews: a later verdict counts | about 30 | Up to 31 rows |
| 10 | Sync debts end when the commit is on master | about 60 | Up to 19 rows (tasks that went to land) |

- **Below two seconds:** slices 1 and 2 together should get there: 0.3 to 0.8 s for the rest, 0.15 to 0.5 s for the notes, plus the historical groups and a smaller transfer. This is a sum of probe numbers, not a live measurement. The runner call and card reads are not in it, so one live read after the deploy must confirm it.
- **Slice 5 must leave the notifier alone:** `BlockedSeatEscalationNotifier.cs:65` uses CallerNoteUndelivered rows to decide on escalation for blocked tasks.
- **Slice 2 changes what the inspection drawer shows:** 400 characters instead of the whole note. For completion notes the full report stays at the task.

### Page suggestions (Storybook first, the user chooses; no slice depends on them)

1. One line per caller and kind ("536 notes for this caller"), opened on demand.
2. Select several parked messages and abandon them together.
3. An Abandon button for sync debts; today there is only the API.

## Remaining uncertainties

- The live split per part is inferred from the probe; the live server reports no time per part.
- Why the notes to `550246fe` are not typed was not found: `GET /api/sessions/{id}/queue` answered 404 to this task for all six callers, and that was not worked around. About 90 to 130 new note rows appear per day, so this is worth its own look.
- The row gains of slices 5, 9 and 10 are bounds. The exact numbers need a database query on the received-report fields and on commit ancestry.
- The live digest setting is not known (shipped off).
