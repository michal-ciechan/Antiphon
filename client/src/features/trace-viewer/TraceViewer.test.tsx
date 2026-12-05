import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderWithProviders, screen, within } from '../../test/utils'
import { oneShotReviewerSpans, otlpDocument, wideTraceSpans } from './traceFixtures'
import { TraceViewer } from './TraceViewer'

describe('TraceViewer (GitHub #147)', () => {
  it('renders only a window of rows for a 2,000-span trace', () => {
    renderWithProviders(
      <TraceViewer document={otlpDocument(wideTraceSpans(2000))} loading={false} content={false} onContentChange={() => {}} />,
    )

    expect(screen.getByTestId('trace-summary')).toHaveTextContent('2,001 spans')
    const rendered = screen.getAllByRole('treeitem')
    expect(rendered.length).toBeGreaterThan(0)
    expect(rendered.length).toBeLessThan(100)
    expect(screen.getByRole('treeitem', { name: 'invoke_agent wide' })).toBeInTheDocument()
    expect(screen.queryByRole('treeitem', { name: 'chat model-1999' })).not.toBeInTheDocument()
  })

  it('shows the root summary, the failed tool roll-up, the compaction marker and the sub-agent nesting', () => {
    renderWithProviders(<TraceViewer document={otlpDocument(oneShotReviewerSpans())} loading={false} content={false} onContentChange={() => {}} />)

    const summary = screen.getByTestId('trace-summary')
    expect(summary).toHaveTextContent('claude-opus-4-1')
    expect(summary).toHaveTextContent('1.5k in / 320 out')
    expect(summary).toHaveTextContent('$0.123')
    expect(screen.getByTestId('trace-exit-code')).toHaveTextContent('exit 0')
    expect(screen.getByTestId('trace-errors')).toHaveTextContent('1 error · 1 failed tool call')

    const bash = screen.getByRole('treeitem', { name: 'execute_tool Bash' })
    expect(within(bash).getByTestId('span-failed')).toHaveTextContent('failed')
    expect(bash).toHaveAttribute('aria-level', '5')
    expect(screen.getByRole('treeitem', { name: 'invoke_agent Explore' })).toHaveAttribute('aria-level', '4')
    expect(within(screen.getByRole('treeitem', { name: 'invoke_agent security' })).getByTestId('span-error-rollup')).toHaveTextContent('1 tool error')
    expect(screen.getAllByTestId('span-compaction')).toHaveLength(1)
  })

  it('collapses a span to hide its children', async () => {
    renderWithProviders(<TraceViewer document={otlpDocument(oneShotReviewerSpans())} loading={false} content={false} onContentChange={() => {}} />)

    await userEvent.click(screen.getByRole('button', { name: 'Collapse execute_tool Task' }))
    expect(screen.queryByRole('treeitem', { name: 'invoke_agent Explore' })).not.toBeInTheDocument()
    await userEvent.click(screen.getByRole('button', { name: 'Expand execute_tool Task' }))
    expect(screen.getByRole('treeitem', { name: 'invoke_agent Explore' })).toBeInTheDocument()
  })

  it('keeps content off by default and asks for it with the toggle', async () => {
    const onContentChange = vi.fn()
    renderWithProviders(<TraceViewer document={otlpDocument(oneShotReviewerSpans())} loading={false} content={false} onContentChange={onContentChange} />)

    expect(screen.getByRole('switch', { name: /Show content/ })).not.toBeChecked()
    await userEvent.click(screen.getByRole('treeitem', { name: 'execute_tool Bash' }))
    expect(within(screen.getByTestId('trace-details')).getByTestId('no-content')).toHaveTextContent('Content is off')
    await userEvent.click(screen.getByRole('switch', { name: /Show content/ }))
    expect(onContentChange).toHaveBeenCalledWith(true)
  })

  it('shows input, output, a visible truncation marker and the diff when content is on', async () => {
    renderWithProviders(<TraceViewer document={otlpDocument(oneShotReviewerSpans(true))} loading={false} content onContentChange={() => {}} />)

    const answer = screen.getAllByRole('treeitem', { name: 'chat claude-opus-4-1' })[1]
    expect(within(answer).getByTestId('span-truncated')).toBeInTheDocument()
    await userEvent.click(answer)
    const details = screen.getByTestId('trace-details')
    expect(within(details).getByTestId('value-truncated')).toHaveTextContent('1,200 characters truncated')
    expect(within(details).getByText(/No findings\./)).toBeInTheDocument()

    await userEvent.click(screen.getByRole('treeitem', { name: 'execute_tool Edit' }))
    await userEvent.click(screen.getByRole('tab', { name: 'Diff' }))
    expect(screen.getByTestId('span-diff')).toHaveTextContent('+new')
  })
})
