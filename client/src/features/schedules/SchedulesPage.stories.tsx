import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { AGENTS, BOARDS } from '../agents/agentsSeed'
import { NIGHTLY_DETAIL, SCHEDULE_ROWS, SPEND_PREVIEW, TRIGGERS } from './schedulesSeed'
import { SchedulesPage } from './SchedulesPage'

/** Every schedule of every kind (`/schedules`): what fires when, how the last one went, and making a new one. */
const meta: Meta<typeof SchedulesPage> = {
  title: 'Pages/Schedules',
  component: SchedulesPage,
  parameters: { layout: 'fullscreen' },
  decorators: [
    (Story, { parameters }) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={[(parameters.path as string | undefined) ?? '/schedules']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof SchedulesPage>

const schedules = (list: StubRoutes[string] = { schedules: SCHEDULE_ROWS }, more: StubRoutes = {}) => () => stubApi({
  'GET /api/schedules/triggers': { triggers: TRIGGERS }, 'GET /api/schedules': list, 'GET /api/schedules/:id': NIGHTLY_DETAIL,
  'GET /api/agents': AGENTS,
  'GET /api/boards': BOARDS, 'POST /api/schedules/preview': SPEND_PREVIEW, ...more,
})

/** Six schedules, one of each kind: a refused one, a failed one and one that was turned off. */
export const EveryKind: Story = { beforeEach: schedules() }

/** Opened from a Needs me item: the failed nightly command's history, with its log and "Got it". */
export const FailedRunOpen: Story = { beforeEach: schedules(), parameters: { path: '/schedules?schedule=nightly' } }

export const Empty: Story = { beforeEach: schedules({ schedules: [] }) }

export const LoadFailed: Story = { beforeEach: schedules(status(500, { title: 'Server error', detail: 'Schedules could not be read.' })) }

async function openEditor(canvasElement: HTMLElement) {
  await userEvent.click(await within(canvasElement).findByRole('button', { name: 'New schedule' }))
  return within(await within(document.body).findByTestId('schedule-editor'))
}

/** "New schedule", as it opens: a prompt to an agent, in 30 minutes. */
export const NewSchedule: Story = {
  beforeEach: schedules(),
  play: async ({ canvasElement }) => {
    await openEditor(canvasElement)
  },
}

/** A task that runs every day: Create stays off until the spend is accepted. */
export const NewTaskWithSpend: Story = {
  beforeEach: schedules(),
  play: async ({ canvasElement }) => {
    const editor = await openEditor(canvasElement)
    await userEvent.click(editor.getByText('Delegate'))
    await userEvent.type(editor.getByRole('textbox', { name: 'Task goal' }), 'Review the open dependency updates')
    await userEvent.click(editor.getByText('Daily'))
    await userEvent.click(editor.getByRole('button', { name: 'Preview' }))
    await editor.findByTestId('schedule-preview')
  },
}

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: schedules() }
