import type { StoryObj } from '@storybook/react'
import { NeedsYouList } from '../features/teamHome/NeedsYouList'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { TeamHomePage } from '../features/teamHome/TeamHomePage'
import { InboxPage } from './InboxPage'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J1: every approval, question and decision waiting on me, in one list, most urgent first. */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J1'), title: 'Scenarios/J1 What needs me now?' }
type Story = StoryObj

const who = PEOPLE.author

export const OpenHome: Story = {
  ...step('J1', 1, 'Open the home page', who, 'See everything waiting on me, most urgent first, without opening another page'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <TeamHomePage />
    </Page>
  ),
}

export const ActOnTopItem: Story = {
  ...step('J1', 2, 'Act on the top item', who, 'Approve, answer or decide the most urgent item in one click from the list'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <NeedsYouList now={NOW} />
    </Page>
  ),
}

export const AnswerInInbox: Story = {
  ...step('J1', 3, 'Answer the agent in the inbox', who, "Answer the agent's rename question and see what else is open"),
  render: () => <InboxPage />,
}
