import { fireEvent } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { act, renderWithProviders, screen, userEvent, waitFor, within } from '../test/utils'
import { PrRef } from './PrRef'

describe('GH286 PrRef', () => {
  it('C2629_tab_describes_the_PR_and_blur_closes', async () => {
    const user = userEvent.setup()
    renderWithProviders(
      <PrRef repo="acme/api" number={7} url="https://github.com/acme/api/pull/7" runId="run-1"
        details={{ title: 'Release the lease', author: 'dana', state: 'open', baseRef: 'main', headRef: 'fix/lease' }} />,
    )
    const pr = screen.getByRole('link', { name: 'api#7' })
    await user.tab()
    expect(pr).toHaveFocus()
    const panel = screen.getByTestId('pr-ref-card')
    expect(pr).toHaveAttribute('aria-expanded', 'true')
    expect(document.getElementById(pr.getAttribute('aria-controls')!)).toBe(panel)
    expect(panel).toContainElement(document.getElementById(pr.getAttribute('aria-describedby')!))
    expect(pr).toHaveAccessibleDescription(/Release the lease/)
    expect(pr).toHaveAccessibleDescription(/by dana/)
    expect(pr).toHaveAccessibleDescription(/\bopen\b/)
    expect(pr).toHaveAccessibleDescription(/main ← fix\/lease/)

    await user.tab()
    expect(screen.getByRole('link', { name: 'Open the run for api#7' })).toHaveFocus()
    expect(panel).not.toBeInTheDocument()
    expect(pr).toHaveAttribute('aria-expanded', 'false')
    expect(pr).not.toHaveAttribute('aria-controls')
    expect(pr).not.toHaveAttribute('aria-describedby')
  })

  it('C2629_escape_dismisses_hover_and_focus_without_navigation', async () => {
    const user = userEvent.setup()
    const rowClick = vi.fn()
    const before = window.location.href
    renderWithProviders(
      <div onClick={rowClick}>
        <PrRef repo="acme/api" number={7} url="https://github.com/acme/api/pull/7" runId="run-1" details={{ title: 'Release the lease' }} />
      </div>,
    )
    const pr = screen.getByRole('link', { name: 'api#7' })
    vi.useFakeTimers()
    try {
      // userEvent's async wrapper needs a real timer to drain its event queue.
      fireEvent.mouseOver(pr)
      expect(screen.queryByTestId('pr-ref-card')).not.toBeInTheDocument()
      await act(async () => { await vi.advanceTimersByTimeAsync(300) })
      expect(screen.getByTestId('pr-ref-card')).toHaveTextContent('Release the lease')
      act(() => pr.focus())
      expect(pr).toHaveFocus()
      fireEvent.keyDown(pr, { key: 'Escape' })
      await act(async () => { await vi.advanceTimersByTimeAsync(400) })
      expect(screen.queryByTestId('pr-ref-card')).not.toBeInTheDocument()
      expect(pr).toHaveFocus()
      expect(rowClick).not.toHaveBeenCalled()
      expect(window.location.href).toBe(before)

      // A fresh hover can queue a new open while the link still has focus.
      fireEvent.mouseOut(pr)
      fireEvent.mouseOver(pr)
      fireEvent.keyDown(pr, { key: 'Escape' })
      await act(async () => { await vi.advanceTimersByTimeAsync(400) })
      expect(screen.queryByTestId('pr-ref-card')).not.toBeInTheDocument()
      fireEvent.mouseOut(pr)
    } finally {
      vi.useRealTimers()
    }
    await user.tab()
    await user.tab({ shift: true })
    expect(pr).toHaveFocus()
    expect(screen.getByTestId('pr-ref-card')).toBeInTheDocument()
  })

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

  // CARD-2537 D-1: the link and the hover card's code-host link take the given URL only when it is https and names this repo's PR.
  it('C2537_http_javascript_and_mismatched_urls_link_to_the_rebuilt_github_pull_request', async () => {
    const github = 'https://github.com/acme/api/pull/7'
    for (const url of ['http://evil.example/x', 'javascript:alert(1)//acme/api/pull/7', 'https://evil.example/acme/other/pull/7']) {
      const { unmount } = renderWithProviders(
        <PrRef repo="acme/api" number={7} url={url} details={{ title: 'Release the lease', state: 'open' }} />,
      )
      const link = screen.getByRole('link', { name: 'api#7' })
      expect(link).toHaveAttribute('href', github)
      await userEvent.hover(link)
      const card = await screen.findByTestId('pr-ref-card')
      await waitFor(() => expect(within(card).getByRole('link', { name: /Open on the code host/ })).toHaveAttribute('href', github))
      unmount()
    }
  })

  it('C2537_an_ownerless_reference_with_an_unchecked_url_is_text', () => {
    renderWithProviders(<PrRef repo="api" number={7} url="http://evil.example/x" />)
    expect(screen.queryByRole('link')).not.toBeInTheDocument()
    expect(screen.getByTestId('pr-ref')).toHaveTextContent('api#7')
  })

  // CARD-2537 (B): neither the run icon link nor the hover card's link (rendered in a portal, where React events still bubble to the
  // row) reaches the row's onClick.
  it('GH286_hover_card_run_link_click_does_not_trigger_the_row_click', async () => {
    const rowClick = vi.fn()
    renderWithProviders(
      <div onClick={rowClick}>
        <PrRef repo="acme/api" number={7} url="https://github.com/acme/api/pull/7" runId="run-1" details={{ title: 'Release the lease' }} />
      </div>,
    )
    const runLink = screen.getByRole('link', { name: 'Open the run for api#7' })
    runLink.addEventListener('click', (e) => e.preventDefault())
    await userEvent.click(runLink)
    expect(rowClick).not.toHaveBeenCalled()

    await userEvent.hover(screen.getByRole('link', { name: 'api#7' }))
    const card = await screen.findByTestId('pr-ref-card')
    const hostLink = await waitFor(() => within(card).getByRole('link', { name: /Open on the code host/ }))
    hostLink.addEventListener('click', (e) => e.preventDefault())
    await userEvent.click(hostLink)
    expect(rowClick).not.toHaveBeenCalled()
  })

  it('GH286_without_a_link_the_reference_is_text', () => {
    renderWithProviders(<PrRef repo="acme/api" number={7} full />)
    expect(screen.queryByRole('link')).not.toBeInTheDocument()
    expect(screen.getByTestId('pr-ref')).toHaveTextContent('acme/api#7')
  })
})
