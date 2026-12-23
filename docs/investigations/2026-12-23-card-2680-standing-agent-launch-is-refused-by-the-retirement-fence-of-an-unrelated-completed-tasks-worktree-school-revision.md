# CARD-2680 · Standing agent launch refused by an unrelated worktree retirement fence

**Confirmed on 2026-12-23.** The server used a shared working directory as evidence of task ownership. It checked the October delegate's worktree before starting the December standing session. No superseding fix on `origin/master` at `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5`. The session store, session service and reservation journal are identical to the deployed `/api/version` SHA `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Reconstruction from stored rows

- `GET /api/agents/0713b081-10b8-4ec2-8ebd-296e885b38f3` and its `/sessions` history show school-revision's persistent session `d1880154-dd37-45d7-a705-a0ccbf4d8b03`, ownership `Stamped`, cwd `C:\src\school-revision`. Stamped excludes a card or worktree ID (`server/Application/Services/StandingSessionOwnership.cs:12–18`).
- At 12:45 UTC I applied the store's session and path comparisons to **23,124 distinct tasks** from `GET /api/agent-tasks` with `includeChecks=true&since=2026-10-27T05:10:55Z`. I included unscoped rows with the school-revision project, then queried each project in `excluded.byProject`. The window starts before the candidate's creation and retains all open tasks (`server/Infrastructure/Data/AgentTaskStore.cs:296–306`). **One match**, by `WorkingDirectory` alone.
- `GET /api/agent-tasks/f1a2101f-7b95-4f15-ace6-934dc735e827` identifies school-revision CARD-0013 TestDesign, created October 27 at 05:10:56 UTC, succeeded 05:35:45. Its different session `706a82ef-3c46-4043-bf3a-5686f931715f` stopped at 05:35:57.
- Debug 6db6bfcc transcript `1eb6f8e8-a24f-48a0-a13f-6375c7046927` entries 12 and 49 capture `antiphon-20261223.log:63557–63558,63747–63748,64411–64412`. The requested retry and supervisor attempts 6 and 7 all failed with `workspace_reserved` for the same standing session. The backoff counter alone does not establish seven identical refusals.
- The supervisor retried again during this investigation. At 12:46:57 UTC, `/incidents` row `bcfbea89-6112-474e-9add-4c93071f8ccf` recorded another `Crash` with `workspace_reserved`. The agent remained Failed with no live session, backoff count 8, no continuity hold and the same conversation.

## Why the fence fires

1. `server/Application/Services/AgentSessionService.cs:4250–4272` starts with the session cwd as path and repository and an empty branch. That triggers `server/Infrastructure/Data/AgentSessionStore.cs:422–429`. Any session, non-null card, worktree path or working directory match qualifies. The newest row wins regardless of status or ownership.
2. `AgentSessionService.cs:4273–4295` replaces the admission coordinates with `C:\Antiphon\worktrees\card-task-f1a2101f`, `refs/heads/feat/card-task-f1a2101f` and the main repo. The launch specification still uses the standing cwd. Admission runs before adapter creation and start (lines 575–588, 617).
3. `server/Infrastructure/Data/WorkspaceReservationJournal.cs:61–68,186–209,266–287` rejects overlap with active `Retirement` or `HistoricalFence` rows regardless of age. Only `Launch` rows undergo orphan cleanup. With the original empty ref, overlap requires the same normalized path. The delegate path differs, while a fence on the actual checkout still matches (`server/Application/Dtos/WorktreeRetirementDtos.cs:97–121,162–165`).
4. `server/Application/Services/WorkspaceUseAdmission.cs:16–22` throws a 409 conflict (`server/Application/Exceptions/ConflictException.cs:12`). This is a queued launch failure (`AgentSessionService.cs:441–449,465–473,501–503`). The start POST's HTTP status was not captured.

The exact reservation ID, owner, kind and creation time remain unknown. Debug entry 35 records Forbidden for residue run `79255da0-f5d4-4447-bfe8-07919541727f`. An authorized reservation read would distinguish the rows. Revocation rejects claimed and completed retirements (`server/Application/Services/TaskWorktreeRetirementService.cs:275–286`).

## Verification evidence

| Case | Current coverage in `tests/Antiphon.Tests/Application/` |
|---|---|
| Standing resume on main with only the unrelated worktree fenced | Missing. `WorktreeRetirementRaceTests.cs:1248–1258,1380–1396,1625–1637` exercises one path and counts launch rows. |
| Interactive launch on the fenced checkout | `WorktreeRetirementRaceTests.cs:601–610` checks only zero starts. It omits the persistent pointer set at 1523–1529, so the ownership guard at `AgentSessionService.cs:571,1001–1012` can refuse first. |
| Existing protections | `WorktreeRetirementRaceTests.cs:578–598,613–643,678–693` covers direct start, resume, interrupted attach and historical fence. `C1767ReflessOverlapTests.cs:23–68,94–146` covers same-path and RefOnly overlap. |

Dispatcher sessions can also lack both card and worktree IDs while bound to a task (`server/Application/Services/AgentTaskDispatcher.cs:6329–6354,6391–6395`). RefOnly launch custody is checked at `AgentSessionService.cs:4275–4283`.

Activation requires a server restart on a release containing the repair. No runner rollout is implicated. CARD-2680 requires resuming the original conversation only, never Fresh (`docs/session-runtime-invariants.md:1923–1929`). No product edit, build, test, release or manual launch occurred here.

## Not done, noted

Keep the standing checkout for admission when no task owns the launch, preserving bound task checks and the existing journal fences.
