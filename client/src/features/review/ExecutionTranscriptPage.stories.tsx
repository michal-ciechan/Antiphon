import type { Meta, StoryObj } from '@storybook/react'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import { NEVER, status } from '../../stories/support/stubApi'
import { ExecutionTranscriptPage } from './ExecutionTranscriptPage'
import { httpApi, seededRun, storyFrame } from './run/runStorySeed'
import { TRANSCRIPT_ROUTE, transcriptPagePath, type TranscriptPageState } from './transcriptLink'
import { reviewerExecution, transcriptRoutes } from './transcriptStorySeed'

/** One reviewer's transcript at full width (`/reviews/:runId/executions/:executionId/transcript`). */
const meta: Meta = {
  title: 'Review/Transcript page',
  parameters: { layout: 'fullscreen' },
}
export default meta

type Story = StoryObj

const run = seededRun(612)
const execution = reviewerExecution(run)
const page = (state: TranscriptPageState = {}, executionId = execution.id) =>
  storyFrame(<ExecutionTranscriptPage />, { path: transcriptPagePath(run.id, executionId, state), route: TRANSCRIPT_ROUTE })

const serve = (state: 'done' | 'failed' | 'running') => () => httpApi(transcriptRoutes(run, state))
/** Opens a step: a row of the tree, or with the new viewer on, the step's button. */
const select = async (canvasElement: HTMLElement, name: string, step: string | RegExp, at = 0) => {
  const canvas = within(canvasElement)
  await waitFor(() => expect(canvas.queryAllByRole('treeitem').length + canvas.queryAllByTestId('reader-steps').length).toBeGreaterThan(0))
  const row = canvas.queryAllByRole('treeitem', { name })[at] ?? canvas.getAllByRole('button', { name: step })[0]
  await userEvent.click(row)
}

/** As it opens: the steps with time and tokens, prompts and answers still hidden. */
export const Finished: Story = { beforeEach: serve('done'), render: () => page() }

/** With content on, the reviewer's first turn and what it was thinking. */
export const Thinking: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }),
  play: async ({ canvasElement }) => {
    await select(canvasElement, 'chat opus', /start with the refund service/)
    const tab = within(canvasElement).queryByRole('tab', { name: 'Thinking' })
    await userEvent.click(tab ?? (await within(canvasElement).findAllByRole('button', { name: 'Thinking' }))[0])
  },
}

/** The test run that failed, with its command and output. */
export const FailedTool: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }),
  play: ({ canvasElement }) => select(canvasElement, 'execute_tool Bash', /^Ran tests/),
}

/** A long file the reviewer read. */
export const LongOutput: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }),
  play: ({ canvasElement }) => select(canvasElement, 'execute_tool Read', 'Read RefundService.cs'),
}

/** The second attempt's prompt and final answer. */
export const FinalAnswer: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true, attempt: 2 }),
  play: ({ canvasElement }) => select(canvasElement, 'invoke_agent claude-cli', /^Answered/),
}

/** Both attempts failed: the seat was lost, then the answer was cut off. */
export const Failed: Story = {
  beforeEach: serve('failed'),
  render: () => page({ content: true }),
  play: ({ canvasElement }) => select(canvasElement, 'invoke_agent claude-cli', /^Attempt 2/, 1),
}

/** Still working: the sub-agent is the newest step. */
export const StillRunning: Story = { beforeEach: serve('running'), render: () => page({ content: true }) }

/** Opened from the reviewer list on the security reviewer; the others of the round are beside it. */
export const AnotherReviewer: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }, run.nodes.find((n) => n.itemKey === 'security' && n.iteration === execution.iteration)?.id),
}

const openDownloads = async (canvasElement: HTMLElement) =>
  userEvent.click(await within(canvasElement).findByRole('button', { name: /^Download (transcript|reviewer)/ }))

/** The Download menu of the whole transcript, open. */
export const Downloads: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }),
  play: ({ canvasElement }) => openDownloads(canvasElement),
}

/** The Download menu when the server cut the answer short. */
export const DownloadsCutShort: Story = {
  beforeEach: serve('failed'),
  render: () => page({ content: true }),
  play: ({ canvasElement }) => openDownloads(canvasElement),
}

/** Phone: the Download menu, open. */
export const DownloadsOnPhone: Story = { ...Downloads, globals: { viewport: { value: 'iphone12' } } }

/** Phone: the failed test run, opened. */
export const FailedToolOnPhone: Story = { ...FailedTool, globals: { viewport: { value: 'iphone12' } } }

/** The span tree with its numbers. */
export const Tree: Story = {
  beforeEach: serve('done'),
  render: () => page({ content: true }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await waitFor(() => expect(canvas.queryAllByRole('treeitem').length + canvas.queryAllByTestId('reader-steps').length).toBeGreaterThan(0))
    const tree = canvas.queryByRole('radio', { name: 'Tree' })
    if (tree) await userEvent.click(tree)
  },
}

/** The run is there but its transcript was never kept, or has expired. */
export const NotRetained: Story = {
  beforeEach: () =>
    httpApi({ ...transcriptRoutes(run, 'done'),
      'GET /api/review-runs/:id/executions/:executionId/trace': status(404, { title: 'Not Found' }) }),
  render: () => page(),
}

/** A link to an execution this run does not have. */
export const NoSuchExecution: Story = {
  beforeEach: serve('done'),
  render: () => page({}, '5eed0006-0000-4000-8000-00000000ffff'),
}

/** A run that does not exist, or that the viewer may not see. */
export const NoSuchRun: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id': status(404, { title: 'Not Found', detail: `No review run ${run.id}.` }) }),
  render: () => page(),
}

/** The transcript is still loading. */
export const Loading: Story = {
  beforeEach: () => httpApi({ ...transcriptRoutes(run, 'done'), 'GET /api/review-runs/:id/executions/:executionId/trace': NEVER }),
  render: () => page(),
}

/** The transcript on a phone, with content on. */
export const FinishedOnPhone: Story = {
  globals: { viewport: { value: 'iphone12' } },
  beforeEach: serve('done'),
  render: () => page({ content: true }),
}
