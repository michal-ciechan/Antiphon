import { useState } from 'react'
import { useSuggestion } from '../../../../shared/suggestions'
import { spanName } from '../../../trace-viewer/readerModel'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { TranscriptReader, type ReaderView } from '../../../trace-viewer/TranscriptReader'
import { OpenTranscriptLink } from '../../components/OpenTranscriptLink'
import { useExecutionReader } from '../../useExecutionReader'
import { useExecutionTrace, useReviewRun } from '../../useReview'

/**
 * GitHub #147: the node panel's Transcript tab. One execution's retained attempts and transcripts (one-shot reviewers,
 * decision calls, delegated reviewers' briefs and answers) as a span tree, from
 * `GET /api/review-runs/{id}/executions/{executionId}/trace?format=otlp`. Content is off by default; "Show content"
 * refetches with `content=true`. GitHub #199: "Open full screen" opens the same tree full width in a new tab, at its own
 * URL, with the content state carried over.
 */
export function ExecutionTranscriptTrace(props: { runId: string; executionId: string }) {
  return useSuggestion('transcript-page') ? <StepReader {...props} /> : <StepTree {...props} />
}

function StepReader({ runId, executionId }: { runId: string; executionId: string }) {
  const run = useReviewRun(runId)
  const execution = run.data?.nodes.find((n) => n.id === executionId) ?? null
  const { doc, trace } = useExecutionReader(run.data, execution, null)
  const downloads = useSuggestion('transcript-downloads')
  const [view, setView] = useState<ReaderView>('steps')
  const [step, setStep] = useState<string | null>(null)
  if (!doc) return <StepTree runId={runId} executionId={executionId} />
  return (
    <section aria-label="Transcript">
      <TranscriptReader doc={doc} downloads={downloads} view={view} onView={setView} selectedId={step} onSelect={setStep}
        onPick={(id) => { setView('steps'); setStep(id) }}
        toolbar={<OpenTranscriptLink runId={runId} executionId={executionId} content />}
        tree={() => (
          <TraceViewer document={trace.data} loading={false} content onContentChange={() => {}} names={spanName} treeHeight={320}
            selection={{ spanId: step, onSpanChange: setStep }} />
        )} />
    </section>
  )
}

function StepTree({ runId, executionId }: { runId: string; executionId: string }) {
  const [content, setContent] = useState(false)
  const trace = useExecutionTrace(runId, executionId, content)
  return (
    <section aria-label="Transcript trace">
      <TraceViewer
        document={trace.data}
        loading={trace.isPending}
        error={trace.error}
        onRetry={() => void trace.refetch()}
        content={content}
        onContentChange={setContent}
        toolbar={<OpenTranscriptLink runId={runId} executionId={executionId} content={content} />}
        treeHeight={320}
        emptyText="No retained transcript for this execution."
      />
    </section>
  )
}
