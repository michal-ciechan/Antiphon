// @vitest-environment node

import { describe, expect, it } from 'vitest'
import type { BoardColumnDto, BoardDetailDto, CardDto } from '../../api/boards'
import snapshot from '../../test/fixtures/antiphon-board-2026-08-13.json'
import {
  BAND_THRESHOLD,
  EMPTY_FILTER,
  buildBoardShape,
  canMoveTo,
  canReopenFrom,
  cardMatchesFilter,
  defaultExpandedState,
  describeSignal,
  hasLiveSession,
  legalMoveTargets,
  orderCards,
  quadrantBands,
  spineNeighbours,
} from './boardShapeModel'

// The Antiphon board exactly as fetched on 2026-08-13 (descriptions truncated to 160 chars to
// keep the fixture readable; nothing else altered): 45 cards — Backlog 31, In Progress 1,
// Review 0, Done 13. The empty state and the 31-card state are the board, not hypotheticals.
const board = snapshot as unknown as BoardDetailDto
const NOW = new Date('2026-08-13T12:00:00Z')

function state(shape: ReturnType<typeof buildBoardShape>, key: string) {
  const found = shape.states.find((item) => item.stateKey === key)
  if (!found) throw new Error(`no state ${key}`)
  return found
}

describe('buildBoardShape — the real board', () => {
  const shape = buildBoardShape(board, EMPTY_FILTER, NOW)

  it('counts every state, including the empty one', () => {
    expect(shape.states.map((item) => [item.stateKey, item.filteredCount])).toEqual([
      ['backlog', 31],
      ['in-progress', 1],
      ['review', 0],
      ['done', 13],
    ])
    expect(shape.totalCount).toBe(45)
  })

  it('renders the importance mix within each state', () => {
    expect(state(shape, 'backlog').importanceMix).toEqual([8, 10, 11, 2])
    expect(state(shape, 'backlog').criticalCount).toBe(8)
    expect(state(shape, 'done').importanceMix).toEqual([9, 3, 1, 0])
    expect(state(shape, 'review').importanceMix).toEqual([0, 0, 0, 0])
  })

  it('reports the OLDEST card by creation, which is card age and not time in state', () => {
    expect(state(shape, 'backlog').oldest?.identifier).toBe('CARD-0002')
    expect(state(shape, 'done').oldest?.identifier).toBe('CARD-0001')
    expect(state(shape, 'review').oldest).toBeNull()
  })

  it('orders a state lowest rank first, then oldest first', () => {
    const backlog = state(shape, 'backlog').cards
    expect(backlog[0].identifier).toBe('CARD-0019')
    expect(backlog.slice(0, 8).every((card) => card.importance === 'Critical')).toBe(true)
    for (let index = 1; index < backlog.length; index += 1) {
      expect(backlog[index - 1].rank).toBeLessThanOrEqual(backlog[index].rank)
    }
  })

  it('collects the board label vocabulary', () => {
    expect(shape.labels).toHaveLength(50)
    expect(shape.labels).toContain('ux')
    expect(shape.labels[0] < shape.labels[1]).toBe(true)
  })

  it('derives one signal line per state by rule', () => {
    expect(describeSignal(state(shape, 'review').signal)).toBe('—')
    expect(describeSignal(state(shape, 'backlog').signal)).toBe('8 Critical · oldest #2 · 3d')
    expect(describeSignal(state(shape, 'in-progress').signal)).toBe('oldest #42 · 0d')
    expect(describeSignal(state(shape, 'done').signal)).toBe('last closed 2026-08-13')
  })

  it('sees no live session anywhere — every session on this board has failed or stopped', () => {
    expect(shape.states.every((item) => item.liveSessionCount === 0)).toBe(true)
  })
})

describe('buildBoardShape — under filters', () => {
  it('keeps every state rendered and reports n of m', () => {
    const shape = buildBoardShape(board, { ...EMPTY_FILTER, query: 'pty' }, NOW)

    expect(shape.states).toHaveLength(4)
    expect(shape.filteredCount).toBe(11)
    expect([state(shape, 'backlog').filteredCount, state(shape, 'backlog').totalCount]).toEqual([5, 31])
    expect([state(shape, 'in-progress').filteredCount, state(shape, 'in-progress').totalCount]).toEqual([0, 1])
    expect([state(shape, 'done').filteredCount, state(shape, 'done').totalCount]).toEqual([6, 13])
  })

  it('a filtered-empty state signals empty, not stale', () => {
    const shape = buildBoardShape(board, { ...EMPTY_FILTER, query: 'pty' }, NOW)
    expect(describeSignal(state(shape, 'in-progress').signal)).toBe('—')
  })

  it('filters by importance and by label (AND)', () => {
    const p0 = buildBoardShape(board, { ...EMPTY_FILTER, importances: ['Critical'] }, NOW)
    expect(p0.filteredCount).toBe(17)
    expect(state(p0, 'backlog').filteredCount).toBe(8)

    const ux = buildBoardShape(board, { ...EMPTY_FILTER, labels: ['ux'] }, NOW)
    expect(ux.filteredCount).toBe(8)

    const uxBoard = buildBoardShape(board, { ...EMPTY_FILTER, labels: ['ux', 'board'] }, NOW)
    expect(uxBoard.filteredCount).toBeLessThan(8)
  })

  it('finds a card by every form of its identifier', () => {
    for (const form of ['#42', '42', 'CARD-0042', 'card-42']) {
      const shape = buildBoardShape(board, { ...EMPTY_FILTER, query: form }, NOW)
      expect(state(shape, 'in-progress').cards.map((card) => card.identifier)).toEqual(['CARD-0042'])
    }
  })
})

