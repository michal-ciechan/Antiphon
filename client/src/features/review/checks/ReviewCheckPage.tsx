import { Alert, Anchor, Badge, Box, Button, Code, CopyButton, Group, Paper, SimpleGrid, Skeleton, Stack, Table, Text, Title } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import { TbArrowLeft, TbCheck, TbLink } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../../api/client'
import type { CheckDetail } from '../../../api/reviewChecks'
import { useByoaPageContext } from '../../byoa/byoaContext'
import { reviewCheckContribution } from '../../byoa/pageContexts'
import { FakeApiBanner } from '../components/FakeApiBanner'
import { QueryErrorAlert } from '../components/ReviewProblem'
import { currentReviewApiMode } from '../reviewApi'
import { SetBy } from '../run/SetBy'
import { RunContextLine } from './CheckLink'
import { severityColor, useCheckDetail } from './useCheckDetail'
import { PhoneTable } from '../../../shared/PhoneTable'

const short = (sha: string | null | undefined) => (sha ? sha.slice(0, 12) : '')
const percent = (rate: number | null | undefined) => (rate == null ? 'n/a' : `${Math.round(rate * 100)}%`)

function Row({ label, children }: { label: string; children: React.ReactNode }) {
  return (
    <Table.Tr>
      <Table.Th w={150} fw={500}>
        {label}
      </Table.Th>
      <Table.Td>{children}</Table.Td>
    </Table.Tr>
  )
}

function triggersText(t: CheckDetail['triggers']) {
  const parts = [
    t.globs.length ? `globs ${t.globs.join(', ')}` : null,
    t.languages.length ? `languages ${t.languages.join(', ')}` : null,
    t.tags.length ? `tags ${t.tags.join(', ')}` : null,
    t.symbols.length ? `symbols ${t.symbols.join(', ')}` : null,
  ].filter(Boolean)
  return parts.length ? parts.join('; ') : 'none: always a candidate'
}

function Definition({ detail }: { detail: CheckDetail }) {
  return (
    <Table withTableBorder fz="xs" data-testid="check-definition">
      <Table.Tbody>
        <Row label="Category">{detail.category}</Row>
        <Row label="Severity">
          <Badge size="xs" variant="light" color={severityColor(detail.severity)} tt="none">
            {detail.severity}
          </Badge>
        </Row>
        <Row label="Requires a human">{detail.requiresHuman ? 'yes' : 'no'}</Row>
        <Row label="Status">{detail.status}</Row>
        <Row label="Triggers">{triggersText(detail.triggers)}</Row>
        <Row label="Model">{detail.model ?? 'tier by severity'}</Row>
        {detail.flags.length > 0 && <Row label="Flags">{detail.flags.join(', ')}</Row>}
        {detail.relatedFiles.length > 0 && <Row label="Related files">{detail.relatedFiles.join(', ')}</Row>}
      </Table.Tbody>
    </Table>
  )
}

function Source({ detail }: { detail: CheckDetail }) {
  return (
    <Table withTableBorder fz="xs" data-testid="check-source">
      <Table.Tbody>
        <Row label="Layer">
          <Group gap={6}>
            <SetBy label={detail.layer} layers={detail.layers} />
            <Text size="xs" c="dimmed">
              {detail.layerKind} · {detail.action}
              {detail.replaced ? ` (replaces ${detail.replaced})` : ''}
            </Text>
          </Group>
        </Row>
        <Row label="File">
          {detail.file ? (
            detail.link ? (
              <Anchor href={detail.link} target="_blank" rel="noreferrer" size="xs">
                {detail.file}
              </Anchor>
            ) : (
              <Code>{detail.file}</Code>
            )
          ) : (
            <Code>{detail.source}</Code>
          )}
        </Row>
        <Row label="Commit">
          {detail.commit ? (
            detail.commitLink ? (
              <Anchor href={detail.commitLink} target="_blank" rel="noreferrer" size="xs">
                {short(detail.commit)}
              </Anchor>
            ) : (
              <Code>{short(detail.commit)}</Code>
            )
          ) : (
            <Text size="xs" c="dimmed">
              none (instance file)
            </Text>
          )}
        </Row>
        <Row label="Content hash">
          <Code title={detail.promptHash}>{short(detail.promptHash)}</Code>
        </Row>
        {detail.derivedFrom && <Row label="Derived from">{detail.derivedFrom}</Row>}
        {detail.patchedBy.length > 0 && <Row label="Patched by">{detail.patchedBy.join('; ')}</Row>}
        {detail.guard && <Row label="Guard">{detail.guard}</Row>}
        {detail.lock && <Row label="Lock">{detail.lock}</Row>}
        {detail.fields.some((f) => f.setBy !== detail.layer) && (
          <Row label="Fields set elsewhere">
            <Stack gap={2}>
              {detail.fields
                .filter((f) => f.setBy !== detail.layer)
                .map((f) => (
                  <Group key={f.field} gap={4}>
                    <Text size="xs">
                      {f.field}: <strong>{f.value}</strong>
                    </Text>
                    <SetBy label={f.setBy} layers={detail.layers} />
                  </Group>
                ))}
            </Stack>
          </Row>
        )}
      </Table.Tbody>
    </Table>
  )
}

