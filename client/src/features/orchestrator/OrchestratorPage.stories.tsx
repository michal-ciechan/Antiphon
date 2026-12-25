import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { OrchestratorPage } from './OrchestratorPage'
import { ATTENTION, COLUMNS, DECISION, IDLE_STATE, ORCHESTRATOR_NOW, ORCHESTRATOR_ROUTES } from './orchestratorSeed'

/** The Orchestrator page whole, tab by tab (`/orchestrator?tab=`). Single panels are under Orchestrator/ and Delegations/. */
const meta: Meta<typeof OrchestratorPage> = {
  title: 'Pages/Orchestrator',
  component: OrchestratorPage,
  parameters: { layout: 'fullscreen' },
  decorators: [
    (Story, { parameters }) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={[`/orchestrator?tab=${parameters.tab as string}`]}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof OrchestratorPage>

/** The fixtures' instants are fixed, so the clock is held at their moment and given back when the story ends. */
const tab = (name: string, more: StubRoutes = {}): Story => ({
  parameters: { tab: name },
  beforeEach: () => {
    const clock = Date.now
    Date.now = () => ORCHESTRATOR_NOW
    const restore = stubApi({ ...PEOPLE_ROUTES, ...ORCHESTRATOR_ROUTES, ...more })
    return () => {
      restore()
      Date.now = clock
    }
  },
})

/** What the page opens on: keep-six, running sessions, the retry queue and the backlog. */
export const Cards: Story = tab('cards')

/** Paused, with nothing running and an empty backlog. */
export const CardsPausedAndEmpty: Story = tab('cards', {
  'GET /api/orchestrator/state': IDLE_STATE, 'GET /api/orchestrators/keep-six': [], 'GET /api/cards': { cards: [], truncated: false },
  'GET /api/attention': { ...ATTENTION, items: [], kindCounts: [] },
})

/** The orchestrator's state cannot be read. */
export const CardsLoadFailed: Story = tab('cards', { 'GET /api/orchestrator/state': status(500, { title: 'Server error' }) })

export const Delegations: Story = tab('delegations')

/** Hosts (server2 is over its budget) above the stages. */
export const Pipeline: Story = tab('pipeline')

export const History: Story = tab('history')

/** What is stuck, under the model holds and the routing summary. */
export const NeedsAttention: Story = tab('attention')

/** One question for a person, with its whole text and the move that answers it. */
export const Decisions: Story = tab('decisions', { 'GET /api/attention': DECISION, 'GET /api/boards/:id/columns': COLUMNS })

export const CardsOnPhone: Story = { ...tab('cards'), globals: { viewport: { value: 'iphone12' } } }
export const NeedsAttentionOnPhone: Story = { ...tab('attention'), globals: { viewport: { value: 'iphone12' } } }
