import { Alert, Anchor, Badge, Button, Checkbox, Group, Modal, NumberInput, ScrollArea, SegmentedControl, Select, Stack, Table, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbEye, TbSend } from 'react-icons/tb'
import { Link } from 'react-router'
import type { DryRunBulkPublishDto, DryRunBulkPublishRequest, DryRunBulkResult, DryRunOutcomeFilter } from '../../../api/reviewEngine'
import { ReviewProblemText } from '../components/ReviewProblem'
import { reviewProblem } from '../reviewErrors'
import { usePublishDryRuns } from '../useReview'

const RESULT_META: Record<DryRunBulkResult, { label: string; color: string }> = {
  'would-publish': { label: 'would publish', color: 'blue' },
  published: { label: 'published', color: 'success' },
  'skipped-stale': { label: 'PR moved', color: 'warning' },
  'skipped-closed': { label: 'PR closed', color: 'gray' },
  'skipped-live': { label: 'live run open', color: 'gray' },
  'skipped-superseded': { label: 'newer dry run', color: 'gray' },
  'skipped-limit': { label: 'over the limit', color: 'gray' },
  failed: { label: 'failed', color: 'danger' },
}

/** One line for a report's counts, e.g. "3 published · 1 PR moved · 1 failed". */
export function bulkPublishSummary(report: DryRunBulkPublishDto): string {
  const parts = [
    report.preview ? `${report.wouldPublish} would publish` : `${report.published} published`,
    report.skippedStale > 0 ? `${report.skippedStale} PR moved` : null,
    report.skippedClosed > 0 ? `${report.skippedClosed} PR closed` : null,
    report.skippedOther > 0 ? `${report.skippedOther} skipped` : null,
    report.failed > 0 ? `${report.failed} failed` : null,
  ]
  return parts.filter(Boolean).join(' · ')
}

