import { createElement, type ComponentProps, type ComponentType } from 'react'
import { describe, expect, test, vi } from 'vitest'
import { renderWithProviders, screen, userEvent, within } from '../../../test/utils'
import type { DeckDetail } from './deckApi'
import { deckRefUrl } from './deckLinks'
import { deckCoverage, deckCoverageLabel } from './deckCoverageSummary'
import { DeckShell } from './DeckShell'
import { FlowDiagram } from './FlowDiagram'
import { slideForKey } from './deckNav'

vi.mock('@xyflow/react', async (importOriginal) => {
  const original = await importOriginal<typeof import('@xyflow/react')>()
  type CanvasProps = ComponentProps<typeof original.ReactFlow>
  function Canvas({ nodes, nodeTypes, onNodeClick, onNodesChange }: CanvasProps) {
    return (
      <div>
        {nodes?.map((node) => {
          const View = nodeTypes?.[node.type ?? ''] as ComponentType<{ data: unknown }> | undefined
          return (
            <div key={node.id} data-y={node.position.y} onClick={(event) => onNodeClick?.(event, node)}>
              {View && createElement(View, { data: node.data })}
            </div>
          )
        })}
        <button onClick={() => onNodesChange?.([{ type: 'dimensions', id: 'send', dimensions: { width: 190, height: 166 } }])}>
          Measure wrapped step
        </button>
      </div>
    )
  }
  return { ...original, ReactFlow: Canvas, Handle: () => null }
})

const anchor = 'diff-0123456789abcdef'
const detail: DeckDetail = {
  deck: {
    id: 'd1', runId: 'r1', repo: 'acme/widgets', prNumber: 7, headSha: 'b'.repeat(40), iteration: 1, kind: 'reviewer', title: 'acme/widgets#7',
    source: 'node', slides: 4, costUsd: 0.001, createdAt: '2026-12-09T12:00:00Z', currentRun: true,
    standalonePath: '/reviews/r1/decks/d1', downloadPath: '/api/review-runs/r1/decks/d1/download',
  },
  problems: [],
  hunks: {
    version: 1,
    headSha: 'b'.repeat(40),
    files: [{ path: 'src/Lease.cs', status: 'modified', additions: 2, deletions: 1, anchor, kind: 'production' }],
    hunks: [
      {
        id: 'h1', path: 'src/Lease.cs', header: '@@ -10,3 +10,4 @@', oldStart: 10, oldLines: 3, newStart: 10, newLines: 4,
        lines: [
          { kind: 'ctx', old: 10, new: 10, text: '{' },
          { kind: 'del', old: 11, text: 'await _db.SaveChangesAsync(ct);' },
          { kind: 'add', new: 11, text: 'try { await _db.SaveChangesAsync(ct); }' },
          { kind: 'add', new: 12, text: 'finally { _lock.Release(); }' },
          { kind: 'ctx', old: 12, new: 13, text: '}' },
        ],
      },
    ],
  },
  story: {
    version: 1,
    pr: { host: 'GitHub', repo: 'acme/widgets', number: 7, title: 'Release the lease', baseSha: 'a'.repeat(40), headSha: 'b'.repeat(40),
      url: 'https://github.example/acme/widgets/pull/7', focusFile: 'src/Lease.cs', chips: [{ label: 'size S', tone: 'info' }] },
    slides: [
      { kicker: 'The change', title: 'Release the lease after the save', layout: 'two', columns: [
        [{ type: 'summary', headline: { text: 'Release the lease', label: 'inferred' }, why: { text: 'It leaked', label: 'documented' }, points: [],
          totals: { files: 1, productionAdded: 2, productionRemoved: 1, testAdded: 0, testRemoved: 0 },
          risk: { level: 'medium', reason: { text: 'Categorise says 3 of 5', label: 'verified' } } }],
        [{ type: 'files', paths: ['src/Lease.cs'] }],
      ] },
      { kicker: 'Call path', title: 'Save path', layout: 'single', columns: [[{ type: 'flow', id: 'flow1', title: 'Save path', nodes: [
        { id: 'save', label: 'Lease.SaveAsync', state: 'changed', hunks: ['h1'], provenance: 'verified', ref: { path: 'src/Lease.cs', line: 11, inDiff: true } },
        { id: 'release', label: 'Release the lock', state: 'added', hunks: ['h1'], provenance: 'verified' },
        { id: 'old', label: 'Save without release', state: 'removed', hunks: [], provenance: 'inferred' },
      ], edges: [{ from: 'save', to: 'release', state: 'added' }, { from: 'save', to: 'old', state: 'removed' }] }]] },
      { kicker: 'Questions', title: 'What to ask the author', layout: 'single', columns: [[
        { type: 'question', level: 'major', body: { text: 'Release before flush', label: 'verified' }, ask: 'Can it race?', source: 'finding',
          refs: [{ path: 'src/Lease.cs', line: 12, inDiff: true }, { path: 'src/Lease.cs', line: 3, inDiff: false }] },
      ]] },
      { kicker: 'Test plan', title: 'What is tested', layout: 'single', columns: [[{ type: 'tests', rows: [
        { layer: 'unit', status: 'in-pr', name: 'Save_releases_the_lock', ref: { path: 'src/Lease.cs', line: 12, inDiff: true } },
        { layer: 'manual', status: 'documented', name: 'Tested manually' },
        { layer: 'integration', status: 'missing', name: 'No integration testing' },
      ] }]] },
    ],
  },
}

