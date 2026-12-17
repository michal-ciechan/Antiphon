import { describe, expect, test } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import { DiffHunk, TestMatrix, type DeckContext } from './DeckBlocks'
import type { DeckFlowNode, DeckHunk } from './deckApi'
import { subtitle } from './flowLayout'

// GitHub #318: a Read first hunk opens at its declaration with the start of the file folded, and a flow node's second line
// leaves out what the label or the colour already says.

const hunk: DeckHunk = {
  id: 'h1',
  path: 'src/LegBuilder.cs',
  header: '@@ -0,0 +1,8 @@',
  oldStart: 0,
  oldLines: 0,
  newStart: 1,
  newLines: 8,
  lines: [
    'using System;',
    'using System.Linq;',
    '',
    'namespace Acme.Orders;',
    '',
    'public sealed class LegBuilder',
    '{',
    '}',
  ].map((text, i) => ({ kind: 'add' as const, old: null, new: i + 1, text })),
}

const ctx: DeckContext = {
  pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 'Legs', baseSha: 'a'.repeat(40), headSha: 'b'.repeat(40), chips: [] },
  files: new Map(),
  hunks: new Map([[hunk.id, hunk]]),
}

// Highlighting splits a line into spans: read each rendered line's code cell.
const shown = (container: HTMLElement) =>
  [...container.querySelectorAll('[data-kind]')].map((line) => line.lastElementChild?.textContent ?? '')

describe('GitHub #318 deck display', () => {
  test('C2562 linked test rows show their case count or test type alongside the source link', () => {
    const rows = [
      { name: 'Roles_see_their_orders', detail: 'test method, 3 cases', layer: 'unit' },
      { name: 'lists the orders', detail: 'component test', layer: 'unit' },
      { name: 'shows the orders', detail: 'browser end-to-end test', layer: 'integration' },
    ] as const
    const linked = { ...ctx, pr: { ...ctx.pr, url: 'https://github.example/acme/widgets/pull/7' } }
    renderWithProviders(<TestMatrix ctx={linked} rows={rows.map((row, i) => ({
      ...row, status: 'in-pr', ref: { path: 'orders.ts', line: i + 1, inDiff: false },
    }))} />)

    const rendered = screen.getAllByRole('row').slice(1)
    expect(rendered).toHaveLength(rows.length)
    rows.forEach(({ name, detail }, i) => {
      expect(rendered[i]).toHaveTextContent(name)
      expect(within(rendered[i]).getByRole('link')).toHaveTextContent(`orders.ts:${i + 1}`)
      expect.soft(rendered[i]).toHaveTextContent(detail)
    })
  })

  test('C2562 Read first links to the visible declaration until the preamble is unfolded', async () => {
    const url = 'https://github.example/acme/widgets/pull/7'
    const file = { path: hunk.path, anchor: 'diff-123', kind: 'production', status: 'added', additions: 8, deletions: 0 }
    const linked = { ...ctx, pr: { ...ctx.pr, url }, files: new Map([[file.path, file]]) }
    renderWithProviders(<DiffHunk hunk={hunk} ctx={linked} from={6} />)

    expect(screen.getByRole('link', { name: 'src/LegBuilder.cs:6' })).toHaveAttribute('href', `${url}/files#diff-123R6`)
    await userEvent.click(screen.getByTestId('hunk-h1-unfold'))
    expect(screen.getByRole('link', { name: 'src/LegBuilder.cs:1' })).toHaveAttribute('href', `${url}/files#diff-123R1`)
  })

  test('a hunk with a start line folds the lines above it until asked', async () => {
    const { container } = renderWithProviders(<DiffHunk hunk={hunk} ctx={ctx} from={6} />)

    expect(shown(container)).toEqual(['public sealed class LegBuilder', '{', '}'])
    expect(screen.getByTestId('hunk-h1-unfold').textContent).toContain('Show 5 lines above')
    await userEvent.click(screen.getByTestId('hunk-h1-unfold'))
    expect(shown(container)).toHaveLength(8)
    expect(shown(container)[0]).toBe('using System;')
    expect(screen.queryByTestId('hunk-h1-unfold')).toBeNull()
  })

  test('a hunk without a start line shows every line', () => {
    const { container } = renderWithProviders(<DiffHunk hunk={hunk} ctx={ctx} />)

    expect(shown(container)).toHaveLength(8)
    expect(screen.queryByTestId('hunk-h1-unfold')).toBeNull()
  })

  test("a node's subtitle drops a symbol the label names and a verified provenance", () => {
    const node: DeckFlowNode = { id: 'n1', label: 'Map legs', state: 'changed', hunks: ['h1'], symbol: 'Map', provenance: 'verified' }

    expect(subtitle(node)).toBe('changed · 1 hunk')
    expect(subtitle({ ...node, label: 'Leg builder', hunks: ['h1', 'h2'] })).toBe('changed · Map · 2 hunks')
    expect(subtitle({ ...node, symbol: null, provenance: 'inferred', hunks: [] })).toBe('changed · inferred')
  })
})
