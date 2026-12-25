import { describe, expect, it, vi } from 'vitest'
import type { ContextLookupsDto, ReviewDiffCoverageDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { LookupsTab } from './LookupsTab'
import { coverageBudget } from './diffCoverageFormat'
import { lookupSummary, lookupTarget, prefetchOutcome } from './lookupsFormat'

/** GitHub #274: the run page's Lookups tab: each group's calls in order, outside the pack by default, and repeats across groups. */

const data: ContextLookupsDto = {
  runId: 'r1',
  summary: { lookups: 4, reads: 2, heldReads: 1, changedReads: 0, unchangedReads: 1, greps: 2, globs: 0, repeated: 1 },
  iterations: [
    {
      iteration: 1,
      groups: [
        {
          group: 'correctness', lookups: 3, outsidePack: 2, turns: 2,
          items: [
            { part: 0, turn: 1, sequence: 1, tool: 'read', path: 'src/Lease.cs', searchPath: null, pattern: null, glob: null, lineStart: null, lineEnd: null, files: [], kind: 'held', outsidePack: false, alsoBy: [] },
            { part: 0, turn: 1, sequence: 2, tool: 'read', path: 'src/Retry.cs', searchPath: null, pattern: null, glob: null, lineStart: 10, lineEnd: 29, files: [], kind: 'unchanged', outsidePack: true, alsoBy: [] },
            { part: 0, turn: 2, sequence: 3, tool: 'grep', path: null, searchPath: 'src', pattern: 'ReleaseAsync', glob: '*.cs', lineStart: null, lineEnd: null, files: ['src/Lease.cs', 'src/Retry.cs'], kind: null, outsidePack: true, alsoBy: ['security'] },
          ],
        },
        {
          group: 'security', lookups: 1, outsidePack: 1, turns: 1,
          prefetched: [
            { path: 'src/Auth/Tokens.cs', placement: 'group', decision: 'full', by: 'rule', tokens: 900, reason: 'opened by this group in 3 pull requests', opened: false, cited: true, used: true },
            { path: 'src/Clock.cs', placement: 'shared', decision: 'full', by: 'model', tokens: 300, reason: 'model chose full for every group', opened: false, cited: false, used: false },
          ],
          items: [
            { part: 0, turn: 1, sequence: 1, tool: 'grep', path: null, searchPath: 'src', pattern: 'ReleaseAsync', glob: '*.cs', lineStart: null, lineEnd: null, files: [], kind: null, outsidePack: true, alsoBy: ['correctness'] },
          ],
        },
      ],
      repeats: [{ tool: 'grep', path: null, searchPath: 'src', pattern: 'ReleaseAsync', glob: '*.cs', kind: null, groups: ['correctness', 'security'], calls: 2 }],
    },
  ],
}

vi.mock('../useReview', () => ({ useContextLookups: () => ({ isLoading: false, error: null, data }) }))

describe('LookupsTab', () => {
  it('names a lookup by its file and lines, or its pattern, directory and filter', () => {
    expect(lookupTarget({ tool: 'read', path: 'src/A.cs', searchPath: null, pattern: null, glob: null, lineStart: 10, lineEnd: 29 })).toBe('src/A.cs:10-29')
    expect(lookupTarget({ tool: 'read', path: 'src/A.cs', searchPath: null, pattern: null, glob: null, lineStart: 5, lineEnd: 5 })).toBe('src/A.cs:5')
    expect(lookupTarget({ tool: 'grep', path: null, searchPath: null, pattern: 'Foo', glob: null })).toBe('"Foo" in the repo')
    expect(lookupTarget({ tool: 'glob', path: null, searchPath: 'tests', pattern: '**/*.cs', glob: null })).toBe('"**/*.cs" in tests')
    expect(lookupSummary(data.summary)).toBe(
      "4 lookups: 2 reads (1 held by the pack, 1 not: 0 changed, 1 unchanged), 2 greps, 0 globs; 1 repeated another group's lookup")
  })

  it('lists each group outside the pack by default and the repeats across groups', async () => {
    const user = userEvent.setup()
    renderWithProviders(<LookupsTab runId="r1" />)

    const repeats = screen.getByRole('table', { name: 'Lookups more than one group made' })
    expect(within(repeats).getByText('correctness, security')).toBeInTheDocument()
    const correctness = screen.getByRole('table', { name: 'Lookups of correctness' })
    expect(within(correctness).queryByText('src/Lease.cs')).toBeNull()
    expect(within(correctness).getByText('src/Retry.cs:10-29')).toBeInTheDocument()
    expect(within(correctness).getByText('"ReleaseAsync" in src [*.cs]')).toBeInTheDocument()
    expect(within(correctness).getByText('2 files')).toBeInTheDocument()
    expect(within(correctness).getByText('security')).toBeInTheDocument()

    // GitHub #275: the files prefetched for the group and what it did with them.
    const prefetched = screen.getByRole('table', { name: 'Prefetched for security' })
    expect(within(prefetched).getByText('src/Auth/Tokens.cs')).toBeInTheDocument()
    expect(within(prefetched).getByText('cited in a finding')).toBeInTheDocument()
    expect(within(prefetched).getByText('shared section')).toBeInTheDocument()
    expect(within(prefetched).getByText('ignored')).toBeInTheDocument()
    expect(screen.getByText(/2 prefetched, 1 used/)).toBeInTheDocument()
    expect(screen.queryByRole('table', { name: 'Prefetched for correctness' })).toBeNull()
    expect(prefetchOutcome({ opened: true, cited: true })).toBe('opened and cited')
    expect(prefetchOutcome({ opened: true, cited: false })).toBe('opened')

    await user.click(screen.getByRole('switch', { name: 'Only lookups outside the pack' }))
    expect(within(screen.getByRole('table', { name: 'Lookups of correctness' })).getByText('src/Lease.cs')).toBeInTheDocument()
  })
  it('C327_shows_what_each_reviewer_group_saw_and_every_production_file_none_saw', async () => {
    const user = userEvent.setup()
    const unseen = Array.from({ length: 60 }, (_, i) => `src/Unseen${i}.cs`)
    const coverage: ReviewDiffCoverageDto = {
      iteration: 2, changed: 253, whole: 120, headersOnly: 128, opened: 40, unseen: 90, productionUnseen: 60, unseenProduction: unseen, outlined: 5,
      groups: [
        { groupKey: 'security', whole: 120, opened: 12, relevant: 10, relevantUnseen: 2, unseenPaths: ['src/Auth/Token.cs', 'src/Auth/Keys.cs'], packTokens: 31000, shardTokens: 0 },
        { groupKey: 'data', whole: 131, opened: 3, relevant: 4, relevantUnseen: 0, unseenPaths: [], packTokens: 36000, shardTokens: 5500 },
      ],
      diffBudgetTokens: 60000, diffTokens: 59880, packTier: 40000, changedTokens: 140000,
      skipped: [], noDiffText: 0, noDiffTextPaths: [], diffSource: null, findingsWithoutDiff: 0, partial: true,
    }
    renderWithProviders(<LookupsTab runId="r1" coverage={coverage} />)

    const panel = screen.getByTestId('diff-coverage')
    expect(within(panel).getByText('Diff coverage, iteration 2')).toBeInTheDocument()
    expect(within(panel).getByText(
      "253 changed files: 120 whole in a reviewer's pack, 5 outlined, 128 hunk headers only, 40 opened by a reviewer; 90 no reviewer saw (60 production)")).toBeInTheDocument()
    expect(coverageBudget(coverage)).toBe(
      'The shared diff used 59,880 of its 60,000-token budget (the pack tier for changes of 40,000 tokens or more); the change is about 140,000 tokens.')
    const groups = within(panel).getByRole('table', { name: 'Coverage per reviewer group' })
    const security = within(groups).getByText('security').closest('tr')!
    expect(within(security).getByText('2 of 10')).toBeInTheDocument()
    expect(within(security).getByText('31,000')).toBeInTheDocument()
    await user.hover(within(security).getByText('2 of 10'))
    expect(await screen.findByText('src/Auth/Keys.cs')).toBeInTheDocument()
    expect(within(within(groups).getByText('data').closest('tr')!).getByText('5,500')).toBeInTheDocument()
    expect(within(panel).getByText('Production files no reviewer saw (60)')).toBeInTheDocument()
    expect(within(panel).getByText('src/Unseen59.cs')).toBeInTheDocument()

    // Coverage measured before #327 listed the first 50 and had no groups or budget.
    expect(coverageBudget({ ...coverage, diffBudgetTokens: null })).toBeNull()
  })
})
