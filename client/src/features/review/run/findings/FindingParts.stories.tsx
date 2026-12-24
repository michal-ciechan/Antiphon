import { Box, Stack, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ReplyIntentDto, ReviewFindingDto, ReviewFindingFixCheckDto } from '../../../../api/reviewEngine'
import { status } from '../../../../stories/support/stubApi'
import { NOW, ago, httpApi, seededFinding, seededFindings, seededRun, storyFrame } from '../runStorySeed'
import type { Draft, Drafts } from './drafts'
import { DROPPED, SHADOW_CHECKS, SHADOW_FINDINGS, event, fixCheck, intent } from './findingStorySeed'
import { FixCheckPanel } from './FixCheckPanel'
import { ReplyIntentLine } from './ReplyIntentLine'
import { ShadowFindings } from './ShadowFindings'
import { SubmitBar } from './SubmitBar'
import { ThrownAway } from './ThrownAway'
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

const FIRST = { provider: 'cheap', model: 'jev-2' }
const SECOND = { provider: 'strong', model: 'claude-sonnet-5-6' }
const said = (label: string, text: string, read: ReplyIntentDto) => ({ label, reply: event('Reply', 'druiz', 'Dana Ruiz', 40, text, { intent: read }) })

/** GitHub #388: replies the first model was not sure of, read again by a second one that sees the thread and the commits. */
export const SecondReadings: Story = {
  render: () =>
    storyFrame(
      <Stack maw={760} gap="md">
        {[
          said('The second one counts', 'Good catch, that is handled in the follow-up branch.', intent('WillFix', {
            confidence: 0.93, option: 'fixed_elsewhere', optionSet: '3f9c2a71be04',
            judgement: { bar: 0.8, first: { outcome: 'fixed', intent: 'Fixed', confidence: 0.6, ...FIRST }, escalated: true,
              judge: { outcome: 'fixed_elsewhere', intent: 'WillFix', confidence: 0.93, ...SECOND }, decidedBy: 'judge' },
          })),
          said('Both agree', 'We hold it this long on purpose, see the runbook.', intent('ByDesign', {
            confidence: 0.9,
            judgement: { bar: 0.8, first: { outcome: 'by_design', intent: 'ByDesign', confidence: 0.71, ...FIRST }, escalated: true,
              judge: { outcome: 'by_design', intent: 'ByDesign', confidence: 0.9, ...SECOND }, decidedBy: 'judge' },
          })),
          said('No second answer', 'Hm, not sure this one matters for us.', intent('Other', {
            confidence: 0.52,
            judgement: { bar: 0.8, first: { outcome: 'other', intent: 'Other', confidence: 0.52, ...FIRST }, escalated: true, judge: null,
              decidedBy: 'first', reason: 'The judge chain gave no answer: the provider timed out.' },
          })),
          said('Sure the first time: nothing new', 'Will do in this PR.', intent('WillFix', {
            confidence: 0.97,
            judgement: { bar: 0.8, first: { outcome: 'will_fix', intent: 'WillFix', confidence: 0.97, ...FIRST }, escalated: false, decidedBy: 'first' },
          })),
        ].map(({ label, reply }) => (
          <Box key={label}>
            <Text size="xs" c="dimmed" mb={4}>{label}</Text>
            <Text size="sm">{reply.text}</Text>
            <ReplyIntentLine runId={run.id} findingId={idOf('F1')} event={reply} />
          </Box>
        ))}
      </Stack>,
    ),
}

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

const openThrownAway: Story['play'] = async ({ canvasElement }) =>
  userEvent.click(await within(canvasElement).findByText('see why'))

/** What the reviewers raised and Antiphon did not post, with the reason for each. */
export const Dropped: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': { items: DROPPED } }),
  render: () => storyFrame(<Box maw={820}><ThrownAway runId={run.id} /></Box>),
  play: openThrownAway,
}

/** Nothing was dropped. */
export const DroppedNone: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': { items: [] } }),
  render: () => storyFrame(<Box maw={820}><ThrownAway runId={run.id} /></Box>),
}

/** The dropped list could not be loaded. */
export const DroppedError: Story = {
  beforeEach: () => httpApi({ 'GET /api/review-runs/:id/findings/dropped': status(500) }),
  render: () => storyFrame(<Box maw={820}><ThrownAway runId={run.id} /></Box>),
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
