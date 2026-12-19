import { HttpResponse, http } from 'msw'
import { describe, expect, test, vi } from 'vitest'
import { server } from '../../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, waitFor } from '../../../test/utils'
import { useRequestReviewRound } from '../useReview'
import { DeckTab } from './DeckTab'
import { storyAtVersions, type DeckDetail } from './deckApi'

vi.mock('@xyflow/react', async (importOriginal) => {
  const original = await importOriginal<typeof import('@xyflow/react')>()
  return { ...original, ReactFlow: () => null, Handle: () => null }
})

const runId = '11111111-1111-1111-1111-111111111111'
const deckId = '22222222-2222-2222-2222-222222222222'
const summary = {
  id: deckId, runId, repo: 'acme/widgets', prNumber: 7, headSha: 'b'.repeat(40), iteration: 1, kind: 'reviewer', title: 'acme/widgets#7',
  source: 'lazy', slides: 2, model: 'm1', costUsd: 0.002, inputTokens: 900, outputTokens: 300, regenerationCostUsd: 0, totalCostUsd: 0.002,
  createdAt: '2026-12-09T12:00:00Z', currentRun: true, stale: false, standalonePath: `/reviews/${runId}/decks/${deckId}`,
  downloadPath: `/api/review-runs/${runId}/decks/${deckId}/download`,
}
const card = (kicker: string, title: string) => ({ kicker, title, layout: 'single', columns: [[{ type: 'card', title, body: { text: title, label: 'inferred' } }]] })
const detail = {
  deck: summary, problems: [], hunks: { version: 1, headSha: 'b'.repeat(40), files: [], hunks: [] },
  story: { version: 1, pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 'T', baseSha: 'a', headSha: 'b', chips: [] },
    slides: [card('The change', 'First take'), card('Test plan', 'Tests')] },
  slideVersions: [],
}
const generation = { mode: 'lazy', source: 'default', set: false, policyMode: 'lazy', policySource: 'default', userPreference: null }
const kindRow = (kind: string, label: string, scope: string, state: string, currentDeckId: string | null) =>
  ({ kind, label, scope, outline: ['The change'], description: label, state, currentDeckId, generation, promptVersion: 'v1', openPath: null })

