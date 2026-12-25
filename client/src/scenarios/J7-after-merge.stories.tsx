import type { StoryObj } from '@storybook/react'
import { Route, Routes } from 'react-router'
import { seeded } from '../features/afterMerge/afterMergeSeed'
import { EnvironmentsPane } from '../features/afterMerge/EnvironmentsPane'
import { ReleasePage } from '../features/afterMerge/ReleasePage'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step } from './scenario'

/** J7: dev and beta results, what waits for promotion, what is in production and how it behaves. */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J7'), title: 'Scenarios/J7 After merge' }
type Story = StoryObj

const who = PEOPLE.author

export const SeeEnvironments: Story = {
  ...step('J7', 1, 'See dev, beta and production', who, 'See what each environment runs, what passed, and what waits for promotion'),
  render: () => (
    <Page client={seeded()}>
      <EnvironmentsPane />
    </Page>
  ),
}

export const LookIntoRelease: Story = {
  ...step('J7', 2, 'Look into the regressed release', who, 'See why production regressed and roll back to the last good release'),
  render: () => (
    <Page client={seeded()} path="/releases/d1">
      <Routes>
        <Route path="/releases/:id" element={<ReleasePage />} />
      </Routes>
    </Page>
  ),
}
