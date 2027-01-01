import type { AgentSummaryDto } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskStatus, AgentTaskSummaryDto } from '../../../api/agentTasks'
import { isSettled } from '../../delegations/taskVisuals'
import type { Job } from './cockpitModel'

/**
 * - `agent`: no job, an agent on its own.
 * - `none`: the job has no task (a card nobody worked on).
 * - `loading`: the task's attempt is not known yet, or its sources disagree and the detail is being read again.
 * - `failed`: the task could not be read.
 * - `waiting`: the attempt has no session (yet): a retry waits for its new one.
 * - `session`: the attempt's session is known.
 */
export type WorkerState = 'agent' | 'none' | 'loading' | 'failed' | 'waiting' | 'session'

/** The worker of one attempt: its agent, session, name and status, never mixed with another attempt's. */
export interface JobWorker {
  state: WorkerState
  attempt: number | null
  status: AgentTaskStatus | null
  settled: boolean
  agentId: string | null
  name: string | null
  sessionId: string | null
  /** The agent list's row for this attempt's agent; never another agent (the card's owner, a retired worker). */
  agent: AgentSummaryDto | null
  /** The session runs now: it is the agent's live session, or the task's own session record says so. */
  live: boolean
  /** A message box may aim at the session: it is this attempt's, it runs, and the attempt is not settled. */
  canMessage: boolean
  /** Set when the sources disagree: the detail is read again, and the answer trusted, once per key. */
  doubt: string | null
}

const RUNNING = new Set(['Starting', 'Running'])

const progress = (task: AgentTaskSummaryDto) => (isSettled(task.status) ? 2 : task.agentSessionId ? 1 : 0)

/**
 * CARD-2932 review round 2 and CARD-2935. The job pane's sources arrive at different times: the task list's row and the
 * task's detail carry the attempt; the home feed's worker and the agent list do not. A retry keeps the task id, clears its
 * agent (an ephemeral worker is retired), its session and its dispatch, so a source still holding the old attempt looks
 * like the task itself. One attempt is picked (the highest, else the one further along) and everything comes from it:
 * the feed never lends a session or a name, and an agent is used only when it is this attempt's agent (the job's agent
 * falls back to the card's owner when the worker is cleared). When the feed or the attempt's agent disagree with the
 * pick, nothing can tell which is older, so the pane says loading, shows no message box and reads the detail again; the
 * detail read after the disagreement was seen is trusted.
 */
export function jobWorker(job: Job | null, agent: AgentSummaryDto | null, detail: AgentTaskDetailDto | undefined,
  { detailFailed, trusted }: { detailFailed: boolean; trusted: ReadonlySet<string> }): JobWorker {
  if (!job) {
    const sessionId = agent?.liveSession?.id ?? agent?.persistentSessionId ?? null
    return {
      state: 'agent', attempt: null, status: null, settled: false, agentId: agent?.id ?? null, name: agent?.name ?? null, sessionId,
      agent, live: !!agent?.liveSession, canMessage: !!sessionId, doubt: null,
    }
  }
  const none = (state: WorkerState, doubt: string | null = null): JobWorker => ({
    state, attempt: null, status: null, settled: false, agentId: null, name: null, sessionId: null, agent: null, live: false,
    canMessage: false, doubt,
  })
  if (!job.taskId) return none('none')

  const fromDetail = detail?.summary.id === job.taskId ? detail.summary : null
  const rows = [job.task, fromDetail].filter((row): row is AgentTaskSummaryDto => !!row)
  if (rows.length === 0) return none(detailFailed ? 'failed' : 'loading')
  const doubts: string[] = []
  // The detail is read for this pane, so on a tie it is the later of the two.
  const pick = rows.reduce((list, read) => {
    if (list.attempt !== read.attempt) return list.attempt > read.attempt ? list : read
    if (progress(list) !== progress(read)) return progress(list) > progress(read) ? list : read
    if (list.agentSessionId !== read.agentSessionId || list.status !== read.status)
      doubts.push(`rows:${list.agentSessionId}:${list.status}:${read.agentSessionId}:${read.status}`)
    return read
  })
  const sessionId = pick.agentSessionId ?? null
  const settled = isSettled(pick.status)

  const feed = job.item.source === 'Card' ? job.item.worker : null
  const feedSession = (feed ? feed.agentSessionId : job.item.agentSessionId) ?? null
  const feedStatus = feed ? feed.status : (job.item.state as AgentTaskStatus)
  if (feedSession !== sessionId || isSettled(feedStatus) !== settled) doubts.push(`feed:${feedSession}:${feedStatus}`)

  const own = agent && pick.agentId && agent.id === pick.agentId ? agent : null
  if (own?.liveSession && own.liveSession.id !== sessionId) doubts.push(`agent:${own.liveSession.id}`)

  const doubt = doubts.length ? `${job.taskId}:${pick.attempt}:${sessionId}:${pick.status}|${doubts.join('|')}` : null
  if (doubt && !trusted.has(doubt)) return none(detailFailed ? 'failed' : 'loading', doubt)

  const task = detail?.session && detail.session.sessionId === sessionId ? detail.session : null
  const live = !!sessionId && ((own?.liveSession?.id === sessionId && own.liveSession.status !== 'Stopping')
    || (!!task && task.endedAt === null && RUNNING.has(task.status)))
  return {
    state: sessionId ? 'session' : 'waiting', attempt: pick.attempt, status: pick.status, settled, agentId: pick.agentId ?? null,
    name: pick.agentName ?? own?.name ?? null, sessionId, agent: own, live, canMessage: !!sessionId && live && !settled, doubt,
  }
}
