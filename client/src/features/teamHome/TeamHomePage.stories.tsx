import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { TeamFlowPane } from '../flows/TeamFlowPane'
import { MyChangesPane } from './MyChangesPane'
import { RunChangePanel } from './RunChangePanel'
import { NeedsYouList } from './NeedsYouList'
import { NOW, seeded } from './teamHomeSeed'
import { TeamHomePage } from './TeamHomePage'

/** GitHub #235: the team home at `/`, seeded so it renders with no network (data in teamHomeSeed.ts). */
const meta: Meta<typeof TeamHomePage> = {
  title: 'Pages/Team home',
  component: TeamHomePage,
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof TeamHomePage>

/** Desktop: what needs you (with stuck machines, as an operator) beside My changes and My work in flight. */
export const Desktop: Story = {}

/** Phone: the Needs you list on its own (the page puts it first, above In motion). */
export const NeedsMeOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <NeedsYouList now={NOW} />,
}

/** GitHub #236, phone: My changes, with who each change waits on and Send agent to fix. */
export const MyChangesOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <MyChangesPane now={NOW} />,
}

/** GitHub #237: the Team flow pane: changes per flow stage, the ones waiting on a person in orange, failed in red. */
export const TeamFlow: Story = {
  render: () => <TeamFlowPane />,
}

/** GitHub #236: on a review run, who built the change and the fixes sent (here one the repo rule started, still running). */
export const RunChange: Story = {
  render: () => <RunChangePanel runId="r4" now={NOW} />,
}
