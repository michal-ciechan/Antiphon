# CARD-2940: what an open page asks for while nobody touches it

2027-01-02, Laptop-Antiphon. This is the first census: what each page requests while it is only open, and the three largest
wastes. The script is `client/scripts/page-census.mjs`, so the same table can be taken again on the live instance after the
release (see "Repeat it live").

## How it was measured

- **Server.** An isolated server from master 4e9aec64ff minus its last two commits (the task totals; they change no client
  request). It ran with its own Postgres in Docker, with every background job off, and every outbound address (runner, API,
  messaging) pointed at a closed local port.
- **Data.** One project, one board with 40 cards, and the built-in agents. **Bytes are therefore small-instance numbers.**
  Request counts depend on the client, not on the data, so they carry over to live. Kilobytes scale with the lists.
- **Client.** The built bundle (`vite build`, then `vite preview`), in headless Chromium. Each page got its own browser
  context: desktop 1600x1000, and the phone home at 390x844.
- **Procedure.** 30 s to settle. Then the state was set, and 120 s were counted. Only `/api` and `/hubs` traffic was
  counted, with response headers and body. Hub frames are counted apart, as received bytes.
- **States.**
  - **Hidden tab:** the page was loaded visible, then `document.visibilityState` became `hidden` with a `visibilitychange`
    event. This is what the query library and the app read.
  - **Connection lost:** the hub WebSocket was closed and every later `/hubs` request was refused. `/api` kept working. This
    is a dropped hub, not a server that is down.

## The table (requests per minute, KB per minute)

| Page | Visible, connected | Visible, connection lost | Hidden, connected | Hidden, connection lost |
| --- | --- | --- | --- | --- |
| Phone home (`/`) | 17 / 6.8 | 26 / 6.8 | 0 / 0 | 9 / 0 |
| Cockpit (`/cockpit`) | 35 / 77 | 44 / 77 | 0 / 0 | 9 / 0 |
| Board (`/boards/{id}`) | 6 / 1.9 | 15 / 1.9 | 0 / 0 | 9 / 0 |
| Agents (`/agents`) | 34.5 / 63.1 | 44 / 64.8 | 0 / 0 | 9 / 0 |
| Attention (`/attention`) | 11.5 / 6.6 | 20.5 / 6.6 | 0 / 0 | 9 / 0 |
| Channels (`/channels`) | 6 / 1.9 | 15 / 1.9 | 0 / 0 | 9 / 0 |
| Schedules (`/schedules`) | 12 / 21.3 | 21 / 21.2 | 0 / 0 | 9 / 0 |
| Review (`/reviews`) | 13 / 4.6 | 22 / 4.6 | 0 / 0 | 9 / 0 |
| Settings (`/settings`) | 6 / 1.9 | 15 / 1.9 | 0 / 0 | 9 / 0 |

With the hub connected, every page also receives 5.5 hub frames a minute (pings, 0.4 KB). No events arrived: nothing
changed during the census.

How to read it:

- **Every page's floor is 6 requests a minute.** These are the layout's task summary (`/api/agent-tasks/summary`, every
  15 s) and the personal count (`/api/needs-me/count`, every 30 s).
- **A lost connection adds 9 requests a minute on every page.** These are hub `negotiate` attempts. No poll speeds up or slows
  down: each page's own polls stay as they were.
- **A hidden tab with the hub up asks for nothing.** The app's query client keeps the library default, so no poll runs in
  the background. **A hidden tab with the hub lost keeps trying it, 9 times a minute, without end.**

What the busy pages ask for, visible and connected:

| Page | Route | Every | Per minute | KB per minute | An event already refreshes it |
| --- | --- | --- | --- | --- | --- |
| Cockpit | `/api/home/tasks` | 15 s | 4 | 38.9 | yes: 7 events |
| Cockpit, agents, schedules | `/api/agents?hideStoppedWorkers=true` | 10 s | 6 | 19.3 | partly: chosen in CARD-2933 because some paths send none |
| Cockpit | `/api/agent-tasks/pipeline` | 15 s | 3.5 | 8.9 | yes |
| Cockpit, attention | `/api/attention` | 15 s | 3.5 | 2.9 | yes |
| Cockpit, phone home | `/api/agent-tasks?since=` | 15 s | 4 | 1.3 | yes |
| Cockpit | `/api/hosts` | 15 s | 4 | 1.9 | no |
| Agents | `/api/agents/{id}` (the open agent) | 5 s | 11.5 | 37.9 | yes, except the working spinner |
| Agents | `/api/agents/{id}/review/threads` | 10 s | 6 | 1.6 | no |
| Agents | `/api/agents/{id}/files?since=checkpoint` | 15 s | 4 | 2.2 | no |

