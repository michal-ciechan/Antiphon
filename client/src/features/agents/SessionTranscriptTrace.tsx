import { Button } from '@mantine/core'
import { TbRefresh } from 'react-icons/tb'
import { useSessionTranscriptTrace } from '../../api/sessions'
import { TraceViewer } from '../trace-viewer/TraceViewer'
import { spanName } from '../trace-viewer/readerModel'

/**
 * GitHub #147: the session viewer's Tree: the session's stored transcript rows as a span tree
 * (`GET /api/sessions/{id}/transcript/trace?format=otlp&content=true`). A snapshot: OTLP cannot show open spans, so the steps
 * (SignalR) stay the live view and this refetches when asked.
 */
export function SessionTranscriptTrace({ sessionId, fitHeight = false }: { sessionId: string; fitHeight?: boolean }) {
  const trace = useSessionTranscriptTrace(sessionId, true, true)
  return (
    <section aria-label="Session trace" style={fitHeight ? { flexGrow: 1, minHeight: 0, overflow: 'auto' } : undefined}>
      <TraceViewer
        document={trace.data}
        loading={trace.isPending}
        error={trace.error}
        onRetry={() => void trace.refetch()}
        content
        onContentChange={() => {}}
        toolbar={
          <Button size="compact-xs" variant="subtle" leftSection={<TbRefresh size={12} />} loading={trace.isFetching} onClick={() => void trace.refetch()}>
            Refresh
          </Button>
        }
        treeHeight={300}
        names={spanName}
        emptyText="No stored transcript for this session yet."
      />
    </section>
  )
}
