# CARD-0686: silent sessions after a background-task notification

Task 3b40e076, 2026-12-27, master `0e6e1d5b5d`, production server `746d22b4e9`. No source was changed.

## Does it still matter?

**No, not as filed.** In the last 14 days no delegate went silent after a notification, and no work was lost to it. Two smaller faults remain:

1. One standing seat (Antiphon-Orchestrator, session `550246fe`) had the real wedge four times on 13 and 14 December, 11.2 hours in total. Nothing reported it.
2. The only task that failed at the 20-minute model wait was not wedged. The agent had finished 7 minutes earlier, and the server judged an old copy of its transcript.

## How it was measured

- Window: 2026-12-13 09:00Z to 2026-12-27 09:20Z. Tasks from `GET /api/agent-tasks?since=`, rows from `GET /api/sessions/{id}/transcript`.
- 2,557 sessions read, 2,425 with activity in the window: 1,080 Codex, 1,035 Claude, 310 Grok.
- Each row was reduced in memory to sequence, time, kind, tool name and a class for the fixed text the CLI itself writes (notification, compaction, slash command). No conversation text was stored or quoted.
- "Working" follows `SessionStateSnapshot.IsEnd` / `IsActivity`. A silence is 8 minutes or more between two non-queue rows while working.
- The database holds no CLI version per session. Versions below come from local CLI files on server2. Desktop versions are unknown.

## Silences of 8 minutes or more

| Kind | Sessions | A tool was open | No tool row open | Longest with a tool open |
|---|---|---|---|---|
| Claude (server2: 726 on 2.1.327, 46 on 2.1.354, 45 unknown) | 1,035 | 1,379 | 9 | 15 min, excluding three operator questions of up to 80 min |
| Codex (0.177.4 on server2) | 1,080 | 26 | 316 | 23.8 min |
| Grok | 310 | 164 | 0 | 60 min |

What the 1,894 silences were:

- **1,569 with a tool open:** all ended with a later row from the same turn. For Claude, 1,354 of 1,379 lasted 8 to 11 minutes, which is a foreground command running to its 10-minute limit.
- **316 Codex with no tool row:** Codex was polling a tool that Antiphon does not store as a row. For 192 of the 193 on server2 the raw Codex file was found: records kept arriving, and the longest raw silence was 8.6 minutes. The 123 on the desktop have the same shape but could not be read from here.
- **9 Claude with no tool open:** 4 real wedges, and 5 idle stretches after a compaction (below).

Seven more sessions were cancelled by their caller during a silence of 8.3 to 24.7 minutes: four Codex, two Claude and one Grok. The Claude and Grok ones had a tool open. The one Codex case readable here (1f7ad3a9) was polling a tool.

**Lost work:** none found. All seven cancelled tasks are covered by the shapes above, and the six with their own branch have it on origin. Whether a cancelled desktop checkout held a later unpushed commit cannot be checked from here.

## What happens after a notification

| Seats | Notifications | Sessions | Never left the CLI queue | Wedged |
|---|---|---|---|---|
| Delegates | 809 | 411 | 0 | 0 |
| Standing | 519 | 5 | 0 | 3, all on `550246fe` |

In 677 of the 1,328 cases a tool was running, so the notification correctly waited for it.

The four wedges on `550246fe`:

| Prompt became a turn | Silent for | Prompt | Ended by |
|---|---|---|---|
| 12-13 14:17:46Z | 329.4 min | notification | the next prompt, answered in 7 s |
| 12-14 01:10:10Z | 292.8 min | notification | the next prompt, answered in 7 s |
| 12-14 16:26:31Z | 42.9 min | ordinary | session restart |
| 12-14 18:32:45Z | 9.7 min | notification | the next prompt |

None recovered alone. There has been no repeat since the seat restarted at 12-14 21:56Z, across 214 further notifications. Other Claude sessions were being answered during all four windows, so it was not a general provider outage.

## Cause

**Which step wedges (confirmed from the rows).** The order is `TurnEnd`, `QueueEnqueue`, `QueueDequeue`, `UserPrompt`, then nothing. The notification is delivered and becomes a prompt within 2.2 seconds. The model's answer never arrives. The card's first theory, a notification stuck in the queue, did not occur once.

**Why the answer never arrives (not known).** A hung model request fits. No screen, process or socket evidence from those times exists. The original September case 21cf2d98 stopped at the enqueue row, and that shape did not recur.

**Why nobody was told.** The session reads as working, so:

