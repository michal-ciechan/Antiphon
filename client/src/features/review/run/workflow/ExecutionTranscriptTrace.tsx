import { useState } from 'react'
import { spanName } from '../../../trace-viewer/readerModel'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { TranscriptReader, type ReaderView } from '../../../trace-viewer/TranscriptReader'
import { OpenTranscriptLink } from '../../components/OpenTranscriptLink'
import { useExecutionReader } from '../../useExecutionReader'
import { useReviewRun } from '../../useReview'

/**
 * GitHub #147: the node panel's Transcript tab. One execution's retained attempts and transcripts (one-shot reviewers, decision calls,
 * delegated reviewers' briefs and answers), as the transcript page shows them. GitHub #199: "Open full screen" opens that page in a new tab.
 */
export function ExecutionTranscriptTrace({ runId, executionId }: { runId: string; executionId: string }) {
  const run = useReviewRun(runId)
  const execution = run.data?.nodes.find((n) => n.id === executionId) ?? null
  const { doc, trace } = useExecutionReader(run.data, execution, null)
  const [view, setView] = useState<ReaderView>('steps')
  const [step, setStep] = useState<string | null>(null)
  const toolbar = <OpenTranscriptLink runId={runId} executionId={executionId} />
  const tree = (
    <TraceViewer document={doc ? trace.data : undefined} loading={!run.error && (trace.isPending || trace.isPlaceholderData)}
      error={run.error ?? trace.error}
      onRetry={() => void trace.refetch()} content onContentChange={() => {}} names={spanName} treeHeight={320}
      toolbar={doc ? undefined : toolbar} emptyText="No retained transcript for this execution."
      selection={{ spanId: step, onSpanChange: setStep }} />
  )
  return (
    <section aria-label="Transcript">
      {doc ? (
        <TranscriptReader doc={doc} view={view} onView={setView} selectedId={step} onSelect={setStep}
          onPick={(id) => { setView('steps'); setStep(id) }} toolbar={toolbar} tree={() => tree} />
      ) : tree}
    </section>
  )
}
