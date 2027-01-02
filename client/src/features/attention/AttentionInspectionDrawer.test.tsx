import { focusManager } from '@tanstack/react-query'
import { HttpResponse, http } from 'msw'
import { afterEach, expect, it } from 'vitest'
import type { TranscriptEntryDto } from '../../api/sessions'
import { server } from '../../test/mocks/server'
import { act, renderWithProviders, screen, waitFor } from '../../test/utils'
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

// CARD-2940: the conversation of a standing session is 100 MB, and every focus loaded all of it again.
it('asks for the lines after the last one when the window gets the focus back', async () => {
  const asked: (string | null)[] = []
  const lines: TranscriptEntryDto[] = []
  server.use(
    http.get('/api/sessions/s1/transcript', ({ request }) => {
      const since = new URL(request.url).searchParams.get('since')
      asked.push(since)
      return HttpResponse.json({
        sessionId: 's1', entries: lines.filter((l) => l.sequence > Number(since)), lastSequence: lines.at(-1)?.sequence ?? 0,
      })
    }),
  )
  window.history.pushState({}, '', '/attention?session=s1')
  renderWithProviders(<AttentionInspectionDrawer items={[]} />)
  await screen.findByText('No transcript entries are available for this session.')

  lines.push(prompt(7, 'the first question'))
  look()
  await screen.findAllByText(/the first question/)
  lines.push(prompt(9, 'the second question'))
  look()
  await screen.findAllByText(/the second question/)
  expect(screen.getAllByText(/the first question/).length).toBeGreaterThan(0)
  look()
  await waitFor(() => expect(asked).toEqual(['0', '0', '7', '9']))
})
