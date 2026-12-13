import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { boardKeys, type BoardColumnDto, type BoardDetailDto, type BoardSummaryDto } from '../../api/boards'
import { BoardPage } from './BoardPage'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts) against the
// real backend: one board with four cards (needs decision, in progress, review, done).
import boardFixture from '../../test/fixtures/contract/board-detail.json'
import columnsFixture from '../../test/fixtures/contract/board-columns.json'
import boardsFixture from '../../test/fixtures/contract/boards-page.json'

const board = boardFixture as unknown as BoardDetailDto
const firstCard = board.columns.flatMap((column) => column.cards)[0]

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(boardKeys.all, boardsFixture as unknown as BoardSummaryDto[])
  client.setQueryData(boardKeys.detailSummary(board.id), board)
  client.setQueryData(boardKeys.columns(board.id), columnsFixture as unknown as BoardColumnDto[])
  return client
}

const at = (path: string) => (
  <QueryClientProvider client={seeded()}>
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/boards/:id" element={<BoardPage />} />
      </Routes>
    </MemoryRouter>
  </QueryClientProvider>
)

/** GitHub #240: a board (`/boards/:id`) and its card modal, seeded from the board contract fixtures. */
const meta: Meta = {
  title: 'Pages/Board',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

/** The board's columns with its four cards. */
export const Board: Story = { render: () => at(`/boards/${board.id}`) }

/** A card opened in the modal (`?card=`). */
export const CardModal: Story = { render: () => at(`/boards/${board.id}?card=${firstCard?.id ?? ''}`) }

/** The board on a phone. */
export const BoardOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => at(`/boards/${board.id}`) }