describe('card matching', () => {
  const card: CardDto = {
    ...board.columns[0].cards[0],
    identifier: 'CARD-0007',
    title: 'Surface launch errors',
    description: 'The queue drops the reason',
    labels: ['reliability', 'ui'],
    importance: 'High', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal', quadrant: 'Schedule', rank: 7,
  }

  it('matches title, description and labels case-insensitively', () => {
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'LAUNCH' })).toBe(true)
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'drops the reason' })).toBe(true)
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'reliab' })).toBe(true)
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'nowhere' })).toBe(false)
  })

  it('combines filters conjunctively', () => {
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'launch', importances: ['Critical'] })).toBe(false)
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, query: 'launch', importances: ['High'] })).toBe(true)
    expect(cardMatchesFilter(card, { ...EMPTY_FILTER, labels: ['ui', 'missing'] })).toBe(false)
  })
})

describe('live sessions', () => {
  const base = board.columns[0].cards[0]

  it('counts a running session as live', () => {
    const card: CardDto = {
      ...base,
      sessions: [{
        id: 'session-1',
        definitionName: 'claude',
        agentKind: 'ClaudeCode',
        status: 'Running',
        cwd: 'C:/src/Antiphon',
        createdAt: '2026-08-13T00:00:00Z',
        startedAt: '2026-08-13T00:00:00Z',
        lastSeenAt: '2026-08-13T00:00:00Z',
        endedAt: null,
        exitCode: null,
        failureReason: null,
      }],
    }
    expect(hasLiveSession(card)).toBe(true)

    const shape = buildBoardShape(
      { ...board, columns: [{ ...board.columns[0], cards: [card] } as BoardColumnDto] },
      EMPTY_FILTER,
      NOW,
    )
    expect(describeSignal(shape.states[0].signal)).toBe('● 1 running')
  })

  it('does not count a finished session, however it ended', () => {
    const failed = board.columns[3].cards.find((card) => card.sessions.length > 0)
    expect(failed).toBeDefined()
    expect(hasLiveSession(failed as CardDto)).toBe(false)
  })

  it('counts an owner claim whose session is not in the list', () => {
    expect(hasLiveSession({ ...base, ownerSessionId: 'ghost', sessions: [] })).toBe(true)
  })
})

describe('quadrant bands', () => {
  it('splits a 31-card state DoFirst first and drops empty bands', () => {
    const shape = buildBoardShape(board, EMPTY_FILTER, NOW)
    const backlog = state(shape, 'backlog')
    expect(backlog.filteredCount).toBeGreaterThan(BAND_THRESHOLD)

    const bands = quadrantBands(backlog.cards)
    expect(bands.map((band) => [band.quadrant, band.cards.length])).toEqual([
      ['Schedule', 18], ['Someday', 13],
    ])
    expect(quadrantBands(state(shape, 'review').cards)).toEqual([])
  })
})

describe('default expansion', () => {
  it('opens the first non-empty non-terminal state after the first', () => {
    const shape = buildBoardShape(board, EMPTY_FILTER, NOW)
    expect(defaultExpandedState(shape.states)).toBe('in-progress')
  })

  it('falls back to the first populated state when nothing downstream has cards', () => {
    const backlogOnly = {
      ...board,
      columns: board.columns.map((column) =>
        column.stateKey === 'backlog' ? column : { ...column, cards: [] }),
    }
    const shape = buildBoardShape(backlogOnly, EMPTY_FILTER, NOW)
    expect(defaultExpandedState(shape.states)).toBe('backlog')
  })

  it('opens nothing on an empty board', () => {
    const empty = { ...board, columns: board.columns.map((column) => ({ ...column, cards: [] })) }
    expect(defaultExpandedState(buildBoardShape(empty, EMPTY_FILTER, NOW).states)).toBeNull()
  })
})

