import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { attentionKeys, type AttentionDto } from '../../api/attention'
import { AttentionPage } from './AttentionPage'
// CONTRACT fixture: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts)
// against the real backend: an agent task blocked on a question and one that failed.
import attentionFixture from '../../test/fixtures/contract/attention.json'

const attention = attentionFixture as unknown as AttentionDto

// The fixture's instants are fixed; pin the clock to them so ages read in minutes, not months (one story per page load).
const NOW = Date.parse('2026-02-03T09:40:00Z')

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(attentionKeys.all, attention)
  return client
}

/** GitHub #240: the Attention page (`/attention`), seeded from the attention contract fixture. */
const meta: Meta<typeof AttentionPage> = {
  title: 'Pages/Attention',
  component: AttentionPage,
  parameters: { layout: 'padded', now: NOW },
  decorators: [
    (Story) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter initialEntries={['/attention']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof AttentionPage>

/** A blocked question and a failed task, each with its actions. */
export const Desktop: Story = {}

/** Phone: the same list stacked. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } } }
