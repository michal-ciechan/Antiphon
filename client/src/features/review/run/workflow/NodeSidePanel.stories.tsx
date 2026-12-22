import { Paper } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { NodeApprovalDto, NodeDecisionDto, NodeExecutionDto } from '../../../../api/reviewEngine'
import { DEFAULT_WORKFLOW } from '../../fake/workflowSeed'
import { transcriptRoutes } from '../../transcriptStorySeed'
import { NOW, httpApi, seededRun, storyFrame } from '../runStorySeed'
import { NodeSidePanel } from './NodeSidePanel'

/** The Workflow tab's side panel: what one step does, and what it did in each round. */
const meta: Meta = {
  title: 'Review/Workflow step panel',
  beforeEach: () => httpApi(transcriptRoutes(seededRun(612), 'done')),
}
export default meta

type Story = StoryObj

const refunds = seededRun(612)
const nodeDef = (id: string) => {
  const def = DEFAULT_WORKFLOW.nodes.find((n) => n.id === id)
  if (!def) throw new Error(`No workflow step ${id}`)
  return def
}

function panel(id: string, run = refunds, change: (e: NodeExecutionDto) => Partial<NodeExecutionDto> = () => ({}), only?: string) {
  const execs = run.nodes.filter((n) => n.nodeId === id && (!only || n.itemKey === only)).map((e) => ({ ...e, ...change(e) }))
  return storyFrame(
    <Paper withBorder p="sm" maw={460}>
      <NodeSidePanel def={nodeDef(id)} runId={run.id} execs={execs} iteration={run.round}
        now={NOW} policyPending={false} policyUnavailable={false} />
    </Paper>,
  )
}

const SELECT: NodeDecisionDto = {
  changeKind: null,
  scores: null,
  categories: null,
  selectedChecks: null,
  candidates: [
    { id: 'CHK-0311', title: 'Deduplication keys include the tenant', category: 'security', severity: 'Blocker', selected: true,
      probability: 0.96, reason: 'adds an idempotency key' },
    { id: 'CHK-0142', title: 'A lock covers the save it guards', category: 'concurrency', severity: 'Major', selected: true,
      probability: 0.88, reason: 'adds a lock' },
    { id: 'CHK-0087', title: 'Migrations keep the old value until readers move', category: 'data-loss', severity: 'Major', selected: true,
      probability: 0.93, reason: 'rewrites a column' },
    { id: 'LEARN-0007', title: 'Lock key matches the balance it protects', selected: false, shadow: true, shadowSelected: true,
      reason: 'on trial' },
    { id: 'CHK-0610', title: 'React lists have stable keys', category: 'frontend', severity: 'Minor', selected: false, probability: 0.02,
      reason: 'no client files' },
  ],
  candidatesOmitted: 138,
}

/** Choosing the checks: what was picked, how sure the model was, and what was left out. */
export const SelectChecks: Story = { render: () => panel('select', refunds,
  (e) => ({ decision: e.iteration === refunds.round ? SELECT : null })) }

/** One reviewer over three rounds, with turns, tools, tokens and cost. */
export const Reviewer: Story = {
  render: () =>
    panel('reviewer', refunds, (e) => ({
      activity: { turns: 14 + e.iteration * 6, toolCalls: 31 + e.iteration * 9,
        tools: { Read: 22 + e.iteration * 5, Grep: 9 + e.iteration * 4 } },
      promptCacheReadTokens: 48_000,
      promptCacheWriteTokens: 2_100,
      uncachedInputTokens: 1_300,
      costSource: 'cli',
    }), 'security'),
}

/** A reviewer of a one-round run, with its transcript opened in the panel. */
export const ReviewerTranscript: Story = {
  render: () => panel('reviewer', seededRun(617)),
  beforeEach: () => httpApi(transcriptRoutes(seededRun(617), 'done')),
  play: async ({ canvasElement }) =>
    userEvent.click(await within(canvasElement).findByRole('button', { name: 'Show raw input and output' })),
}

/** A reviewer whose seat was lost: the step that failed the run. */
export const FailedStep: Story = { render: () => panel('reviewer', seededRun(1851)) }

const APPROVAL: NodeApprovalDto = {
  rationale: 'The change moves money and rewrites a column, so a person has to approve it.',
  facts: [
    { key: 'risk tier', values: ['money-movement'], source: 'paths' },
    { key: 'categories', values: ['public-api', 'migration'], source: 'categorise' },
  ],
  factNotes: null,
  required: true,
  reasons: ['External contract 5 is at or over 4', 'Category: migration'],
  notChecked: ['ci-green'],
  policySource: 'team lumen/payments-core',
}

/** Why a person has to approve, with the facts the rule used. */
export const NeedsApproval: Story = { render: () => panel('needs-human-approval', seededRun(609), () => ({ approval: APPROVAL })) }

/** A step this run has not reached. */
export const NotReached: Story = {
  render: () =>
    storyFrame(
      <Paper withBorder p="sm" maw={460}>
        <NodeSidePanel def={nodeDef('await-merge')} runId={refunds.id} execs={[]} iteration={3}
        now={NOW} policyPending={false} policyUnavailable={false} />
      </Paper>,
    ),
}
