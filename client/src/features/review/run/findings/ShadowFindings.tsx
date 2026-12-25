import { Accordion, Badge, Group, Paper, Stack, Text } from '@mantine/core'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { CheckLink } from '../../checks/CheckLink'

/**
 * GitHub #210: what the shadow checks found, apart from the real review. Shadow checks run on the PR but are never posted and
 * never count toward approval, blocking or a gate; this panel is the only place their findings and check rows appear. Hidden
 * when no shadow check was reviewed.
 */
export function ShadowFindings({ run }: { run: Pick<ReviewRunDetailDto, 'id' | 'shadowFindings' | 'shadowChecks'> }) {
  const findings = run.shadowFindings ?? []
  const checks = run.shadowChecks ?? []
  if (findings.length === 0 && checks.length === 0) return null
  const checkCount = new Set(checks.map((c) => c.checkId)).size
  return (
    <Paper withBorder radius="md" p={0} data-testid="review-shadow-findings">
      <Accordion chevronPosition="left">
        <Accordion.Item value="shadow" style={{ borderBottom: 'none' }}>
          <Accordion.Control>
            <Stack gap={0}>
              <Text size="sm" fw={500}>
                Shadow checks
              </Text>
              <Text size="xs" c="dimmed" data-testid="review-shadow-summary">
                {findings.length} {findings.length === 1 ? 'finding' : 'findings'} from {checkCount} shadow{' '}
                {checkCount === 1 ? 'check' : 'checks'} · never posted, never counted toward approval or gates
              </Text>
            </Stack>
          </Accordion.Control>
          <Accordion.Panel>
            <Stack gap={8}>
              {checks.length > 0 && (
                <Group gap={6} data-testid="review-shadow-checks">
                  {checks.map((c, i) => (
                    <Badge
                      key={`${c.iteration}-${c.checkId}-${i}`}
                      size="xs"
                      variant="light"
                      color={c.status === 'finding' ? 'orange' : c.status === 'unverified' ? 'yellow' : 'gray'}
                      tt="none"
                      title={c.detail ?? undefined}
                    >
                      {c.checkId}: {c.status} (iteration {c.iteration})
                    </Badge>
                  ))}
                </Group>
              )}
              {findings.map((f, i) => (
                <Stack key={`${f.iteration}-${f.group}-${i}`} gap={0} data-testid="review-shadow-finding">
                  <Group gap={6} wrap="nowrap">
                    <Badge size="xs" variant="light" color="violet" tt="none">
                      shadow
                    </Badge>
                    <Text size="xs" ff="monospace">
                      <CheckLink checkId={f.checkId} runId={run.id} />
                    </Text>
                    <Text size="xs" truncate>
                      {f.title}
                    </Text>
                  </Group>
                  <Text size="xs" c="dimmed">
                    {f.filePath}
                    {f.line != null ? `:${f.line}` : ''} · iteration {f.iteration} · {f.group} · {f.severity} · reviewer{' '}
                    {f.confidence.toFixed(2)}
                    {f.note ? ` · ${f.note}` : ''}
                  </Text>
                  <Text size="xs" style={{ whiteSpace: 'pre-wrap' }}>
                    {f.body}
                  </Text>
                </Stack>
              ))}
            </Stack>
          </Accordion.Panel>
        </Accordion.Item>
      </Accordion>
    </Paper>
  )
}
