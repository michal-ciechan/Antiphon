import { HttpResponse, http } from 'msw'
import { describe, expect, test, vi } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, settleQueries } from '../../../test/utils'
import { DeckView } from './DeckView'

vi.mock('@xyflow/react', async (importOriginal) => {
  const original = await importOriginal<typeof import('@xyflow/react')>()
  return { ...original, ReactFlow: () => null, Handle: () => null }
})

const runId = '11111111-1111-1111-1111-111111111111'
const deckId = '22222222-2222-2222-2222-222222222222'

describe('DeckView opens the slide the hash names (GitHub #218)', () => {
  test('a deck opened at hash slide 3 writes that slide only', async () => {
    const opened: number[] = []
    const card = (title: string) => ({
      kicker: 'K', title, layout: 'single', columns: [[{ type: 'card', title, body: { text: title, label: 'inferred' } }]],
    })
    const summary = {
      id: deckId, runId, repo: 'acme/widgets', prNumber: 7, headSha: 'b'.repeat(40), iteration: 1, kind: 'reviewer',
      title: 'acme/widgets#7', source: 'node', slides: 4, costUsd: 0, createdAt: '2026-12-09T12:00:00Z', currentRun: true,
      standalonePath: `/reviews/${runId}/decks/${deckId}`, downloadPath: `/api/review-runs/${runId}/decks/${deckId}/download`,
    }
    const detail = {
      deck: summary, problems: [],
      hunks: { version: 1, headSha: 'b'.repeat(40), files: [], hunks: [] },
      story: {
        version: 1, pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 'T', baseSha: 'a', headSha: 'b', chips: [] },
        slides: [card('First'), card('Second'), card('Third'), card('Fourth')], pending: [0, 2, 3],
      },
    }
    server.use(
      http.get('/api/review-runs/:id/decks', () => HttpResponse.json({ runId, deckNode: null, decks: [summary] })),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json(detail)),
      http.post('/api/review-runs/:id/decks/:deckId/slides/:slide/open', ({ params }) => {
        const slide = Number(params.slide)
        opened.push(slide)
        return HttpResponse.json({ deck: detail, slide, cached: true, modelCalls: 0 })
      }),
    )
    window.history.replaceState(null, '', `/reviews/${runId}/decks/${deckId}#/3`)
    const { queryClient } = renderWithProviders(<DeckView runId={runId} deckId={deckId} />)
    await settleQueries(queryClient)
    expect(opened).toEqual([3])
  })
})