function FullText({ detail }: { detail: CheckDetail }) {
  if (detail.sections.length === 0) return <Code block>{detail.text}</Code>
  return (
    <Stack gap="xs" data-testid="check-text">
      {detail.sections.map((s) => (
        <Box key={`${s.audience}:${s.name}`}>
          <Text size="xs" fw={600}>
            @{s.audience}: {s.name}
          </Text>
          <Box component="pre" fz="xs" p="xs" m={0} style={{ whiteSpace: 'pre-wrap', wordBreak: 'break-word', border: '1px solid var(--mantine-color-default-border)', borderRadius: 4 }}>
            {s.body}
          </Box>
        </Box>
      ))}
    </Stack>
  )
}

/**
 * Where the definition came from. GitHub #366: without a run in the URL the page reads the newest live run that used the check; an eval
 * or dry run only when no live run did, and then it says so, since its variant or enableChecks may have changed the check.
 */
function configuredBy(d: CheckDetail): string {
  if (d.from !== 'run') return 'From the instance catalogue (built-in, instance and pinned sources).'
  const kind = d.configRunKind === 'eval' ? 'eval run' : d.configRunKind === 'dry-run' ? 'dry run' : 'run'
  if (!d.run && kind !== 'run')
    return `As ${kind} ${short(d.configRunId)}'s configuration resolved it: no live run in the last ${d.stats.windowDays} days used this check, and an eval variant or a dry run's enableChecks may have changed it.`
  return `As ${kind} ${short(d.configRunId)}'s configuration resolved it.`
}

function Stats({ detail }: { detail: CheckDetail }) {
  const s = detail.stats
  const tiles: [string, string][] = [
    ['Runs selected', String(s.runsSelected)],
    ['Runs with findings', String(s.runsWithFindings)],
    ['Finding rate', percent(s.findingRate)],
    ['Findings', String(s.findings)],
    ['Dismissed', `${s.dismissed}${s.disputed ? ` (+${s.disputed} disputed)` : ''}`],
    ['Dismissal rate', percent(s.dismissalRate)],
    // GitHub #335: people's reactions on the check's GitHub finding comments.
    ['Reactions', `\u{1F44D} ${s.reactionsPositive ?? 0} \u00B7 \u{1F44E} ${s.reactionsNegative ?? 0}`],
    ['Reaction precision', percent(s.reactionPrecision)],
    // GitHub #366: eval and dry runs are counted apart, so an A/B eval does not read as production selections.
    ['Eval and dry runs (not counted)', String(s.evalRuns ?? 0)],
  ]
  return (
    <Stack gap={4} data-testid="check-stats">
      <SimpleGrid cols={{ base: 2, sm: 4, md: 8 }} spacing="xs">
        {tiles.map(([label, value]) => (
          <Paper key={label} withBorder p="xs">
            <Text size="xs" c="dimmed">
              {label}
            </Text>
            <Text size="sm" fw={600}>
              {value}
            </Text>
          </Paper>
        ))}
      </SimpleGrid>
      <Text size="xs" c="dimmed">
        Over the last {s.windowDays} days, in the runs you can read.
      </Text>
    </Stack>
  )
}

