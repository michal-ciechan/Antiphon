import type { Meta, StoryObj } from '@storybook/react'
import { status, type StubCall } from '../../../stories/support/stubApi'
import { NOW, httpApi, storyFrame } from '../run/runStorySeed'
import type { RuleChange, RuleChangeList } from './ruleChange'
import { RuleChangesPage } from './RuleChangesPage'
import { DISMISSED_WEEKS, RULE_CHANGES } from './ruleChangeSeed'

/** The rule changes page (`/reviews/rule-changes`): changes to the checks that lost disputes suggest. */
const meta: Meta = { title: 'Review/Suggested rule changes', parameters: { layout: 'fullscreen' } }
export default meta

type Story = StoryObj

const NO_BUTTONS = { needsPerson: false, mayApprove: false, mayOpenPullRequest: false, mayEdit: false, mayDismiss: false }

/** The page on a small server that remembers what is pressed. */
function served(start: RuleChange[]): Story {
  return {
    beforeEach: () => {
      let changes = start
      const list = (): RuleChangeList => ({ changes, total: changes.length, weeks: changes.length ? DISMISSED_WEEKS : [], mayDecide: true })
      const change = (to: (c: RuleChange, body: Record<string, string>) => RuleChange) => (call: StubCall) => {
        changes = changes.map((c) => (c.id === call.params.id ? to(c, call.body as Record<string, string>) : c))
        return { change: changes.find((c) => c.id === call.params.id) }
      }
      const inPullRequest = (c: RuleChange) => ({ ...c, problem: null, pullRequestNumber: c.pullRequestNumber ?? 641,
        pullRequestUrl: c.pullRequestUrl ?? 'https://github.com/lumen/payments-api/pull/641' })
      return httpApi({
        'GET /api/review-learn/changes': list,
        'POST /api/review-learn/proposals/:id/decision': change((c, { decision }) => decision === 'dismiss'
          ? { ...c, ...NO_BUTTONS, status: 'rejected', problem: 'Dismissed by asmith.' }
          : { ...inPullRequest(c), ...NO_BUTTONS, status: 'merged', mergedAt: new Date(NOW).toISOString(), mergedBy: 'asmith' }),
        'POST /api/review-learn/proposals/:id/pull-request': change((c) => ({ ...inPullRequest(c), mayOpenPullRequest: false, mayEdit: false,
          status: c.status === 'proposed' ? 'awaiting-eval' : c.status })),
        'PUT /api/review-learn/proposals/:id/text': change((c, { text }) => ({ ...c, patchText: text, replay: null, status: 'proposed',
          needsPerson: false, mayApprove: false })),
      })
    },
    render: () => storyFrame(<RuleChangesPage />, { path: '/reviews/rule-changes', route: '/reviews/rule-changes' }),
  }
}

/** Two need a person, two move by themselves. */
export const Waiting: Story = served(RULE_CHANGES)

/** What was merged in the last months, and whether people dismiss those checks less since. */
export const Merged: Story = { ...Waiting, play: async ({ canvas, userEvent }) => {
  await userEvent.click(await canvas.findByText(/^Merged \d/))
} }

const phone = { viewport: { value: 'iphone12' } }
export const MergedOnPhone: Story = { ...Merged, globals: phone }

/** Nothing has been suggested. */
export const Empty: Story = served([])

/** Somebody who may read the reviews but not change the rules: no buttons. */
export const ReadOnly: Story = served(RULE_CHANGES.map((c) => ({ ...c, mayApprove: false, mayOpenPullRequest: false, mayEdit: false, mayDismiss: false })))

/** The page needs access to every repository, or a `?repo=`. */
export const NoAccess: Story = {
  ...Waiting,
  beforeEach: () => httpApi({ 'GET /api/review-learn/changes': () => status(403, { detail: 'You need access to the repository to see its rule changes.' }) }),
}

export const OnPhone: Story = { ...Waiting, globals: phone }
