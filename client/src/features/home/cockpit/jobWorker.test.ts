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
const none = { detailFailed: false }
const running = (sessionId: string) =>
  ({ sessionId, status: 'Running', working: true, lastSeenAt: '', endedAt: null, lastTranscriptAt: null }) as AgentTaskDetailDto['session']

describe('jobWorker: one attempt decides what is shown; the task state decides the box', () => {
  it('a retry waiting for its session never brings back the retired worker, whichever source came first', () => {
    const retry = row(2, 'Queued', null, null)
    const stale = row(1, 'Succeeded', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Succeeded' as const }
    for (const [listed, detail] of [[retry, stale], [stale, retry]]) {
      const worker = jobWorker(job(listed, feed), LEAD, detailOf(detail), none)
      expect(worker).toMatchObject({ state: 'waiting', attempt: 2, sessionId: null, agent: null, name: null, canMessage: false })
      expect(worker.doubt).not.toBeNull()
    }
  })

  it('shows the session the newest attempt names; a feed still saying settled withholds the box', () => {
    const working = row(2, 'Working', 'w2', 's2')
    const oldFeed = { agentId: 'w1', session: 's1', status: 'Succeeded' as const }
    const doubtful = jobWorker(job(row(1, 'Succeeded', 'w1', 's1'), oldFeed), agent('w2', 's2'), detailOf(working), none)
    expect(doubtful).toMatchObject({ state: 'session', sessionId: 's2', name: 'name-w2', canMessage: false })
    const agreed = jobWorker(job(working, { agentId: 'w2', session: 's2', status: 'Working' }), agent('w2', 's2'), detailOf(working), none)
    expect(agreed).toMatchObject({ state: 'session', sessionId: 's2', live: true, canMessage: true, doubt: null })
  })

  it('an older attempt that settled says nothing about the running one', () => {
    const feed = { agentId: 'w2', session: 's2', status: 'Working' as const }
    const worker = jobWorker(job(row(1, 'Failed', 'w1', 's1'), feed), agent('w2', 's2'), detailOf(row(2, 'Working', 'w2', 's2')), none)
    expect(worker).toMatchObject({ attempt: 2, sessionId: 's2', canMessage: true })
  })

  it('review round 3, 2: the same attempt read as emptied and as working: no box until they agree', () => {
    const emptied = row(2, 'Queued', null, null)
    const older = row(2, 'Working', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    for (const [listed, detail] of [[emptied, older], [older, emptied]]) {
      const worker = jobWorker(job(listed, feed), agent('w1', 's1'), detailOf(detail, running('s1')), none)
      expect(worker.canMessage).toBe(false)
      expect(worker.doubt).not.toBeNull()
    }
  })

  it('review round 3, 3: a source saying settled or blocked withholds the box; the task route refuses the rest', () => {
    const working = row(1, 'Working', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    expect(jobWorker(job(working, { ...feed, status: 'Succeeded' }), agent('w1', 's1'), detailOf(working), none).canMessage).toBe(false)
    expect(jobWorker(job(working, { ...feed, status: 'Blocked' }), agent('w1', 's1'), detailOf(working), none).canMessage).toBe(false)
    expect(jobWorker(job(row(1, 'Blocked', 'w1', 's1'), feed), agent('w1', 's1'), undefined, none).canMessage).toBe(false)
    expect(jobWorker(job(row(1, 'Succeeded', 'w1', 's1'), feed), agent('w1', 's1'), undefined, none).canMessage).toBe(false)
    // An ended session record while the task says Working: the box stays, and the task route decides (409 keeps the text).
    const ended = detailOf(working, { ...running('s1')!, status: 'Stopped', endedAt: '2027-01-01T00:00:00Z' })
    expect(jobWorker(job(working, feed), agent('w1', 's1'), ended, none)).toMatchObject({ live: false, canMessage: true })
  })

  it('a failed detail read leaves the list row to decide; the server refuses when it is wrong', () => {
    const working = row(1, 'Working', 'w1', 's1')
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    expect(jobWorker(job(working, feed), agent('w1', 's1'), undefined, { detailFailed: true }))
      .toMatchObject({ state: 'session', sessionId: 's1', canMessage: true })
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
    expect(jobWorker(job(working, feed), LEAD, detailOf(working), none))
      .toMatchObject({ sessionId: 's1', agent: null, live: false, name: 'name-w1' })
  })

  it('the same attempt with two different sessions is a doubt: the detail is read again', () => {
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    const worker = jobWorker(job(row(1, 'Working', 'w1', 's1'), feed), agent('w1', 's1'), detailOf(row(1, 'Working', 'w1', 's9')), none)
    expect(worker.doubt).not.toBeNull()
  })

  it("a card without a task shows its agent's live session, with a box only when nothing names another session", () => {
    const card = (session: string | null) =>
      ({ key: 'card:c2', taskId: null, task: null, item: { source: 'Card', state: 'InProgress', agentSessionId: session, worker: null } }) as unknown as Job
    expect(jobWorker(card(null), agent('lead', 'lead-session'), undefined, none))
      .toMatchObject({ state: 'session', sessionId: 'lead-session', canMessage: true })
    expect(jobWorker(card('other-session'), agent('lead', 'lead-session'), undefined, none).canMessage).toBe(false)
    const stopping = { ...agent('lead', 'lead-session'), liveSession: { id: 'lead-session', status: 'Stopping' } } as AgentSummaryDto
    expect(jobWorker(card(null), stopping, undefined, none).canMessage).toBe(false)
    expect(jobWorker(card(null), null, undefined, none)).toMatchObject({ state: 'none', canMessage: false })
  })

  it('says loading until an attempt is known, and failed when the task cannot be read', () => {
    const feed = { agentId: 'w1', session: 's1', status: 'Working' as const }
    expect(jobWorker(job(null, feed), agent('w1', 's1'), undefined, none)).toMatchObject({ state: 'loading', canMessage: false })
    expect(jobWorker(job(null, feed), agent('w1', 's1'), undefined, { detailFailed: true }))
      .toMatchObject({ state: 'failed', canMessage: false })
  })
})
