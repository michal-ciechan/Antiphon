import { describe, expect, it } from 'vitest'
import type { AgentSummaryDto } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskStatus, AgentTaskSummaryDto } from '../../../api/agentTasks'
import type { Job } from './cockpitModel'
import { jobWorker } from './jobWorker'

// CARD-2932 review round 2 and CARD-2935: one task, retried. Attempt 1 ran on the ephemeral worker w1 in session s1; the retry
// retired w1 and cleared the task's agent, session and dispatch. The card's owner (an always-on lead) has its own live session.
const TASK = 'task-1'

function row(attempt: number, status: AgentTaskStatus, agentId: string | null, sessionId: string | null): AgentTaskSummaryDto {
  return { id: TASK, attempt, status, agentId, agentName: agentId ? `name-${agentId}` : null, agentSessionId: sessionId } as AgentTaskSummaryDto
}

function job(task: AgentTaskSummaryDto | null, feed: { agentId: string | null; session: string | null; status: AgentTaskStatus }): Job {
  return {
    key: 'card:c1', taskId: TASK, task,
    item: {
      source: 'Card', state: 'InProgress', ownerAgentId: 'lead', agentSessionId: null,
      worker: { taskId: TASK, agentId: feed.agentId, agentName: feed.agentId ? `name-${feed.agentId}` : null, agentSessionId: feed.session, status: feed.status },
    },
  } as unknown as Job
}

const detailOf = (summary: AgentTaskSummaryDto, session?: AgentTaskDetailDto['session']) =>
  ({ summary, session: session ?? null }) as AgentTaskDetailDto

const agent = (id: string, liveSessionId: string | null) =>
  ({ id, name: `name-${id}`, liveSession: liveSessionId ? { id: liveSessionId, status: 'Running' } : null }) as AgentSummaryDto

const LEAD = agent('lead', 'lead-session')
const none = { detailFailed: false, trusted: new Set<string>() }
// What the pane does after reading the detail again: it trusts the pick for the doubt it saw.
const settle = (...args: Parameters<typeof jobWorker>) => {
  const first = jobWorker(...args)
  return first.doubt ? jobWorker(args[0], args[1], args[2], { ...args[3], trusted: new Set([first.doubt]) }) : first
}

describe('jobWorker: one attempt decides worker, session, name and state', () => {
  it('a retry waiting for its session never brings back the retired worker, whichever source came first', () => {
    const retry = row(2, 'Queued', null, null)
    const stale = row(1, 'Succeeded', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Succeeded' as const }
    // The list knows the retry and the detail is old, or the other way round: the higher attempt wins both times.
    for (const [listed, detail] of [[retry, stale], [stale, retry]]) {
      const doubtful = jobWorker(job(listed, feed), LEAD, detailOf(detail), none)
      expect(doubtful).toMatchObject({ state: 'loading', sessionId: null, canMessage: false })
      expect(doubtful.doubt).not.toBeNull()
      expect(settle(job(listed, feed), LEAD, detailOf(detail), none)).toMatchObject({
        state: 'waiting', attempt: 2, sessionId: null, agent: null, name: null, canMessage: false,
      })
    }
  })

  it('aims the message box at the session the newest attempt names, never at the old one', () => {
    const working = row(2, 'Working', 'w2', 's2')
    const feed = { agentId: 'w1', session: 's1', status: 'Succeeded' as const }
    const worker = settle(job(row(1, 'Succeeded', 'w1', 's1'), feed), agent('w2', 's2'), detailOf(working), none)
    expect(worker).toMatchObject({ state: 'session', sessionId: 's2', name: 'name-w2', live: true, canMessage: true })
    expect(worker.agent?.id).toBe('w2')
  })

  it('a stale detail that says succeeded while the feed and the agent show the retry: loading, then the fresh detail gives the box', () => {
    const feed = { agentId: 'w2', session: 's2', status: 'Working' as const }
    const stale = jobWorker(job(null, feed), agent('w2', 's2'), detailOf(row(1, 'Succeeded', 'w2', 's1')), none)
    expect(stale).toMatchObject({ state: 'loading', canMessage: false, sessionId: null })
    const fresh = jobWorker(job(null, feed), agent('w2', 's2'), detailOf(row(2, 'Working', 'w2', 's2')), none)
    expect(fresh).toMatchObject({ state: 'session', sessionId: 's2', canMessage: true, doubt: null })
  })

  it('a cleared worker shows its own finished session and name, never the owner the job falls back to (CARD-2935)', () => {
    const done = row(1, 'Succeeded', null, 's1')
    const worker = jobWorker(job(done, { agentId: null, session: 's1', status: 'Succeeded' }), LEAD, detailOf(done), none)
    expect(worker).toMatchObject({ state: 'session', sessionId: 's1', agent: null, canMessage: false, doubt: null })
    expect(worker.name).not.toBe('name-lead')
  })

  it('an owner with a live session never lends it to a worker the agent list lacks', () => {
    const working = row(1, 'Working', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    const unknownLiveness = jobWorker(job(working, feed), LEAD, detailOf(working), none)
    expect(unknownLiveness).toMatchObject({ sessionId: 's1', agent: null, live: false, canMessage: false, name: 'name-w1' })
    const running = detailOf(working, { sessionId: 's1', status: 'Running', working: true, lastSeenAt: '', endedAt: null, lastTranscriptAt: null })
    expect(jobWorker(job(working, feed), LEAD, running, none)).toMatchObject({ sessionId: 's1', live: true, canMessage: true })
    const ended = detailOf(working, { sessionId: 's1', status: 'Stopped', working: false, lastSeenAt: '', endedAt: '2027-01-01T00:00:00Z', lastTranscriptAt: null })
    expect(jobWorker(job(working, feed), LEAD, ended, none)).toMatchObject({ live: false, canMessage: false })
  })

  it('the same attempt with two different sessions is a doubt', () => {
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    const worker = jobWorker(job(row(1, 'Working', 'w1', 's1'), feed), agent('w1', 's1'), detailOf(row(1, 'Working', 'w1', 's9')), none)
    expect(worker).toMatchObject({ state: 'loading', canMessage: false })
  })

  it('says loading until an attempt is known, and failed when the task cannot be read', () => {
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    expect(jobWorker(job(null, feed), agent('w1', 's1'), undefined, none)).toMatchObject({ state: 'loading', canMessage: false })
    expect(jobWorker(job(null, feed), agent('w1', 's1'), undefined, { ...none, detailFailed: true }))
      .toMatchObject({ state: 'failed', canMessage: false })
  })
})
