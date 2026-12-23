import { HttpResponse, http } from 'msw'
import { Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { SuggestionContext } from '../../shared/suggestions'
import { server } from '../../test/mocks/server'
import { renderWithProviders, screen, settleQueries, userEvent, within } from '../../test/utils'
import { otlpDocument } from '../trace-viewer/traceFixtures'
import { ExecutionTranscriptPage } from './ExecutionTranscriptPage'
import { executionFileName } from './executionReader'
import { createSeed } from './fake/seed'
import { forceReviewApiMode } from './reviewApi'
import { reviewersBeside } from './reviewersBeside'
import { transcriptPagePath } from './transcriptLink'
import { reviewerExecution, reviewerTranscript } from './transcriptStorySeed'

const run = createSeed(Date.parse('2026-12-21T10:00:00Z')).runs.find((r) => r.subject.prNumber === 612)!
const execution = reviewerExecution(run)
const beside = reviewersBeside(run.nodes, execution)

const readBlob = (blob: Blob) =>
  new Promise<string>((done) => {
    const reader = new FileReader()
    reader.onload = () => done(String(reader.result))
    reader.readAsText(blob)
  })

const saved: { name: string; text: Promise<string> }[] = []
beforeEach(() => {
  forceReviewApiMode('http')
  saved.length = 0
  let last: Blob
  URL.createObjectURL = (b) => ((last = b as Blob), 'blob:x')
  URL.revokeObjectURL = () => {}
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    if (this.download) saved.push({ name: this.download, text: readBlob(last) })
  })
})
afterEach(() => {
  forceReviewApiMode(null)
  vi.restoreAllMocks()
})

async function open(state: 'done' | 'failed' = 'done', path = transcriptPagePath(run.id, execution.id)) {
  server.use(
    http.get('/api/review-runs/:id', () => HttpResponse.json(run)),
    http.get('/api/review-runs/:id/executions/:executionId/artifacts', () => HttpResponse.json({
      executionId: execution.id, kind: 'Agent', items: [{ part: 'output', attempt: 2, taskId: null, available: true, reason: null }],
    })),
    http.get('/api/review-runs/:id/executions/:executionId/artifacts/output', ({ request }) =>
      HttpResponse.json(new URL(request.url).searchParams.get('offset') === '5' ? { text: 'answer', nextOffset: null }
        : { text: 'whole ', nextOffset: 5 })),
    http.get('/api/review-runs/:id/executions/:executionId/trace', ({ request, params }) => {
      const node = run.nodes.find((n) => n.id === params.executionId)
      return HttpResponse.json(otlpDocument(reviewerTranscript(new URL(request.url).searchParams.get('content') === 'true', state,
        node?.itemKey ?? undefined)))
    }),
  )
  window.history.replaceState(null, '', path)
  const { queryClient } = renderWithProviders(
    <SuggestionContext.Provider value="all">
      <Routes><Route path="/reviews/:runId/executions/:executionId/transcript" element={<ExecutionTranscriptPage />} /></Routes>
    </SuggestionContext.Provider>,
  )
  await settleQueries(queryClient)
  return queryClient
}

describe('the transcript viewer', () => {
  it('shows the finding first, then what mattered, and a moment opens its step and its link', async () => {
    await open()
    expect(within(screen.getByTestId('reader-answer')).getByText(/Over-refund race/)).toBeVisible()
    await userEvent.click(within(screen.getByTestId('reader-moments')).getByText('Ran tests: 1 of 3 failed'))
    expect(within(screen.getByTestId('step-details')).getByText('dotnet run --project tests/Refunds.Tests')).toBeVisible()
    expect(new URLSearchParams(window.location.search).get('step')).toBeTruthy()
  })
  it('keeps thinking folded until asked, and the tree one click away', async () => {
    await open()
    const thinking = screen.getAllByRole('button', { name: 'Thinking' })[0]
    expect(thinking).toHaveAttribute('aria-expanded', 'false')
    await userEvent.click(thinking)
    expect(thinking).toHaveAttribute('aria-expanded', 'true')
    await userEvent.click(screen.getByRole('radio', { name: 'Tree' }))
    expect(screen.getByRole('treeitem', { name: 'Read RefundService.cs' })).toBeInTheDocument()
    expect(new URLSearchParams(window.location.search).get('view')).toBe('tree')
  })
  it('narrows to what failed and finds text inside an output', async () => {
    await open()
    await userEvent.click(screen.getByRole('checkbox', { name: 'Failures only (2)' }))
    expect(screen.queryByRole('button', { name: 'Read RefundService.cs' })).toBeNull()
    await userEvent.click(screen.getByRole('checkbox', { name: 'Failures only (2)' }))
    await userEvent.type(screen.getByRole('textbox', { name: 'Search steps' }), 'autorefundjob.cs:71')
    expect(within(screen.getByTestId('reader-steps')).getByRole('button', { name: /^Searched for RefundAsync/ })).toBeInTheDocument()
    expect(within(screen.getByTestId('reader-steps')).queryByRole('button', { name: /^Ran tests/ })).toBeNull()
  })
  it('saves the prompt, and fetches the whole answer when the page holds a cut one', async () => {
    await open('failed')
    await userEvent.click(screen.getByRole('button', { name: 'Download transcript' }))
    const menu = within(await screen.findByRole('group', { name: 'What to download' }))
    await userEvent.click(menu.getByRole('button', { name: 'Download original prompt' }))
    await userEvent.click(menu.getByRole('button', { name: 'Download final output' }))
    await vi.waitFor(() => expect(saved).toHaveLength(2))
    const name = executionFileName(run, execution, null)
    expect(saved.map((s) => s.name)).toEqual([`${name}-prompt.txt`, `${name}-final-output.txt`])
    expect(await saved[1].text).toBe('whole answer')
    expect(menu.getByTestId('download-gaps')).toHaveTextContent('cut long text short in 1 step')
  })
  it('lands on the reviewer in the link and offers the others of its round', async () => {
    const other = beside.round.find((n) => n.id !== execution.id)!
    const queryClient = await open()
    const nav = within(screen.getByRole('navigation', { name: 'Reviewers of this round' }))
    expect(nav.getAllByRole('link', { current: 'page' })[0]).toHaveTextContent('concurrency')
    await userEvent.click(nav.getByRole('link', { name: new RegExp(other.itemKey!) }))
    await settleQueries(queryClient)
    expect(window.location.pathname).toContain(other.id)
    expect(screen.getByRole('heading', { level: 3 })).toHaveTextContent(other.itemKey!)
  })
})
