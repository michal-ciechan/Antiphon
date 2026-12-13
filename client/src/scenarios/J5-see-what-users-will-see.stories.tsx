import type { StoryObj } from '@storybook/react'
import { QueryClient } from '@tanstack/react-query'
import { ScreensView } from '../features/flows/ScreensPanel'
import { VIEW } from '../features/flows/screensSeed'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step } from './scenario'

/** J5: rendered screens, Storybook stories and HTML examples, compared with before. */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J5'), title: 'Scenarios/J5 See what users will see' }
type Story = StoryObj

const who = PEOPLE.uiReviewer
const client = () => new QueryClient({ defaultOptions: { queries: { retry: false } } })

export const CompareScreens: Story = {
  ...step('J5', 1, 'Compare the screens with before', who, 'See which screens the change altered, before beside after, and what the check flagged'),
  render: () => (
    <Page client={client()}>
      <ScreensView data={{ ...VIEW, comments: [] }} />
    </Page>
  ),
}

export const PinAndSend: Story = {
  ...step('J5', 2, 'Pin what to change and send it', who, 'Mark the overlapping buttons on the screenshot and send the note to the building agent'),
  render: () => (
    <Page client={client()}>
      <ScreensView data={VIEW} />
    </Page>
  ),
}
