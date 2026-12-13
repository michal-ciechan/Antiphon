import type { StoryObj } from '@storybook/react'
import { MyChangesPane } from '../features/teamHome/MyChangesPane'
import { RunChangePanel } from '../features/teamHome/RunChangePanel'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J2: each change I own, its stage, who it waits on, and a one-click way to unstick it. */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J2'), title: 'Scenarios/J2 Where are my changes?' }
type Story = StoryObj

const who = PEOPLE.author

export const SeeMyChanges: Story = {
  ...step('J2', 1, 'See my changes and who each waits on', who, 'Know which of my changes waits on me, on an agent or on a reviewer'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <MyChangesPane now={NOW} />
    </Page>
  ),
}

export const SeeWhoBuiltIt: Story = {
  ...step('J2', 2, 'See who built a change and what runs on it', who, 'See the agent that built the change and the fix it is making now'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <RunChangePanel runId="r4" now={NOW} />
    </Page>
  ),
}
