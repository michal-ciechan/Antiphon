import { Anchor, Badge, Group, Paper, Stack, Table, Text, Tooltip } from '@mantine/core'
import { Link, useNavigate } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { CostText } from '../components/CostText'
import { PersonChip } from '../components/PersonChip'
import { BehindBadge, PausedBadge, RunTriggerPolicyStatus } from '../triggers/RunTriggerDetails'
import { ModelBadges, RunStatusBadge, StageText } from '../components/ReviewBadges'
import { RoundPips } from '../components/RoundPips'
import { RunActivity } from '../components/RunActivity'
import { BOT_ROUND_LIMIT, displayedRunStatus, WAITING_ON_META } from '../reviewMeta'
import { fmtAgo, runCostSplit } from '../reviewFormat'
import { RunPrRef } from '../components/RunPrRef'
import { ReviewLatestButton } from '../run/RunPauseControls'
import { summaryHumanGate } from '../run/runPause'
import { FINISHED_STATUSES } from './runFilters'
import { nonBlockingText } from './openCounts'
import { RunHealthBadge } from '../components/RunHealthBadge'
import { QueuePositionBadge } from '../components/QueuePositionBadge'
import { PendingRoundTimer } from '../run/PendingRoundTimer'
import { IgnoreBackBadge, IgnoreButton, IgnoresChip } from '../components/RunIgnore'
import { useReviewMe } from '../useReview'

export function OpenFindingsCell({ run, nonBlockingClassName }: { run: ReviewRunSummaryDto; nonBlockingClassName?: string }) {
  if (run.openFindings === 0)
    return (
      <Text size="xs" c="dimmed">
        none open
      </Text>
    )
  const nonBlocking = nonBlockingText(run)
  return (
    <Group gap={4} wrap="nowrap">
      <Text size="sm" fw={700} c={run.openBlockers > 0 ? 'danger.4' : undefined}>
        {run.openFindings}
      </Text>
      <Text size="xs" c="dimmed">
        open
      </Text>
      {nonBlocking && (
        <Tooltip label="Open findings that do not block: placed below their round's bar, or rated advice by the verifier (WorthAdviceBelow)">
          <Text size="xs" c="dimmed" className={nonBlockingClassName} data-testid="review-runs-open-nonblocking">
            ({nonBlocking})
          </Text>
        </Tooltip>
      )}
      {run.openBlockers > 0 && (
        <Badge size="xs" color="danger" variant="light">
          {run.openBlockers} blocker{run.openBlockers === 1 ? '' : 's'}
        </Badge>
      )}
    </Group>
  )
}

export function AuthorLine({ run }: { run: ReviewRunSummaryDto }) {
  const s = run.subject
  return (
    <Group gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
      <PersonChip login={s.authorLogin} displayName={s.authorDisplayName} size="xs" room="medium" />
      {s.authorResolvedBy && (
        <Tooltip multiline w={300} label={`Resolved author: ${s.authorResolvedBy}`}>
          <Badge size="xs" variant="light" color="grape" tt="none">
            resolved
          </Badge>
        </Tooltip>
      )}
    </Group>
  )
}

/** GitHub #165: an eval case run's labels: suite/case (a link to its eval), the variant and the repeat. */
export function EvalCell({ run }: { run: ReviewRunSummaryDto }) {
  const e = run.eval
  if (!e)
    return (
      <Text size="xs" c="dimmed">
        —
      </Text>
    )
  return (
    <Stack gap={0} data-testid="run-eval-label">
      <Anchor component={Link} to={`/reviews/evals/${e.evalId}`} size="xs" ff="monospace" onClick={(ev) => ev.stopPropagation()}>
        {e.suite}/{e.case}
      </Anchor>
      <Text size="xs" c="dimmed">
        {e.variant ?? 'no variant'} · #{e.repeat}
      </Text>
    </Stack>
  )
}

function RoundActions({ run }: { run: ReviewRunSummaryDto }) {
  const gate = summaryHumanGate(run)
  return (
    <>
      {gate && run.behindHeadSha && <ReviewLatestButton run={run} gate={gate} size="compact-xs" />}
      {run.pendingRound && <PendingRoundTimer run={run} gate={gate} size="compact-xs" />}
    </>
  )
}

