import type { StoryObj } from '@storybook/react'
import { NeedsYouList } from '../features/teamHome/NeedsYouList'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { InboxPage } from './InboxPage'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J8: a ping for what needs me, a digest for the rest, quiet when nothing does. */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J8'), title: 'Scenarios/J8 Be told at the right time' }
type Story = StoryObj

const who = PEOPLE.author

export const TurnOnPings: Story = {
  ...step('J8', 1, 'Turn on pings for what needs me', who, 'Turn on browser notifications so I am pinged when something waits on me'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <NeedsYouList now={NOW} />
    </Page>
  ),
}

export const QuietHoursAndDigest: Story = {
  ...step('J8', 2, 'Set quiet hours and a digest', who, 'Keep nights quiet and get the rest as one daily digest instead of a ping each'),
  render: () => <InboxPage only="delivery" />,
}
