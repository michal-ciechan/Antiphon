import { Button } from '@mantine/core'
import { TbExternalLink } from 'react-icons/tb'
import { transcriptPagePath, type TranscriptPageState } from '../transcriptLink'

/**
 * GitHub #199: opens one execution's transcript full width in a new browser tab, at its own shareable URL. A plain link
 * (not a router link), so it works in any panel and the browser's own "open in new tab" and "copy link" apply.
 */
export function OpenTranscriptLink({
  runId,
  executionId,
  attempt = null,
  content = false,
  label = 'Open full screen',
}: {
  runId: string
  executionId: string
  label?: string
} & TranscriptPageState) {
  return (
    <Button
      component="a"
      href={transcriptPagePath(runId, executionId, { attempt, content })}
      target="_blank"
      rel="noopener noreferrer"
      size="compact-xs"
      variant="subtle"
      leftSection={<TbExternalLink size={12} />}
      data-testid="open-transcript"
    >
      {label}
    </Button>
  )
}
