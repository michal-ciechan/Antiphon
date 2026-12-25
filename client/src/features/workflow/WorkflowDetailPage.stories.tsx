import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import type { WorkflowDetailDto } from '../../api/workflows'
import { WorkflowDetailPage } from './WorkflowDetailPage'
// CONTRACT fixture: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts) against the real
// backend: a workflow waiting at its human review gate after plan and build.
import workflowFixture from '../../test/fixtures/contract/workflow-detail.json'

const workflow = workflowFixture as unknown as WorkflowDetailDto

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(['workflow', workflow.id], workflow)
  return client
}

const page = () => (
  <QueryClientProvider client={seeded()}>
    <MemoryRouter initialEntries={[`/workflow/${workflow.id}`]}>
      <Routes>
        <Route path="/workflow/:id" element={<WorkflowDetailPage />} />
      </Routes>
    </MemoryRouter>
  </QueryClientProvider>
)

/** GitHub #240: a workflow (`/workflow/:id`), seeded from the workflow-detail contract fixture. */
const meta: Meta = {
  title: 'Pages/Workflow detail',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

export const AtTheGate: Story = { render: page }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: page }