function Report({ report }: { report: DryRunBulkPublishDto }) {
  if (report.items.length === 0)
    return (
      <Text size="xs" c="dimmed" data-testid="publish-dry-runs-empty">
        No dry run has anything left to publish with these filters.
      </Text>
    )
  return (
    <Stack gap={4}>
      <Text size="xs" fw={700} data-testid="publish-dry-runs-summary">
        {bulkPublishSummary(report)}
        {report.truncated && ' · more remain: run it again'}
      </Text>
      <ScrollArea.Autosize mah={320} type="auto">
        <Table striped withTableBorder fz="xs" verticalSpacing={4} data-testid="publish-dry-runs-report">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Pull request</Table.Th>
              <Table.Th>Outcome</Table.Th>
              <Table.Th>Writes</Table.Th>
              <Table.Th>Result</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {report.items.map((item) => (
              <Table.Tr key={item.runId} data-testid={`publish-dry-runs-row-${item.runId}`}>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/${item.runId}`} size="xs">
                    {item.repo}#{item.prNumber}
                  </Anchor>
                  <Text size="xs" c="dimmed" lineClamp={1}>
                    {item.title}
                  </Text>
                </Table.Td>
                <Table.Td>{item.outcome === 'clean' ? 'clean' : `${item.openFindings} findings`}</Table.Td>
                <Table.Td>{item.writes.join(', ')}</Table.Td>
                <Table.Td>
                  <Badge size="xs" variant="light" color={RESULT_META[item.result]?.color ?? 'gray'}>
                    {RESULT_META[item.result]?.label ?? item.result}
                  </Badge>
                  {item.detail && (
                    <Text size="xs" c="dimmed">
                      {item.detail}
                    </Text>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </ScrollArea.Autosize>
    </Stack>
  )
}

function BulkForm({ repos, initialRepo, onDone }: { repos: string[]; initialRepo: string | null; onDone: () => void }) {
  const publish = usePublishDryRuns()
  const [repo, setRepo] = useState<string | null>(initialRepo)
  const [maxAgeDays, setMaxAgeDays] = useState<number | ''>('')
  const [outcome, setOutcome] = useState<DryRunOutcomeFilter>('any')
  const [approve, setApprove] = useState(false)
  const [preview, setPreview] = useState<DryRunBulkPublishDto | null>(null)
  const [report, setReport] = useState<DryRunBulkPublishDto | null>(null)
  const request: DryRunBulkPublishRequest = { repo, maxAgeDays: maxAgeDays === '' ? null : maxAgeDays, outcome, approve }
  const problem = publish.error ? reviewProblem(publish.error, 'The review API refused the bulk publish.') : null
  // Changing a filter invalidates the preview, so "Publish" always posts what was last listed.
  const changed = <T,>(set: (value: T) => void) => (value: T) => {
    set(value)
    setPreview(null)
    setReport(null)
  }

  const run = (asPreview: boolean) =>
    publish.mutate(
      { ...request, preview: asPreview },
      {
        onSuccess: (result) => {
          if (asPreview) {
            setPreview(result)
            setReport(null)
            return
          }
          setReport(result)
          setPreview(null)
          notifications.show({ color: result.failed > 0 ? 'warning' : 'success', message: `Bulk publish: ${bulkPublishSummary(result)}.` })
        },
      },
    )

  const shown = report ?? preview
  return (
    <Stack gap="sm" data-testid="publish-dry-runs-form">
      <Text size="xs" c="dimmed">
        Publishes the newest dry run of each pull request that still has a recorded review (or, with approvals, a recorded approval) left to post, when the PR is open, still at the recorded head and has no live run. Nothing runs again.
      </Text>
      <Group gap="sm" align="flex-end" wrap="wrap">
        <Select size="xs" w={220} label="Repository" placeholder="All repos" clearable searchable data={repos} value={repo}
          onChange={changed(setRepo)} data-testid="publish-dry-runs-repo" />
        <NumberInput size="xs" w={140} label="Started within (days)" placeholder="any age" min={1} allowDecimal={false} value={maxAgeDays}
          onChange={(v) => changed(setMaxAgeDays)(typeof v === 'number' ? v : '')} data-testid="publish-dry-runs-age" />
        <SegmentedControl size="xs" value={outcome} onChange={(v) => changed(setOutcome)(v as DryRunOutcomeFilter)}
          data={[
            { value: 'any', label: 'Any' },
            { value: 'clean', label: 'Only clean' },
            { value: 'findings', label: 'Only with findings' },
          ]}
          data-testid="publish-dry-runs-outcome" />
      </Group>
      <Checkbox size="xs" label="Also post each recorded approval" checked={approve} onChange={(e) => changed(setApprove)(e.currentTarget.checked)}
        data-testid="publish-dry-runs-approve" />
      {problem && (
        <Alert color="danger" variant="light" p={8} title={<Text size="xs" fw={700}>Not published</Text>} data-testid="publish-dry-runs-error">
          <ReviewProblemText problem={problem} />
        </Alert>
      )}
      {shown && <Report report={shown} />}
      <Group justify="flex-end" gap="xs">
        <Button size="xs" variant="subtle" color="gray" onClick={onDone}>
          {report ? 'Done' : 'Cancel'}
        </Button>
        <Button size="xs" variant="default" leftSection={<TbEye size={14} />} loading={publish.isPending && publish.variables?.preview === true}
          onClick={() => run(true)} data-testid="publish-dry-runs-preview">
          Preview
        </Button>
        <Button size="xs" leftSection={<TbSend size={14} />} disabled={!preview || preview.wouldPublish === 0}
          loading={publish.isPending && publish.variables?.preview === false} onClick={() => run(false)} data-testid="publish-dry-runs-submit">
          {preview ? `Publish ${preview.wouldPublish}` : 'Publish'}
        </Button>
      </Group>
    </Stack>
  )
}

/**
 * GitHub #145 item 2: the Review Runs page's "Publish dry runs": preview (`?preview=true`) the unposted dry runs the filters
 * pick, then publish them, with a per-run report (published, PR moved, PR closed, failed, and why).
 */
export function PublishDryRunsModal({ opened, onClose, repos, repo }: { opened: boolean; onClose: () => void; repos: string[]; repo: string | null }) {
  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={700}>Publish dry runs</Text>} size="xl">
      {opened && <BulkForm repos={repos} initialRepo={repo} onDone={onClose} />}
    </Modal>
  )
}
