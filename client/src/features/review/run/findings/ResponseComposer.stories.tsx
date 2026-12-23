import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { httpApi, seededFinding, seededRun, storyFrame } from '../runStorySeed'
import type { Draft } from './drafts'
import { ResponseComposer } from './ResponseComposer'

/** Answering one finding, with each answer picked: what it asks for and the reply it will post. */
const meta: Meta = {
  title: 'Review/Response composer',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const subject = seededRun(612).subject
const major = seededFinding(612, 'F3')
const blocker = seededFinding(612, 'F1')

function Composer({ finding, initial }: { finding: ReviewFindingDto; initial?: Draft }) {
  const [draft, setDraft] = useState<Draft | undefined>(initial)
  return <ResponseComposer finding={finding} subject={subject} draft={draft} onChange={setDraft} actorName="Alice Smith" isAuthor />
}

const composer = (finding: ReviewFindingDto, initial?: Draft) =>
  storyFrame(
    <Box maw={620}>
      <Composer finding={finding} initial={initial} />
    </Box>,
  )

/** Nothing picked yet: the row of answers. */
export const Unanswered: Story = { render: () => composer(major) }

/** Will fix, with a note. */
export const WillFix: Story = { render: () => composer(major,
  { action: 'WillFix', text: 'Moving the save inside the lock in the next push.' }) }

/** Fixed, naming the commit. */
export const Fixed: Story = { render: () => composer(major,
  { action: 'Fixed', text: 'Fixed in 3b81f0d: the save now runs inside the lock.' }) }

/** Dismiss for this finding only: a reason and a scope. */
export const Dismiss: Story = {
  render: () => composer(major, { action: 'Dismiss', reasonCategory: 'AcceptedRisk', scope: 'Instance',
    text: 'Refunds are capped at one per minute per payment upstream.' }),
}

/** Dismiss for the whole repo: it cannot post until the rule it creates is confirmed. */
export const DismissForRepo: Story = {
  render: () => composer(major, { action: 'Dismiss', reasonCategory: 'ByDesign', scope: 'Repo',
    text: 'Every aggregate here has a row version.' }),
}

/** Dispute with no text yet: the reason is required. */
export const DisputeNeedsReason: Story = { render: () => composer(major, { action: 'Dispute', text: '' }) }

/** Dispute on a security finding: it goes to the owning team instead of being conceded by the bot. */
export const DisputeSecurity: Story = {
  render: () => composer(blocker, { action: 'Dispute',
    text: 'The gateway prefixes the key with the merchant id before it reaches this service.' }),
}

/** A question for the reviewer. */
export const Question: Story = { render: () => composer(major, { action: 'Question', text: 'Does the lock survive a Redis failover?' }) }

/** Defer to a follow-up. */
export const Defer: Story = { render: () => composer(major,
  { action: 'Defer', text: 'Tracked as payments-api#640, before partial refunds go live.' }) }

/** Not a blocker: only on blockers, with one of three reasons. */
export const NotABlocker: Story = {
  render: () => composer(blocker, { action: 'NotABlocker', reasonCategory: 'AcceptedRisk',
    text: 'One merchant is enabled until January; the key is unique within it.' }),
}

/** The last reply is still on its way to GitHub, so the answers are locked. */
export const LockedWhileSyncing: Story = { render: () => composer({ ...major, syncState: 'Pending' }) }
