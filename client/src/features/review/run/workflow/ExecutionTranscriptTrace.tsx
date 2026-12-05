import { useState } from 'react'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { useExecutionTrace } from '../../useReview'

/**
 * GitHub #147: the node panel's Transcript tab. One execution's retained attempts and transcripts (one-shot reviewers,
 * decision calls, delegated reviewers' briefs and answers) as a span tree, from
 * `GET /api/review-runs/{id}/executions/{executionId}/trace?format=otlp`. Content is off by default; "Show content"
 * refetches with `content=true`.
 */
export function ExecutionTranscriptTrace({ runId, executionId }: { runId: string; executionId: string }) {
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
        treeHeight={320}
        emptyText="No retained transcript for this execution."
      />
    </section>
  )
}
