import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Review page' } satisfies Meta

export const Header: StoryObj = { name: 'Whose move it is', render: () => <SuggestionPage id="run-header" /> }
export const Tabs: StoryObj = { name: 'Fewer tabs', render: () => <SuggestionPage id="run-tabs" /> }
export const SinceYouWereHere: StoryObj = { name: 'Since you were here', render: () => <SuggestionPage id="run-since" /> }
export const Live: StoryObj = { name: 'Watch it run', render: () => <SuggestionPage id="run-live" /> }
export const Graph: StoryObj = { name: 'The workflow graph', render: () => <SuggestionPage id="run-graph" /> }
