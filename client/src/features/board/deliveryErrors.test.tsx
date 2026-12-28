import { Notifications, notifications, notificationsStore } from '@mantine/notifications'
import { HttpResponse, http } from 'msw'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { DiffReview } from './DiffReview'
import { SessionTerminal } from './SessionTerminal'
import { DIFF, REVIEW, RUNNING } from './cardSeed'
import { NOT_SENT, TOO_LONG, UNKNOWN } from './deliveryErrorSeed'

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

const sentence = (answer: { body: unknown }) => (answer.body as { detail: string }).detail
const answers = [['may have arrived (409)', UNKNOWN], ['was not sent (503)', NOT_SENT], ['is too long (413)', TOO_LONG]] as const
/** Failures that carry no sentence of the server. */
const wordless = [
  ['the connection is lost', () => HttpResponse.error()],
  ['the answer is empty', () => new HttpResponse(null, { status: 502, statusText: 'Bad Gateway' })],
  ['the sentence is blank', () => HttpResponse.json({ status: 409, detail: ' ' }, { status: 409 })],
  ['a proxy answers with its page', () => new HttpResponse('<html><body>Bad Gateway</body></html>', { status: 502 })],
] as const

async function sendAComment(answer: () => Response) {
  const posted = vi.fn()
  server.use(
    http.get('/api/cards/:id/diff', () => HttpResponse.json(DIFF)),
    http.post('/api/cards/:id/comments', () => { posted(); return answer() }),
  )
  renderWithProviders(<><Notifications /><DiffReview boardId="board-1" card={REVIEW} /></>)
  await userEvent.click(await screen.findByLabelText('Comment on src/Webhooks/DeliveryJob.cs new line 23'))
  await userEvent.type(screen.getByLabelText('Comment for src/Webhooks/DeliveryJob.cs new line 23'), 'Stop here.')
  await userEvent.click(screen.getByLabelText('Send comment for src/Webhooks/DeliveryJob.cs new line 23'))
  return posted
}

/** Presses one key. Each key of the test gets the next answer. */
async function pressAKey(...inOrder: (() => Response)[]) {
  const posted = vi.fn()
  server.use(
    http.get('/api/sessions/:id/buffer', () => HttpResponse.json({ buffer: '', lastSequence: 0 })),
    http.post('/api/sessions/:id/input', () => { posted(); return inOrder[posted.mock.calls.length - 1]() }),
  )
  renderWithProviders(<SessionTerminal session={RUNNING.sessions[0]} />)
  await userEvent.click(screen.getByText('key y'))
  return posted
}
const strip = 'session-terminal-input-error'

describe('CARD-2807 a comment that failed', () => {
  afterEach(() => notifications.clean())

  it.each(answers)('shows the server’s sentence when it %s, and sends it once', async (_, { comment }) => {
    const posted = await sendAComment(() => HttpResponse.json(comment.body as object, { status: comment.code }))
    expect(await screen.findByText(sentence(comment))).toBeInTheDocument()
    expect(screen.queryByText(/API Error/)).not.toBeInTheDocument()
    expect(notificationsStore.getState().notifications).toMatchObject([{ autoClose: 10_000 }])
    expect(screen.getByLabelText('Comment for src/Webhooks/DeliveryJob.cs new line 23')).toHaveValue('Stop here.')
    expect(posted).toHaveBeenCalledTimes(1)
  })

  it.each(wordless)('shows a plain text when %s', async (_, answer) => {
    await sendAComment(answer)
    expect(await screen.findByRole('alert')).toHaveTextContent(/^The comment may not have arrived$/)
  })
})

describe('CARD-2807 a key that failed', () => {
  it.each(answers)('shows the server’s sentence when it %s, over the terminal', async (_, { input }) => {
    const posted = await pressAKey(() => HttpResponse.json(input.body as object, { status: input.code }))
    const shown = await screen.findByTestId(strip)
    expect(shown).toHaveTextContent(sentence(input))
    // Out of the flow, so that the terminal keeps its size.
    expect(shown).toHaveStyle({ position: 'absolute' })
    expect(posted).toHaveBeenCalledTimes(1)
  })

  it.each(wordless)('shows a plain text when %s', async (_, answer) => {
    await pressAKey(answer)
    expect(await screen.findByTestId(strip)).toHaveTextContent(/^The key may not have arrived$/)
  })

  it('goes when a later key arrives', async () => {
    await pressAKey(() => HttpResponse.json(UNKNOWN.input.body as object, { status: 409 }), () => new HttpResponse(null, { status: 204 }))
    await screen.findByTestId(strip)
    await userEvent.click(screen.getByText('key y'))
    await waitFor(() => expect(screen.queryByTestId(strip)).not.toBeInTheDocument())
  })

  it('stays when only a key pressed before it arrives', async () => {
    let arrive!: () => void
    const early = new Promise<void>((resolve) => { arrive = resolve })
    let presses = 0
    server.use(
      http.get('/api/sessions/:id/buffer', () => HttpResponse.json({ buffer: '', lastSequence: 0 })),
      http.post('/api/sessions/:id/input', async () => {
        if (++presses > 1) return HttpResponse.json(UNKNOWN.input.body as object, { status: 409 })
        await early
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const answered = vi.fn()
    server.events.on('response:mocked', answered)
    renderWithProviders(<SessionTerminal session={RUNNING.sessions[0]} />)
    await userEvent.click(screen.getByText('key y'))
    await waitFor(() => expect(presses).toBe(1))
    await userEvent.click(screen.getByText('key y'))
    await screen.findByTestId(strip)
    answered.mockClear()
    arrive()
    await waitFor(() => expect(answered).toHaveBeenCalled())
    await new Promise((resolve) => setTimeout(resolve, 50))
    server.events.removeAllListeners()
    expect(screen.getByTestId(strip)).toBeInTheDocument()
  })
})
