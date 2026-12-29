import { HttpResponse, http } from 'msw'
import { act } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { NO_INPUT_BOX } from './parkedSeed'
import { SessionMessageQueue } from './SessionMessageQueue'
import userEvent from '@testing-library/user-event'

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }))

// The live half is SignalR; this file is about what the HTTP shape RENDERS, so the hub is stubbed
// to a connection that never connects. A test can push through the handler that `hub.on` got.
const hub = vi.hoisted(() => ({ on: vi.fn() }))
vi.mock('@microsoft/signalr', () => ({
  HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' },
  LogLevel: { Warning: 3 },
  HubConnectionBuilder: class {
    withUrl() {
      return this
    }
    withAutomaticReconnect() {
      return this
    }
    configureLogging() {
      return this
    }
    build() {
      return {
        state: 'Disconnected',
        on: hub.on,
        off: vi.fn(),
        onreconnected: vi.fn(),
        start: () => Promise.reject(new Error('no hub in tests')),
        invoke: vi.fn(),
        stop: vi.fn(),
      }
    }
  },
}))

// The composer pulls its own slash-command catalog; it is not what this file is about.
vi.mock('./SmartComposer', () => ({ SmartComposer: () => <div data-testid="composer" /> }))

function message(overrides: Record<string, unknown> = {}) {
  return {
    id: 'm1',
    sequence: 1,
    body: 'the guest list, as asked',
    status: 'Pending',
    createdAt: '2026-08-17T09:00:00Z',
    deliveryAttempts: 0,
    origin: 'Ui',
    parked: false,
    ...overrides,
  }
}

function serve(messages: unknown[], extras: Record<string, unknown> = {}) {
  server.use(
    http.get('/api/sessions/s1/messages', () =>
      HttpResponse.json({ sessionId: 's1', messages, working: false, ...extras }),
    ),
  )
}