No two identical requests went out together (none within 300 ms of each other): the query cache already folds the same key.

## The three largest wastes

### 1. Asked although an event reports it: the open agent every 5 s, and the cockpit's task lists every 15 s

- **The agents page** reads the open agent every 5 s (`useAgent`, `client/src/api/agents.ts`). That is 11.5 requests and
  38 KB a minute at 3 KB an answer.
  - `AgentChanged`, `AgentQueueChanged` and `SessionFinished` already refresh `['agents', 'detail', id]`.
  - The poll stays for the working spinner in the header, because `SessionWorkingChanged` refreshes only the lists.
  - **Fix:** let `SessionWorkingChanged` refresh the open agent too. Then poll it like the light list (10 s), or every
    60 s while connected.
- **The cockpit** polls five lists every 10 to 15 s that events already refresh: `/api/home/tasks`, the task pipeline,
  attention, the light task list and the agent list.
  - Together they are 21 of its 35 requests a minute, and 71 of its 77 KB.
  - `useHomeTasks`' own comment says the interval "only covers a dropped connection", yet it polls at 15 s while connected.
  - **Fix:** 60 s while connected and 15 s while disconnected, as the full agent list did before CARD-2933. Keep the light
    agent list at 10 s: the janitor and the reconciliation send no agent event.
- At live sizes, `/api/home/tasks` was the largest answer in the cost table after the board and the plans (9.7 KB at 40
  cards). It grows with the board.

### 2. Asked twice by two components: the count beside the list, and the task set four ways on the cockpit

- **The count beside the list.** On the phone home and attention, `/api/needs-me?lens=me` already carries `count`; the
  page's badge has read it since CARD-2933. The header still asks `/api/needs-me/count` on its own, every 30 s. The server
  work is the same query twice.
  - **Fix:** the header takes the count from the cached list when one is fresh, and asks for the count alone only when the
    page has no list.
- **The task set four ways.** The cockpit reads the same tasks as `/api/home/tasks`, `/api/agent-tasks?since=`,
  `/api/agent-tasks/pipeline` and `/api/agent-tasks/summary`. That is 15.5 requests and 50 KB a minute.
  - This census does not prove that one answer could serve them all. It is the first place to check whether two of the
    four can merge.
- **Related big answer (CARD-2940).** The phone home downloads the whole plan catalog (`GET /api/plans`: 1,752 plans,
  191 KB, 7.9 s mean, 21.6 s cold here) every time it opens.
  - It also downloads it again on every return after 30 s (`staleTime` 30 s with refetch on focus).
  - All this is only to find the plans changed since the last visit (`computeAwayDelta`).
  - **Fix:** a `since` parameter, or the same cut on the server.

### 3. Asked in a hidden tab: the hub's retry loop

- Query polls stop in a hidden tab. What keeps running is `useSignalR` (`client/src/hooks/useSignalR.ts`).
  - After the automatic reconnects (0, 2, 10 and 30 s) run out, it retries every 5 s, for ever, hidden or not.
  - That measured 9 `negotiate` requests a minute per tab, in both connection-lost columns.
  - A desktop with ten forgotten tabs asks 90 times a minute while the server restarts, and keeps that up after the
    laptop's screen closes.
- **Fix:** while hidden, stop the timer, and try again at once on `visibilitychange` to visible and on `online`. While
  visible, back off to 30 to 60 s after the automatic attempts.
- The other hidden-tab cost is the return: refetch on focus re-reads every stale query at once. This census did not
  measure that burst.

## After the fixes

Each fix landed on its own. The same census was then taken again, on the same isolated setup, for the pages and states
it changes. Requests per minute, with before and after; kilobytes did not change unless given.

### A. The hub's retry (growing pauses, none while hidden)

`useSignalR` now waits 0, 2, 5, 10 and then 30 s between attempts, for as long as it takes. The 30 s cap keeps a
visible page's reconnect within about 30 s of the server's return. A hidden tab, or a machine without network, does not
try at all. Becoming visible, or the network returning, tries at once, also in the middle of a long pause.

