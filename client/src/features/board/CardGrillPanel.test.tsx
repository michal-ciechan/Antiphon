import { HttpResponse, http } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderWithProviders, screen, userEvent, waitFor } from '../../test/utils'
import { server } from '../../test/mocks/server'
import { CardGrillPanel } from './CardGrillPanel'

const session = {
  id: 's-1', cardId: 'card-1', topic: 'Draft storage', owner: 'agent-bot', decider: 'carol', people: ['alice', 'bob'],
  questions: 2, open: 1, answered: 1, disputed: 1, handled: 2, lastSeq: 2, queued: 0, finished: false,
  upstreamCommit: 'fc0de40', createdAt: '2026-12-07T12:00:00Z', pageUrl: '/api/cards/card-1/grill/s-1/page',
}

describe('CardGrillPanel', () => {
  it('shows each person answer, highlights the disagreement, settles it and accepts a proposed change', async () => {
    const settled: unknown[] = []
    const accepted: string[] = []
    server.use(
      http.get('/api/cards/card-1/grill', () => HttpResponse.json([session])),
      http.get('/api/cards/card-1/grill/s-1', () =>
        HttpResponse.json({
          session, agentAttached: false, skillUrl: '/api/card-grill/skill', pages: [],
          proposals: [],
          questions: [
            {
              id: 'q1', title: 'Where do drafts live?', status: 'reopened', round: 1, kind: null, decisionLabel: null, settledBy: null,
              disputed: true, removed: null, history: [], thread: [],
              answers: [
                { by: 'alice', at: '2026-12-07T12:00:00Z', label: 'A: Postgres', note: null, kind: 'answer' },
                { by: 'bob', at: '2026-12-07T12:01:00Z', label: 'B: Files', note: 'diffs', kind: 'answer' },
              ],
            },
            {
              id: 'q3', title: 'Who may edit?', status: 'answered', round: 1, kind: null, decisionLabel: 'A: Owner', settledBy: 'alice',
              disputed: false, removed: null, history: [], thread: [],
              answers: [{ by: 'alice', at: '2026-12-07T12:00:00Z', label: 'A: Owner', note: null, kind: 'answer' }],
            },
          ],
        }),
      ),
      http.get('/api/cards/card-1/decisions', () => HttpResponse.json({ markdown: '## Decisions\n- **q3 Who may edit?**: A: Owner.', items: [] })),
      http.get('/api/cards/card-1/proposals', () =>
        HttpResponse.json([
          {
            id: 'p-1', cardId: 'card-1', sessionId: 's-1', status: 'proposed', checkpoint: 'final', proposedTitle: null, baseDescription: 'Body',
            proposedDescription: 'Body\nDrafts live in files.', diff: ' Body\n+Drafts live in files.\n', added: 1, removed: 0, stale: false,
            reason: 'From the grill', proposedBy: 'agent-bot', createdAt: '2026-12-07T12:05:00Z', resolvedBy: null, revisionNumber: null,
          },
        ]),
      ),
      http.post('/api/cards/card-1/grill/s-1/questions/q1/settle', async ({ request }) => {
        settled.push(await request.json())
        return HttpResponse.json({})
      }),
      http.post('/api/cards/card-1/proposals/p-1/accept', () => {
        accepted.push('p-1')
        return HttpResponse.json({})
      }),
    )

    renderWithProviders(<CardGrillPanel cardId="card-1" />)

    expect(await screen.findByTestId('grill-disputed-q1')).toHaveTextContent('answers differ')
    expect(screen.getByTestId('grill-answer-q1-alice')).toHaveTextContent('alice: A: Postgres')
    expect(screen.getByTestId('grill-answer-q1-bob')).toHaveTextContent('bob: B: Files')
    expect(screen.queryByTestId('grill-disputed-q3')).toBeNull()
    expect(screen.getByText('Decision:', { exact: false })).toBeInTheDocument()
    expect(screen.getByTestId('card-grill-disputed-count')).toHaveTextContent('1 disputed')
    expect(await screen.findByTestId('card-decisions')).toHaveTextContent('Who may edit?')

    await userEvent.click(screen.getByRole('button', { name: 'B: Files' }))
    await waitFor(() => expect(settled).toEqual([{ option: 'B', reason: "Settled on bob's answer" }]))

    expect(await screen.findByText('+Drafts live in files.', { exact: false })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Accept' }))
    await waitFor(() => expect(accepted).toEqual(['p-1']))
  })
})
