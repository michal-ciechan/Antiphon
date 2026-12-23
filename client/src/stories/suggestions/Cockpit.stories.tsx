import type { Meta, StoryObj } from '@storybook/react'
import { SuggestionPage } from './SuggestionPage'

export default { title: 'Suggestions/Cockpit' } satisfies Meta

const page = (id: string, name: string): StoryObj => ({ name, render: () => <SuggestionPage id={id} /> })

export const Rows = page('cockpit-rows', 'Two-line jobs')
export const OverviewPage = page('cockpit-overview', 'Overview')
export const JobPage = page('cockpit-job', 'A chosen job')
export const Phone = page('cockpit-phone', 'On a phone')
