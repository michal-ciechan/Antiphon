import { focusManager } from '@tanstack/react-query'
import { HttpResponse, http } from 'msw'
import { afterEach, expect, it, vi } from 'vitest'
import type { TranscriptEntryDto } from '../../api/sessions'
import { server } from '../../test/mocks/server'
import { act, renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { AttentionInspectionDrawer } from './AttentionInspectionDrawer'

afterEach(() => {
  focusManager.setFocused(undefined)
  window.history.pushState({}, '', '/')
})

const prompt = (sequence: number, text: string) => ({ sequence, kind: 'UserPrompt', uuid: text, text }) as TranscriptEntryDto
Element.prototype.scrollTo ??= () => {} // jsdom has none
const look = () => {
  act(() => focusManager.setFocused(false))
  act(() => focusManager.setFocused(true))
}

vi.mock('@microsoft/signalr', () => {
  const connection = { on: () => {}, off: () => {}, onreconnected: () => {}, start: async () => {}, stop: async () => {}, invoke: async () => {}, state: 'Connected' }
  const builder = { withUrl: () => builder, withAutomaticReconnect: () => builder, configureLogging: () => builder, build: () => connection }
  return { HubConnectionBuilder: function () { return builder }, HubConnectionState: { Connected: 'Connected' }, LogLevel: { Warning: 3 } }
})

// CARD-2940: the conversation of a standing session is 100 MB, and the drawer loaded all of it.
it('opens a session with its newest lines, follows it, and brings older lines on request', async () => {
  const asked: string[] = []
  let lines: TranscriptEntryDto[] = []
  server.use(
    http.get('/api/sessions/s1/transcript', ({ request }) => {
      const { search, searchParams } = new URL(request.url)
      asked.push(search)
      const since = searchParams.get('since')
      const before = Number(searchParams.get('before') ?? 99)
      const entries = since ? lines.filter((l) => l.sequence > Number(since)) : lines.filter((l) => l.sequence < before).slice(-1)
      return HttpResponse.json({
        sessionId: 's1', entries, lastSequence: lines.at(-1)?.sequence ?? 0, ...(!since && entries[0]?.sequence > 7 ? { hasEarlier: true } : {}),
      })
    }),
  )
  window.history.pushState({}, '', '/attention?session=s1')
  renderWithProviders(<AttentionInspectionDrawer items={[]} />)
  await screen.findByText('No transcript entries are available for this session.')

  lines = [prompt(7, 'the first question'), prompt(9, 'the second question')]
  look()
  await screen.findAllByText(/the second question/)
  expect(screen.queryByText(/the first question/)).not.toBeInTheDocument()
  // The panel asks once for what came between the first page and its live connection.
  await waitFor(() => expect(asked).toEqual(['?last=2000', '?last=2000', '?since=9']))

  look()
  await userEvent.click(screen.getByRole('button', { name: 'Show older' }))
  await screen.findAllByText(/the first question/)
  expect(asked.slice(3)).toEqual(['?last=2000&before=9'])
  expect(screen.queryByRole('button', { name: 'Show older' })).not.toBeInTheDocument()
})

it('says when the session could not be loaded', async () => {
  server.use(http.get('/api/sessions/s1/transcript', () => new HttpResponse(null, { status: 500 })))
  window.history.pushState({}, '', '/attention?session=s1')
  renderWithProviders(<AttentionInspectionDrawer items={[]} />)
  await screen.findByText('Could not load session transcript')
})
