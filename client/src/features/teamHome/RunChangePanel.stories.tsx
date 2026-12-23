import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { expect, userEvent, within } from 'storybook/test'
import { storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { STRIPS } from '../flows/changeSeed'
import { CLEAN_CHANGE, FAILED_CHECK_CHANGE, STORY_NOW } from './needsMeSeed'
import { RunChangePanel } from './RunChangePanel'

/** On a review run: who built the change, the fixes sent so far, and "Send agent to fix". A fix that is running is in Pages/Team home. */
const meta: Meta<typeof RunChangePanel> = {
  title: 'Home/Run change',
  parameters: { layout: 'fullscreen' },
  component: RunChangePanel,
  args: { runId: 'run-612', now: STORY_NOW },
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

type Story = StoryObj<typeof RunChangePanel>

const change = (answer: StubRoutes[string], more: StubRoutes = {}) => () => stubApi({ 'GET /api/review-runs/:id/change': answer, ...more })

/** Two checks still fail after the automatic fix failed too: a person has to send an agent again or fix it themselves. */
export const CheckFailed: Story = { beforeEach: change({ ...FAILED_CHECK_CHANGE, strip: STRIPS[2].strip }) }

/** An agent built it and there is nothing to fix: the button is off, with the reason on hover. */
export const NothingToFix: Story = { beforeEach: change({ ...CLEAN_CHANGE, strip: STRIPS[1].strip }) }

/** Sending an agent is refused because none is free. */
export const SendRefused: Story = {
  beforeEach: change(FAILED_CHECK_CHANGE, {
    'POST /api/review-runs/:id/fix': status(409,
      { title: 'Conflict', detail: 'Every agent slot for lumen/payments-api is in use. Try again when one finishes.' }),
    'GET /api/needs-me': { items: [] }, 'GET /api/my-changes': { items: [] },
  }),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Send agent to fix' }))
    await expect(await within(document.body).findByText(/Every agent slot/)).toBeInTheDocument()
  },
}
