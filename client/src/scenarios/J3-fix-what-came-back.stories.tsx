import type { StoryObj } from '@storybook/react'
import { runIdFor } from '../features/review/fake/seed'
import { fakeReviewApi } from '../features/review/reviewApi'
import { ReviewStoryShell } from '../features/review/ReviewStoryShell'
import { MyChangesPane } from '../features/teamHome/MyChangesPane'
import { RunChangePanel } from '../features/teamHome/RunChangePanel'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J3: review findings or failed tests on my change, and an agent sent to fix them. */
export default {
  ...scenarioMeta('J3'),
  title: 'Scenarios/J3 Fix what came back',
  beforeEach: () => {
    fakeReviewApi.reset()
  },
}
type Story = StoryObj

const who = PEOPLE.author

export const ReadFindings: Story = {
  ...step('J3', 1, 'Read the findings on my change', who, 'See what the reviewers found on payments-api#612 and which findings block'),
  render: () => <ReviewStoryShell initialPath={`/reviews/${runIdFor(612)}`} />,
}

export const SendAgentToFix: Story = {
  ...step('J3', 2, 'Send an agent to fix them', who, 'Send the building agent back to fix the findings and the failed check in one click'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <MyChangesPane now={NOW} />
    </Page>
  ),
}

export const WatchTheFix: Story = {
  ...step('J3', 3, 'Watch the fix', who, 'See that the fix is running, why it started, and that nothing else is needed from me'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <RunChangePanel runId="r4" now={NOW} />
    </Page>
  ),
}
