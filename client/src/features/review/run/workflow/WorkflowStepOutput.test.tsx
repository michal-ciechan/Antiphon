import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import type { ReactNode } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { NodeExecutionDto, NodeStatus, WorkflowNodeDto } from '../../../../api/reviewEngine'
import { fakeReviewApi, forceReviewApiMode } from '../../reviewApi'
import { graphExecution } from './executionOutput'
import { NodeSidePanel } from './NodeSidePanel'
import { StepNodeView } from './WorkflowNodes'
import deltaOutput from './delta-output.fixture.json'

vi.mock('@xyflow/react', async (importOriginal) => ({
  ...await importOriginal<typeof import('@xyflow/react')>(),
  Handle: () => null,
}))

const def: WorkflowNodeDto = {
  id: 'categorise',
  kind: 'Decision',
  run: 'Categorise',
  description: 'Categorise the change.',
  params: { onFailure: 'continue', fallback: 'default' },
}

function execution(overrides: Partial<NodeExecutionDto> = {}): NodeExecutionDto {
  return {
    id: 'execution-1',
    nodeId: def.id,
    iteration: 1,
    kind: def.kind,
    status: 'Succeeded',
    itemKey: null,
    outcome: 'feature',
    provider: null,
    model: null,
    transport: null,
    inputTokens: 0,
    outputTokens: 0,
    costUsd: 0,
    startedAt: null,
    completedAt: null,
    summary: null,
    ...overrides,
  }
}

function renderInTheme(view: ReactNode) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <MantineProvider forceColorScheme="dark">{view}</MantineProvider>
    </QueryClientProvider>,
  )
}

function renderPanel(e: NodeExecutionDto) {
  return renderInTheme(
    <NodeSidePanel def={def} execs={[e]} iteration={1} now={0} policyPending={false} policyUnavailable={false} />,
  )
}

function renderCard(e: NodeExecutionDto) {
  return renderInTheme(
    <StepNodeView
      id={def.id}
      type="step"
      data={{
        def, status: e.status, execs: [graphExecution(e)], items: [], iterationsRun: 1, dir: 'ltr', selected: false,
        item: null, expandable: false, expanded: false, agentCount: 0, diagnostics: [], now: 0,
      }}
      positionAbsoluteX={0}
      positionAbsoluteY={0}
      isConnectable={false}
      dragging={false}
      zIndex={0}
      selectable
      deletable={false}
      selected={false}
      draggable={false}
    />,
  )
}

const deltaExecution = {
  summary: [deltaOutput.body, ...deltaOutput.warnings].join('\n'),
  warnings: deltaOutput.warnings,
}

// The parser shipped in c1743b081 reads only the persisted summary.
function legacyWarnings(summary: string) {
  const body: string[] = []
  const warnings: string[][] = []
  let part = body
  for (const line of summary.split(/\r?\n/)) {
    if (/^status antiphon\/(?:review|approval) not posted: /.test(line)) {
      part = []
      warnings.push(part)
    } else if (line.startsWith("No edge leaves '")) {
      part = body
    }
    part.push(line)
  }
  return warnings.map((lines) => lines.join('\n'))
}

