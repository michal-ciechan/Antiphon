import { beforeEach, describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../../test/utils'
import { SummaryLayoutTab } from './SummaryLayoutTab'
import { STARTER_LAYOUT } from './summaryLayout'

/** GitHub #278 follow-up: the run page's Summary tab previews the run's comments in a summary layout, the viewer's own when saved. */

const api = vi.hoisted(() => ({
  post: vi.fn(),
  put: vi.fn(),
  prefs: { summaryLayout: null as string | null },
}))

vi.mock('../../../api/client', async (original) => ({
  ...(await original<typeof import('../../../api/client')>()),
  apiPost: api.post,
  apiPut: api.put,
}))
vi.mock('../deck/deckApi', () => ({
  useReviewPreferences: () => ({ isSuccess: true, isError: false, data: { login: 'lee', summaryLayout: api.prefs.summaryLayout } }),
}))

describe('SummaryLayoutTab', () => {
  beforeEach(() => {
    api.post.mockReset()
    api.put.mockReset()
    api.prefs.summaryLayout = null
    window.history.replaceState(null, '', '/reviews/r1?tab=summary')
  })

  it('opens on a starting layout and renders the folded summary it returns', async () => {
    api.post.mockResolvedValue({ rendered: '<details><summary>⚠️ MAJOR · 1 open</summary>\n\nFindings:\n- **F1** major\n\n</details>\n' })
    renderWithProviders(<SummaryLayoutTab runId="r1" />)

    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/review-runs/r1/template-preview', { template: 'summary-layout', text: STARTER_LAYOUT, comment: 'publish' }))
    expect(await screen.findByText('⚠️ MAJOR · 1 open')).toBeInTheDocument()
    expect(screen.getByText(/No layout of your own yet/)).toBeInTheDocument()
  })

  it("opens on the viewer's own layout, previews another comment kind from the URL, and saves an edit as theirs", async () => {
    const user = userEvent.setup()
    api.prefs.summaryLayout = 'title: "{{verdict.label}}"'
    window.history.replaceState(null, '', '/reviews/r1?tab=summary&comment=gate')
    api.post.mockResolvedValue({ rendered: 'HUMAN REQUIRED\n' })
    api.put.mockResolvedValue({ login: 'lee', summaryLayout: 'title: "{{round}}"' })
    renderWithProviders(<SummaryLayoutTab runId="r1" />)

    await waitFor(() => expect(api.post).toHaveBeenCalledWith('/review-runs/r1/template-preview', { template: 'summary-layout', text: 'title: "{{verdict.label}}"', comment: 'gate' }))
    expect(screen.getByText(/Your own layout/)).toBeInTheDocument()

    const box = screen.getByTestId('summary-layout-text')
    await user.clear(box)
    await user.click(box)
    await user.paste('title: "{{round}}"')
    await user.click(screen.getByTestId('summary-layout-save'))
    await waitFor(() => expect(api.put).toHaveBeenCalledWith('/review-preferences/summary-layout', { summaryLayout: 'title: "{{round}}"' }))
  })

  it('shows the server problem when a layout cannot be previewed', async () => {
    api.post.mockRejectedValue(new Error('Review:Policy:SummaryLayout:Sections must name findings: a layout cannot drop it.'))
    renderWithProviders(<SummaryLayoutTab runId="r1" />)

    expect(await screen.findByTestId('summary-layout-error')).toHaveTextContent('must name findings')
  })
})