describe('SessionMessageQueue', () => {
  it('pages through truncated unresolved input and can return to the first page', async () => {
    server.use(http.get('/api/sessions/s1/messages', ({ request }) => {
      const next = new URL(request.url).searchParams.get('since') === '1'
      return HttpResponse.json({ sessionId: 's1', working: false,
        messages: [message({ id: next ? 'm2' : 'm1', body: next ? 'second unresolved input' : 'first unresolved input' })],
        since: next ? 1 : 0, nextSince: next ? 2 : 1, truncated: !next })
    }))
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    expect(await screen.findByText('first unresolved input')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Next messages' }))
    expect(await screen.findByText('second unresolved input')).toBeInTheDocument()
    expect(screen.queryByText('first unresolved input')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Next messages' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'First messages' }))
    expect(await screen.findByText('first unresolved input')).toBeInTheDocument()
  })

  it('CARD-1948 labels the loaded page when the queue is truncated', async () => {
    serve([message()], { truncated: true, since: 0, nextSince: 1 })
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    expect(await screen.findByText('1 messages on this page')).toBeInTheDocument()
  })

  it('keeps the full queue count when the page is complete', async () => {
    serve([message()])
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    expect(await screen.findByText('1 messages')).toBeInTheDocument()
  })

  it('shows unconfirmed Sent input with an explicit operator abandon dialog and no resend control', async () => {
    serve([message({ status: 'Sent', deliveryUnconfirmed: true, deliveryAttempts: 1,
      lastDeliveryStartedAt: '2026-11-14T10:00:00Z' })])
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    expect(await screen.findByText('Sent, delivery unconfirmed')).toBeInTheDocument()
    expect(screen.getByText(/attempts 1/)).toBeInTheDocument()
    expect(screen.queryByLabelText('Send now')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Remove')).not.toBeInTheDocument()
    const user = userEvent.setup()
    await user.click(screen.getByRole('button', { name: 'Abandon message' }))
    expect(await screen.findByText(/may have been delivered/)).toBeInTheDocument()
    expect(screen.getByLabelText('Reason')).toBeInTheDocument()
    expect(screen.getByLabelText('Operator token')).toHaveAttribute('type', 'password')
    expect(screen.getByRole('button', { name: 'Confirm abandonment' })).toBeDisabled()
    let abandoned = false
    server.use(
      http.post('/api/sessions/s1/messages/m1/abandon', async ({ request }) => {
        expect(request.headers.get('X-Antiphon-Operator-Token')).toBe('fixture-operator')
        expect(await request.json()).toEqual({ reason: 'Give up waiting for this input' })
        abandoned = true
        return HttpResponse.json({ sessionId: 's1', messageId: 'm1', status: 'Canceled',
          canceledAt: '2026-11-14T12:00:00Z', warning: 'It may have been delivered.' })
      }),
      http.get('/api/sessions/s1/messages', () => HttpResponse.json({ sessionId: 's1', messages: [], working: false })),
    )
    await user.type(screen.getByLabelText('Reason'), 'Give up waiting for this input')
    await user.type(screen.getByLabelText('Operator token'), 'fixture-operator')
    await user.click(screen.getByRole('button', { name: 'Confirm abandonment' }))
    await waitFor(() => expect(abandoned).toBe(true))
    await waitFor(() => expect(screen.queryByText('Sent, delivery unconfirmed')).not.toBeInTheDocument())
  })
  it('marks a parked message, because Pending alone does not say it is going nowhere', async () => {
    // CARD-0055 shipped parking and nothing rendered it: a parked message
    // stays Pending, sits in this list looking exactly like one about to go out, and every automatic
    // path has already excluded it. Without the chip the only honest reading of this queue is wrong.
    serve([message({ parked: true, deliveryAttempts: 3, origin: 'Channel' })])

    renderWithProviders(<SessionMessageQueue sessionId="s1" />)

    expect(await screen.findByText('Parked')).toBeInTheDocument()
    expect(screen.getByText('the guest list, as asked')).toBeInTheDocument()
  })

  it.each([
    ['the sentence of the server', NO_INPUT_BOX.message.parkedText, NO_INPUT_BOX.message.parkedText!],
    ['no number and no advice when an older server sends no sentence', undefined,
      'Nothing shows that the agent got it. It will not be sent again by itself. Look at the session first.'],
  ])('says why a message is parked: %s', async (_, parkedText, text) => {
    serve([{ ...NO_INPUT_BOX.message, parkedText }])
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)

    await userEvent.hover(await screen.findByText('Parked'))

    expect((await screen.findByRole('tooltip')).textContent).toBe(text)
  })

  it('reads the queue again after a push with a parked message, because a push has no reason in it', async () => {
    serve([])
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    await waitFor(() => expect(hub.on).toHaveBeenCalledWith('SessionQueueChanged', expect.any(Function)))
    const push = hub.on.mock.calls.filter(([name]) => name === 'SessionQueueChanged').at(-1)![1]
    serve([NO_INPUT_BOX.message])

    act(() => push({ sessionId: 's1', messages: [{ ...NO_INPUT_BOX.message, parkedText: 'without a look' }], working: false }))
    await waitFor(async () => {
      await userEvent.hover(screen.getByText('Parked'))
      expect(screen.getByRole('tooltip')).toHaveTextContent(/^Held back: no input box/)
    })
  })

  it('does not bring a message back that was sent while the queue was read', async () => {
    let answer = () => {}
    const answered = new Promise<void>((resolve) => { answer = resolve })
    let reads = 0
    server.use(http.get('/api/sessions/s1/messages', async () => {
      if (++reads === 1) return HttpResponse.json({ sessionId: 's1', messages: [], working: false })
      await answered // The look at the terminal takes up to 1.5 s, and the rows were read before it.
      return HttpResponse.json({ sessionId: 's1', messages: [NO_INPUT_BOX.message], working: true })
    }))
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    await waitFor(() => expect(reads).toBe(1))
    const push = hub.on.mock.calls.filter(([name]) => name === 'SessionQueueChanged').at(-1)![1]
    act(() => push({ sessionId: 's1', messages: [NO_INPUT_BOX.message], working: false }))
    expect(screen.getByText('Parked')).toBeInTheDocument()
    await waitFor(() => expect(reads).toBe(2))

    act(() => push({ sessionId: 's1', messages: [], working: false }))
    await act(async () => {
      answer()
      await new Promise((resolve) => setTimeout(resolve, 100))
    })

    expect(screen.queryByText('Parked')).not.toBeInTheDocument()
  })

  it('shows the next page although a push came while it was read', async () => {
    let answer = () => {}
    const answered = new Promise<void>((resolve) => { answer = resolve })
    const first = { sessionId: 's1', working: false, messages: [message({ id: 'm1', body: 'on the first page' })],
      since: 0, nextSince: 1, truncated: true }
    let pages = 0
    server.use(http.get('/api/sessions/s1/messages', async ({ request }) => {
      if (new URL(request.url).searchParams.get('since') !== '1') return HttpResponse.json(first)
      pages++
      await answered
      return HttpResponse.json({ ...first, messages: [message({ id: 'm2', body: 'on the next page' })], since: 1, nextSince: 2, truncated: false })
    }))
    renderWithProviders(<SessionMessageQueue sessionId="s1" />)
    await userEvent.click(await screen.findByRole('button', { name: 'Next messages' }))
    await waitFor(() => expect(pages).toBe(1))
    const push = hub.on.mock.calls.filter(([name]) => name === 'SessionQueueChanged').at(-1)![1]

    act(() => push(first))
    answer()

    expect(await screen.findByText('on the next page')).toBeInTheDocument()
  })

  it('shows the scheduled badge from the note header', async () => {
    serve([
      message({
        origin: 'Scheduled',
        noteHeader: 'Scheduled · Morning triage',
        body: '[scheduled: Morning triage]\nhello',
      }),
    ])

    renderWithProviders(<SessionMessageQueue sessionId="s1" />)

    expect(await screen.findByTestId('scheduled-badge')).toHaveTextContent('Scheduled · Morning triage')
  })

  it('leaves an ordinary pending message unmarked', async () => {
    serve([message({})])

    renderWithProviders(<SessionMessageQueue sessionId="s1" />)

    await waitFor(() =>
      expect(screen.getByText('the guest list, as asked')).toBeInTheDocument(),
    )
    expect(screen.queryByText('Parked')).not.toBeInTheDocument()
  })

  it('C514 renders modal blocked without parking or changing attempts', async () => {
    serve(
      [message({ deliveryAttempts: 0, parked: false, modalBlocked: true, body: 'held work prompt body' })],
      { modalBlocked: true, modalBlockedReason: 'Remote Control menu blocks input' },
    )

    renderWithProviders(<SessionMessageQueue sessionId="s1" />)

    expect(await screen.findByText('Remote Control menu blocks input')).toBeInTheDocument()
    expect(screen.getByText('Modal blocked')).toBeInTheDocument()
    expect(screen.getByText('attempts 0')).toBeInTheDocument()
    expect(screen.queryByText('Parked')).not.toBeInTheDocument()
    expect(screen.queryByText(/Delivered/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/Recovered/i)).not.toBeInTheDocument()
  })
})