function ShadowStats({ detail }: { detail: CheckDetail }) {
  const s = detail.stats
  const recorded = [
    s.shadowRuns,
    s.shadowCandidateRuns,
    s.candidateRate,
    s.shadowSelectedRuns,
    s.shadowSelectedRate,
    s.shadowPass,
    s.shadowFinding,
    s.shadowUnverified,
    s.shadowNotApplicable,
  ].some((value) => value != null)
  if (!recorded)
    return (
      <Stack gap={4} data-testid="check-shadow-stats">
        <Text size="xs" c="dimmed">
          No shadow record in the last {s.windowDays} days.
        </Text>
      </Stack>
    )
  const count = (n: number | null | undefined) => (n == null ? 'n/a' : String(n))
  const tiles: [string, string][] = [
    ['Shadow runs', count(s.shadowRuns)],
    ['Shadow candidates', count(s.shadowCandidateRuns)],
    ['Candidate rate', percent(s.candidateRate)],
    ['Shadow selected', count(s.shadowSelectedRuns)],
    ['Shadow-selected rate', percent(s.shadowSelectedRate)],
    ['Pass', count(s.shadowPass)],
    ['Finding', count(s.shadowFinding)],
    ['Unverified', count(s.shadowUnverified)],
    ['n/a', count(s.shadowNotApplicable)],
  ]
  return (
    <Stack gap={4} data-testid="check-shadow-stats">
      <SimpleGrid cols={{ base: 2, sm: 3, md: 5 }} spacing="xs">
        {tiles.map(([label, value]) => (
          <Paper key={label} withBorder p="xs">
            <Text size="xs" c="dimmed">
              {label}
            </Text>
            <Text size="sm" fw={600}>
              {value}
            </Text>
          </Paper>
        ))}
      </SimpleGrid>
    </Stack>
  )
}

