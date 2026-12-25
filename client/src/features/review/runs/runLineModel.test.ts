import { describe, expect, it, test } from 'vitest'
import type { QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { byNeed, partInMine, waitOf } from './runLineModel'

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

test('what nobody has taken comes first, and in each the longest wait', () => {
  const runs = [run('taken-old', { assignee: 'kim', opened: '2026-12-13T10:00:00Z' }), run('new', { opened: '2026-12-15T10:00:00Z' }),
    run('old', { opened: '2026-12-14T10:00:00Z' })]
  expect(byNeed(runs).map((r) => r.id)).toEqual(['old', 'new', 'taken-old'])
})

test('a review you took is yours to decide; your own pull request is yours to fix', () => {
  expect(partInMine(run('a', { assignee: 'Lee' }), 'lee')).toBe('decide')
  expect(partInMine(run('b', { author: 'lee', gate: false }), 'lee')).toBe('fix')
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
