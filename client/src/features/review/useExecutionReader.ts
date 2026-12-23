import { useMemo } from 'react'
import type { NodeExecutionDto, ReviewRunDetailDto } from '../../api/reviewEngine'
import { readerFromTrace } from '../trace-viewer/readerModel'
import { executionFileName } from './executionReader'
import { useExecutionTrace } from './useReview'

/** One execution's transcript, with its text, as the viewer shows it. */
export function useExecutionReader(run: ReviewRunDetailDto | undefined, execution: NodeExecutionDto | null, attempt: number | null,
  enabled = true) {
  const trace = useExecutionTrace(run?.id ?? '', execution?.id ?? '', true, attempt, enabled && !!execution)
  // Without this the page would show one reviewer's transcript under another's name while the next one loads.
  const data = trace.isPlaceholderData ? undefined : trace.data
  const doc = useMemo(
    () => (data && run && execution ? readerFromTrace(data, executionFileName(run, execution, attempt)) : null),
    [data, run, execution, attempt],
  )
  return { doc, trace }
}
