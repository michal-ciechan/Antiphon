import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { boardKeys, type BoardColumnDto } from '../../api/boards'
import { cardThreadKeys, type CardThreadDto } from '../../api/cardThread'
import { CardThreadPage } from './CardThreadPage'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts) against the
// real backend: the thread of a card that needs a decision, and its board's columns.
import columnsFixture from '../../test/fixtures/contract/board-columns.json'
import threadFixture from '../../test/fixtures/contract/card-thread.json'

const thread = threadFixture as unknown as CardThreadDto
const identifier = thread.card.identifier

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(cardThreadKeys.byId(identifier), thread)
  client.setQueryData(boardKeys.columns(thread.card.boardId), columnsFixture as unknown as BoardColumnDto[])
  return client
}

const page = () => (
  <QueryClientProvider client={seeded()}>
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

export const Desktop: Story = { render: page }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: page }
