import { Notifications, notifications } from '@mantine/notifications'
import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ReactNode } from 'react'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { DiffReview } from './DiffReview'
import { SessionTerminal } from './SessionTerminal'
import { DIFF, REVIEW, RUNNING } from './cardSeed'

// CARD-2807: the suggestion `delivery-errors`. With the switch off both screens are today's.
vi.mock('./TerminalKeypad', () => ({
  TerminalKeypad: ({ onKey }: { onKey: (sequence: string) => void }) => <button onClick={() => onKey('y')}>key y</button>,
}))
vi.mock('@mantine/hooks', async (original) => ({ ...(await original<typeof import('@mantine/hooks')>()), useMediaQuery: () => true }))
vi.mock('./terminalMirror', () => ({
  createMirrorTerminal: () => ({
    cols: 80, rows: 24, loadAddon: vi.fn(), open: vi.fn(), attachCustomKeyEventHandler: vi.fn(), write: vi.fn(), clear: vi.fn(),
    dispose: vi.fn(), onData: () => ({ dispose: vi.fn() }), onResize: () => ({ dispose: vi.fn() }),
  }),
}))
vi.mock('@microsoft/signalr', () => ({
  HubConnectionState: { Connected: 'Connected' },
  LogLevel: { Warning: 3 },
  HubConnectionBuilder: class {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() {
      return { state: 'Disconnected', on: vi.fn(), off: vi.fn(), onreconnected: vi.fn(), invoke: vi.fn(), start: async () => {}, stop: async () => {} }
    }
  },
}))
vi.mock('@xterm/addon-fit', () => ({ FitAddon: class { fit() {} } }))

const detail = 'The message may already have reached the session. Do not send it again.'
const unknown = () => HttpResponse.json({ status: 409, code: 'input_delivery_unknown', detail }, { status: 409 })
const show = (on: boolean, screenUnderTest: ReactNode) => renderWithProviders(
  <SuggestionContext.Provider value={new Set(on ? ['delivery-errors'] : [])}><Notifications />{screenUnderTest}</SuggestionContext.Provider>,
)

async function sendAComment(on: boolean) {
  const posted = vi.fn()
  server.use(
    http.get('/api/cards/:id/diff', () => HttpResponse.json(DIFF)),
    http.post('/api/cards/:id/comments', () => { posted(); return unknown() }),
  )
  show(on, <DiffReview boardId="board-1" card={REVIEW} />)
  await userEvent.click(await screen.findByLabelText('Comment on src/Webhooks/DeliveryJob.cs new line 23'))
  await userEvent.type(screen.getByLabelText('Comment for src/Webhooks/DeliveryJob.cs new line 23'), 'Stop here.')
  await userEvent.click(screen.getByLabelText('Send comment for src/Webhooks/DeliveryJob.cs new line 23'))
  return posted
}

describe('CARD-2807 delivery errors', () => {
  afterEach(() => notifications.clean())

  it('shows what the server says about a comment, and sends it once', async () => {
    const posted = await sendAComment(true)
    expect(await screen.findByText(detail)).toBeInTheDocument()
    expect(posted).toHaveBeenCalledTimes(1)
  })

  it('keeps today’s message with the switch off', async () => {
    await sendAComment(false)
    expect(await screen.findByText(/^API Error 409/)).toBeInTheDocument()
    expect(screen.queryByText(detail)).not.toBeInTheDocument()
  })

  it('shows a key that failed until a later key arrives', async () => {
    let answers = 0
    server.use(
      http.get('/api/sessions/:id/buffer', () => HttpResponse.json({ buffer: '', lastSequence: 0 })),
      http.post('/api/sessions/:id/input', () => (++answers === 1 ? unknown() : new HttpResponse(null, { status: 204 }))),
    )
    show(true, <SessionTerminal session={RUNNING.sessions[0]} />)

    await userEvent.click(screen.getByText('key y'))
    expect(await screen.findByTestId('session-terminal-input-error')).toHaveTextContent(detail)
    expect(answers).toBe(1)

    await userEvent.click(screen.getByText('key y'))
    await waitFor(() => expect(screen.queryByTestId('session-terminal-input-error')).not.toBeInTheDocument())
  })
})
