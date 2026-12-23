import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Transcripts' } satisfies Meta

export const Page: StoryObj = { name: 'The answer first', render: () => <SuggestionPage id="transcript-page" /> }
export const Downloads: StoryObj = { name: 'Download or copy anything', render: () => <SuggestionPage id="transcript-downloads" /> }
export const Sessions: StoryObj = { name: 'One viewer for agents and tasks', render: () => <SuggestionPage id="transcript-session" /> }
export const Reviewers: StoryObj = { name: 'Switch between reviewers', render: () => <SuggestionPage id="transcript-reviewers" /> }
