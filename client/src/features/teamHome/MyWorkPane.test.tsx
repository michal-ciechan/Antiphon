import { describe, expect, it } from 'vitest'
import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { server } from '../../test/mocks/server'
import { renderWithProviders } from '../../test/utils'
import { MyWorkPane } from './TeamHomePage'

const NOW = Date.parse('2026-12-12T12:00:00Z')

function task(id: string, title: string, status: string, ownerLogin: string) {
  return { id, title, status, ownerLogin, createdAt: '2026-12-12T11:00:00Z', cardId: null }
}

describe('My work in flight', () => {
  it('asks the server for running and waiting tasks only and lists the signed-in person\'s', async () => {
    const asked: string[] = []
    server.use(
      http.get('/api/cards', () => HttpResponse.json({ cards: [], truncated: false, nextPageToken: null })),
      http.get('/api/agent-tasks', ({ request }) => {
        asked.push(new URL(request.url).searchParams.get('status') ?? '')
        return HttpResponse.json({
          scope: null,
          excluded: {},
          items: [
            task('t1', 'Alice working task', 'Working', 'alice'),
            task('t2', 'Bob blocked task', 'Blocked', 'bob'),
            task('t3', 'Alice queued task', 'Queued', 'Alice'),
          ],
        })
      }),
    )

    renderWithProviders(<MyWorkPane login="alice" now={NOW} />)

    expect(await screen.findByText('Alice working task')).toBeInTheDocument()
    expect(screen.getByText('Alice queued task')).toBeInTheDocument()
    expect(screen.queryByText('Bob blocked task')).not.toBeInTheDocument()
    expect(asked[0]).toBe('Queued,Dispatched,Working,Blocked')
  })
})
