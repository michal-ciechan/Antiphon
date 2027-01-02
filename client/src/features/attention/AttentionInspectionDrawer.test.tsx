import { focusManager } from '@tanstack/react-query'
import { HttpResponse, http } from 'msw'
import { afterEach, expect, it } from 'vitest'
import { server } from '../../test/mocks/server'
import { act, renderWithProviders, screen } from '../../test/utils'
import { AttentionInspectionDrawer } from './AttentionInspectionDrawer'

afterEach(() => {
  focusManager.setFocused(undefined)
  window.history.pushState({}, '', '/')
})

// CARD-2940: the conversation of a standing session is 100 MB, and the window's focus loaded it again.
it('does not load the conversation again when the window gets the focus back', async () => {
  let asked = 0
  server.use(
    http.get('/api/sessions/s1/transcript', () => {
      asked++
      return HttpResponse.json({ sessionId: 's1', entries: [], lastSequence: 0 })
    }),
  )
  window.history.pushState({}, '', '/attention?session=s1')
  renderWithProviders(<AttentionInspectionDrawer items={[]} />)
  await screen.findByText('No transcript entries are available for this session.')

  act(() => focusManager.setFocused(false))
  act(() => focusManager.setFocused(true))
  await new Promise((resolve) => setTimeout(resolve, 50))
  expect(asked).toBe(1)
})
