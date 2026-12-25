import type { Meta, StoryObj } from '@storybook/react'
import './grill.css'
import { TOPICS } from './topics'

/**
 * Each option from the grill pack (Grill me/Start here) on its own, full page, so it can be opened, resized and screenshotted.
 * The names are the question and the option's letter. These are designs to choose from, not product code.
 */
export default {
  title: 'Grill me/All options',
  parameters: { layout: 'fullscreen' },
  decorators: [(Story) => <div style={{ margin: '-2rem' }}><Story /></div>],
} satisfies Meta
type Story = StoryObj

function option(topicId: string, letter: 'A' | 'B' | 'C'): Story {
  const topic = TOPICS.find((t) => t.id === topicId)
  const found = topic?.options.find((o) => o.id === letter)
  if (!topic || !found) throw new Error(`No option ${letter} in ${topicId}`)
  const View = found.View
  return { render: () => <View /> }
}

export const StatusA: Story = option('status', 'A')
export const StatusB: Story = option('status', 'B')
export const StatusC: Story = option('status', 'C')
export const InboxA: Story = option('inbox', 'A')
export const InboxB: Story = option('inbox', 'B')
export const InboxC: Story = option('inbox', 'C')
export const ListA: Story = option('list', 'A')
export const ListB: Story = option('list', 'B')
export const ListC: Story = option('list', 'C')
export const RunA: Story = option('run', 'A')
export const RunB: Story = option('run', 'B')
export const RunC: Story = option('run', 'C')
export const CatchupA: Story = option('catchup', 'A')
export const CatchupB: Story = option('catchup', 'B')
export const CatchupC: Story = option('catchup', 'C')
export const FindingsA: Story = option('findings', 'A')
export const FindingsB: Story = option('findings', 'B')
export const FindingsC: Story = option('findings', 'C')
export const DecideA: Story = option('decide', 'A')
export const DecideB: Story = option('decide', 'B')
export const DecideC: Story = option('decide', 'C')
export const DisputeA: Story = option('dispute', 'A')
export const DisputeB: Story = option('dispute', 'B')
export const DisputeC: Story = option('dispute', 'C')
export const RunningA: Story = option('running', 'A')
export const RunningB: Story = option('running', 'B')
export const RunningC: Story = option('running', 'C')
export const TranscriptA: Story = option('transcript', 'A')
export const TranscriptB: Story = option('transcript', 'B')
export const TranscriptC: Story = option('transcript', 'C')
export const AgentsA: Story = option('agents', 'A')
export const AgentsB: Story = option('agents', 'B')
export const AgentsC: Story = option('agents', 'C')
export const NavA: Story = option('nav', 'A')
export const NavB: Story = option('nav', 'B')
export const NavC: Story = option('nav', 'C')
export const LookA: Story = option('look', 'A')
export const LookB: Story = option('look', 'B')
export const LookC: Story = option('look', 'C')
