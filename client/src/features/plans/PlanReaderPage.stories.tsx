import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { planKeys } from '../../api/plans'
import { CONTENT, PLAN } from './planSeed'
import { PlanReaderPage } from './PlanReaderPage'

/**
 * GitHub #240: the plan reader (`/plans`). No contract scenario captures `/api/plans` (it reads the server's own checkout), so the
 * catalog and the plan are typed seeds in planSeed.ts, in the shape PlanReaderPage.test.tsx pins.
 */
function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(planKeys.catalog(null), { root: 'C:/src/payments-api', rootResolved: true, generatedAt: '2026-12-10T09:00:00Z', plans: [PLAN] })
  client.setQueryData(planKeys.content(null, PLAN.relativePath, null), { plan: PLAN, content: CONTENT })
  return client
}

const reader = `/plans?file=${encodeURIComponent(PLAN.relativePath)}`

const meta: Meta = {
  title: 'Pages/Plan reader',
  parameters: { layout: 'padded' },
}
export default meta

type Story = StoryObj

const at = (path: string) => (
  <QueryClientProvider client={seeded()}>
    <MemoryRouter initialEntries={[path]}>
      <PlanReaderPage />
    </MemoryRouter>
  </QueryClientProvider>
)

/** The catalog of plans and specs. */
export const Catalog: Story = { render: () => at('/plans') }

/** One plan, read section by section (the table of contents is the landing view). */
export const Reader: Story = { render: () => at(reader) }

/** The plan on a phone. */
export const ReaderOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => at(reader) }
