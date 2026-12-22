import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { status, stubApi } from '../../stories/support/stubApi'
import { CHANGE, CHANGE_NOW, UNSURE_CHANGE } from './changeSeed'
import { ChangeView, ChangeViewerPage } from './ChangeViewerPage'
import { VIEW } from './screensSeed'

/** The change page (`/changes?repo=&pr=`): one pull request's stages, how its flow was picked, and the architecture and UI decisions. */
const meta: Meta<typeof ChangeViewerPage> = {
  title: 'Pages/Change',
  parameters: { layout: 'fullscreen' },
  component: ChangeViewerPage,
  beforeEach: () => stubApi({
    ...PEOPLE_ROUTES,
    'GET /api/screens': { ...VIEW, repo: 'lumen/payments-api', prNumber: 612 },
    'GET /api/changes/view': status(404, { title: 'No change for lumen/payments-api#9999' }),
  }),
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={['/changes?repo=lumen/payments-api&pr=9999']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof ChangeViewerPage>

/** An architect who may approve: the decision sits third, under the strip and how the flow was picked. */
export const WaitingOnMyApproval: Story = { render: () => <ChangeView data={CHANGE} now={CHANGE_NOW} /> }

/** The same change for someone who can only watch: who has to approve, and what was said so far. */
export const WaitingOnSomeoneElse: Story = {
  render: () => <ChangeView data={{ ...CHANGE, architectureGate: { ...CHANGE.architectureGate!,
    viewerCanApprove: false } }} now={CHANGE_NOW} />,
}

/** The flow was a guess, two flow files are broken, and the advisory UI stage asks for a look. */
export const UnsureFlow: Story = { render: () => <ChangeView data={UNSURE_CHANGE} now={CHANGE_NOW} /> }

/** The Screens tab: before and after screenshots with a flagged overlap. */
export const ScreensTab: Story = { render: () => <ChangeView data={CHANGE} now={CHANGE_NOW} initialTab="screens" /> }

/** A pull request opened a moment ago: no flow, so nothing to decide yet. */
export const NoFlowYet: Story = {
  render: () => <ChangeView data={{ ...CHANGE, strip: null, flow: null, architecture: [], architectureGate: null,
    planPath: null }} now={CHANGE_NOW} />,
}

/** A link to a change that is not there. */
export const NotFound: Story = {}

export const OnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <ChangeView data={CHANGE} now={CHANGE_NOW} />,
}
