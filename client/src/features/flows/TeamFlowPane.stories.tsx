import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { GUIDES, REPOS } from '../guides/guidesSeed'
import { BUSY_TEAM_FLOW } from './changeSeed'
import { TeamFlowPane } from './TeamFlowPane'

/** The home page's Team flow pane: changes per stage, and where they wait on a person. A normal week is in Pages/Team home. */
const meta: Meta<typeof TeamFlowPane> = {
  title: 'Flows/Team flow',
  parameters: { layout: 'fullscreen' },
  component: TeamFlowPane,
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <div style={{ maxWidth: 820 }}>
            <Story />
          </div>
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof TeamFlowPane>

const guides = { guides: GUIDES, repos: REPOS.filter((r) => r.flows === 'declared'), canSeeRepos: true, yourRepos: [] }
const flow = (answer: StubRoutes[string]) => () => stubApi({ 'GET /api/team-flow': answer, 'GET /api/guides': guides })

/** Five flows and 61 changes: the queue at Architecture and Code review should be what you see first. */
export const Busy: Story = { beforeEach: flow(BUSY_TEAM_FLOW) }

/** Nothing in flight. */
export const Empty: Story = { beforeEach: flow({ ...BUSY_TEAM_FLOW, flows: [], changes: 0, waitingOnPerson: 0, repos: [], teams: [] }) }

/** The server did not answer. */
export const LoadFailed: Story = { beforeEach: flow(status(500)) }

export const BusyOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: flow(BUSY_TEAM_FLOW) }
