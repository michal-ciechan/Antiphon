import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import { expect, userEvent, within } from 'storybook/test'
import { ApiError } from '../../api/client'
import { oneShotReviewerSpans, otlpDocument, wideTraceSpans } from './traceFixtures'
import { TraceViewer } from './TraceViewer'

/**
 * GitHub #147: the transcript trace viewer on the synthetic fixtures the tests use. `npm run screenshots review-traceviewer`
 * captures these into docs/ui-screenshots/ as its visual check: the span tree with the sub-agent nesting, the failed
 * tool roll-up and the compaction marker; content on; a 2,000-span trace; and the loading, error and empty states.
 */
const meta: Meta<typeof TraceViewer> = {
  title: 'Review/TraceViewer',
  component: TraceViewer,
}
export default meta

type Story = StoryObj<typeof TraceViewer>

function Stateful({ withContent, ...props }: Omit<Parameters<typeof TraceViewer>[0], 'content' | 'onContentChange'> & { withContent: boolean }) {
  const [content, setContent] = useState(withContent)
  return <TraceViewer {...props} content={content} onContentChange={setContent} />
}

export const OneShotReviewer: Story = {
  render: () => <Stateful withContent={false} document={otlpDocument(oneShotReviewerSpans())} loading={false} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await expect(await canvas.findByTestId('trace-errors')).toHaveTextContent('1 error · 1 failed tool call')
    await expect(canvas.getByRole('treeitem', { name: 'execute_tool Bash' })).toHaveAttribute('aria-level', '5')
  },
}

/** Content on, with the `claude -p` attempt selected so its prompt and answer show. */
export const WithContent: Story = {
  render: () => <Stateful withContent document={otlpDocument(oneShotReviewerSpans(true))} loading={false} />,
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement)
    await userEvent.click(await canvas.findByRole('treeitem', { name: 'invoke_agent claude-cli' }))
    await expect(await canvas.findByText('Review the security of this change.')).toBeVisible()
  },
}

export const WideTrace: Story = {
  render: () => <Stateful withContent={false} document={otlpDocument(wideTraceSpans(2000))} loading={false} />,
}

export const Loading: Story = {
  render: () => <Stateful withContent={false} document={undefined} loading />,
}

export const LoadError: Story = {
  render: () => (
    <Stateful withContent={false} document={undefined} loading={false} error={new ApiError(500, 'Internal Server Error', { title: 'The trace request failed.' })} onRetry={() => {}} />
  ),
}

export const NoTrace: Story = {
  render: () => (
    <Stateful withContent={false} document={undefined} loading={false} error={new ApiError(404, 'Not Found', null)} emptyText="This execution kept no transcript." />
  ),
}
