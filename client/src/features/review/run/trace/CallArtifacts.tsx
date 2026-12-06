import { Box, Button, Group, Paper, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { reviewEngineKeys } from '../../../../api/reviewEngine'
import { reviewApi } from '../../reviewApi'
import { ServerPagedText } from '../workflow/ServerPagedText'
import type { CallArtifactLink } from './traceModel'

const LABELS: Record<CallArtifactLink['parts'][number], string> = {
  input: 'Request',
  output: 'Response or error body',
}

/**
 * GitHub #169: a model-call span's retained request and response (or the provider's error body), read from the execution
 * artifact attempt the span links to, a page at a time; the server redacted both when it stored them. Each part loads
 * only when opened.
 */
export function CallArtifacts({ runId, link }: { runId: string; link: CallArtifactLink }) {
  const [open, setOpen] = useState<CallArtifactLink['parts'][number] | null>(null)
  return (
    <Box data-testid="call-artifacts">
      <Group gap={6} mb={4}>
        <Text size="xs" fw={600}>
          Retained call
        </Text>
        <Text size="xs" c="dimmed">
          attempt {link.attempt}
        </Text>
        {link.parts.map((part) => (
          <Button
            key={part}
            variant={open === part ? 'light' : 'subtle'}
            size="compact-xs"
            aria-pressed={open === part}
            onClick={() => setOpen(open === part ? null : part)}
          >
            {LABELS[part]}
          </Button>
        ))}
      </Group>
      {open && (
        <Paper role="region" aria-label={`${LABELS[open]}, attempt ${link.attempt}`} withBorder p="xs">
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
