import type { StoryObj } from '@storybook/react'
import { fakeReviewApi } from '../features/review/reviewApi'
import { ReviewStoryShell } from '../features/review/ReviewStoryShell'
import { TeamFlowPane } from '../features/flows/TeamFlowPane'
import { NeedsMePane } from '../features/teamHome/NeedsMePane'
import { LENS_STORAGE_KEY } from '../features/teamHome/needsMeVisuals'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J6: work in flight by stage and by person, and what is stuck. */
export default {
  ...scenarioMeta('J6'),
  title: 'Scenarios/J6 What is my team doing?',
  beforeEach: () => {
    fakeReviewApi.reset()
  },
}
type Story = StoryObj

const who = PEOPLE.lead

export const SeeTheFlow: Story = {
  ...step('J6', 1, 'See work in flight by stage', who, 'See how many changes sit in each stage and which wait on a person or failed'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <TeamFlowPane />
    </Page>
  ),
}

const teamLens = step('J6', 2, 'See what waits on my team', who, 'See every item waiting on my team, oldest and breached first, and who could take it')
export const WaitingOnTeam: Story = {
  ...teamLens,
  beforeEach: () => {
    teamLens.beforeEach()
    window.localStorage.setItem(LENS_STORAGE_KEY, 'team')
    return () => window.localStorage.removeItem(LENS_STORAGE_KEY)
  },
  render: () => (
    <Page client={teamHomeAs(who)}>
      <NeedsMePane now={NOW} />
    </Page>
  ),
}

export const ReviewQueue: Story = {
  ...step('J6', 3, "Check the team's review queue", who, 'See the reviews waiting on the team and who is assigned to each'),
  render: () => <ReviewStoryShell initialPath="/review-queue" />,
}
