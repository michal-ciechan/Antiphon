import { describe, expect, it } from 'vitest'
import type { AgentSummaryDto } from '../../../api/agents'
import type { AgentTaskDetailDto, AgentTaskSummaryDto } from '../../../api/agentTasks'
import type { HomeTaskItemDto } from '../../../api/homeTasks'
import { lastCheck, placeOf, purposeOf, timeOf, toJob } from './cockpitModel'

const NOW = Date.parse('2026-08-08T12:00:00Z')
const item = (over: object = {}) => ({
  key: 'task:t1', source: 'Delegation', id: 't1', identifier: 't1', title: 'Fix it', group: 'Running', state: 'Working', worker: null,
  createdAt: '2026-08-08T10:00:00Z', updatedAt: '2026-08-08T10:00:00Z', completedAt: null, ...over,
} as unknown as HomeTaskItemDto)
const task = (over: object = {}) => ({
  id: 't1', status: 'Working', createdAt: '2026-08-08T10:00:00Z', dispatchedAt: '2026-08-08T10:30:00Z', completedAt: null,
  expectedDurationMinutes: 60, nextCheckAt: null, ...over,
} as unknown as AgentTaskSummaryDto)
const agent = (over: object = {}) => ({ id: 'a1', name: 'pool-1', details: '', status: 'Idle', working: false,
  ...over } as unknown as AgentSummaryDto)

describe('timeOf', () => {
  it('says how much of the expected time a running job used, past 1 when it runs over', () => {
    expect(timeOf(item(), task(), NOW)).toMatchObject({ short: '1h30m', used: 1.5 })
  })

  it('has no share when nobody estimated the job', () => {
    expect(timeOf(item(), task({ expectedDurationMinutes: 0 }), NOW)?.used).toBeNull()
  })

  it('says how long a queued job waits and how long ago a job finished', () => {
    expect(timeOf(item({ group: 'Next' }), null, NOW)?.line).toBe('Waiting for 2h00m')
    expect(timeOf(item({ group: 'Done', completedAt: '2026-08-08T11:55:00Z' }), null, NOW)?.short).toBe('5m ago')
  })
})

describe('toJob', () => {
  const context = { tasks: new Map([['t1', task({ agentId: 'a1', runnerId: null, modelLevel: 'Low', costUsd: 2 })]]), agents: [agent()],
    attention: [], pipeline: null, now: NOW }

  it("takes a card's agent, time and cost from the task that works on it", () => {
    const card = item({ key: 'card:c1', source: 'Card', id: 'c1', worker: { taskId: 't1', costUsd: 1 }, costUsd: 0 })
    expect(toJob(card, context)).toMatchObject({ taskId: 't1', cost: 2, agent: { id: 'a1' }, time: { used: 1.5 } })
  })

  it('leaves host and agent empty for a card nobody works on', () => {
    expect(toJob(item({ key: 'card:c1', source: 'Card', id: 'c1', group: 'Next' }), context)).toMatchObject({ taskId: null, host: null,
      agent: null })
  })
})

it('lastCheck takes the newest check-in whatever the order', () => {
  const event = (type: string, at: string, detail: string) => ({ type, at, detail })
  const detail = { events: [
    event('Check', '2026-08-08T11:00:00Z', 'new'), event('Check', '2026-08-08T10:00:00Z', 'old'),
      event('Dispatched', '2026-08-08T11:30:00Z', 'started'),
  ] } as unknown as AgentTaskDetailDto
  expect(lastCheck(detail)?.text).toBe('new')
  expect(lastCheck(undefined)).toBeNull()
})

it('puts broken agents before busy ones and everything else with the idle', () => {
  expect(placeOf(agent({ status: 'Disconnected', working: true }))).toBe('trouble')
  expect(placeOf(agent({ working: true }))).toBe('busy')
  expect(placeOf(agent())).toBe('idle')
})

it('names an agent by the first sentence of its standing job, or by its name', () => {
  expect(purposeOf(agent({ details: 'Runs the board. Lands work.' }))).toBe('Runs the board')
  expect(purposeOf(agent())).toBe('pool-1')
})
