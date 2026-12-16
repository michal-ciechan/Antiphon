import { beforeEach, describe, expect, it } from 'vitest'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { createSeed } from '../fake/seed'
import { renderWithProviders, screen, userEvent } from '../../../test/utils'
import { avatarRun, avatarRunNow, resetLocation } from './RunsAuthorAvatarClick.fixture'
import { nonBlockingText } from './openCounts'
import { OpenFindingsCell, RunsTable } from './RunsTable'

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

/** Review 7e81278e D-2 (CARD-2517): the author avatar in a runs row opens the person, not the run. */
describe('RunsTable author avatar', () => {
  beforeEach(resetLocation)

  it('clicking the avatar opens the person and does not also open the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsTable runs={[avatarRun]} now={avatarRunNow} />)
    const before = window.history.length
    await user.click(screen.getByRole('link', { name: 'Pat Author (@pp-author)' }))
    expect(window.location.pathname).toBe('/people/pp-author')
    expect(window.history.length).toBe(before + 1)
  })

  it('clicking a link in the hover card does not also open the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsTable runs={[avatarRun]} now={avatarRunNow} />)
    await user.hover(screen.getByRole('link', { name: 'Pat Author (@pp-author)' }))
    await user.click(await screen.findByRole('link', { name: 'Open profile' }))
    expect(window.location.pathname).toBe('/people/pp-author')
  })

  it('clicking elsewhere on the row still opens the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsTable runs={[avatarRun]} now={avatarRunNow} />)
    await user.click(screen.getByText(avatarRun.subject.headRef))
    expect(window.location.pathname).toBe(`/reviews/${avatarRun.id}`)
  })
})
