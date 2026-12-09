import { Accordion, Anchor, Badge, Group, Paper, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { CheckLink } from '../../checks/CheckLink'
import { VerificationDetails } from './VerificationDetails'
import { useDroppedFindings } from '../../useReview'

/**
 * GitHub #79: the candidates collate and the verifier dropped, collapsed under the findings and read
 * only when opened. Findings kept below the round's bar are in the list as "Not posted inline". The
 * export holds all three kinds as JSON, for scoring replays side by side.
 */
export function DroppedFindings({ runId }: { runId: string }) {
  const [open, setOpen] = useState<string | null>(null)
  const dropped = useDroppedFindings(runId, open === 'dropped')
  const items = dropped.data?.items ?? []
  return (
    <Paper withBorder radius="md" p={0}>
      <Accordion value={open} onChange={setOpen} chevronPosition="left">
        <Accordion.Item value="dropped" style={{ borderBottom: 'none' }}>
          <Accordion.Control>
            <Group justify="space-between" wrap="nowrap">
              <Stack gap={0}>
                <Text size="sm" fw={500}>
                  Dropped before posting
                </Text>
                <Text size="xs" c="dimmed">
                  Candidates that collate or the verifier dropped, and why
                </Text>
              </Stack>
              <Anchor
                size="xs"
                href={`/api/review-runs/${encodeURIComponent(runId)}/findings/export`}
                download={`review-${runId}-findings.json`}
                onClick={(e) => e.stopPropagation()}
              >
                Export JSON
              </Anchor>
            </Group>
          </Accordion.Control>
          <Accordion.Panel>
            {dropped.isLoading ? (
              <Text size="xs" c="dimmed">
                Loading…
              </Text>
            ) : dropped.isError ? (
              <Text size="xs" c="red" role="alert">
                Could not load the dropped candidates: {dropped.error instanceof Error ? dropped.error.message : 'request failed'}
              </Text>
            ) : items.length === 0 ? (
              <Text size="xs" c="dimmed">
                Nothing was dropped.
              </Text>
            ) : (
              <Stack gap={8}>
                {items.map((d, i) => (
                  <Stack key={`${d.iteration}-${d.stage}-${i}`} gap={0}>
                    <Group gap={6} wrap="nowrap">
                      <Badge size="xs" variant="light" color={d.stage === 'verify' ? 'orange' : 'gray'} tt="none">
                        {d.stage === 'verify' ? 'verifier' : d.stage}
                      </Badge>
                      <Text size="xs" ff="monospace">
                        {d.checkId ? <CheckLink checkId={d.checkId} runId={runId} /> : d.checkId}
                      </Text>
                      <Text size="xs" truncate>
                        {d.title ?? d.anchor}
                      </Text>
                    </Group>
                    <Text size="xs" c="dimmed">
                      {d.filePath}
                      {d.line != null ? `:${d.line}` : ''} · iteration {d.iteration} · {d.group}
                      {d.severity ? ` · ${d.severity}` : ''}
                      {d.confidence != null ? ` · reviewer ${d.confidence.toFixed(2)}` : ''} · {d.reason}
                    </Text>
                    <VerificationDetails verification={d.verification} />
                  </Stack>
                ))}
              </Stack>
            )}
          </Accordion.Panel>
        </Accordion.Item>
      </Accordion>
    </Paper>
  )
}
