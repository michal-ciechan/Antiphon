import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, within } from '../../../test/utils'
import { createSeed } from '../fake/seed'
import { ReviewerActivity } from './RunHeaderFacts'

/** GitHub #201: the run header's reviewer turns and tool calls, with each called-out call linked to its transcript page. */

const now = Date.parse('2026-12-07T12:00:00Z')
const run = createSeed(now).runs[0]

describe('ReviewerActivity', () => {
  it('shows the turns and tool calls and links each called-out call to its transcript', () => {
    renderWithProviders(
      <ReviewerActivity
        run={{
          ...run,
          reviewerActivity: {
            calls: 2,
            turns: 33,
            toolCalls: 30,
            tools: { Read: 22, Grep: 8 },
            turnsWarnAt: 20,
            reviewers: [
              {
                executionId: 'e1', group: 'correctness', iteration: 1, turns: 27, toolCalls: 26, tools: { Read: 20, Grep: 6 },
                fileReads: 20, readsOutsidePack: 14, filesOutsidePack: 5, flagged: true, transcriptUrl: `/reviews/${run.id}/executions/e1/transcript`,
              },
              { executionId: 'e2', group: 'style', iteration: 1, turns: 6, toolCalls: 4, tools: { Read: 2, Grep: 2 }, flagged: false, transcriptUrl: '/x' },
            ],
          },
        }}
      />,
    )

    const box = screen.getByTestId('review-run-reviewer-activity')
    expect(within(box).getByText('33 turns · 30 tools')).toBeInTheDocument()
    const flagged = screen.getByTestId('review-run-reviewer-flagged-e1')
    expect(flagged.textContent).toBe('correctness 27 turns, 20 reads (14 not in pack)')
    expect(within(flagged).getByRole('link').getAttribute('href')).toBe(`/reviews/${run.id}/executions/e1/transcript`)
    expect(screen.queryByTestId('review-run-reviewer-flagged-e2')).toBeNull()
  })

  it('shows nothing when no reviewer call counted its turns', () => {
    renderWithProviders(<ReviewerActivity run={{ ...run, reviewerActivity: null }} />)

    expect(screen.queryByTestId('review-run-reviewer-activity')).toBeNull()
  })
})
