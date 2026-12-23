import { Box, Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ReviewFindingDto, ReviewFindingFixCheckDto } from '../../../../api/reviewEngine'
import { status } from '../../../../stories/support/stubApi'
import { NOW, ago, httpApi, seededFinding, seededFindings, seededRun, storyFrame } from '../runStorySeed'
import type { Draft, Drafts } from './drafts'
import { DroppedFindings } from './DroppedFindings'
import { DROPPED, SHADOW_CHECKS, SHADOW_FINDINGS, fixCheck } from './findingStorySeed'
import { FixCheckPanel } from './FixCheckPanel'
import { ShadowFindings } from './ShadowFindings'
import { SubmitBar } from './SubmitBar'
import { WideScopeModal } from './WideScopeModal'

/** The parts around a finding: the fix check, the bar that posts replies, the wider-scope step, and what was not posted. */
const meta: Meta = {
  title: 'Review/Finding parts',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const run = seededRun(612)
const findings = seededFindings(612)
const idOf = (key: string) => seededFinding(612, key).id
const noop = () => {}

const checked = (label: string, check: Partial<ReviewFindingFixCheckDto>) => ({ label, check: fixCheck(check) })

/** Every fix-check verdict, from verified fixed to a person's ruling. */
export const FixChecks: Story = {
  render: () =>
    storyFrame(
      <Stack maw={760} gap="md">
        {[
          checked('Fixed', {}),
          checked('Partly fixed', { verdict: 'partly', confidence: 0.84 }),
          checked('Not fixed', { verdict: 'not-fixed', confidence: 0.92, excerpt: null }),
          checked('Not sure, leaning fixed: a person can settle it',
            { verdict: 'unverified', leaning: 'fixed', confidence: 0.65, canDecide: true }),
          checked('Not touched by the push', { verdict: 'untouched', confidence: null, excerpt: null, citation: null }),
          checked('The code is gone', { verdict: 'outdated', excerpt: null }),
          checked('Settled by a person', {
            verdict: 'unverified', leaning: 'fixed', confidence: 0.65, excerpt: null, decision: 'fixed', decidedBy: 'hmartin',
            decidedAt: ago(8),
          }),
          checked('A person says it is still there', {
            verdict: 'unverified', leaning: 'fixed', confidence: 0.71, excerpt: null, decision: 'present', decidedBy: 'ksato',
            decidedAt: ago(5),
          }),
        ].map(({ label, check }) => (
          <Box key={label}>
            <Text size="xs" c="dimmed" mb={4}>{label}</Text>
            <FixCheckPanel finding={seededFinding(612, 'F3', { fixCheck: check })} now={NOW} />
          </Box>
        ))}
      </Stack>,
    ),
}

const bar = (drafts: Drafts, more: { hostless?: boolean; submitting?: boolean } = {}) =>
  storyFrame(
    <SubmitBar
      drafts={drafts}
      findings={findings}
      actorName="Alice Smith"
      hostLabel="GitHub"
      hostless={more.hostless}
      submitting={more.submitting ?? false}
      onSubmit={noop}
      onDiscard={noop}
    />,
  )

const READY: Drafts = {
  [idOf('F1')]: { action: 'WillFix', text: 'Scoping the key to the merchant.' },
  [idOf('F3')]: { action: 'Dispute', text: 'The row version already rejects the second save.' },
  [idOf('F5')]: { action: 'Dismiss', reasonCategory: 'ByDesign', scope: 'Instance', text: '' },
}

/** No reply drafted yet. */
export const SubmitBarEmpty: Story = { render: () => bar({}) }

/** Three replies ready to post as one review. */
export const SubmitBarReady: Story = { render: () => bar(READY) }

/** One of the replies still needs a reason, so nothing can be posted. */
export const SubmitBarIncomplete: Story = { render: () => bar({ ...READY, [idOf('F6')]: { action: 'Dismiss', text: '' } satisfies Draft }) }

/** A local review: replies are kept in Antiphon only. */
export const SubmitBarLocalReview: Story = { render: () => bar(READY, { hostless: true }) }

/** The pointer is on the signature: how the replies are sent, and what happens when one is not taken. */
export const SubmitBarHowItSends: Story = {
  render: () => <Box pt={180}>{bar(READY)}</Box>,
  play: async ({ canvasElement }) => userEvent.hover(await within(canvasElement).findByText(/^signed/)),
}

/** Three replies on a phone. */
export const SubmitBarOnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => bar(READY) }

const wide = (finding: ReviewFindingDto, scope: 'Path' | 'Repo' | 'Team', reason: 'ByDesign' | 'AcceptedRisk', text: string,
  steer?: string) =>
  storyFrame(
    <WideScopeModal
      opened
      finding={finding}
      subject={run.subject}
      reason={reason}
      scope={scope}
      text={text}
      actorName="Alice Smith"
      initialSteer={steer}
      onClose={noop}
      onConfirm={noop}
    />,
  )

/** Dismissing for the whole repo: the rule it would create, before it is confirmed. */
export const WideScopeRepo: Story = {
  render: () => wide(seededFinding(612, 'F3'), 'Repo', 'ByDesign', 'Every aggregate here has a row version.',
    'only aggregates under src/Refunds and src/Ledger'),
}

/** Suggesting it to the owning team as a note instead of a suppression. */
export const WideScopeTeam: Story = {
  render: () => wide(seededFinding(612, 'F5'), 'Team', 'AcceptedRisk', 'Additive fields ship without a version bump until 4.0.'),
}

const openDropped: Story['play'] = async ({ canvasElement }) =>
  userEvent.click(await within(canvasElement).findByRole('button', { name: /Dropped before posting/ }))

/** What the reviewers raised and Antiphon did not post, with the reason for each. */
export const Dropped: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': { items: DROPPED } }),
  render: () => storyFrame(<Box maw={820}><DroppedFindings runId={run.id} /></Box>),
  play: openDropped,
}

/** Nothing was dropped. */
export const DroppedNone: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': { items: [] } }),
  render: () => storyFrame(<Box maw={820}><DroppedFindings runId={run.id} /></Box>),
  play: openDropped,
}

/** The dropped list could not be loaded. */
export const DroppedError: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': status(500) }),
  render: () => storyFrame(<Box maw={820}><DroppedFindings runId={run.id} /></Box>),
  play: openDropped,
}

/** Checks on trial: what they would have raised, never posted and never counted. */
export const Shadow: Story = {
  render: () =>
    storyFrame(
      <Box maw={820}>
        <ShadowFindings run={{ id: run.id, shadowFindings: SHADOW_FINDINGS, shadowChecks: SHADOW_CHECKS }} />
      </Box>,
    ),
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByText('Shadow checks')),
}
