import type { Meta, StoryObj } from '@storybook/react'
import { QueryClientProvider } from '@tanstack/react-query'
import { useState } from 'react'
import { MemoryRouter } from 'react-router'
import { PEOPLE_ROUTES, storyClient } from '../../shared/chromeSeed'
import { stubApi } from '../../stories/support/stubApi'
import { CHANGE_NOW, PLAN_COMMENTS, PLAN_DIFF, PLAN_FILE, PLAN_REVISIONS, PLAN_SECTIONS } from './changeSeed'
import { PlanReviewPanel } from './PlanReviewPanel'

/** Under a plan: comment on a section, send the open comments to an agent that revises the plan, and compare two revisions. */
const meta: Meta<typeof PlanReviewPanel> = {
  title: 'Flows/Plan review',
  parameters: { layout: 'fullscreen' },
  component: PlanReviewPanel,
  decorators: [
    (Story) => (
      <QueryClientProvider client={storyClient()}>
        <MemoryRouter>
          <Story />
        </MemoryRouter>
      </QueryClientProvider>
    ),
  ],
}
export default meta

type Story = StoryObj<typeof PlanReviewPanel>

function Panel({ open }: { open: boolean }) {
  const [opened, setOpened] = useState(open)
  return (
    <PlanReviewPanel path={null} file={PLAN_FILE} sections={PLAN_SECTIONS} defaultSection="Migration" opened={opened}
      onToggle={() => setOpened((o) => !o)} now={CHANGE_NOW} />
  )
}

const plan = (comments = PLAN_COMMENTS, revisions = PLAN_REVISIONS) => () => stubApi({
  ...PEOPLE_ROUTES, 'GET /api/plan-reviews/comments': comments, 'GET /api/plans/revisions': revisions, 'GET /api/plans/diff': PLAN_DIFF,
})

/** Closed, as the reader first shows it: one button with the number of open comments. */
export const Closed: Story = { beforeEach: plan(), render: () => <Panel open={false} /> }

/** Open: two comments ready to send to an agent, one it already dealt with, and what the last revision changed. */
export const OpenWithComments: Story = { beforeEach: plan(), render: () => <Panel open /> }

/** A plan nobody commented on, with one revision: nothing to send and nothing to compare. */
export const FirstRevision: Story = { beforeEach: plan([], PLAN_REVISIONS.slice(1)), render: () => <Panel open /> }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, beforeEach: plan(), render: () => <Panel open /> }
