import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { screen, userEvent, within } from 'storybook/test'
import { boardKeys, type BoardColumnDto } from '../../api/boards'
import { cardThreadKeys, type CardThreadDto } from '../../api/cardThread'
import { status, stubApi } from '../../stories/support/stubApi'
import { CardThreadPage } from './CardThreadPage'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts) against the
// real backend: the thread of a card that needs a decision, and its board's columns.
import columnsFixture from '../../test/fixtures/contract/board-columns.json'
import threadFixture from '../../test/fixtures/contract/card-thread.json'

const thread = threadFixture as unknown as CardThreadDto
const identifier = thread.card.identifier

function seeded(shown = thread): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(cardThreadKeys.byId(identifier), shown)
  client.setQueryData(boardKeys.columns(thread.card.boardId), columnsFixture as unknown as BoardColumnDto[])
  return client
}

const page = (shown = thread) => (
  <QueryClientProvider client={seeded(shown)}>
    <MemoryRouter initialEntries={[`/thread/${identifier}`]}>
      <Routes>
        <Route path="/thread/:cardId" element={<CardThreadPage />} />
      </Routes>
    </MemoryRouter>
  </QueryClientProvider>
)

/** GitHub #240: a card's thread (`/thread/:cardId`), seeded from the card-thread contract fixture. */
const meta: Meta = {
  title: 'Pages/Thread',
  parameters: { layout: 'padded' },
}
export default meta

type Story = StoryObj

export const Desktop: Story = { render: () => page() }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => page() }

const withPlan: CardThreadDto = {
  ...thread,
  plans: [{
    subject: true,
    plan: {
      relativePath: 'plans/2026-12-20-ledger-writer-split.md', fileName: '2026-12-20-ledger-writer-split.md', kind: 'Plan',
      title: 'Split the ledger writer', date: '2026-12-20', status: 'Waiting for approval', cards: [identifier], mentionedCards: [],
      sizeBytes: 6_200, modifiedAt: '2026-12-20T15:00:00Z',
    },
  }],
}

/** Approve on a plan, with a reason typed over the usual one, and the server refuses. */
export const ApproveRefused: Story = {
  render: () => page(withPlan),
  beforeEach: () => stubApi({
    'PATCH /api/cards/:id': status(409, { title: 'Conflict', detail: 'Somebody else changed this card a moment ago.' }),
    'GET /api/cards/:id/thread': withPlan, 'GET /api/boards/:id/columns': columnsFixture, 'GET /api/people': [],
  }),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByTestId('thread-approve-plan'))
    const reason = await screen.findByRole('textbox', { name: 'Reason' })
    await userEvent.clear(reason)
    await userEvent.type(reason, 'Approved if the backfill runs before the switch.')
    await userEvent.click(screen.getByRole('button', { name: 'Move' }))
  },
}
