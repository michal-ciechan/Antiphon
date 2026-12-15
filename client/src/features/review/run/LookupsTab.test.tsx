import { describe, expect, it, vi } from 'vitest'
import type { ContextLookupsDto } from '../../../api/reviewEngine'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { LookupsTab } from './LookupsTab'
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
})
