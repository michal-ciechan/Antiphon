import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { reviewEngineKeys, type NodeExecutionDto, type ReviewRunDetailDto } from '../../api/reviewEngine'
import { ServerZips, TranscriptDownload } from '../trace-viewer/TranscriptDownload'
import { REVIEW_DOWNLOAD_KINDS, reviewDownloadUrl } from './run/download/reviewDownload'
import { readWholePart } from './executionReader'
import { reviewApi } from './reviewApi'
import { useExecutionReader } from './useExecutionReader'

/** The Download menu of one reviewer's transcript. It reads the transcript with its text when first opened, if the page has not. */
export function ExecutionDownload({ run, execution, attempt, ready = false }: {
  run: ReviewRunDetailDto; execution: NodeExecutionDto; attempt: number | null; ready?: boolean
}) {
  const [asked, setAsked] = useState(false)
  const { doc, trace } = useExecutionReader(run, execution, attempt, ready || asked)
  const parts = useQuery({
    queryKey: reviewEngineKeys.executionArtifacts(run.id, execution.id),
    queryFn: () => reviewApi().listExecutionArtifacts(run.id, execution.id),
    enabled: ready || asked,
  })
  const kept = (part: 'input' | 'output') => parts.data?.items.some((i) => i.part === part && i.available
    && (attempt === null || i.attempt === attempt))
  const load = (part: 'input' | 'output') => (kept(part) ? () => readWholePart(run.id, execution.id, part, attempt) : undefined)
  const zip = (include?: (typeof REVIEW_DOWNLOAD_KINDS)[number]) =>
    reviewDownloadUrl(run.id, { executions: [execution.id] }, include ? [include.value] : undefined)
  return (
    <TranscriptDownload doc={doc} loading={trace.isFetching} whole={{ prompt: load('input'), answer: load('output') }}
      onOpen={() => setAsked(true)}
      server={<ServerZips zips={[
        { label: 'All', href: zip(), title: 'Everything below in one zip' },
        ...REVIEW_DOWNLOAD_KINDS.map((k) => ({ label: k.label, href: zip(k), title: k.description })),
      ]} />} />
  )
}