describe('Workflow execution output', () => {
  const restore: Array<() => void> = []
  afterEach(() => {
    for (const undo of restore.splice(0)) undo()
  })

  it('preserves line breaks and indentation in a wrapping monospace block', () => {
    const summary = 'Changed files\n\n  M src/one.ts (+29 -0)\n  A src/two.ts (+8 -0)'
    const { container } = renderPanel(execution({ summary }))

    const output = container.querySelector('pre')
    expect(output).toBeInTheDocument()
    expect(output?.textContent).toBe(summary)
    expect(output).toHaveStyle({ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' })
    expect(output).toHaveStyle({ fontFamily: 'var(--mantine-font-family-monospace)' })
  })

  it('renders only the producer warnings and keeps the file list and routing failure in output', () => {
    const failure = "No edge leaves 'categorise' for outcome 'feature'."
    const summary = `${deltaExecution.summary}\n${failure}`
    const { container } = renderPanel(execution({ ...deltaExecution, status: 'Failed', summary }))

    expect(container.querySelector('pre')?.textContent).toBe(`${deltaOutput.body}\n${failure}`)
    const warnings = within(screen.getByRole('list', { name: 'Warnings' })).getAllByRole('listitem')
    expect(warnings.map((warning) => warning.textContent)).toEqual(deltaOutput.warnings)
  })

  it('renders the persisted response once and keeps its warning readable by an older client', () => {
    const { container } = renderPanel(execution(deltaExecution))

    expect(legacyWarnings(deltaExecution.summary)).toContain(deltaExecution.warnings[0])
    expect(container.querySelector('pre')?.textContent).toBe(deltaOutput.body)
    const warnings = within(screen.getByRole('list', { name: 'Warnings' })).getAllByRole('listitem')
    expect(warnings.map((warning) => warning.textContent)).toEqual(deltaExecution.warnings)
  })

  it.each([undefined, null])('preserves ambiguous legacy output with warnings %s as literal text', (warnings) => {
    const legacy = `${deltaExecution.summary}\n<img src=x><b>literal</b>`
    const { container } = renderPanel(execution({ summary: legacy, warnings }))

    expect(container.querySelector('pre')?.textContent).toBe(legacy)
    expect(container.querySelector('pre img, pre b')).toBeNull()
    expect(screen.queryByRole('list', { name: 'Warnings' })).not.toBeInTheDocument()
  })

  it('declares theme-aware output and keyboard focus colors', () => {
    const { container } = renderPanel(execution(deltaExecution))

    expect(container.querySelector('pre')?.parentElement).toHaveStyle({
      background: 'var(--mantine-color-default)',
      color: 'var(--mantine-color-text)',
    })
    const region = screen.getByRole('region', { name: 'Execution history' })
    expect(region.className).toMatch(/executionHistory/i)
    expect(region).toHaveStyle({ '--execution-history-focus-color': 'var(--mantine-color-text)' })
  })

  it('loads the rest of a large summary on demand one page at a time', async () => {
    const prefix = 'large summary'
    const summary = prefix + 'x'.repeat(1024 * 1024) + '<b>last page</b>'
    const { container } = renderPanel(execution({ summary }))
    const pre = () => container.querySelector('pre')

    expect(pre()?.textContent?.startsWith(prefix)).toBe(true)
    expect(pre()?.textContent?.length).toBeLessThanOrEqual(1024)
    expect(screen.queryByRole('button', { name: 'Next page' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Show full output' }))
    expect(pre()?.textContent?.length).toBeLessThanOrEqual(4096)
    await userEvent.click(screen.getByRole('button', { name: 'Last page' }))
    expect(pre()?.textContent?.endsWith('<b>last page</b>')).toBe(true)
    expect(pre()?.querySelector('b')).toBeNull()
    await userEvent.click(screen.getByRole('button', { name: 'Show preview' }))
    expect(pre()?.textContent?.startsWith(prefix)).toBe(true)
  })

  it('pages a truncated summary from the server on demand', async () => {
    const body = 'first page'.padEnd(4096, 'a') + 'b'.repeat(4096) + 'c'.repeat(1800) + 'body end'
    const warning = 'status antiphon/review not posted: ' + 'w'.repeat(3000)
    const full = `${body}\n${warning}`
    const original = fakeReviewApi.getExecutionSummaryPage
    const page = vi.fn(async (_runId: string, _executionId: string, offset = 0) => {
      const nextOffset = offset + 4096 < full.length ? offset + 4096 : null
      return { text: full.slice(offset, offset + 4096), nextOffset }
    })
    forceReviewApiMode('fake')
    fakeReviewApi.getExecutionSummaryPage = page
    restore.push(() => {
      fakeReviewApi.getExecutionSummaryPage = original
      forceReviewApiMode(null)
    })
    const { container } = renderInTheme(
      <NodeSidePanel
        def={def}
        execs={[execution({ summary: body.slice(0, 1024), summaryTruncated: true, summaryLength: body.length, warnings: [warning] })]}
        iteration={1}
        now={0}
        runId="run-1"
        policyPending={false}
        policyUnavailable={false}
      />,
    )
    const pre = () => container.querySelector('pre')

    expect(screen.queryByRole('button', { name: 'Show full output' })).toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Show full output' }))
    expect(await screen.findByText('Page 1')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'execution-1', 0)
    expect(pre()?.textContent).toBe(body.slice(0, 4096))
    await userEvent.click(screen.getByRole('button', { name: 'Next page' }))
    expect(await screen.findByText('Page 2')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'execution-1', 4096)
    await userEvent.click(screen.getByRole('button', { name: 'Next page' }))
    expect(await screen.findByText('Page 3')).toBeInTheDocument()
    expect(page).toHaveBeenLastCalledWith('run-1', 'execution-1', 8192)
    expect(pre()?.textContent).toBe(body.slice(8192))
    expect(screen.getByRole('button', { name: 'Next page' })).toBeDisabled()
    expect(page).not.toHaveBeenCalledWith('run-1', 'execution-1', 12288)
    expect(within(screen.getByRole('list', { name: 'Warnings' })).getAllByRole('listitem')).toHaveLength(1)
    await userEvent.click(screen.getByRole('button', { name: 'Previous page' }))
    expect(await screen.findByText('Page 2')).toBeInTheDocument()
    expect(pre()?.textContent).toBe(body.slice(4096, 8192))
    await userEvent.click(screen.getByRole('button', { name: 'First page' }))
    expect(await screen.findByText('Page 1')).toBeInTheDocument()
    expect(pre()?.textContent).toBe(body.slice(0, 4096))
  })

  it('copies the whole local output', async () => {
    const user = userEvent.setup()
    const summary = 'first line\n  indented\n' + 'x'.repeat(9000) + '\nlast line'
    renderPanel(execution({ summary }))

    await user.click(screen.getByRole('button', { name: 'Copy output' }))
    expect(await navigator.clipboard.readText()).toBe(summary)
  })

  it('keeps wide execution rows in a keyboard-focusable horizontal scroll region', async () => {
    const outcome = 'feature-with-a-wide-decision-outcome'
    renderPanel(execution({
      outcome, itemKey: 'a-wide-reviewer-group-name', model: 'claude-opus-4-7', inputTokens: 10000, outputTokens: 2000,
    }))

    const region = screen.getByRole('region', { name: 'Execution history' })
    expect(region).toHaveStyle({ overflowX: 'auto', maxWidth: '100%' })
    const table = within(region).getByRole('table')
    expect(table).toHaveStyle({ whiteSpace: 'nowrap' })
    expect(within(table).getByRole('columnheader', { name: 'Time' })).toBeVisible()
    expect(within(table).getByText(`→ ${outcome}`)).toBeVisible()
    await userEvent.tab()
    expect(region).toHaveFocus()
  })
})

describe('Workflow graph outcome', () => {
  it.each([
    ['Succeeded', 'Succeeded', 'feature', 'feature'],
    ['Failed', 'Failed', 'feature', null],
    ['Skipped', 'Skipped', null, null],
    ['FailedContinued', 'Failed, continued', 'affected', 'affected'],
  ] as const)('shows the recorded %s outcome and its route', (status: NodeStatus, label, outcome, route) => {
    renderCard(execution({ status, outcome }))

    expect(screen.getByText(label, { exact: true })).toBeVisible()
    if (route) expect(screen.getByText(route, { exact: true })).toBeVisible()
    else if (outcome) expect(screen.queryByText(outcome, { exact: true })).not.toBeInTheDocument()
  })

  it('shows the first output line of a successful step without a labelled route', () => {
    renderCard(execution({ outcome: null, summary: '2 kept, 2 disproved\nMore detail' }))

    expect(screen.getByText('2 kept, 2 disproved')).toBeVisible()
    expect(screen.queryByText('More detail')).not.toBeInTheDocument()
  })

  it('bounds the displayed and titled preview of a long first line', () => {
    const prefix = 'large summary'
    renderCard(execution({ outcome: null, summary: prefix + 'x'.repeat(1024 * 1024) }))

    const preview = screen.getByText(new RegExp(`^${prefix}`))
    expect(preview.textContent?.length).toBeLessThanOrEqual(160)
    expect(preview.getAttribute('title')?.length ?? 0).toBeLessThanOrEqual(160)
  })
})
