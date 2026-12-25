import type { StoryObj } from '@storybook/react'
import { QueryClient } from '@tanstack/react-query'
import { planKeys } from '../api/plans'
import { PlanReaderPage } from '../features/plans/PlanReaderPage'
import { CONTENT, PLAN } from '../features/plans/planSeed'
import { runIdFor } from '../features/review/fake/seed'
import { fakeReviewApi } from '../features/review/reviewApi'
import { ReviewStoryShell } from '../features/review/ReviewStoryShell'
import { NeedsYouList } from '../features/teamHome/NeedsYouList'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs } from './scenario'

/** J4: architecture feedback on the plan, revised in minutes, before code exists. */
export default {
  ...scenarioMeta('J4'),
  title: 'Scenarios/J4 Approve a design early',
  beforeEach: () => {
    fakeReviewApi.reset()
  },
}
type Story = StoryObj

const who = PEOPLE.architect

function planClient(): QueryClient {
  const client = teamHomeAs(who)
  client.setQueryData(planKeys.catalog(null), { root: 'C:/src/payments-api', rootResolved: true, generatedAt: new Date(NOW).toISOString(), plans: [PLAN] })
  client.setQueryData(planKeys.content(null, PLAN.relativePath, null), { plan: PLAN, content: CONTENT })
  return client
}

export const FindTheDesign: Story = {
  ...step('J4', 1, 'Find the design waiting on me', who, 'See that the ledger writer split waits on my architecture approval'),
  render: () => (
    <Page client={teamHomeAs(who)}>
      <NeedsYouList now={NOW} />
    </Page>
  ),
}

export const ReadThePlan: Story = {
  ...step('J4', 2, 'Read the plan before code exists', who, 'Read the plan section by section and comment on the design'),
  render: () => (
    <Page client={planClient()} path={`/plans?file=${encodeURIComponent(PLAN.relativePath)}`}>
      <PlanReaderPage />
    </Page>
  ),
}

export const DecideAtTheGate: Story = {
  ...step('J4', 3, 'Approve or ask for another round', who, 'Approve the change, or send it back with one steer, at the review gate'),
  render: () => <ReviewStoryShell initialPath={`/reviews/${runIdFor(612)}`} />,
}
