import type { Meta, StoryObj } from '@storybook/react'
import { GrillPack } from './GrillPack'
import { TOPICS } from './topics'

/** The review UX decision pack: today's pages, what is wrong with them, three working options each, and questions to answer. */
export default {
  title: 'Grill me/Start here',
  parameters: { layout: 'fullscreen' },
  decorators: [(Story) => <div style={{ margin: '-2rem' }}><Story /></div>],
} satisfies Meta
type Story = StoryObj

export const Pack: Story = { name: 'The pack', render: () => <GrillPack /> }
export const Bugs: Story = { name: 'Bugs to fix', render: () => <GrillPack start={TOPICS.length} /> }
export const Answers: Story = { name: 'Your answers', render: () => <GrillPack start={TOPICS.length + 1} /> }
