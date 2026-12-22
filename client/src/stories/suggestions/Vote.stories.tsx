import type { Meta, StoryObj } from '@storybook/react'
import { VotePage } from './VotePage'

/** For other people: compare two versions without knowing which is new, and send the picks back as a GitHub issue. */
export default { title: 'Suggestions/Ask people' } satisfies Meta

export const Vote: StoryObj = { name: 'Compare two versions', render: () => <VotePage /> }
