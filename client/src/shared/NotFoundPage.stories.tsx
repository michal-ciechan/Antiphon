import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { AgentsPage } from '../features/agents/AgentsPage'
import { LEAD, agentRoutes, session, storyApi } from '../features/agents/agentsSeed'
import { SessionTranscriptPanel } from '../features/agents/SessionTranscriptPanel'
import { CHROME_ROUTES, storyClient } from './chromeSeed'
import { Layout } from './Layout'
import { NotFoundPage } from './NotFoundPage'
import { useSuggestion } from './suggestions'

/** The app's routes in small, with the same rule for an unknown address as App.tsx. */
function SmallApp({ path }: { path: string }) {
  const sayNotFound = useSuggestion('dead-links')
  return (
    <QueryClientProvider client={storyClient()}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route element={<Layout />}>
            <Route index element={<SessionTranscriptPanel sessionId={session(1).id} initialEntries={[]} liveStatus="Running"
              transcriptBinding="unbound" agentId={LEAD.id} />} />
            <Route path="agents" element={<AgentsPage />} />
            {sayNotFound && <Route path="*" element={<NotFoundPage />} />}
          </Route>
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>
  )
}

/** Where a link the app does not know ends up. */
const meta: Meta = {
  title: 'Shell/Unknown address',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => storyApi({ ...CHROME_ROUTES, ...agentRoutes() }),
}
export default meta

type Story = StoryObj

/** An old or mistyped link. */
export const UnknownAddress: Story = { render: () => <SmallApp path="/session/5e551000?tab=log" /> }

/** "See incidents" was pressed on a session whose transcript cannot be read. */
export const SeeIncidents: Story = {
  render: () => <SmallApp path="/" />,
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('link', { name: 'See incidents.' }))
  },
}
