import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../test/utils'
import { PrRef } from './PrRef'

describe('GH286 PrRef', () => {
  it('GH286_links_to_the_pull_request_in_a_new_tab_without_opening_the_row_and_shows_a_hover_card_and_the_run', async () => {
    const rowClick = vi.fn()
    renderWithProviders(
      <div onClick={rowClick}>
        <PrRef repo="acme/api" number={7} url="https://github.com/acme/api/pull/7" runId="run-1"
          details={{ title: 'Release the lease', author: 'dana', state: 'open', baseRef: 'main', headRef: 'fix/lease' }} />
      </div>,
    )

    const link = screen.getByRole('link', { name: 'api#7' })
    expect(link).toHaveAttribute('href', 'https://github.com/acme/api/pull/7')
    expect(link).toHaveAttribute('target', '_blank')
    expect(screen.getByRole('link', { name: 'Open the run for api#7' })).toHaveAttribute('href', '/reviews/run-1')
    link.addEventListener('click', (e) => e.preventDefault())
    await userEvent.click(link)
    expect(rowClick).not.toHaveBeenCalled()

    await userEvent.hover(link)
    const card = await screen.findByTestId('pr-ref-card')
    await waitFor(() => expect(card).toHaveTextContent('acme/api#7'))
    expect(card).toHaveTextContent('Release the lease')
    expect(card).toHaveTextContent('by dana')
    expect(card).toHaveTextContent('main ← fix/lease')
  })

  it('GH286_without_a_link_the_reference_is_text', () => {
    renderWithProviders(<PrRef repo="acme/api" number={7} full />)
    expect(screen.queryByRole('link')).not.toBeInTheDocument()
    expect(screen.getByTestId('pr-ref')).toHaveTextContent('acme/api#7')
  })
})