function renderAt(hash: string) {
  window.history.replaceState(null, '', `/reviews/r1/decks/d1${hash}`)
  return renderWithProviders(<DeckShell detail={detail} />)
}

describe('the React deck (GitHub #221)', () => {
  test('C2562 long labels and subtitles wrap and leave room for the next node in the column', async () => {
    const label = 'Test builds block leg records of one booking, each with a drop copy sent to the matching trader'
    const symbol = 'SendMatchingTraderDropCopy'
    renderWithProviders(<FlowDiagram block={{
      type: 'flow', id: 'copies', title: 'Copies', edges: [], nodes: [
        { id: 'send', label, symbol, state: 'changed', provenance: 'verified', hunks: ['h1', 'h2'] },
        { id: 'next', label: 'Next', state: 'same', provenance: 'inferred', hunks: [] },
      ],
    }} after onAfterChange={vi.fn()} onOpen={vi.fn()} />)

    const step = screen.getByTestId('flow-node-send')
    for (const line of [label, `changed · ${symbol} · 2 hunks`]) {
      const text = within(step).getByText(line)
      expect.soft(text.style.getPropertyValue('--text-line-clamp')).toBe('')
      expect.soft(text).toHaveStyle({ overflowWrap: 'anywhere' })
    }
    await userEvent.click(screen.getByRole('button', { name: 'Measure wrapped step' }))
    const next = screen.getByTestId('flow-node-next').parentElement!
    expect(Number(next.dataset.y)).toBeGreaterThan(166)
  })

  test('keys move between slides and the URL keeps the slide', async () => {
    renderAt('#/3')
    expect(screen.getByTestId('deck-shell')).toHaveAttribute('data-slide', '3')
    expect(screen.getByRole('heading', { name: 'What to ask the author' })).toBeInTheDocument()

    await userEvent.keyboard('{ArrowRight}')
    expect(window.location.hash).toBe('#/4')
    await userEvent.keyboard('{Home}')
    expect(window.location.hash).toBe('#/1')
    await userEvent.keyboard('{End}')
    expect(window.location.hash).toBe('#/4')
    await userEvent.keyboard('{PageUp}')
    expect(window.location.hash).toBe('#/3')
    await userEvent.keyboard('2')
    expect(window.location.hash).toBe('#/2')
    await userEvent.keyboard(' ')
    expect(window.location.hash).toBe('#/3')
    await userEvent.keyboard('{PageDown}{ArrowLeft}')
    expect(window.location.hash).toBe('#/3')
    await userEvent.keyboard('?')
    expect(await screen.findByText('Flip flows between Before and After')).toBeInTheDocument()
    expect(slideForKey('9', 0, 4)).toBe(3)
    expect(slideForKey('x', 0, 4)).toBeNull()
  })

  test('B flips a flow between Before and After, a node opens the drawer with its hunks, and Esc closes it', async () => {
    renderAt('#/2')
    expect(screen.getByTestId('flow-node-release')).toHaveAttribute('data-state', 'added')
    expect(screen.queryByTestId('flow-node-old')).toBeNull()

    await userEvent.keyboard('b')
    expect(screen.getByTestId('flow-node-old')).toHaveAttribute('data-state', 'removed')
    expect(screen.queryByTestId('flow-node-release')).toBeNull()
    await userEvent.keyboard('B')
    expect(screen.getByTestId('flow-node-release')).toBeInTheDocument()

    await userEvent.click(screen.getByTestId('flow-node-save'))
    const hunk = await screen.findByTestId('hunk-h1')
    expect(within(hunk).getByText('@@ -10,3 +10,4 @@')).toBeInTheDocument()
    expect(hunk.querySelectorAll('[data-kind="add"]')).toHaveLength(2)
    expect(hunk.querySelectorAll('[data-kind="del"]')).toHaveLength(1)
    await userEvent.keyboard('{Escape}')
    expect(screen.queryByTestId('hunk-h1')).toBeNull()

    screen.getByTestId('flow-node-release').focus()
    await userEvent.keyboard('{Enter}')
    expect(await screen.findByTestId('hunk-h1')).toBeInTheDocument()
    await userEvent.keyboard('{ArrowRight}')
    expect(window.location.hash).toBe('#/2')
  })

  test('file:line links go to the diff anchor inside the diff and to the file at head outside it', () => {
    renderAt('#/3')
    const links = screen.getAllByTestId('deck-ref').map((a) => a.getAttribute('href'))
    expect(links).toContain(`https://github.example/acme/widgets/pull/7/files#${anchor}R12`)
    expect(links).toContain(`https://github.example/acme/widgets/blob/${'b'.repeat(40)}/src/Lease.cs#L3`)
    const files = new Map(detail.hunks.files.map((f) => [f.path, f]))
    expect(deckRefUrl({ ...detail.story.pr, url: null }, files, { path: 'src/Lease.cs', line: 1, inDiff: true })).toBeNull()
  })

  test('the test matrix shows in-pr, documented and missing rows', () => {
    renderAt('#/4')
    const rows = screen.getByTestId('deck-tests').querySelectorAll('tbody tr')
    expect([...rows].map((r) => r.getAttribute('data-status'))).toEqual(['in-pr', 'documented', 'missing'])
  })
  // GitHub #311: a slide written from part of the diff says so, with which files the model saw in full, in part or not at all; a slide
  // whose own call saw every file in full shows nothing.
  test('C311_a_slide_written_from_a_partial_diff_says_which_files_the_model_saw', async () => {
    const partial = [
      { path: 'src/Lease.cs', state: 'full' as const },
      { path: 'tests/LeaseTests.cs', state: 'headers' as const },
      { path: 'client/src/api/generated.ts', state: 'summarised' as const },
      { path: 'docs/diagram.png', state: 'noText' as const },
    ]
    const covered: DeckDetail = {
      ...detail,
      story: {
        ...detail.story,
        diffCoverage: partial,
        slides: detail.story.slides.map((slide, i) => (i === 1 ? { ...slide, diffCoverage: [{ path: 'src/Lease.cs', state: 'full' as const }] } : slide)),
      },
    }
    window.history.replaceState(null, '', '/reviews/r1/decks/d1#/1')
    renderWithProviders(<DeckShell detail={covered} />)
    const badge = screen.getByTestId('deck-coverage')
    expect(badge).toHaveTextContent('Partial diff: 1 of 4 files in full')
    await userEvent.hover(badge)
    const files = await screen.findByTestId('deck-coverage-files')
    expect(within(files).getByText('Seen in part (2)')).toBeInTheDocument()
    expect(within(files).getByText('tests/LeaseTests.cs (hunk headers only)')).toBeInTheDocument()
    expect(within(files).getByText('Not seen (1)')).toBeInTheDocument()
    expect(within(files).getByText('docs/diagram.png (no diff text)')).toBeInTheDocument()

    await userEvent.keyboard('{ArrowRight}')
    expect(screen.queryByTestId('deck-coverage')).not.toBeInTheDocument()
    expect(deckCoverageLabel(deckCoverage(null))).toBeNull()
    expect(deckCoverage(partial)?.part.map((f) => f.path)).toEqual(['tests/LeaseTests.cs', 'client/src/api/generated.ts'])
  })
})
