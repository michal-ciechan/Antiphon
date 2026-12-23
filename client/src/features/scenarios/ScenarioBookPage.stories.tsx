import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { status, stubApi, type StubRoutes } from '../../stories/support/stubApi'
import { BOOK, bookRun, NO_BOOK } from './scenarioBookSeed'
import { ScenarioBookPage } from './ScenarioBookPage'

/** The scenario book (`/scenarios`): each job's steps with a screenshot per width and its simple and obvious scores. */
const meta: Meta<typeof ScenarioBookPage> = {
  title: 'Pages/Scenario book',
  parameters: { layout: 'fullscreen' },
  component: ScenarioBookPage,
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter initialEntries={['/scenarios']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof ScenarioBookPage>

const book = (answer: StubRoutes[string]) => () => stubApi({ ...PEOPLE_ROUTES, 'GET /api/scenarios': answer })

/** Two jobs: good and poor scores, a layout problem on the phone, a person's own score, and a step that did not render. */
export const Book: Story = { beforeEach: book(BOOK) }

/** A newer book is being made; the last one stays below. */
export const MakingANewOne: Story = {
  beforeEach: book({ ...BOOK, jobs: BOOK.jobs.slice(1), pending: bookRun({ id: 'book-8', status: 'running', headSha: '51be0c77a9d2ff10',
    finishedAt: null }) }),
}

/** The newest book failed to build. */
export const NewestFailed: Story = {
  beforeEach: book({ ...BOOK, jobs: BOOK.jobs.slice(1), pending: bookRun({ id: 'book-8', status: 'failed',
    reason: 'storybook build exited 1 in client', headSha: '51be0c77a9d2ff10' }) }),
}

/** No repo has a book: how to get one. */
export const NoBookYet: Story = { beforeEach: book(NO_BOOK) }

export const LoadFailed: Story = { beforeEach: book(status(500, { title: 'Server error', detail: 'The screens store did not answer.' })) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: book(BOOK) }