describe('legal move targets (lockstep with CardStateMachine)', () => {
  const backlogCard = board.columns[0].cards[0]
  const doneCard = board.columns[3].cards[0]

  it('offers every other state from a live state', () => {
    expect(legalMoveTargets(backlogCard, board.columns).map((column) => column.stateKey))
      .toEqual(['in-progress', 'review', 'done'])
  })

  it('offers nothing out of a terminal state', () => {
    expect(legalMoveTargets(doneCard, board.columns)).toEqual([])
    expect(canMoveTo('Done', 'Backlog')).toBe(false)
    expect(canMoveTo('Canceled', 'Review')).toBe(false)
    expect(canMoveTo('Review', 'Backlog')).toBe(true)
    expect(canMoveTo('NeedsDecision', 'Done')).toBe(true)
  })

  // The case the lockstep claim above is easiest to break on: the server excludes self from every
  // row (`Without(self)`), so a same-status move is NOT legal. This board hides it - each column
  // carries a distinct status, so `legalMoveTargets`' column filter removes the only candidate -
  // hence the direct assertions, and a two-column board to prove the filter is not the guard.
  it('reopens only from Done or Canceled — every live status is refused', () => {
    expect(canReopenFrom('Done')).toBe(true)
    expect(canReopenFrom('Canceled')).toBe(true)
    expect(canReopenFrom('Backlog')).toBe(false)
    expect(canReopenFrom('InProgress')).toBe(false)
    expect(canReopenFrom('Review')).toBe(false)
    expect(canReopenFrom('NeedsDecision')).toBe(false)
  })

  it('refuses a self-move, even between two columns sharing one status', () => {
    expect(canMoveTo('Backlog', 'Backlog')).toBe(false)
    expect(canMoveTo('InProgress', 'InProgress')).toBe(false)
    expect(canMoveTo('Done', 'Done')).toBe(false)

    const [triage, second] = [board.columns[0], { ...board.columns[1], cardStatus: 'Backlog' as const }]
    expect(legalMoveTargets(triage.cards[0], [triage, second]).map((column) => column.stateKey))
      .toEqual([])
  })
})

describe('spine neighbours', () => {
  const shape = buildBoardShape(board, EMPTY_FILTER, NOW)

  it('reports the states that feed a state and the ones it leads to', () => {
    const review = spineNeighbours(shape.states, 'review')
    expect(review.previous?.stateKey).toBe('in-progress')
    expect(review.next?.stateKey).toBe('done')
    expect(review.index).toBe(2)
  })

  it('has no neighbour past the ends of the spine', () => {
    expect(spineNeighbours(shape.states, 'backlog').previous).toBeNull()
    expect(spineNeighbours(shape.states, 'done').next).toBeNull()
    expect(spineNeighbours(shape.states, 'nope').current).toBeNull()
  })
})

describe('orderCards — position inside a rank cell', () => {
  const base = board.columns[0].cards[0]

  it('sorts a later-created card first when it has position 1', () => {
    const older = { ...base, id: 'older', rank: 10, position: null, createdAt: '2026-01-01T00:00:00Z', dueAt: null }
    const placed = { ...base, id: 'placed', rank: 10, position: 1, createdAt: '2026-08-01T00:00:00Z', dueAt: null }
    expect(orderCards([older, placed]).map((card) => card.id)).toEqual(['placed', 'older'])
  })

  it('ignores position across different ranks', () => {
    const highUnplaced = { ...base, id: 'high', rank: 7, position: null, createdAt: '2026-08-01T00:00:00Z', dueAt: null }
    const lowPlaced = { ...base, id: 'low', rank: 13, position: 1, createdAt: '2026-01-01T00:00:00Z', dueAt: null }
    expect(orderCards([lowPlaced, highUnplaced]).map((card) => card.id)).toEqual(['high', 'low'])
  })
})

describe('buildBoardShape - a terminal column the summary capped', () => {
  // The Done column arrives with its 13 newest cards and says it holds 2,582.
  const capped: BoardDetailDto = {
    ...board,
    columns: board.columns.map((column) => (column.stateKey === 'done'
      ? { ...column, cardCount: 2582, olderBefore: 'cursor', olderVersion: 'v1' }
      : column)),
  }

  it('counts the cards it did not send, unfiltered', () => {
    const done = state(buildBoardShape(capped, EMPTY_FILTER, NOW), 'done')
    expect(done.cards).toHaveLength(13)
    expect(done.unloadedCount).toBe(2569)
    expect(done.hasOlder).toBe(true)
    expect(done.filteredCount).toBe(2582)
    expect(done.totalCount).toBe(2582)
    expect(buildBoardShape(capped, EMPTY_FILTER, NOW).totalCount).toBe(31 + 1 + 0 + 2582)
  })

  it('filters only the loaded cards, against the real total', () => {
    const done = state(buildBoardShape(capped, { ...EMPTY_FILTER, urgentOnly: true }, NOW), 'done')
    expect(done.filteredCount).toBe(done.cards.length)
    expect(done.totalCount).toBe(2582)
  })

  it('has nothing unloaded on the full view, which sends no count', () => {
    expect(state(buildBoardShape(board, EMPTY_FILTER, NOW), 'done').unloadedCount).toBe(0)
  })

  it('has nothing older when the server sends no cursor, whatever the count says (CARD-2931 review round 2)', () => {
    const complete: BoardDetailDto = {
      ...capped,
      columns: capped.columns.map((column) => (column.stateKey === 'done' ? { ...column, olderBefore: undefined } : column)),
    }
    const done = state(buildBoardShape(complete, EMPTY_FILTER, NOW), 'done')
    expect(done.hasOlder).toBe(false)
    expect(done.unloadedCount).toBe(0)
  })
})
