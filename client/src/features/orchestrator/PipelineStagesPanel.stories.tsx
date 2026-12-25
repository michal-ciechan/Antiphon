import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { agentTaskKeys, type AgentTaskPipelineDto } from '../../api/agentTasks'
import { PipelineStagesPanel } from './PipelineStagesPanel'
import pipelineFixture from '../../test/fixtures/contract/pipeline.json'
import { BUSY_NIGHT, BUSY_NIGHT_DONE, BUSY_NIGHT_NOW } from './pipelineBusyNight'

const pipeline = pipelineFixture as AgentTaskPipelineDto

function calmPipeline(dto: AgentTaskPipelineDto): AgentTaskPipelineDto {
  return {
    ...dto,
    inFlightAgainstCap: 0,
    investigateBacklog: { total: 0, items: [] },
    stages: dto.stages.map((stage) => ({
      ...stage,
      inFlightCount: 0,
      atOrAboveRecommendation: false,
      inFlight: [],
      queued: [],
      blocked: [],
      ready: [],
    })),
  }
}

// The fixture's instants are fixed, and elapsed / ago are measured against the clock, so without
// pinning "now" every screenshot would show months of drift. `now` below pins it.
const NOW = Date.parse('2026-02-03T09:14:00Z')

function withPipeline(data: AgentTaskPipelineDto) {
  return function Decorator(Story: () => React.ReactElement) {
    const client = new QueryClient({
      defaultOptions: {
        queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false },
      },
    })
    client.setQueryData(agentTaskKeys.pipeline(), data)
    return (
      <QueryClientProvider client={client}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    )
  }
}

const meta: Meta<typeof PipelineStagesPanel> = {
  title: 'Orchestrator/Pipeline stages',
  component: PipelineStagesPanel,
  parameters: { layout: 'padded', now: NOW },
}
export default meta

type Story = StoryObj<typeof PipelineStagesPanel>

/** Docs in flight, Docs queued behind the lease, Deploy blocked, CARD-0031 ready. */
export const Live: Story = {
  decorators: [withPipeline(pipeline)],
  render: () => (
    <Box maw={390} mx="auto">
      <PipelineStagesPanel />
    </Box>
  ),
  globals: { viewport: { value: 'iphone12' } },
}

/** The same contract DTO with every collection emptied — calm is a designed state. */
export const Calm: Story = {
  decorators: [withPipeline(calmPipeline(pipeline))],
  render: () => (
    <Box maw={390} mx="auto">
      <PipelineStagesPanel />
    </Box>
  ),
  globals: { viewport: { value: 'iphone12' } },
}

/** A fresh Backlog queue without a delegated task yet. */
export const CandidatesOnly: Story = {
  decorators: [withPipeline({
    ...calmPipeline(pipeline),
    investigateBacklog: pipeline.investigateBacklog,
  })],
  render: () => (
    <Box maw={390} mx="auto">
      <PipelineStagesPanel />
    </Box>
  ),
  globals: { viewport: { value: 'iphone12' } },
}

/**
 * CARD-2733: a busy night, 25 tasks over six stages, one blocked. The suggestions in
 * Suggestions / Pipeline show this story before and after. The done numbers are story data.
 */
export const BusyNight: Story = {
  decorators: [withPipeline(BUSY_NIGHT)],
  parameters: { now: BUSY_NIGHT_NOW },
  render: () => (
    <Box maw={390} mx="auto">
      <PipelineStagesPanel doneCards={BUSY_NIGHT_DONE} />
    </Box>
  ),
  globals: { viewport: { value: 'iphone12' } },
}

/** The same night at desktop width: the list keeps its one centred column. */
export const BusyNightDesktop: Story = {
  decorators: [withPipeline(BUSY_NIGHT)],
  parameters: { now: BUSY_NIGHT_NOW },
  render: () => <PipelineStagesPanel doneCards={BUSY_NIGHT_DONE} />,
}
