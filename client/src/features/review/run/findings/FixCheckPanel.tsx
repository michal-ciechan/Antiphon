import { Button, Code, Group, Paper, Stack, Text } from '@mantine/core'
import { TbCheck, TbX } from 'react-icons/tb'
import type { ReviewFindingDto } from '../../../../api/reviewEngine'
import { fmtAgo, shortSha } from '../../reviewFormat'
import { useDecideFixVerdict } from '../../useReview'
import { fixVerdictText } from './fixStatus'

/**
 * GitHub #320: the finding's latest fix-check verdict: what it said, its probability against the bar, the cited line and a short
 * excerpt. On an unconfirmed verdict a person settles it in one click: Confirm fixed closes the finding (no later check reopens it),
 * Still present replies on the thread and keeps it open.
 */
export function FixCheckPanel({ finding, now }: { finding: ReviewFindingDto; now: number }) {
  const decide = useDecideFixVerdict(finding.runId)
  const check = finding.fixCheck
  if (!check) return null
  const answer = (decision: 'fixed' | 'present') => decide.mutate({ findingId: finding.id, decision })
  return (
    <Paper p={6} radius="sm" bg="dark.6" data-testid="review-finding-fix-check">
      <Stack gap={4}>
        <Group gap={6} wrap="wrap">
          <Text size="xs" fw={600}>
            Fix check
          </Text>
          <Text size="xs">
            at <Code fz={11}>{shortSha(check.head)}</Code>: {fixVerdictText(check)}
          </Text>
          {check.citation && (
            <Text size="xs" ff="monospace" c="dimmed">
              {check.citation}
            </Text>
          )}
          <Text size="xs" c="dimmed">
            {fmtAgo(check.checkedAt, now)}
          </Text>
        </Group>
        {check.excerpt && (
          <Code block fz={11} mah={180} style={{ overflow: 'auto' }}>
            {check.excerpt}
          </Code>
        )}
        {check.decision && (
          <Text size="xs" c={check.decision === 'fixed' ? 'success.4' : 'danger.4'} data-testid="review-finding-fix-decision">
            {check.decision === 'fixed' ? 'Confirmed fixed' : 'Still present'} by {check.decidedBy}
            {check.decidedAt ? ` ${fmtAgo(check.decidedAt, now)}` : ''}
          </Text>
        )}
        {check.canDecide && (
          <Group gap={6}>
            <Button size="compact-xs" color="success" variant="light" leftSection={<TbCheck size={12} />} loading={decide.isPending && decide.variables?.decision === 'fixed'}
              disabled={decide.isPending} onClick={() => answer('fixed')} data-testid="review-finding-confirm-fixed">
              Confirm fixed
            </Button>
            <Button size="compact-xs" color="danger" variant="light" leftSection={<TbX size={12} />} loading={decide.isPending && decide.variables?.decision === 'present'}
              disabled={decide.isPending} onClick={() => answer('present')} data-testid="review-finding-still-present">
              Still present
            </Button>
          </Group>
        )}
      </Stack>
    </Paper>
  )
}
