import { describe, expect, it } from 'vitest'
import type { QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { groupRuns, waitOf } from './runGroupModel'

const run = (id: string,
  o: { author?: string; assignee?: string | null; opened?: string; status?: string; waitingOn?: string | null; gate?: boolean } = {}) =>
  ({
    id, status: o.status ?? 'AtGate', waitingOn: o.waitingOn === undefined ? 'Humans' : o.waitingOn,
    subject: { authorLogin: o.author ?? 'dana', openedByLogin: o.author ?? 'dana', authorResolvedBy: null, owners: [{ kind: 'Team',
      name: '@org/platform' }] },
    checks: null, behindHeadSha: null, pendingRound: null, eval: null, dryRun: false, costUsd: 0, updatedAt: '2026-12-15T09:00:00Z',
    openGate: o.gate === false ? null : {
      id: `g-${id}`, kind: 'ApprovalGate', title: 'Approval gate', assignee: o.assignee ?? null, assigneeLogin: o.assignee ?? null,
      openedAt: o.opened ?? '2026-12-15T08:00:00Z', addressedTo: [], addressedPersonally: [], teamKey: 'platform',
    },
  }) as unknown as ReviewRunSummaryDto

const lee = { login: 'lee', teams: ['platform'] }
const ids = (runs: ReviewRunSummaryDto[]) => runs.map((r) => r.id)

describe('groupRuns', () => {
  it('keeps yours, your pull requests and the team apart, and taken apart from not taken', () => {
    const g = groupRuns([
      run('mine', { assignee: 'Lee' }), run('pr-open', { author: 'lee' }), run('pr-taken', { author: 'lee', assignee: 'kim' }),
      run('team-open'), run('team-taken', { assignee: 'kim' }),
      run('fix', { author: 'lee', status: 'AwaitingFixes', waitingOn: 'Author', gate: false }),
    ], lee)
    expect(ids(g.decide)).toEqual(['mine'])
    expect(ids(g.fix)).toEqual(['fix'])
    expect(ids(g['mine-open'])).toEqual(['pr-open'])
    expect(ids(g['mine-taken'])).toEqual(['pr-taken'])
    expect(ids(g['team-open'])).toEqual(['team-open'])
    expect(ids(g['team-taken'])).toEqual(['team-taken'])
  })

  it('puts the longest wait first and every run in one group', () => {
    const runs = [run('new', { opened: '2026-12-15T10:00:00Z' }), run('old', { opened: '2026-12-14T10:00:00Z' })]
    const g = groupRuns(runs, lee)
    expect(ids(g['team-open'])).toEqual(['old', 'new'])
    expect(Object.values(g).flat()).toHaveLength(runs.length)
  })
})

describe('waitOf', () => {
  const item = (ageWorkingMinutes: number) => ({ ageWorkingMinutes }) as QueueItemDto
  it('is late from 4 working hours, whatever the team limit says', () => {
    expect(waitOf(run('a'), item(239), 0).tone).toBe('soon')
    expect(waitOf(run('a'), item(240), 0).tone).toBe('late')
  })

  it('counts plain time, never late, when the server gave no working time', () => {
    expect(waitOf(run('a', { gate: false }), undefined, Date.parse('2026-12-15T21:00:00Z'))).toMatchObject({ tone: 'none', text: '12h' })
  })
})