describe('the Deck tab (GitHub #218)', () => {
  test('an open tab drops implicit selection during a same-head round, retries, and can still select history', async () => {
    function RunWithDeck() {
      const round = useRequestReviewRound(runId)
      return <><button onClick={() => round.mutate({})}>Another round</button><DeckTab runId={runId} /></>
    }

    const next = { ...summary, id: '55555555-5555-5555-5555-555555555555', iteration: 2, source: 'on-demand' }
    const prior = { ...summary, stale: true }
    let iteration = 1
    let opens = 0
    let resume!: () => void
    const refreshing = new Promise<void>((resolve) => { resume = resolve })
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.post('/api/review-runs/:id/rounds', () => {
        iteration = 2
        return HttpResponse.json({ id: runId, stage: 'Intake', iterations: [1, 2].map((i) => ({ iteration: i, headSha: summary.headSha })) })
      }),
      http.get('/api/review-runs/:id/decks', async () => {
        const list = { runId, generation, headSha: summary.headSha, iteration }
        if (iteration === 1) return HttpResponse.json({ ...list, decks: [summary], state: 'ready', currentDeckId: deckId })
        await refreshing
        return HttpResponse.json(opens < 2
          ? { ...list, decks: [prior], state: 'stale', currentDeckId: null }
          : { ...list, decks: [next, prior], state: 'ready', currentDeckId: next.id })
      }),
      http.post('/api/review-runs/:id/decks/open', () => ++opens === 1
        ? HttpResponse.json({ code: 'review_deck_inputs_pending', iteration, detail: 'Waiting for iteration 2.' }, { status: 409 })
        : HttpResponse.json({ deck: next, cached: false, modelCalls: 1 })),
      http.get('/api/review-runs/:id/decks/:deckId', ({ params }) => HttpResponse.json(params.deckId === next.id
        ? { ...detail, deck: next, story: { ...detail.story, slides: [card('The change', 'Second round')] } } : detail)),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    const { queryClient } = renderWithProviders(<RunWithDeck />)
    await settleQueries(queryClient)
    expect(screen.getByRole('heading', { name: 'First take' })).toBeInTheDocument()
    expect(opens).toBe(0)
    try {
      await userEvent.click(screen.getByRole('button', { name: 'Another round' }))
      await waitFor(() => {
        expect(iteration).toBe(2)
        expect(screen.queryByRole('heading', { name: 'First take' })).not.toBeInTheDocument()
      })
    } finally {
      resume()
      await settleQueries(queryClient)
    }
    expect(opens).toBe(1)
    expect(screen.getByText('Waiting for iteration 2.')).toBeInTheDocument()
    expect(screen.queryByRole('heading', { name: 'First take' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: /bbbbbbb/ })).toHaveAttribute('href', summary.standalonePath)
    await userEvent.click(screen.getByRole('button', { name: 'Retry opening deck' }))
    await settleQueries(queryClient)
    expect(opens).toBe(2)
    expect(screen.getByRole('heading', { name: 'Second round' })).toBeInTheDocument()
    await userEvent.click(screen.getByTestId('deck-picker'))
    await userEvent.click(screen.getByRole('option', { name: /bbbbbbb · lazy/ }))
    await settleQueries(queryClient)
    expect(screen.getByRole('heading', { name: 'First take' })).toBeInTheDocument()
    expect(screen.getByTestId('deck-stale')).toBeInTheDocument()
    expect(opens).toBe(2)
  })

  test('switching between two waiting kinds leaves a working retry for the displayed kind', async () => {
    const opens: string[] = []
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, decks: [], generation, state: 'none', headSha: summary.headSha,
          kinds: [kindRow('reviewer', 'Reviewer deck', 'pr', 'none', null), kindRow('release', 'Release deck', 'pr', 'none', null)] })),
      http.post('/api/review-runs/:id/decks/open', ({ request }) => {
        const kind = new URL(request.url).searchParams.get('kind') ?? 'reviewer'
        opens.push(kind)
        return HttpResponse.json({ code: 'review_deck_inputs_pending', detail: `Waiting for ${kind}.` }, { status: 409 })
      }),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    expect(screen.getByText('Waiting for reviewer.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('radio', { name: 'Release deck' }))
    await settleQueries(queryClient)
    expect(screen.getByText('Waiting for release.')).toBeInTheDocument()
    await userEvent.click(screen.getByRole('radio', { name: 'Reviewer deck' }))
    await settleQueries(queryClient)
    expect(screen.getByText('Waiting for reviewer.')).toBeInTheDocument()
    expect(screen.queryByText('Waiting for release.')).not.toBeInTheDocument()
    const attempts = opens.length
    await userEvent.click(screen.getByRole('button', { name: 'Retry opening deck' }))
    await settleQueries(queryClient)
    expect(opens.slice(attempts)).toEqual(['reviewer'])
  })

  test('a late reviewer success cannot change the release selection', async () => {
    const release = { ...summary, id: '44444444-4444-4444-4444-444444444444', kind: 'release' }
    let finish!: () => void
    const held = new Promise<void>((resolve) => { finish = resolve })
    let started = false
    let ready = false
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, decks: ready ? [summary, release] : [release], generation, headSha: summary.headSha,
          state: ready ? 'ready' : 'none', currentDeckId: ready ? deckId : null,
          kinds: [kindRow('reviewer', 'Reviewer deck', 'pr', ready ? 'ready' : 'none', ready ? deckId : null),
            kindRow('release', 'Release deck', 'pr', 'ready', release.id)] })),
      http.post('/api/review-runs/:id/decks/open', async () => {
        started = true
        await held
        ready = true
        return HttpResponse.json({ deck: summary, cached: false, modelCalls: 1 })
      }),
      http.get('/api/review-runs/:id/decks/:deckId', ({ params }) => HttpResponse.json(params.deckId === release.id
        ? { ...detail, deck: release, story: { ...detail.story, slides: [card('The change', 'Release notes')] } } : detail)),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    try {
      await waitFor(() => expect(started).toBe(true))
      await userEvent.click(screen.getByRole('radio', { name: 'Release deck' }))
    } finally {
      finish()
      await settleQueries(queryClient)
    }
    expect(screen.getByRole('radio', { name: 'Release deck' })).toBeChecked()
    expect(screen.getByRole('heading', { name: 'Release notes' })).toBeInTheDocument()
    expect(new URLSearchParams(window.location.search).get('deck')).not.toBe(deckId)
  })

  test('a same-head recheck offers retry and keeps the previous deck available only by explicit selection', async () => {
    const prior = { ...summary, stale: true, staleReason: 'Waiting for review results.' }
    let reads = 0
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, decks: [prior], generation, state: 'stale', currentDeckId: null, headSha: summary.headSha })),
      http.post('/api/review-runs/:id/decks/open', () =>
        HttpResponse.json({ code: 'review_deck_inputs_pending', detail: 'Retry after iteration 2.' }, { status: 409 })),
      http.get('/api/review-runs/:id/decks/:deckId', () => {
        reads++
        return HttpResponse.json(detail)
      }),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    expect(screen.getByRole('button', { name: 'Retry opening deck' })).toBeInTheDocument()
    expect(reads).toBe(0)
    expect(screen.queryByRole('heading', { name: 'First take' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: /bbbbbbb/ })).toHaveAttribute('href', summary.standalonePath)
  })

  test('an intake conflict offers a retry that opens the deck at the latest head and clears the hint', async () => {
    let opens = 0
    const hint = 'Refresh the run and retry when categorise and select finish.'
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json(opens < 2
          ? { runId, decks: [], generation, state: 'none', headSha: 'a'.repeat(40) }
          : { runId, decks: [summary], generation, state: 'ready', headSha: summary.headSha, currentDeckId: deckId }),
      ),
      http.post('/api/review-runs/:id/decks/open', () => {
        opens++
        return opens === 1
          ? HttpResponse.json({ code: 'review_deck_inputs_pending', detail: hint }, { status: 409 })
          : HttpResponse.json({ deck: summary, cached: false, modelCalls: 1 })
      }),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json(detail)),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    renderWithProviders(<DeckTab runId={runId} />)
    expect(await screen.findByText(hint)).toBeInTheDocument()
    expect(opens).toBe(1)
    await userEvent.click(screen.getByRole('button', { name: 'Retry opening deck' }))
    expect(await screen.findByRole('heading', { name: 'First take' })).toBeInTheDocument()
    expect(opens).toBe(2)
    expect(screen.queryByText(hint)).not.toBeInTheDocument()
  })

  test('the first open generates the deck once, shows its cost, and a regenerated slide keeps both versions', async () => {
    let opens = 0
    let regenerated = false
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json(opens === 0
          ? { runId, deckNode: null, decks: [], generation, state: 'none', estimatedCostUsd: 0.002 }
          : { runId, deckNode: null, decks: [summary], generation, state: 'ready', currentDeckId: deckId }),
      ),
      http.post('/api/review-runs/:id/decks/open', () => {
        opens++
        return HttpResponse.json({ deck: summary, cached: false, modelCalls: 1 })
      }),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json(detail)),
      http.post('/api/review-runs/:id/decks/:deckId/slides/:slide/regenerate', () => {
        regenerated = true
        const v1 = { slide: 0, version: 1, kicker: 'The change', title: 'First take', content: card('The change', 'First take'), source: 'deck',
          model: 'm1', inputTokens: 0, outputTokens: 0, costUsd: 0, createdAt: '2026-12-09T12:00:00Z', problems: [] }
        const v2 = { ...v1, version: 2, title: 'Second take', content: card('The change', 'Second take'), source: 'regenerate', inputTokens: 400,
          outputTokens: 100, costUsd: 0.0005 }
        return HttpResponse.json({
          deck: { ...detail, deck: { ...summary, regenerationCostUsd: 0.0005, totalCostUsd: 0.0025 },
            story: { ...detail.story, slides: [card('The change', 'Second take'), card('Test plan', 'Tests')] }, slideVersions: [v1, v2] },
          version: v2,
        })
      }),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    await waitFor(() => expect(screen.getByRole('heading', { name: 'First take' })).toBeInTheDocument())
    expect(opens).toBe(1)
    expect(screen.getByTestId('deck-cost')).toHaveTextContent('1,200 tokens')
    expect(screen.getByTestId('deck-cost')).toHaveTextContent('$0.0020')

    await userEvent.click(screen.getByTestId('deck-regenerate-slide'))
    await waitFor(() => expect(regenerated).toBe(true))
    await settleQueries(queryClient)
    await waitFor(() => expect(screen.getByRole('heading', { name: 'Second take' })).toBeInTheDocument())
    expect(screen.getByTestId('deck-slide-cost')).toHaveTextContent('$0.0005')
    await userEvent.click(screen.getByRole('radio', { name: 'v1' }))
    expect(screen.getByRole('heading', { name: 'First take' })).toBeInTheDocument()
    expect(opens).toBe(1)
  })

  test('never offers no generation, open or download', async () => {
    let opens = 0
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [], state: 'disabled',
          generation: { ...generation, mode: 'never', source: 'repo', set: true, policyMode: 'never', policySource: 'repo' } }),
      ),
      http.post('/api/review-runs/:id/decks/open', () => {
        opens++
        return HttpResponse.json({}, { status: 409 })
      }),
    )
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    expect(screen.getByTestId('deck-disabled')).toHaveTextContent('set by the repo layer')
    expect(screen.queryByTestId('deck-generate')).not.toBeInTheDocument()
    expect(screen.queryByTestId('deck-download')).not.toBeInTheDocument()
    expect(opens).toBe(0)
  })

  test('an updated deck shows a badge per slide, the changes since the old head and a link to it; Rebuild from scratch posts rebuild', async () => {
    const oldId = '33333333-3333-3333-3333-333333333333'
    const old = { ...summary, id: oldId, headSha: 'c'.repeat(40), stale: true, standalonePath: `/reviews/${runId}/decks/${oldId}` }
    const updated = { ...summary, previousDeckId: oldId, previousHeadSha: 'c'.repeat(40), updateMode: 'incremental' }
    const update = {
      mode: 'incremental', previousDeckId: oldId, previousHeadSha: 'c'.repeat(40), interdiff: 'interdiff', interdiffNote: null,
      interdiffFiles: ['src/Lease.cs'], budgetChars: 80000, inputChars: 5000, split: 'single',
      calls: [{ name: 'update', model: 'm1', inputTokens: 500, outputTokens: 120, costUsd: 0.001, inputChars: 5000 }],
      changes: [
        { slide: 0, id: 'change', kicker: 'The change', title: 'First take', status: 'updated', note: 'SaveAsync now retries' },
        { slide: 1, id: 'tests', kicker: 'Test plan', title: 'Tests', status: 'unchanged', note: 'carried', carriedFrom: 'c'.repeat(40) },
        { slide: -1, id: 'flow2', kicker: 'Call path', title: 'Old path', status: 'removed', note: 'gone' },
      ],
    }
    let body: unknown = null
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [updated, old], generation, state: 'ready', currentDeckId: deckId, incremental: true })),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json({ ...detail, deck: updated, update })),
      http.post('/api/review-runs/:id/decks', async ({ request }) => {
        body = await request.json()
        return HttpResponse.json({ ...summary, updateMode: 'rebuild' }, { status: 201 })
      }),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck&deck=${deckId}`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    await waitFor(() => expect(screen.getByTestId('deck-changes')).toHaveTextContent('Changes since ccccccc'))
    expect(screen.getByTestId('deck-changes')).toHaveTextContent('1 unchanged')
    expect(screen.getByTestId('deck-changes')).toHaveTextContent('1 removed')
    expect(screen.getAllByTestId('deck-change-row').map((r) => r.textContent)).toContain('1. The change · updated: SaveAsync now retries')
    expect(screen.getByTestId('deck-previous-link')).toHaveAttribute('href', `/reviews/${runId}/decks/${oldId}`)
    expect(screen.getByTestId('deck-slide-change')).toHaveTextContent('updated')

    await userEvent.click(screen.getByTestId('deck-rebuild'))
    await waitFor(() => expect(body).toEqual({ focus: null, rebuild: true }))
  })

  test('GitHub #219: picking the release deck opens that kind lazily, and a deck over several PRs shows which pinned PR moved', async () => {
    const releaseId = '44444444-4444-4444-4444-444444444444'
    const linkedId = '55555555-5555-5555-5555-555555555555'
    const linked = { ...summary, id: linkedId, kind: 'linked', kindLabel: 'Linked change', stale: true, staleReason: 'acme/web#34 moved',
      members: [{ repo: 'acme/web', prNumber: 34, title: 'w', headSha: 'e'.repeat(40), currentHeadSha: 'f'.repeat(40), moved: true }] }
    let opened = ''
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [summary, linked], generation, state: 'ready', currentDeckId: deckId,
          kinds: [kindRow('reviewer', 'Reviewer deck', 'pr', 'ready', deckId), kindRow('release', 'Release deck', 'pr', 'none', null),
            kindRow('summary', 'Summary card', 'pr', 'none', null), kindRow('linked', 'Linked change', 'multi', 'stale', null)] })),
      http.post('/api/review-runs/:id/decks/open', ({ request }) => {
        opened = new URL(request.url).search
        return HttpResponse.json({ deck: { ...summary, id: releaseId, kind: 'release' }, cached: false, modelCalls: 1 })
      }),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json(detail)),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck&deck=${linkedId}`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    expect(screen.getByTestId('deck-member')).toHaveTextContent('acme/web#34 @ eeeeeee → fffffff')
    expect(screen.getByTestId('deck-stale')).toHaveTextContent('1 pull request moved')
    expect(screen.getByTestId('deck-multi')).toBeInTheDocument()
    expect(opened).toBe('')

    await userEvent.click(screen.getByRole('radio', { name: 'Release deck' }))
    await waitFor(() => expect(opened).toBe('?kind=release'))
  })

  // CARD-2537 (A): a pinned member of a GitHub Enterprise deck links on that host: the server sends each member's URL and the
  // reference keeps it (https, this repo and number).
  test('C2537_enterprise_deck_members_link_to_their_own_host', async () => {
    const linkedId = '66666666-6666-6666-6666-666666666666'
    const linked = { ...summary, id: linkedId, kind: 'linked', kindLabel: 'Linked change',
      members: [
        { repo: 'acme/web', prNumber: 34, title: 'w', headSha: 'e'.repeat(40), moved: false, url: 'https://ghe.example.com/acme/web/pull/34' },
        { repo: 'acme/api', prNumber: 12, title: 'a', headSha: 'c'.repeat(40), moved: false, url: 'https://ghe.example.com/acme/api/pull/12' },
      ] }
    server.use(
      http.get('/api/review-preferences', () => HttpResponse.json({ login: 'dana', deckGeneration: null })),
      http.get('/api/review-runs/:id/decks', () =>
        HttpResponse.json({ runId, deckNode: null, decks: [linked], generation, state: 'ready', currentDeckId: linkedId })),
      http.get('/api/review-runs/:id/decks/:deckId', () => HttpResponse.json({ ...detail, deck: linked })),
    )
    window.history.replaceState(null, '', `/reviews/${runId}?tab=deck&deck=${linkedId}`)
    const { queryClient } = renderWithProviders(<DeckTab runId={runId} />)
    await settleQueries(queryClient)
    await waitFor(() =>
      expect(screen.getByRole('link', { name: 'acme/web#34' })).toHaveAttribute('href', 'https://ghe.example.com/acme/web/pull/34'),
    )
    expect(screen.getByRole('link', { name: 'acme/api#12' })).toHaveAttribute('href', 'https://ghe.example.com/acme/api/pull/12')
  })

  test('a picked version replaces only its slide', () => {
    const d = { ...detail, slideVersions: [{ slide: 0, version: 1, content: card('The change', 'Old') }] } as unknown as DeckDetail
    const story = storyAtVersions(d, { 0: 1 })
    expect(story.slides.map((s) => s.title)).toEqual(['Old', 'Tests'])
    expect(storyAtVersions(d, {}).slides.map((s) => s.title)).toEqual(['First take', 'Tests'])
  })
})
