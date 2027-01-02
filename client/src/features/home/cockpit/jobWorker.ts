import type { AgentSummaryDto } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskStatus, AgentTaskSummaryDto } from '../../../api/agentTasks'
import { isSettled } from '../../delegations/taskVisuals'
import type { Job } from './cockpitModel'

/**
 * - `agent`: no job, an agent on its own.
 * - `none`: the job has no task (a card nobody worked on).
 * - `loading`: the task's attempt is not known yet.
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
  /**
   * A message box may show. A job with a task: the task is Dispatched or Working and no source says it settled or is
   * blocked; the box sends to the task, which picks its worker. A job without a task: its agent's live session, when no
   * source names another session and it is not stopping.
   */
  canMessage: boolean
  /** Set when the sources disagree; the pane reads the detail again so they can agree. */
  doubt: string | null
}

const RUNNING = new Set(['Starting', 'Running'])
/** The states in which the task route takes a message for a running worker (refine). */
const TAKES_MESSAGES = new Set<AgentTaskStatus>(['Dispatched', 'Working'])

const progress = (task: AgentTaskSummaryDto) => (isSettled(task.status) ? 2 : task.agentSessionId ? 1 : 0)

/**
 * CARD-2932 and CARD-2935. The job pane's sources arrive at different times: the task list's row and the task's detail
 * carry the attempt; the home feed's worker and the agent list do not. One attempt is picked (the highest, else the one
 * further along) and what the pane shows comes from it alone: the feed never lends a session or a name, and an agent is
 * used only when it is this attempt's agent.
 *
 * Review round 3: the page cannot tell which of two disagreeing sources is older, so it never decides where a message
 * goes. A job with a task sends to the task (refine), and the server picks its current worker, refusing when the task
 * settled or is blocked; the page only chooses by the task's state.
 */
export function jobWorker(job: Job | null, agent: AgentSummaryDto | null, detail: AgentTaskDetailDto | undefined,
  { detailFailed }: { detailFailed: boolean }): JobWorker {
  if (!job) {
    const sessionId = agent?.liveSession?.id ?? agent?.persistentSessionId ?? null
    return {
      state: 'agent', attempt: null, status: null, settled: false, agentId: agent?.id ?? null, name: agent?.name ?? null, sessionId,
      agent, live: !!agent?.liveSession, canMessage: !!sessionId, doubt: null,
    }
  }
  const none = (state: WorkerState): JobWorker => ({
    state, attempt: null, status: null, settled: false, agentId: null, name: null, sessionId: null, agent: null, live: false,
    canMessage: false, doubt: null,
  })
  if (!job.taskId) {
    // A card without a task: its agent works on it itself, in the agent's own session.
    const liveSession = agent?.liveSession ?? null
    const sessionId = liveSession?.id ?? agent?.persistentSessionId ?? null
    if (!sessionId) return none('none')
    const named = job.item.agentSessionId ?? null
    const agrees = !!liveSession && liveSession.id === sessionId && liveSession.status !== 'Stopping'
      && (named === null || named === liveSession.id)
    return {
      state: 'session', attempt: null, status: null, settled: false, agentId: agent?.id ?? null, name: agent?.name ?? null,
      sessionId, agent, live: !!liveSession, canMessage: agrees, doubt: null,
    }
  }

  const fromDetail = detail?.summary.id === job.taskId ? detail.summary : null
  const rows = [job.task, fromDetail].filter((row): row is AgentTaskSummaryDto => !!row)
  if (rows.length === 0) return none(detailFailed ? 'failed' : 'loading')
  const doubts: string[] = []
  // The detail is read for this pane, so on a tie it is the later of the two.
  const pick = rows.reduce((list, read) => {
    if (list.attempt !== read.attempt) return list.attempt > read.attempt ? list : read
    if (progress(list) !== progress(read)) return progress(list) > progress(read) ? list : read
    return read
  })
  if (rows.some((row) => row.attempt !== pick.attempt || row.agentSessionId !== pick.agentSessionId || row.status !== pick.status))
    doubts.push(`rows:${rows.map((row) => `${row.attempt}:${row.agentSessionId}:${row.status}`).join(',')}`)
  const sessionId = pick.agentSessionId ?? null
  const settled = isSettled(pick.status)

  const feed = job.item.source === 'Card' ? job.item.worker : null
  const feedSession = (feed ? feed.agentSessionId : job.item.agentSessionId) ?? null
  const feedStatus = feed ? feed.status : (job.item.state as AgentTaskStatus)
  if (feedSession !== sessionId || isSettled(feedStatus) !== settled) doubts.push(`feed:${feedSession}:${feedStatus}`)

  const own = agent && pick.agentId && agent.id === pick.agentId ? agent : null
  if (own?.liveSession && own.liveSession.id !== sessionId) doubts.push(`agent:${own.liveSession.id}`)

  const task = detail?.session && detail.session.sessionId === sessionId ? detail.session : null
  const stopped = rows.some((row) => isSettled(row.status)) || isSettled(feedStatus)
    || own?.liveSession?.status === 'Stopping' || (!!task && (task.endedAt !== null || !RUNNING.has(task.status)))
  const live = !!sessionId && !stopped && (own?.liveSession?.id === sessionId || !!task)
  const doubt = doubts.length ? `${job.taskId}:${pick.attempt}:${sessionId}:${pick.status}|${doubts.join('|')}` : null
  // An older attempt's row says nothing about this one; the feed carries no attempt, so it always counts.
  const saysOtherwise = rows.some((row) => row.attempt === pick.attempt && !TAKES_MESSAGES.has(row.status))
    || (!!feed && !TAKES_MESSAGES.has(feed.status))
  return {
    state: sessionId ? 'session' : 'waiting', attempt: pick.attempt, status: pick.status, settled, agentId: pick.agentId ?? null,
    name: pick.agentName ?? own?.name ?? null, sessionId, agent: own, live,
    canMessage: !!sessionId && TAKES_MESSAGES.has(pick.status) && !saysOtherwise, doubt,
  }
}
