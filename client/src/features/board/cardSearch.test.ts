// @vitest-environment node

import { describe, expect, it } from 'vitest'
import type { CardDto } from '../../api/boards'
import { cardMatchesQuery, isExactReference, issueNumberOf, parseCardQuery, uniqueExactHit } from './cardSearch'

const ISSUE_URL = 'https://github.com/michal-ciechan/Antiphon/issues/183'

function card(overrides: Partial<CardDto> & { id: string; identifier: string }): CardDto {
  return {
    boardId: 'board-1', boardColumnId: 'col', ownerSessionId: null, currentWorktreeId: null,
    assignedAgentId: null, assignedAgentName: null, agentQueuePosition: null, activeWorkflowRunId: null,
    workflowRunStatus: null, currentWorkflowStageName: null, title: 'Untitled', description: '',
    importance: 'Normal', urgency: 'Normal', dueAt: null, urgentSince: null, effectiveUrgency: 'Normal',
    quadrant: 'Schedule', rank: 1, labels: [], status: 'Backlog', concurrencyToken: 't',
    createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z', startedAt: null, completedAt: null,
    terminalReason: null, sessions: [], revisionCount: 0, archivedAt: null, archivedReason: null, archivedBy: null,
    ...overrides,
  }
}

const synced = card({
  id: 'synced', identifier: 'CARD-2339', title: 'Board search',
  externalIssue: { trackerKind: 'GitHubIssues', key: '#183', url: ISSUE_URL, author: 'octo-owner' },
})
const nearMiss = card({
  id: 'near', identifier: 'CARD-1834', title: 'Unrelated',
  externalIssue: {
    trackerKind: 'GitHubIssues', key: '#1830',
    url: 'https://github.com/michal-ciechan/Antiphon/issues/1830', author: 'someone',
  },
})
const card183 = card({ id: 'c183', identifier: 'CARD-0183', title: 'Card one-eight-three' })
const titled = card({ id: 'titled', identifier: 'CARD-0500', title: 'Fix the 183 regression' })

describe('parseCardQuery', () => {
  it.each([
    ['183', 183, 183],
    ['#183', 183, 183],
    [' # 183 ', 183, 183],
    ['CARD-0183', 183, null],
    ['card 183', 183, null],
    ['GH-183', null, 183],
    ['gh #183', null, 183],
    ['issue 183', null, 183],
    ['Issue #183', null, 183],
    ['github issue 183', null, 183],
  ])('%s → card %s, issue %s', (query, cardNumber, issueNumber) => {
    const parsed = parseCardQuery(query)
    expect(parsed.referenceOnly).toBe(true)
    expect(parsed.cardNumber).toBe(cardNumber)
    expect(parsed.issueNumber).toBe(issueNumber)
  })

  it('treats a pasted URL as an exact issue URL, ignoring fragment and trailing slash', () => {
    expect(parseCardQuery(`${ISSUE_URL}/#issuecomment-1`).issueUrl).toBe(ISSUE_URL.toLowerCase())
  })

  it('leaves plain text as text', () => {
    expect(parseCardQuery('board search')).toMatchObject({ referenceOnly: false, cardNumber: null, issueNumber: null })
  })
})

describe('issueNumberOf', () => {
  it('reads the key, else the URL', () => {
    expect(issueNumberOf({ key: '#183', url: '' })).toBe(183)
    expect(issueNumberOf({ key: 'opaque', url: ISSUE_URL })).toBe(183)
    expect(issueNumberOf({ key: 'ANT-1', url: 'https://linear.app/x' })).toBeNull()
  })
})

describe('cardMatchesQuery — issue numbers', () => {
  it.each(['183', '#183', 'GH-183', 'issue 183', ISSUE_URL])('%s finds the card synced from GitHub #183', (query) => {
    expect(cardMatchesQuery(synced, query)).toBe(true)
    expect(isExactReference(synced, query)).toBe(true)
  })

  it.each(['183', '#183', 'GH-183', 'issue 183', ISSUE_URL])('%s never matches #1830 / CARD-1834 as a substring', (query) => {
    expect(cardMatchesQuery(nearMiss, query)).toBe(false)
  })

  it('keeps identifier forms on the card identifier', () => {
    for (const query of ['2339', 'CARD-2339', '#2339', 'card-2339']) {
      expect(cardMatchesQuery(synced, query)).toBe(true)
    }
    expect(cardMatchesQuery(card183, '183')).toBe(true)
    expect(cardMatchesQuery(card183, 'GH-183')).toBe(false)
    expect(cardMatchesQuery(synced, 'CARD-0183')).toBe(false)
  })

  it('still matches a number in the text, but not as an exact reference', () => {
    expect(cardMatchesQuery(titled, '183')).toBe(true)
    expect(isExactReference(titled, '183')).toBe(false)
  })

  it('matches the issue key, URL and author as text', () => {
    expect(cardMatchesQuery(synced, 'octo-own')).toBe(true)
    expect(cardMatchesQuery(synced, 'michal-ciechan/antiphon')).toBe(true)
    expect(cardMatchesQuery(card({ id: 'a', identifier: 'CARD-1', alias: 'searchy' }), 'SEARCHY')).toBe(true)
  })
})

describe('uniqueExactHit', () => {
  it('returns the one card a reference names, counting duplicates by id once', () => {
    expect(uniqueExactHit([synced, nearMiss, titled, synced], 'GH-183')?.id).toBe('synced')
  })

  it('is null when a bare number names two cards, or for text', () => {
    expect(uniqueExactHit([synced, card183], '183')).toBeNull()
    expect(uniqueExactHit([synced], 'board')).toBeNull()
  })
})
