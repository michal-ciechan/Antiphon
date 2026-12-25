import { Box } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { NOW, httpApi, seededFinding, seededRun, storyFrame } from '../runStorySeed'
import type { Draft } from './drafts'
import { FindingDetail } from './FindingDetail'
import { BUSY_THREAD, DISPUTED, FIX_REQUESTED, PARTLY_FIXED, SYNC_FAILED, fixCheck } from './findingStorySeed'

/** One finding as the run page's middle pane shows it: what is wrong, the code, the thread and the answer box. */
const meta: Meta = {
  title: 'Review/Finding detail',
  beforeEach: () => httpApi(),
}
export default meta

type Story = StoryObj

const subject = seededRun(612).subject

function Pane({ finding, initial, actorName,
  isAuthor }: { finding: ReviewFindingDto; initial?: Draft; actorName: string; isAuthor: boolean }) {
  const [draft, setDraft] = useState<Draft | undefined>(initial)
  return <FindingDetail finding={finding} subject={subject} draft={draft}
    onDraft={setDraft} actorName={actorName} isAuthor={isAuthor} now={NOW} />
}

const detail = (finding: ReviewFindingDto, initial?: Draft, actorName = 'Alice Smith') =>
  storyFrame(
    <Box maw={820}>
      <Pane finding={finding} initial={initial} actorName={actorName} isAuthor={actorName === 'Alice Smith'} />
    </Box>,
  )

/** A security blocker, seen by the author before answering. */
export const Blocker: Story = { render: () => detail(seededFinding(612, 'F1')) }

/** The author is disputing it: the reason is written and the preview shows what will be posted. */
export const Disputing: Story = {
  render: () =>
    detail(seededFinding(612, 'F3'), {
      action: 'Dispute',
      text: 'The refunds table has a row version, so the second save fails with a concurrency error. No double refund.',
    }),
}

/** Disputed twice, held twice: the finding waits for a person to rule, seen by the reviewer who can. */
export const AwaitingRuling: Story = { render: () => detail(DISPUTED, undefined, 'Hugo Martin') }

/** A long thread in which each reply was read as something else, one of them corrected by a person. */
export const BusyThread: Story = { render: () => detail(BUSY_THREAD, undefined, 'Hugo Martin') }

/** Marked fixed, but the reply never resolved the thread on GitHub. */
export const SyncFailed: Story = { render: () => detail(SYNC_FAILED) }

/** The next push was checked and the fix check is not sure: one click settles it. */
export const FixUnconfirmed: Story = {
  render: () =>
    detail({
      ...seededFinding(612, 'F3', { status: 'WillFix' }),
      fixCheck: fixCheck({ verdict: 'unverified', leaning: 'fixed', confidence: 0.65, canDecide: true }),
    }),
}

/** The coding agent was asked for the fix and nothing has been pushed since. */
export const FixRequested: Story = { render: () => detail(FIX_REQUESTED) }

/** One half is fixed, and the reply says what is left. */
export const PartlyFixed: Story = { render: () => detail(PARTLY_FIXED) }

/** Below the round's bar and in unchanged code: kept in Antiphon, no diff to show. */
export const NotPostedNoDiff: Story = { render: () => detail(seededFinding(612, 'F9')) }

/** The code under it changed, so it can no longer be answered. */
export const Outdated: Story = { render: () => detail(seededFinding(612, 'F6', { status: 'Outdated' })) }

/** The blocker on a phone. */
export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => detail(seededFinding(612, 'F1')) }
