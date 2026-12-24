import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { expect, userEvent, within } from 'storybook/test'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { NEVER, status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { BUSY_ITEMS, needsMe, STORY_NOW } from './needsMeSeed'
import { NeedsYouList } from './NeedsYouList'
import { NOW } from '../agents/agentsSeed'
import { LENS_STORAGE_KEY } from './needsMeVisuals'
import { veryBusyRoutes } from './needsYouSeed'

/** The list of what needs you on its own, for the days the home page's story does not show: a full one, an empty one, and when it cannot load. */
const meta: Meta<typeof NeedsYouList> = {
  title: 'Home/Needs you',
  parameters: { layout: 'fullscreen' },
  component: NeedsYouList,
  args: { now: STORY_NOW },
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

type Story = StoryObj<typeof NeedsYouList>

function answers(needs: StubRoutes[string], more: StubRoutes = {}) {
  return () => {
    window.localStorage.removeItem(LENS_STORAGE_KEY)
    return stubApi({ ...PEOPLE_ROUTES, 'GET /api/needs-me': needs, 'GET /api/push/config': { enabled: false, publicKey: null }, ...more })
  }
}

/** Nine things of nine kinds, two of them late, with the operator's Fleet group below. */
export const Busy: Story = { beforeEach: answers(needsMe(BUSY_ITEMS, true)) }

/** Nothing waits: says what will show up here. */
export const Empty: Story = { beforeEach: answers(needsMe([])) }

/** The list could not be read. */
export const LoadFailed: Story = { beforeEach: answers(status(503, { title: 'Service unavailable',
  detail: 'The database is restarting. Try again in a minute.' })) }

export const Loading: Story = { beforeEach: answers(NEVER) }

/** Someone else took the gate first: the action is refused, and only a toast says so. */
export const ActionRefused: Story = {
  beforeEach: answers(needsMe(BUSY_ITEMS.slice(2, 4)), {
    'POST /api/review-gates/:id/assign': status(409, { title: 'Conflict', detail: 'Dana Ruiz took this gate 2 minutes ago.' }),
    'GET /api/needs-me/count': { count: 2, fleetCount: 0, ids: [], newest: [] },
  }),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByRole('button', { name: 'Take' }))
    await expect(await within(document.body).findByText(/Dana Ruiz took this gate/)).toBeInTheDocument()
  },
}

export const BusyOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: answers(needsMe(BUSY_ITEMS, true)) }

/** Forty things after a day off: reviews, fixes, questions with options, card decisions, the team's, machines and notes. */
export const VeryBusy: Story = { args: { now: NOW }, beforeEach: answers(null, veryBusyRoutes()) }

export const VeryBusyOnPhone: Story = { ...VeryBusy, globals: { viewport: { value: 'iphone12' } } }
