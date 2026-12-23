import type { Meta, StoryObj } from '@storybook/react'
import { oneShotReviewerSpans, otlpDocument } from '../trace-viewer/traceFixtures'
import { status } from '../../stories/support/stubApi'
import { SessionTranscriptTrace } from './SessionTranscriptTrace'
import { inApp, session, storyApi } from './agentsSeed'

/** The transcript panel's Trace view: the session's stored transcript as a tree of timed steps. */
const meta: Meta<typeof SessionTranscriptTrace> = {
  title: 'Agents/SessionTranscriptTrace',
  component: SessionTranscriptTrace,
  args: { sessionId: session(1).id },
  decorators: [inApp],
}
export default meta

type Story = StoryObj<typeof SessionTranscriptTrace>

/** A stored session with a sub-agent and one failed tool call. */
export const Trace: Story = {
  beforeEach: () => storyApi({ 'GET /api/sessions/:id/transcript/trace': otlpDocument(oneShotReviewerSpans()) }),
}

/** The same session with its text, which the new viewer always asks for. */
export const WithText: Story = {
  beforeEach: () => storyApi({ 'GET /api/sessions/:id/transcript/trace': otlpDocument(oneShotReviewerSpans(true)) }),
}

/** The session has no stored transcript. */
export const NothingStored: Story = {
  beforeEach: () => storyApi({ 'GET /api/sessions/:id/transcript/trace': status(404, { title: 'No transcript' }) }),
}
