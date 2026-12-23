import type { Meta, StoryObj } from '@storybook/react'
import { userEvent, within } from 'storybook/test'
import type { ReviewThreadDto, SectionReviewDto } from '../../api/review'
import { RenderedMarkdownReview } from './RenderedMarkdownReview'
import { sectionHash, splitSections } from './markdownSections'
import { LEDGER, ago, inApp, storyApi } from './agentsSeed'

const BEFORE = `# Settling a batch

A batch settles once a day and posts one entry per merchant.

## Who settles

The nightly job settles every open batch.

## Retries

A failed batch is retried by hand.

## Rollback

Reverse the postings with \`ledger reverse <batch>\`.
`
const AFTER = `# Settling a batch

A batch settles once a day and posts one entry per merchant.

## Who settles

The nightly job and the payout webhook both settle. The batch row is locked first, so the second caller waits.

| Caller | When |
|---|---|
| \`SettleJob\` | 02:00 every night |
| \`PayoutConfirmed\` | as each payout is confirmed |

## Retries

A failed batch is retried three times, ten minutes apart.

## Alerts

Payments on-call is paged after the third failure.

## Rollback

Reverse the postings with \`ledger reverse <batch>\`.
`
const sections = splitSections(AFTER)
const mark = (key: string, contentHash?: string): SectionReviewDto => ({
  key, contentHash: contentHash ?? sections.find((section) => section.key === key)?.hash ?? '', updatedAt: ago(30),
})
const THREADS: ReviewThreadDto[] = [
  {
    id: 'thread-1', agentId: LEDGER.id, path: 'docs/settling.md', line: 7, snippet: 'The batch row is locked first', status: 'Open',
    createdAt: ago(22), updatedAt: ago(22), comments: [{
      id: 'comment-1', author: 'Human', body: 'For how long does the second caller wait?', createdAt: ago(22),
    }],
  },
]

/** The files view's reading mode for a Markdown file: tick sections off as reviewed, comment on one, see what changed. */
const meta: Meta<typeof RenderedMarkdownReview> = {
  title: 'Agents/RenderedMarkdownReview',
  component: RenderedMarkdownReview,
  args: { agentId: LEDGER.id, path: 'docs/settling.md', workText: AFTER, baseText: BEFORE, threads: THREADS, onCommentAtLine: () => {} },
  decorators: [inApp],
  beforeEach: () => storyApi({
    'GET /api/agents/:id/review/sections': [mark('rollback'), mark('retries', sectionHash('an earlier text'))],
  }),
}
export default meta

type Story = StoryObj<typeof RenderedMarkdownReview>

/** Reading the new text: Rollback is reviewed and folded, Retries changed since it was reviewed, one section has a comment. */
export const Clean: Story = {}

/** What changed, inline. */
export const InlineDiff: Story = {
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByText('Inline diff')),
}

/** What changed, old beside new. */
export const SideBySide: Story = {
  play: async ({ canvasElement }) => userEvent.click(await within(canvasElement).findByText('Side by side')),
}

/** A file with nothing to compare against and nothing reviewed. */
export const NothingReviewed: Story = {
  args: { baseText: null, threads: [] },
  beforeEach: () => storyApi({ 'GET /api/agents/:id/review/sections': [] }),
}
