import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { Text } from '@mantine/core'
import { MemoryRouter, Route, Routes } from 'react-router'
import { userEvent, within } from 'storybook/test'
import { agentKeys } from '../../api/agents'
import { agentTaskKeys, type AgentTaskListEnvelopeDto, type AgentTaskPipelineDto } from '../../api/agentTasks'
import { attentionKeys, type AttentionDto } from '../../api/attention'
import { boardKeys, type CardListDto } from '../../api/boards'
import { homeTaskKeys, type HomeTasksDto } from '../../api/homeTasks'
import { planKeys } from '../../api/plans'
import { CHROME_ROUTES, storyClient } from '../../shared/chromeSeed'
import { Layout } from '../../shared/Layout'
import { useConnectionStore } from '../../stores/connectionStore'
import { storyApi } from '../agents/agentsSeed'
import { currentReviewApiMode, forceReviewApiMode } from '../review/reviewApi'
import { COCKPIT_ROUTES, keyOfJob } from './cockpit/cockpitSeed'
import { AWAY_LAST_SEEN_KEY } from './awayDelta'
import { HomePage } from './HomePage'
import { MobileHomePage } from './MobileHomePage'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests against the real backend.
import agentTasksFixture from '../../test/fixtures/contract/agent-tasks.json'
import attentionFixture from '../../test/fixtures/contract/attention.json'
import cardsFixture from '../../test/fixtures/contract/cards-backlog.json'
import homeTasksFixture from '../../test/fixtures/contract/home-tasks.json'
import pipelineFixture from '../../test/fixtures/contract/pipeline.json'

/**
 * GitHub #240: Home (`/cockpit`) and the mobile home, seeded from contract fixtures (the repo's no-MSW convention): the agent tasks,
 * the home tasks rail, the pipeline, the attention rows and the recent cards. No agent is registered and no plan catalog resolves, so
 * those panes show their empty states rather than invented rows.
 */
// The fixtures' instants are fixed; pin the clock to them (one story per page load, as TasksSection's stories do).
const NOW = Date.parse('2026-02-03T09:14:00Z')

function seeded(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  const tasks = agentTasksFixture as unknown as AgentTaskListEnvelopeDto
  client.setQueryData(agentKeys.all, [])
  client.setQueryData(agentTaskKeys.list(false, { since: 'default' }), tasks)
  client.setQueryData(agentTaskKeys.list(false, {}), tasks)
  client.setQueryData(homeTaskKeys.list, homeTasksFixture as HomeTasksDto)
  client.setQueryData(agentTaskKeys.pipeline(), pipelineFixture as AgentTaskPipelineDto)
  client.setQueryData(attentionKeys.all, attentionFixture as unknown as AttentionDto)
  client.setQueryData(boardKeys.cardsFor({ updatedSince: new Date(NOW - 24 * 60 * 60 * 1000).toISOString() }), cardsFixture as unknown as CardListDto)
  client.setQueryData(planKeys.catalog(null), { root: '', rootResolved: false, generatedAt: new Date(NOW).toISOString(), plans: [] })
  return client
}

const meta: Meta = {
  title: 'Pages/Home',
  parameters: { layout: 'fullscreen', now: NOW },
  beforeEach: () => {
    // The mobile home's "while you were away" window starts from the last visit; start fresh so its card query is the seeded one.
    window.localStorage.removeItem(AWAY_LAST_SEEN_KEY)
  },
  decorators: [
    (Story, { parameters }) => (
      <QueryClientProvider client={seeded()}>
        <MemoryRouter initialEntries={[(parameters.path as string | undefined) ?? '/cockpit']}>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj

/** The desktop workspace: projects, the tasks rail and the delegate box. */
export const Desktop: Story = { render: () => <HomePage /> }

/** The mobile home at phone width: the glance (blocked, broken, to review), in motion, and what changed while away. */
export const MobileHome: Story = {
  globals: { viewport: { value: 'iphone12' } },
  render: () => <MobileHomePage />,
}

/** A busy afternoon inside the app's own frame: 13 agents and 18 jobs in every state, with nothing chosen yet. */
export const Busy: Story = busy('/cockpit')

/** The same afternoon with a running job chosen. */
export const BusyJobChosen: Story = busy(`/cockpit?job=${encodeURIComponent(keyOfJob(2))}`)

/** The same afternoon with a job chosen that asked a question. */
export const BusyQuestionChosen: Story = busy(`/cockpit?job=${encodeURIComponent(keyOfJob(3))}`)

/** The same afternoon with a file of the chosen job open. */
export const BusyFileOpen: Story = {
  ...busy(`/cockpit?job=${encodeURIComponent(keyOfJob(2))}`),
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByText('README.md', {}, { timeout: 5_000 }))
  },
}

/** A question on a phone. Today's phone page has no place for a chosen job, so it shows its list. */
export const BusyQuestionOnPhone: Story = { ...BusyQuestionChosen, globals: { viewport: { value: 'iphone12' } } }

/** The busy afternoon on a phone. */
export const BusyOnPhone: Story = { ...busy('/cockpit'), globals: { viewport: { value: 'iphone12' } } }

function busy(path: string): Story {
  return {
    parameters: { now: undefined, path },
    beforeEach: () => {
      // Only what these screens remember: this browser also holds the reader's answers to the suggestions.
      for (const key of Object.keys(window.localStorage)) if (/^antiphon-(home|cockpit|menu|mobile)-/.test(key)) window.localStorage.removeItem(key)
      const mode = currentReviewApiMode()
      forceReviewApiMode('http')
      useConnectionStore.getState().setStatus('connected')
      const restore = storyApi({ ...COCKPIT_ROUTES, ...CHROME_ROUTES, ...COCKPIT_ROUTES })
      return () => {
        restore()
        forceReviewApiMode(mode)
      }
    },
    render: (_, { globals }) => (
      <div style={{ margin: globals.bare === 'on' ? 0 : '-2rem' }}>
        <QueryClientProvider client={storyClient()}>
          <Routes>
            <Route element={<Layout />}>
              <Route path="/cockpit" element={<HomePage />} />
              <Route path="*" element={<Text c="dimmed">Another page</Text>} />
            </Route>
          </Routes>
        </QueryClientProvider>
      </div>
    ),
  }
}