function RecentRuns({ detail }: { detail: CheckDetail }) {
  if (detail.recentRuns.length === 0)
    return (
      <Text size="xs" c="dimmed">
        No run you can read selected this check or raised findings from it in the last {detail.stats.windowDays} days.
      </Text>
    )
  return (
    <PhoneTable
      phone={{ rows: ['line', { as: 'fit', label: 'Selected' }, { as: 'fit', label: 'Shadow' }, { as: 'line', order: 1 }, { as: 'fit', label: 'Findings' }, 'fit'] }}
      withTableBorder striped fz="xs" data-testid="check-recent-runs">
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Run</Table.Th>
          <Table.Th>Selected</Table.Th>
          <Table.Th>Shadow</Table.Th>
          <Table.Th>Why</Table.Th>
          <Table.Th>Findings</Table.Th>
          <Table.Th>When</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {detail.recentRuns.map((r) => (
          <Table.Tr key={r.runId}>
            <Table.Td>
              <PrRef repo={r.repo} number={r.prNumber} url={r.url} runId={r.runId} full dimmed={false} />{' '}
              <Text span size="xs" c="dimmed">
                {r.title} · {r.status}
              </Text>
            </Table.Td>
            <Table.Td>{r.selected == null ? '' : r.selected ? 'yes' : 'no'}</Table.Td>
            <Table.Td>{r.shadowSelected == null ? '' : r.shadowSelected ? 'yes' : 'no'}</Table.Td>
            <Table.Td>{r.reason}</Table.Td>
            <Table.Td>
              {r.findings}
              {r.dismissed ? ` (${r.dismissed} dismissed)` : ''}
            </Table.Td>
            <Table.Td>{r.at ? new Date(r.at).toLocaleString() : ''}</Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
    </PhoneTable>
  )
}

/**
 * GitHub #202: `/review-checks/:checkId?run=:runId`, a check's own page: its definition (title, category, severity, requiresHuman,
 * triggers, model), its source layer with the file and commit or content hash, its full text, its recent runs and finding and dismissal
 * rates; with a run, why that run selected it and its result. The page a PR comment's check link opens.
 */
export function ReviewCheckPage() {
  const { checkId = '' } = useParams<{ checkId: string }>()
  const [params] = useSearchParams()
  const runId = params.get('run')
  const live = currentReviewApiMode() === 'http'
  const detail = useCheckDetail(checkId, runId)
  const errors = detail.error ? [getApiErrorMessage(detail.error, 'Could not load the check.')] : []
  useByoaPageContext(checkId ? reviewCheckContribution({ checkId, runId, errors }) : null)

  const back = (
    <Anchor component={Link} to={runId ? `/reviews/${encodeURIComponent(runId)}` : '/reviews'} size="xs" c="dimmed">
      <Group gap={4}>
        <TbArrowLeft size={12} /> {runId ? 'Review run' : 'Reviews'}
      </Group>
    </Anchor>
  )

  if (!live)
    return (
      <Stack gap="sm" p="md">
        <FakeApiBanner />
        {back}
        <Alert color="gray" title={checkId}>
          Check details are read from the live API.
        </Alert>
      </Stack>
    )
  if (detail.isLoading)
    return (
      <Stack gap="sm" p="md" data-testid="check-page-loading">
        <Skeleton h={12} w={110} />
        <Skeleton h={26} w="50%" />
        <Skeleton h={200} radius="md" />
      </Stack>
    )
  if (!detail.data) {
    const missing = detail.error instanceof ApiError && detail.error.status === 404
    return (
      <Stack gap="sm" p="md">
        {back}
        <QueryErrorAlert
          title={missing ? 'No such check' : 'Could not load the check'}
          error={detail.error}
          onRetry={missing ? undefined : () => void detail.refetch()}
          retrying={detail.isFetching}
        />
      </Stack>
    )
  }

  const d = detail.data
  return (
    <Stack gap="md" p="md" miw={0} maw={1100} data-testid="check-page">
      {back}
      <Group justify="space-between" align="flex-start" wrap="wrap" gap="xs">
        <Stack gap={4} miw={0}>
          <Group gap="xs" wrap="wrap">
            <Title order={3}>{d.id}</Title>
            <Badge size="sm" variant="light" color={severityColor(d.severity)} tt="none">
              {d.severity}
            </Badge>
            {d.requiresHuman && (
              <Badge size="sm" variant="light" color="grape" tt="none">
                requires a human
              </Badge>
            )}
            <SetBy label={d.layer} layers={d.layers} />
          </Group>
          <Text size="sm" fw={600}>
            {d.title}
          </Text>
          <Text size="sm" c="dimmed">
            {d.purpose}
          </Text>
          <Text size="xs" c="dimmed">
            {configuredBy(d)}
          </Text>
        </Stack>
        <CopyButton value={window.location.href}>
          {({ copied, copy }) => (
            <Button size="compact-xs" variant="light" onClick={copy} leftSection={copied ? <TbCheck size={12} /> : <TbLink size={12} />}>
              {copied ? 'Link copied' : 'Copy link'}
            </Button>
          )}
        </CopyButton>
      </Group>
      {d.problems.map((p) => (
        <Alert key={p} color="yellow" p="xs">
          {p}
        </Alert>
      ))}
      {d.run && (
        <Paper withBorder p="xs">
          <RunContextLine context={d.run} />
          {d.run.findings.length > 0 && (
            <Stack gap={2} mt={4}>
              {d.run.findings.map((f) => (
                <Anchor
                  key={f.key}
                  component={Link}
                  to={`/reviews/${encodeURIComponent(f.runId)}?tab=findings&finding=${encodeURIComponent(f.key)}`}
                  size="xs"
                >
                  {f.key} · {f.severity} · {f.status} · {f.title}
                </Anchor>
              ))}
            </Stack>
          )}
        </Paper>
      )}
      <SimpleGrid cols={{ base: 1, md: 2 }} spacing="md">
        <Stack gap={4}>
          <Text size="sm" fw={600}>
            Definition
          </Text>
          <Definition detail={d} />
        </Stack>
        <Stack gap={4}>
          <Text size="sm" fw={600}>
            Source
          </Text>
          <Source detail={d} />
        </Stack>
      </SimpleGrid>
      <Stack gap={4}>
        <Text size="sm" fw={600}>
          Finding and dismissal rates
        </Text>
        <Stats detail={d} />
      </Stack>
      <Stack gap={4}>
        <Text size="sm" fw={600}>
          Shadow statistics
        </Text>
        <ShadowStats detail={d} />
      </Stack>
      <Stack gap={4}>
        <Text size="sm" fw={600}>
          Recent runs
        </Text>
        <RecentRuns detail={d} />
      </Stack>
      <Stack gap={4}>
        <Text size="sm" fw={600}>
          Full text
        </Text>
        <FullText detail={d} />
      </Stack>
    </Stack>
  )
}
