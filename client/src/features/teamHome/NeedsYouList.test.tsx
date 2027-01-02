import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor, within } from '../../test/utils'
import { NOW } from '../agents/agentsSeed'
import { NeedsYouList } from './NeedsYouList'
import { VERY_BUSY_ITEMS, veryBusyNeeds } from './needsYouSeed'

beforeEach(() => {
  window.localStorage.clear()
  window.history.replaceState(null, '', '/')
  server.use(
    http.get('/api/needs-me', () => HttpResponse.json(veryBusyNeeds())),
    http.get('/api/inbox', () => HttpResponse.json([])),
    http.get('/api/push/config', () => HttpResponse.json({ enabled: false, publicKey: null })),
  )
})

const pane = () => renderWithProviders(<NeedsYouList now={NOW} />)

describe('Needs you', () => {
  it('answers a card decision with one of its options', async () => {
    let posted: unknown
    server.use(http.post('/api/needs-me/cards/422/decide', async ({ request }) => {
      posted = await request.json()
      return HttpResponse.json({})
    }))
    pane()
    const row = await screen.findByTestId('needs-you-row-card:422')
    await userEvent.click(within(row).getByRole('button', { name: /Take it off their next payout/ }))
    await waitFor(() => expect(posted).toEqual({ answer: expect.stringMatching(/^A\. Take it off their next payout/) }))
  })

  it('asks for the reason first, and keeps what was typed when the server refuses', async () => {
    const posted: unknown[] = []
    server.use(http.post('/api/asks/a1/act', async ({ request }) => {
      posted.push(await request.json())
      return HttpResponse.json({ applied: false, reply: 'Somebody answered this already.', ask: {} })
    }))
    pane()
    const row = await screen.findByTestId('needs-you-row-ask:a1')
    await userEvent.click(within(row).getByRole('button', { name: 'Reject' }))
    expect(posted).toEqual([])
    const box = within(row).getByRole('textbox')
    await userEvent.type(box, 'too many files')
    await userEvent.click(within(row).getByRole('button', { name: 'Send' }))
    expect(await within(row).findByRole('alert')).toHaveTextContent('Somebody answered this already.')
    expect(posted).toEqual([expect.objectContaining({ actionId: 'reject', reason: 'too many files' })])
    expect(box).toHaveValue('too many files')
  })

  // CARD-2933 review: the badge and "Nothing needs you" take the server's personal count, the number the header shows. A gate
  // nobody in my team has taken counts for me there, so the page never says "nothing" above the gate it lists.
  it("the badge and the empty state agree with the header's count", async () => {
    const teamGate = VERY_BUSY_ITEMS.find((i) => i.audience === 'team' && i.actions.some((a) => a.kind === 'take-gate'))!
    server.use(http.get('/api/needs-me', () => HttpResponse.json({ ...veryBusyNeeds([teamGate]), fleet: [], count: 1 })))
    pane()
    expect(await screen.findByTestId(`needs-you-row-${teamGate.id}`)).toBeInTheDocument()
    expect(screen.getByTestId('needs-you-count')).toHaveTextContent('1')
    expect(screen.queryByText(/Nothing needs you right now/)).not.toBeInTheDocument()
  })

  it('says nothing needs you when the personal count is zero', async () => {
    server.use(http.get('/api/needs-me', () => HttpResponse.json({ ...veryBusyNeeds([]), fleet: [], count: 0 })))
    pane()
    expect(await screen.findByText(/Nothing needs you right now/)).toBeInTheDocument()
    expect(screen.getByTestId('needs-you-count')).toHaveTextContent('0')
  })

  it('shows one kind, from the chips or from a link', async () => {
    window.history.replaceState(null, '', '/?needs=questions')
    pane()
    expect(await screen.findByTestId('needs-you-questions')).toBeInTheDocument()
    expect(screen.queryByTestId('needs-you-reviews')).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('checkbox', { name: 'All' }))
    expect(screen.getByTestId('needs-you-reviews')).toBeInTheDocument()
  })
})
