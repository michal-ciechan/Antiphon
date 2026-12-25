import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Pipeline' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const FoldMore = page('pipeline-fold-more', 'Busy stage: two tasks and more')
export const FoldCounts = page('pipeline-fold-counts', 'Busy stage: one line of counts')
export const FoldIds = page('pipeline-fold-ids', 'Busy stage: card numbers only')
export const Totals = page('pipeline-totals', 'Totals at the top')
