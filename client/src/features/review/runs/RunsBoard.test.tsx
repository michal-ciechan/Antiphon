import { beforeEach, describe, expect, it } from 'vitest'
import { renderWithProviders, screen, userEvent } from '../../../test/utils'
import { avatarRun, avatarRunNow, resetLocation } from './RunsAuthorAvatarClick.fixture'
import { RunsBoard } from './RunsBoard'

/** Review 7e81278e D-2 (CARD-2517): the author avatar on a board card opens the person, not the run. */
describe('RunsBoard author avatar', () => {
  beforeEach(resetLocation)

  it('clicking the avatar opens the person and does not also open the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsBoard runs={[avatarRun]} now={avatarRunNow} />)
    const before = window.history.length
    await user.click(screen.getByRole('link', { name: 'Pat Author (@pp-author)' }))
    expect(window.location.pathname).toBe('/people/pp-author')
    expect(window.history.length).toBe(before + 1)
  })

  it('clicking a link in the hover card does not also open the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsBoard runs={[avatarRun]} now={avatarRunNow} />)
    await user.hover(screen.getByRole('link', { name: 'Pat Author (@pp-author)' }))
    await user.click(await screen.findByRole('link', { name: 'Open profile' }))
    expect(window.location.pathname).toBe('/people/pp-author')
  })

  it('clicking elsewhere on the card still opens the run', async () => {
    const user = userEvent.setup()
    renderWithProviders(<RunsBoard runs={[avatarRun]} now={avatarRunNow} />)
    await user.click(screen.getByTestId('review-board-card'))
    expect(window.location.pathname).toBe(`/reviews/${avatarRun.id}`)
  })
})
