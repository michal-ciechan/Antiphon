import { Box, Button, Group, Paper, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { reviewEngineKeys, type ExecutionArtifactPart } from '../../../../api/reviewEngine'
import { OpenTranscriptLink } from '../../components/OpenTranscriptLink'
import { reviewApi } from '../../reviewApi'
import { ServerPagedText } from '../workflow/ServerPagedText'
import type { CallArtifactLink } from './traceModel'

const LABELS: Record<CallArtifactLink['parts'][number], string> = {
  input: 'Request',
  output: 'Response or error body',
}

/** The parts the span links, each with its button label: the call's own record parts (GitHub #171), else the attempt's (#169). */
function linkedParts(link: CallArtifactLink): { part: ExecutionArtifactPart; label: string }[] {
  if (link.call) {
    const own: { part: ExecutionArtifactPart; label: string }[] = []
    if (link.call.request) own.push({ part: link.call.request, label: 'Open full request' })
    if (link.call.response) own.push({ part: link.call.response, label: 'Open full response' })
    return own
  }
  return link.parts.map((part) => ({ part, label: LABELS[part] }))
}

/**
 * GitHub #169: a model-call span's retained request and response (or the provider's error body), read from the execution
 * artifact attempt the span links to, a page at a time; the server redacted both when it stored them. Each part loads
 * only when opened. GitHub #171: a call with its own record opens its exact request and raw response ("Open full request /
 * response") and names its call id. GitHub #199: "Open transcript" opens the call's attempt full width in a new tab.
 */
export function CallArtifacts({ runId, link, content = false }: { runId: string; link: CallArtifactLink; content?: boolean }) {
  const [open, setOpen] = useState<ExecutionArtifactPart | null>(null)
  const parts = linkedParts(link)
  const label = parts.find((p) => p.part === open)?.label
  return (
    <Box data-testid="call-artifacts">
      <Group gap={6} mb={4}>
        <Text size="xs" fw={600}>
          Retained call
        </Text>
        <Text size="xs" c="dimmed">
          attempt {link.attempt}
        </Text>
        {link.call && (
          <Text size="xs" c="dimmed" data-testid="call-id">
            call {link.call.id}
          </Text>
        )}
        {parts.map(({ part, label: text }) => (
          <Button
            key={part}
            variant={open === part ? 'light' : 'subtle'}
            size="compact-xs"
            aria-pressed={open === part}
            onClick={() => setOpen(open === part ? null : part)}
          >
            {text}
          </Button>
        ))}
        <OpenTranscriptLink runId={runId} executionId={link.executionId} attempt={link.attempt} content={content} label="Open transcript" />
      </Group>
      {open && (
        <Paper role="region" aria-label={`${label}, attempt ${link.attempt}`} withBorder p="xs">
          <Stack gap={4}>
            <ServerPagedText
              key={open}
              queryKey={reviewEngineKeys.executionText(runId, link.executionId, open, link.attempt)}
              load={(offset) => reviewApi().getExecutionArtifactPage(runId, link.executionId, open, link.attempt, offset)}
            />
          </Stack>
        </Paper>
      )}
    </Box>
  )
}