| Page | Visible, connection lost | Hidden, connection lost |
| --- | --- | --- |
| Phone home | 26 -> 20 | 9 -> 0 |
| Cockpit | 44 -> 38 | 9 -> 0 |
| Board | 15 -> 9 | 9 -> 0 |
| Agents | 44 -> 38 | 9 -> 0 |
| Attention | 20.5 -> 14.5 | 9 -> 0 |
| Channels | 15 -> 9 | 9 -> 0 |
| Schedules | 21 -> 15 | 9 -> 0 |
| Review | 22 -> 16 | 9 -> 0 |
| Settings | 15 -> 9 | 9 -> 0 |

The hub's own share of a lost connection fell from 9 to 3 attempts a minute in the measured two minutes (attempts at 2,
7, 17, 47, 77 and 107 s after the loss). Once the pauses reach 30 s, it is 2 a minute.

### The Needs me notice in a hidden tab (found while checking A)

The in-tab notice (`useNeedsMeNotifier`) fires when the Needs me count shows a new entry while the tab is hidden. It had
never fired there, before A or after it. No hub event refreshes the count, and its 30 s poll stopped in a hidden tab (the
census above measured 0 requests from hidden tabs, count included). Web Push reaches only browsers that subscribed through
the push toggle.

- **Background read.** With notices on (`Notification.permission` is `granted`), a hidden tab now keeps reading the count,
  every 60 s; a visible tab still reads it every 30 s. It is plain HTTP, so it recovers by itself after a server restart,
  and the hub needs no attempt in a hidden tab for it. Without notices, a hidden tab reads nothing.
- **One notice per entry.** Several hidden tabs of one browser share the tag `needs-me`: a notice with a tag already shown
  replaces it without a second alert. A browser subscribed to Web Push gets the entry from the server only, not from the
  page too.
- **Quiet baseline.** The first read, and the first read more than 5 minutes after the one before (a sleeping laptop, a
  long outage), set the baseline without a notice. Unchanged reads keep the baseline fresh.

| Page (every page the same) | Hidden, connected | Hidden, connection lost |
| --- | --- | --- |
| Notices on | 0 -> 1 (0.3 KB) | 0 -> 1 (0.3 KB) |
| Notices off | 0 -> 0 | 0 -> 0 |

### B. Polls that an event reports, and the gaps that keep the rest

- **The open agent.** Every 10 s, not every 5 s. `SessionWorkingChanged` refreshes it since CARD-2933 slice C. The poll
  remains for what no event reports: a session closed by the runner-slot store, the reconciliation or the janitor, held
  rows, and fields that only change with time. `AGENT_LIST_POLL_MS` is its one constant, shared with the agent list.
- **The task summary.** `AgentTaskChanged` now also refreshes `['agentTasks','summary']`. No event reached it before.
- **Back to connected.** The first connect refreshes the agent list only, as before. Every later return to connected
  refreshes all six lists that events keep current: agents, home tasks, the task list, the summary, the pipeline and
  attention. Events sent while the connection was lost are not replayed, so each list is read again once (one request
  per list, shared with any poll already running).
- **The "dashboard" group.** The five `AgentTaskChanged` of the sync recovery (BlockedTaskSyncRecoveryService and
  SettlementSyncRecoveryService) went to the group "dashboard", which no client joins, so they reached nobody. They now
  go to every client, like every other `AgentTaskChanged`.
- **Not done, by decision.** No new events at the ~40 places that write task rows without one. The other lists keep their
  10 to 15 s polls, and the gaps below are why. Viewers in GitHub auth mode get no broadcasts at all (only the operator
  group does); a card of its own.

| List (poll) | What changes it without an event |
| --- | --- |
| Home tasks, task list, pipeline (10 to 15 s) | Dispatcher blocks and claim failures, review pickup, land start, the 7 callers of the set-based task writer, optional-work expiry on every tick |
| Task summary (15 s) | The same task writes as above |
| Attention (15 s) | The task writes above, session closes, held rows, items that appear only with time |
| Open agent (10 s) | Session closes (runner-slot store, reconciliation, janitor), held rows, time-only fields |
| Agent list (10 s) | Session closes as above |

| Page (visible, connected) | Before | After B |
| --- | --- | --- |
| agents | 34.5 req/min, 63 KB/min | 29 req/min, 45 KB/min |
| of which `GET /api/agents/{id}` | 11.5 req/min, 38.8 KB/min | 6 req/min, 20.3 KB/min |
| cockpit | 35 req/min, 77 KB/min | 35 req/min, 77 KB/min (unchanged; its four task reads are the merge proposal) |

