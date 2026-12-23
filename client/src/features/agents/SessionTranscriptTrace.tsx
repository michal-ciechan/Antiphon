import { Button } from '@mantine/core'
import { useState } from 'react'
import { TbRefresh } from 'react-icons/tb'
import { useSessionTranscriptTrace } from '../../api/sessions'
import { useSuggestion } from '../../shared/suggestions'
import { TraceViewer } from '../trace-viewer/TraceViewer'
import { spanName } from '../trace-viewer/readerModel'

/**
 * GitHub #147: the session panel's "Trace view": the session's stored transcript rows as a span tree
 * (`GET /api/sessions/{id}/transcript/trace?format=otlp`). A snapshot: OTLP cannot show open spans, so the live chat
 * view (SignalR) stays the live tail and this refetches when asked. Content is off until "Show content".
 */
export function SessionTranscriptTrace({ sessionId, fitHeight = false }: { sessionId: string; fitHeight?: boolean }) {
  const reader = useSuggestion('transcript-session')
  const [content, setContent] = useState(reader)
  const trace = useSessionTranscriptTrace(sessionId, content, true)
  return (
    <section aria-label="Session trace" style={fitHeight ? { flexGrow: 1, minHeight: 0, overflow: 'auto' } : undefined}>
      <TraceViewer
        document={trace.data}
        loading={trace.isPending}
        error={trace.error}
        onRetry={() => void trace.refetch()}
        content={content}
        onContentChange={setContent}
        toolbar={
          <Button size="compact-xs" variant="subtle" leftSection={<TbRefresh size={12} />} loading={trace.isFetching} onClick={() => void trace.refetch()}>
            Refresh
          </Button>
        }
        treeHeight={reader ? 300 : 420}
        names={reader ? spanName : undefined}
        emptyText="No stored transcript for this session yet."
      />
    </section>
  )
}
