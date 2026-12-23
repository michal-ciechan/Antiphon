import { Box, Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { status, stubApi } from '../../stories/support/stubApi'
import { ArtifactDiffViewer } from '../artifact/ArtifactDiffViewer'
import { GateActionBar } from '../gate/GateActionBar'
import { AuditDetailView } from './AuditDetailView'
import { BranchDiffViewer } from './BranchDiffViewer'
import { CascadeDecisionCard } from './CascadeDecisionCard'
import { ConversationTimeline } from './ConversationTimeline'
import { GateView } from './GateView'
import { StagePipeline } from './StagePipeline'
import {
  AFFECTED, BRANCH_DIFF, FAILED_STAGES, LLM_RECORD, LONG_STAGES, MESSAGES, PLAN_V2, PLAN_V3, STAGES, TOOL_RECORD, VERSIONS, WORKFLOW_ID,
} from './workflowSeed'
import { WorkflowOutputsTab } from './WorkflowOutputsTab'

/** The parts of a workflow's page, one by one. The whole page is in Pages/Workflow detail. */
const meta: Meta = {
  title: 'Workflow/Parts',
  parameters: { layout: 'fullscreen' },
  beforeEach: () => {
    window.localStorage.removeItem('antiphon.reviewedFiles.v1')
    return stubApi({
      ...PEOPLE_ROUTES,
      'GET /api/workflows/:id/branch-diff': BRANCH_DIFF,
      'GET /api/workflows/:id/file-content': ({ url }) => ({ path: url.searchParams.get('path') ?? '', content: PLAN_V3 }),
    })
  },
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj

const nothing = () => undefined
const phone = { globals: { viewport: { value: 'iphone12' } } }

const pipelines = (
  <Stack gap="xl">
    {([['Waiting at the plan', STAGES], ['The code stage failed', FAILED_STAGES],
      ['Eight stages', LONG_STAGES]] as const).map(([name, stages]) => (
      <Box key={name}>
        <Text size="xs" c="dimmed" mb={4}>
          {name}
        </Text>
        <StagePipeline stages={stages} onStageClick={nothing} />
      </Box>
    ))}
  </Stack>
)

/** The strip on top: a running, a failed and a long workflow. */
export const Pipeline: Story = { render: () => pipelines }
export const PipelineOnPhone: Story = { ...phone, render: () => pipelines }

const artifact = {
  id: 'artifact-3', stageId: 'stage-2', stageName: 'Plan', fileName: 'payout-retries.md', content: PLAN_V3, version: 3, isPrimary: true,
  createdAt: new Date(Date.now() - 80 * 60_000).toISOString(),
}
const bar = (gate: boolean, disabled = false) => (
  <GateActionBar showGateActions={gate} onApprove={nothing} onReject={nothing} onGoBack={nothing}
    onSendToAgent={nothing} onAddComment={nothing} disabled={disabled} />
)
const gate = (
  <Box style={{ height: '88vh', display: 'flex', flexDirection: 'column' }}>
    <Box style={{ flex: 1, minHeight: 0, overflow: 'auto', display: 'flex', flexDirection: 'column' }}>
      <GateView stageName="Plan" artifact={artifact} versions={VERSIONS} onViewConversation={nothing} onSelectVersion={nothing} />
    </Box>
    {bar(true)}
  </Box>
)

/** At a gate: read the plan, then approve, reject, go back or tell the agent what to change. */
export const AtTheGate: Story = { render: () => gate }
export const AtTheGateOnPhone: Story = { ...phone, render: () => gate }

/** The gate while the stage has written nothing, and while its document loads. */
export const GateWithoutADocument: Story = {
  render: () => (
    <Stack>
      <Box h={260} style={{ display: 'flex', flexDirection: 'column' }}>
        <GateView stageName="Plan" artifact={null} />
      </Box>
      <Box h={260} style={{ display: 'flex', flexDirection: 'column' }}>
        <GateView stageName="Plan" isLoading />
      </Box>
    </Stack>
  ),
}

/** The bar at the bottom: at a gate, while the agent works, and while a decision is being sent. */
export const ActionBar: Story = {
  render: () => (
    <Stack gap="xl">
      {bar(true)}
      {bar(false)}
      {bar(true, true)}
    </Stack>
  ),
}

/** The conversation by stage: the current one open, the finished one folded. */
export const Conversation: Story = {
  render: () => (
    <Box style={{ height: '88vh', display: 'flex' }}>
      <ConversationTimeline messages={MESSAGES} currentStageId="stage-2" />
    </Box>
  ),
}

/** Going back to the spec: what should happen to each stage after it. */
export const GoingBack: Story = { render: () => <CascadeDecisionCard affectedStages={AFFECTED} onConfirm={nothing} onCancel={nothing} /> }
export const GoingBackOnPhone: Story = { ...phone,
  render: () => <CascadeDecisionCard affectedStages={AFFECTED} onConfirm={nothing} onCancel={nothing} /> }

/** Every changed file on the workflow's branch, to mark reviewed one by one. */
export const BranchDiff: Story = { render: () => <BranchDiffViewer workflowId={WORKFLOW_ID} /> }

/** The branch is not there yet. */
export const BranchDiffNotReady: Story = {
  beforeEach: () => stubApi({ 'GET /api/workflows/:id/branch-diff': status(404) }),
  render: () => <BranchDiffViewer workflowId={WORKFLOW_ID} />,
}

/** The files a workflow wrote, as a tree with the selected one beside it. */
export const Outputs: Story = { render: () => <Box h="88vh"><WorkflowOutputsTab workflowId={WORKFLOW_ID} /></Box> }
export const OutputsOnPhone: Story = { ...phone, render: () => <Box h="88vh"><WorkflowOutputsTab workflowId={WORKFLOW_ID} /></Box> }

/** What changed between two versions of the plan. */
export const VersionDiff: Story = {
  render: () => <ArtifactDiffViewer oldContent={PLAN_V2} newContent={PLAN_V3} oldLabel="Version 2" newLabel="Version 3" />,
}

/** One model call from the audit trail: what was asked, what came back, and what it cost. */
export const AuditModelCall: Story = { render: () => <Box h="88vh"><AuditDetailView record={LLM_RECORD} onBack={nothing} /></Box> }

/** One tool call from the audit trail. */
export const AuditToolCall: Story = { render: () => <Box h="60vh"><AuditDetailView record={TOOL_RECORD} onBack={nothing} /></Box> }