The other pages did not change. The return-to-connected refresh costs six requests once per return; the census states
do not include a return, so the table does not show it.

### Proposal, not built: the cockpit's four task reads

Measured on the cockpit, visible and connected, after B:

| Read | Req/min | KB/min | Who uses it |
| --- | --- | --- | --- |
| `GET /api/home/tasks` | 4 | 39 | The job lists themselves (`useCockpitWork`) |
| `GET /api/agent-tasks?since=` | 4 | 1.35 | Only a lookup by task id inside `toJob` |
| `GET /api/agent-tasks/pipeline` | 3.5 | 8.9 | Why a Next job waits, and the "By stage" panel |
| `GET /api/agent-tasks/summary` | 4 | 1.3 | The header's running and blocked pills, on every page |

- **Merge the list into home tasks.** `toJob` takes agent, kind, level, runner, platforms, role and cost from the task
  when it has one, else from `item.worker`, which already carries them, status and `dispatchedAt` included. Only three come
  from the task alone: `expectedDurationMinutes`, `nextCheckAt` and `effectiveModelId`. With those three on
  `HomeTaskWorkerDto`, the cockpit can drop the list: 4 requests a minute less (35 to 31). Here the list is small (0.34 KB,
  a seeded board with few tasks); on live it is every task since the default window, so the saving in bytes is larger
  there than this census shows.
- **Keep the pipeline.** It is a different projection: stages, queue reasons and places against the cap. Its mean of
  2 s here is the wait for an unreachable runner, a card of its own.
- **Keep the summary.** It belongs to the header and is read on every page (with the Needs me count it is the floor of 6
  a minute). Counting the cockpit's own tasks instead would give a different scope: home tasks include cards.

### C. The phone home asks only for the plans changed while the user was away (landed 1308f2aad7)

`GET /api/plans` takes `modifiedSince`; the phone home sends the start of its away window. The server still caches the whole
catalog (30 s) and filters the cached list, so the desktop pages that want every plan are unchanged.

- Measured straight against the census server (1752 plans): the full list is 730,712 bytes; since midnight 1,976 bytes;
  since 08:00 524 bytes; since now 113 bytes (the empty envelope).
- The census itself cannot show it: every plan file of the census checkout is dated the day of the checkout, so a 24 h
  window still holds all of them, and the plan read falls in the warm-up, not in the measured two minutes. On live, where
  plans change a few times a day, the phone's read shrinks from the whole list to those few.
- The 7.9 s mean in the request-cost log is not the read itself: it is one cold read of 17.7 s (cancelled) and one of
  21.6 s right after a server start; warm reads take 3 to 7 ms, and 0.3 s after the cache's 30 s.

### D. The header's Needs me count comes from the page's own Me list (landed 1308f2aad7)

