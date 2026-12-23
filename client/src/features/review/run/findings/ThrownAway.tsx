import { Anchor, Badge, Group, Modal, Stack, Text, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useState } from 'react'
import { TbTrash } from 'react-icons/tb'
import { CheckLink } from '../../checks/CheckLink'
import { useDroppedFindings } from '../../useReview'
import { PlainCode } from './PlainCode'
import { VerificationDetails } from './VerificationDetails'

const BY: Record<string, string> = { verify: 'checked and found wrong', collate: 'merged or not usable' }

/** How many findings Antiphon threw away before posting, as one line under the list; the link opens them with the reason for each. */
export function ThrownAway({ runId }: { runId: string }) {
  const [open, setOpen] = useState(false)
  const phone = useMediaQuery('(max-width: 48em)', false)
  const dropped = useDroppedFindings(runId, true)
  const items = dropped.data?.items ?? []
  if (dropped.isLoading) return null
  const line = dropped.isError ? 'Could not read what Antiphon threw away'
    : items.length === 0 ? 'Antiphon threw nothing away' : `Antiphon threw away ${items.length} more`
  return (
    <>
      <Group gap={4} wrap="nowrap" pt={4} mt={4} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }} data-testid="thrown-away">
        <TbTrash size={12} color="var(--mantine-color-dimmed)" />
        <Text size="xs" c="dimmed">{line}</Text>
        {items.length > 0 && <UnstyledButton ml="auto" onClick={() => setOpen(true)}><Text size="10px" c="active.4">see why</Text>
        </UnstyledButton>}
      </Group>
      <Modal opened={open} onClose={() => setOpen(false)} size="lg" fullScreen={phone}
        title={<Text size="sm" fw={600}>Thrown away before posting · {items.length}</Text>}>
        <Stack gap={10}>
          {items.map((d, i) => (
            <Stack key={`${d.iteration}-${d.stage}-${i}`} gap={0}>
              <Group gap={6} wrap="wrap">
                <Badge size="xs" variant="light" color={d.stage === 'verify' ? 'orange' : 'gray'} tt="none">{BY[d.stage] ?? d.stage}</Badge>
                {d.checkId && <Text size="xs" ff="monospace"><CheckLink checkId={d.checkId} runId={runId} /></Text>}
                <Text size="xs" fw={500}><PlainCode>{d.title ?? d.anchor ?? ''}</PlainCode></Text>
              </Group>
              <Text size="xs">{d.reason}</Text>
              <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }}>
                {d.filePath}{d.line != null ? `:${d.line}` : ''} · round {d.iteration} · {d.group}{d.severity ? ` · ${d.severity}` : ''}
                {d.confidence != null ? ` · ${Math.round(d.confidence * 100)}% sure` : ''}
              </Text>
              <VerificationDetails verification={d.verification} />
            </Stack>
          ))}
          <Anchor size="xs" href={`/api/review-runs/${encodeURIComponent(runId)}/findings/export`}
            download={`review-${runId}-findings.json`}>Export JSON</Anchor>
        </Stack>
      </Modal>
    </>
  )
}