/** The dense runs table (the operator's default view). A row opens the run. GitHub #165: an Eval column when any run is an eval case run. */
export function RunsTable({ runs, now }: { runs: ReviewRunSummaryDto[]; now: number }) {
  const navigate = useNavigate()
  const evals = runs.some((r) => !!r.eval)
  const login = useReviewMe().data?.login
  return (
    <Paper withBorder radius="md">
      <Table.ScrollContainer minWidth={1180} type="native">
        <Table verticalSpacing={6} horizontalSpacing="sm" fz="sm" highlightOnHover stickyHeader>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Pull request</Table.Th>
              <Table.Th w={170}>Stage · status</Table.Th>
              <Table.Th w={120}>Round</Table.Th>
              <Table.Th w={100}>Waiting on</Table.Th>
              <Table.Th w={140}>Findings</Table.Th>
              <Table.Th w={180}>Models</Table.Th>
              {evals && <Table.Th w={170}>Eval</Table.Th>}
              <Table.Th w={70} ta="right">
                Cost
              </Table.Th>
              <Table.Th w={90} ta="right">
                Updated
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {runs.map((r) => (
              <Table.Tr
                key={r.id}
                onClick={() => navigate(`/reviews/${r.id}`)}
                style={{ cursor: 'pointer', opacity: FINISHED_STATUSES.includes(r.status) || r.ignoredByMe ? 0.6 : 1 }}
                data-ignored={!!r.ignoredByMe}
              >
                <Table.Td maw={460}>
                  <Group gap={6} wrap="nowrap">
                    <RunPrRef run={r} />
                    <Anchor component={Link} to={`/reviews/${r.id}`} size="sm" fw={500} c="gray.1" truncate onClick={(e) => e.stopPropagation()}>
                      {r.subject.title}
                    </Anchor>
                    {/* GitHub #344: who ignores the PR, and the viewer's own Ignore. */}
                    <Group gap={4} wrap="nowrap" onClick={(e) => e.stopPropagation()}>
                      <IgnoreBackBadge run={r} />
                      <IgnoresChip run={r} />
                      {login && <IgnoreButton run={r} login={login} />}
                    </Group>
                  </Group>
                  <Group gap={8} wrap="nowrap" mt={2}>
                    <AuthorLine run={r} />
                    <Text size="xs" c="dimmed" ff="monospace" truncate>
                      {r.subject.headRef}
                    </Text>
                  </Group>
                </Table.Td>
                <Table.Td>
                  <StageText stage={r.stage} openGate={r.openGate} runId={r.id} />
                  <Group gap={4}>
                    <RunStatusBadge status={displayedRunStatus(r)} size="xs" />
                    <BehindBadge run={r} />
                    <QueuePositionBadge run={r} />
                    <PausedBadge run={r} />
                    <RoundActions run={r} />
                  </Group>
                  <RunTriggerPolicyStatus run={r} />
                  <RunActivity run={r} now={now} />
                </Table.Td>
                <Table.Td>
                  <RoundPips round={r.round} botOnly={r.botOnlyRounds} compact />
                  <Text size="xs" c={r.botOnlyRounds >= BOT_ROUND_LIMIT ? 'pink.4' : 'dimmed'} mt={2} style={{ whiteSpace: 'nowrap' }}>
                    R{r.round} · bot {r.botOnlyRounds}/{BOT_ROUND_LIMIT}
                  </Text>
                </Table.Td>
                <Table.Td>
                  {r.waitingOn ? (
                    <Badge size="sm" variant="light" color={WAITING_ON_META[r.waitingOn].color}>
                      {WAITING_ON_META[r.waitingOn].label}
                    </Badge>
                  ) : (
                    <Text size="xs" c="dimmed">
                      —
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Stack gap={2}>
                    <OpenFindingsCell run={r} />
                    <RunHealthBadge run={r} />
                  </Stack>
                </Table.Td>
                <Table.Td>
                  <ModelBadges models={r.models} max={4} />
                </Table.Td>
                {evals && (
                  <Table.Td>
                    <EvalCell run={r} />
                  </Table.Td>
                )}
                <Table.Td ta="right">
                  <CostText usd={r.costUsd} split={runCostSplit(r)} />
                </Table.Td>
                <Table.Td ta="right">
                  <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
                    {fmtAgo(r.updatedAt, now)}
                  </Text>
                </Table.Td>
              </Table.Tr>
            ))}
            {runs.length === 0 && (
              <Table.Tr>
                <Table.Td colSpan={evals ? 9 : 8}>
                  <Text size="sm" c="dimmed" ta="center" py="md">
                    No runs match these filters.
                  </Text>
                </Table.Td>
              </Table.Tr>
            )}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Paper>
  )
}
