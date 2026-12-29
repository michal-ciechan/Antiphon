import { HttpResponse, http } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, within } from '../../test/utils'
import { AttentionPanel } from './AttentionPanel'
import { LEAKED_ROW, REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW, attentionOf } from './attentionSeed'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

async function rows(...on: string[]) {
  server.use(http.get('/api/attention', () => HttpResponse.json(attentionOf([REFUSED_CLOSE_ROW, REFUSED_REOPEN_ROW, LEAKED_ROW]))))
  renderWithProviders(
    <SuggestionContext.Provider value={new Set(on)}>
      <AttentionPanel />
    </SuggestionContext.Provider>,
  )
  return screen.findAllByTestId('attention-row-TrackerPushRefused')
}

describe('CARD-2879 refused push', () => {
  it.each([
    ['push-not-on-github', 'Not on GitHub'],
    ['push-github-refused', 'GitHub refused'],
  ])('%s names both lines and offers both buttons', async (id, label) => {
    const [close, reopen] = await rows(id)
    for (const line of [close, reopen]) {
      expect(within(line).getByText(label)).toBeInTheDocument()
      expect(line).toHaveTextContent('GitHub refused the change (no permission). Every sync tries again.')
      expect(within(line).getByRole('button', { name: 'Try again' })).toBeInTheDocument()
      expect(within(line).getByRole('button', { name: 'Open card' })).toBeInTheDocument()
    }
    expect(close).toHaveTextContent('Done here, but issue #142 is still open on GitHub.')
    expect(reopen).toHaveTextContent('Open here, but issue #157 is still closed on GitHub.')
    expect(screen.getByTestId('attention-row-SessionDisagreement')).toHaveTextContent('Kill session')
  })

  it('shows the first name when both are on', async () => {
    const [close] = await rows('push-not-on-github', 'push-github-refused')
    expect(within(close).getByText('Not on GitHub')).toBeInTheDocument()
  })

  it('changes nothing in the app while both are off', async () => {
    const [close] = await rows()
    expect(within(close).getByText('Unknown kind')).toBeInTheDocument()
    expect(within(close).queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument()
  })
})
