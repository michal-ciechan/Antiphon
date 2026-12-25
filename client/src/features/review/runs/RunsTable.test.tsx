import { describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { createSeed } from '../fake/seed'
import { renderWithProviders, screen } from '../../../test/utils'
import { nonBlockingText } from './openCounts'
import { OpenFindingsCell } from './RunsTable'

const base = createSeed(Date.parse('2026-12-14T12:00:00Z')).runs[0] as ReviewRunSummaryDto

describe('open findings that do not block are named apart (GitHub #267)', () => {
  it('names below-bar and advice counts, and nothing when every open finding can block', () => {
    expect(nonBlockingText({ openBelowBar: 1, openAdvice: 1 })).toBe('1 below the bar, 1 advice')
    expect(nonBlockingText({ openBelowBar: 2 })).toBe('2 below the bar')
    expect(nonBlockingText({})).toBeNull()
  })

  it('the runs list cell shows them beside the open count', () => {
    renderWithProviders(<OpenFindingsCell run={{ ...base, openFindings: 2, openBlockers: 0, openBelowBar: 2, openAdvice: 0 }} />)
    expect(screen.getByText('2')).toBeInTheDocument()
    expect(screen.getByTestId('review-runs-open-nonblocking')).toHaveTextContent('(2 below the bar)')
  })
})
