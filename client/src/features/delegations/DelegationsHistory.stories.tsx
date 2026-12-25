import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import type { AgentTaskDetailDto, AgentTaskListEnvelopeDto, AgentTaskListSummaryDto, AgentTaskSummaryDto } from '../../api/agentTasks'
import { agentTaskKeys } from '../../api/agentTasks'
import { boardKeys } from '../../api/boards'
import { agentTaskEnvelope } from '../../test/agentTaskEnvelope'
import { DelegationsHistory } from './DelegationsHistory'
import { SETTLED_STATUSES, isSettled } from './taskVisuals'
import agentTasksFixture from '../../test/fixtures/contract/agent-tasks.json'
import agentTaskDetailFixture from '../../test/fixtures/contract/agent-task-detail.json'

const fixture = agentTasksFixture as AgentTaskListEnvelopeDto | AgentTaskSummaryDto[]
const tasks = Array.isArray(fixture) ? fixture : fixture.items
const detail = agentTaskDetailFixture as unknown as AgentTaskDetailDto
const settled = tasks.filter((task) => isSettled(task.status))
const listSummary: AgentTaskListSummaryDto = {
  active: tasks.filter((task) => task.status === 'Dispatched' || task.status === 'Working').length,
  blocked: tasks.filter((task) => task.status === 'Blocked').length,
  runs: new Set(tasks.map((task) => task.rootTaskId)).size,
  totalCostUsd: tasks.reduce((sum, task) => sum + task.costUsd, 0),
  byStatus: {},
}

const NOW = Date.parse('2026-02-03T09:14:00Z')

function withHistoryData(Story: () => React.ReactElement) {
  const client = new QueryClient({
    defaultOptions: {
      queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false },
    },
  })
  client.setQueryData(
    agentTaskKeys.list(false, { since: 'default', status: SETTLED_STATUSES }),
    agentTaskEnvelope(settled),
  )
  client.setQueryData(agentTaskKeys.summary(), listSummary)
  client.setQueryData(agentTaskKeys.detail(detail.summary.id), detail)
  client.setQueryData(boardKeys.all, [])
  return (
    <QueryClientProvider client={client}>
      <MemoryRouter><Story /></MemoryRouter>
    </QueryClientProvider>
  )
}

const meta: Meta<typeof DelegationsHistory> = {
  title: 'Delegations/History',
  component: DelegationsHistory,
  parameters: { layout: 'fullscreen', now: NOW },
  decorators: [withHistoryData],
}
export default meta

type Story = StoryObj<typeof DelegationsHistory>

/** Newest-settled first, one row per task. */
export const History: Story = {}