When the page already holds a fresh Me list (success, not invalidated, idle, younger than the count's poll, same login),
the count is worked out from it; otherwise `/api/needs-me/count` is asked as before. Visible and connected, per minute:

| Page | `/needs-me/count` before | after | Why |
| --- | --- | --- | --- |
| home (phone) | 2 (0.65 KB) | 0.5 (0.16 KB) | The one left is the first read, before the Me list exists |
| attention | 2 (0.65 KB) | 0 | |
| cockpit | 2 (0.65 KB) | 2 (0.65 KB) | The cockpit does not load the Me list, so there is nothing to derive from |

Page totals on the same run: home (phone) 17 to 15.5 req/min, attention 11.5 to 10 req/min. The attention read itself
varies by one between runs (7 or 8 in the window), which is why its KB moved up slightly.

### E. A hidden tab marks its lists old and reads once when visible

mac's census against live data found that a hidden tab still reloaded its lists on every event, about 200 kB a time for the
agent list on the live server. Now, while the tab is hidden, an event (or a return to connected) only marks the named lists
old; when the tab becomes visible each marked list that a page shows is read once. TanStack's own focus refetch of the same
query shares that read. The lists to read are kept by the hook, not taken from the query's invalidated flag, because a
read already running when the event came clears that flag with data from before the event. The Needs me notice's count
(once a minute in a hidden tab, when switched on) is unchanged.

## The same on the live data

2027-01-02, about 03:55 CET, MacBook. The bundle of master 73794169e4 against the live server, which was older and did not know
`hideStoppedWorkers`. Three minutes per page and state, a quiet night with one `AgentTaskChanged` a minute. A repeated question was
answered from a cache with the delay of the first answer, so production got about 50 requests. KB are after Brotli compression. "Hidden"
means the hub stayed connected.

| Page | Visible, connected | Visible, connection lost | Hidden |
| --- | --- | --- | --- |
| Phone home | 17 / 170 | 17 / 157 | 1 / 38 |
| Cockpit | 42 / 3,200 | 39 / 2,839 | 6 / 509 |
| Board | 7 / 259 | 6 / 1 | 1 / 258 |
| Agents | 33 / 2,815 | 32 / 2,746 | 1 / 201 |
| Attention | 11 / 220 | 11 / 176 | 1 / 87 |
| Channels | 14 / 2,276 | 13 / 2,078 | 1 / 198 |
| Schedules | 14 / 2,276 | 13 / 2,078 | 1 / 198 |
| Review queue | 8 / 3 | 8 / 3 | 0 / 0 |
| Settings | 6 / 1 | 6 / 1 | 0 / 0 |

| Route | Per minute, all pages | KB per minute | Mean ms on the server and the way |
| --- | --- | --- | --- |
| `/api/agents?hideStoppedWorkers=true` | 30.7 on 4 pages | 9,099 | 3,123 |
| `/api/agents/{id}/files?since=checkpoint` | 1.3 | 519 | 18,498 |
| `/api/attention` | 6.7 on 2 pages | 435 | 7,131 |
| `/api/home/tasks` | 4.7 | 403 | 1,005 |
| `/api/agent-tasks?since=` | 8.7 on 2 pages | 330 | 797 |
| `/api/boards/{id}` | 0.3 | 257 | 3,505 |
| `/api/agent-tasks/pipeline` | 4.3 | 138 | 1,020 |

- **The agent list was four fifths of everything.** It had 3,150 agents, 3.7 MB unpacked. By the rule of `hideStoppedWorkers` 35 of them
  remain, 95 KB.
- **The files of a standing agent** were 15,789 since its old checkpoint, 4 MB unpacked, each one read and hashed for every answer, for as
  long as the Agents page is open. Since 1ca87daa4a a file is read again only when its size or time changed, and a list of more than 2,000
  files is asked for once a minute.
- **The cockpit never got its branch names.** It asked `/api/filesystem/workspaces` for 2,898 folders in one address of 133 KB and always got
  431. With 35 agents the address is short enough.
- **A hidden tab does ask when events arrive.** The isolated census had none; here each event reloaded the lists, about 200 KB for the agents.

## Seen on the way (isolation, worth a look on live)

- `/api/attention` and `/api/agent-tasks/pipeline` took 2.0 s each here: they wait for the runner. Its address was a closed
  port, which fails after 2 s on Windows (`LIVE_SLOW_CALL ... outcome=failed-or-canceled` in the server log).
  - On live this cost appears whenever a runner is unreachable. Every attention and pipeline poll then holds a request for
    2 s.

## Repeat it live

The script only opens pages and counts their traffic. It writes a JSON file, one row per page and state, with `byRoute`
counts and request times, and prints the table.

```
cd client
CENSUS_BASE=https://<the live client> CENSUS_BOARD=<a board id> node scripts/page-census.mjs census.json
```

- **Chromium:** set `CENSUS_CHROME` to a Chromium executable if `playwright-core` has none installed. This census used
  Playwright's Chromium 1228.
- **Shorter runs:** `CENSUS_MEASURE_S` and `CENSUS_STATES` (names separated by `|`) shorten a run. The default is 4 states
  of 2.5 minutes each, with all pages at once.
- **Server side:** `scripts/antiphon request-costs --last hour --sort max-bytes` gives the same interval: counts, total
  bytes and the largest answer per route (docs/logs.md). Take it after a 15-minute window has ended. Here the isolated
  server's own log gave, in the window with the census:

| Route | Count | Bytes | Largest | Mean ms |
| --- | --- | --- | --- | --- |
| `GET /api/plans/` | 5 | 766,589 | 191,605 | 7,943 |
| `GET /api/boards/{id}` | 6 | 137,466 | 64,636 | 122 |
| `GET /api/home/tasks` | 29 | 271,247 | 9,682 | 16 |
| `GET /api/agents/` | 134 | 407,557 | 5,365 | 14 |
| `GET /api/agents/{id}` | 78 | 241,878 | 3,101 | 19 |
| `GET /api/agent-tasks/pipeline` | 24 | 53,852 | 2,341 | 1,998 |
| `GET /api/attention/` | 49 | 28,700 | 983 | 2,056 |