- `QueuedInputWatchdogService` stops at `:123-124`, and also treats the dequeue as closing the case.
- `BootReplyWatchdogService` watches only the first prompt after a launch.
- `TaskDeadlinePolicy` and its warning at 80% apply only to tasks. A standing seat has none.

**The false failure (771244ea, Review, server2).**

- The agent wrote 68 records between 04:39:14Z and 04:51:49Z and ended its turn at 04:51:48Z.
- The server failed it at 04:59:15Z, saying the last entry was a tool result 20 minutes old. The stored copy had stopped at 04:39:13Z.
- `TryFailOverdueAsync` pulls the transcript first, but ignores whether the pull worked. `PullAndPersistAsync` (`AgentSessionRuntime.cs:1020`) swallows a failed read and returns `Pulled = false`; `CatchUpTranscriptAsync` (`:956`) drops that flag.
- The ceiling path already refuses to act without a confirmed pull (`confirmedCeilingPull`). The model-wait and local-tool paths do not.
- That this pull failed is inferred. Four other server2 tasks failed to launch between 05:02Z and 05:05Z with missing worktree directories, which fits a runner disruption.

The deadline fails the task only. It does not stop the session or remove the worktree.

## Telling a wedge from slow work

| Signal | Usable? |
|---|---|
| Prompt became a turn, no later model row, no tool open | Yes. Of 4,342 other Claude prompts, the slowest answer took 2.8 min. |
| Same, after a tool result | Mostly. Of 60,777, three took over 3 min, and at least one of those was a parallel tool still running. |
| Enqueue without dequeue | No. It never happened in 7,532 enqueues. |
| Silence alone | No. 1,569 healthy tool waits. |
| Codex or Grok rows | No. Codex polling is not stored, and neither has queue rows. |
| CPU and open connections | Not shown. A 20 s sample of three healthy agents gave 4 to 10% CPU and 1 to 3 open HTTPS connections. No wedged process was available to compare. |

A check can be wrong in three ways:

- **Old copy of the transcript:** 771244ea. It needs a confirmed pull.
- **After an automatic compaction:** since about 20 December the desktop CLI puts 208 characters before the "This session is being continued" sentence. Antiphon looks for that sentence at the start, so an idle seat reads as working. `4f71db42` did so four times, for 9.5 to 227.6 minutes. Server2's 2.1.354 still starts with the sentence.
- **Parallel tools:** the last row can be a tool result while another tool runs. That happened in 23 Claude and 13 Grok silences.

With those three excluded, a rule of "Claude, prompt became a turn, no model row for 8 minutes" finds the four wedges and nothing else in this window.

## Repair proposal (requested by the brief)

| Order | Change | Files | Size | Risk |
|---|---|---|---|---|
| 1 | Notice: "prompt accepted N minutes ago, the model has not answered". Claude only, 8 min, after a confirmed pull. Never types or stops. | `QueuedInputWatchdogService.cs`, its store and interface, a new `AgentIncidentKind`, `AttentionService.cs`, `QueuedInputWatchdogTests.cs` | Small to medium | Low: a wrong notice only |
| 2 | Do not fail a task on the model-wait or local-tool clock unless the pull is confirmed. | `AgentTaskDispatcher.cs`, `AgentSessionRuntime.cs`, `AgentTaskOverdueDeadlineTests.cs` | Small | A task on an unreachable runner stays open longer, so it needs a visible held reason |

- **Push of work so far:** not justified. No loss was found and the deadline leaves the worktree in place.
- **Input that wakes the agent:** not justified yet. A later prompt did restart the turn in three of three cases, but four events on one seat do not prove the wedge well enough to type automatically. The notice can tell the operator that sending a message worked.

## What the related cards cover

- **CARD-0292 (Done):** input stuck in the CLI queue while the session reads idle. Not a prompt that was accepted and never answered.
- **CARD-0512 (Review):** a tool call that never returned a result. A different shape, with a tool open.
- **CARD-0682 (Done):** delivering a caller's message during a long turn. It is a way to send a wake-up by hand, not a detector.

## Remaining uncertainties

- Why the model request got no answer, and the desktop CLI version at the time.
- The 123 desktop Codex silences are classified by shape only.
- The failed pull for 771244ea is inferred from the rows, not from a server log.

## Not done, noted

- Match the compaction sentence when text precedes it. The rule is repeated in SQL, server, runner and client code, and CARD-0079's stop uses it too. This deserves its own card.
- The transcript API masks `<task-notification>` as `<task-***>`, because `sk-` followed by 8 or more characters looks like a key (`DiagnosticsRedactor.cs:97`). Stored rows were not checked directly.
