import { EvalCasePull } from './EvalCasePull'
import { Fragment, useState } from 'react'
import { Anchor, Badge, Group, Paper, Skeleton, Stack, Switch, Table, Text, Title, UnstyledButton } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft, TbChevronDown, TbChevronRight } from 'react-icons/tb'
import { Link, useSearchParams } from 'react-router'
import {
  compareReviewEvals,
  getReviewEvalTraceDiffMany,
  reviewEvalKeys,
  type ReviewEvalComparisonCellDto,
  type ReviewEvalComparisonColumnDto,
  type ReviewEvalComparisonDto,
  type ReviewEvalComparisonHitDto,
  type ReviewReplyIntentStatsDto,
} from '../../../api/reviewEvals'
import { useSuggestion } from '../../../shared/suggestions'
import { QueryErrorAlert } from '../components/ReviewProblem'
import { fmtCost } from '../reviewFormat'
import { EvalTraceMultiDiffTable } from './EvalTraceMultiDiffTable'
import { fmtStat } from './evalFormat'

const pct = (v: number) => `${Math.round(v * 100)}%`
const num = (v: number) => (Number.isInteger(v) ? `${v}` : v.toFixed(1))

const share = (v: number) => v.toFixed(2)
const replySecs = (v: number) => `${v.toFixed(1)}s`

const secs = (v: number) => (v >= 60 ? `${(v / 60).toFixed(1)}m` : `${Math.round(v)}s`)

/**
 * GitHub #387: how the reply classifier read the suite's reply cases: right answers, replies that would close a finding wrongly, whether its
 * confidence tells right from wrong, and which answers it mixed up.
 */
function ReplyMeasures({ s }: { s: ReviewReplyIntentStatsDto }) {
  const mixed = s.confusion.filter((c) => !c.right)
  return (
    <Stack gap={0} data-testid="comparison-replies">
      <Text size="xs" ff="monospace">
        replies {fmtStat(s.accuracy, pct)} right of {s.judged}
      </Text>
      <Text size="xs" ff="monospace" c={s.wrongCloses.mean ? 'red' : 'dimmed'}>
        closes wrongly {fmtStat(s.wrongCloses, num)} of {s.mustStayOpen}
      </Text>
      {(s.calibration.n > 0 || s.latencySeconds.n > 0 || s.costPerCallUsd.n > 0) && (
        <Text size="xs" ff="monospace" c="dimmed">
          {[
            s.calibration.n > 0 && `calibration ${fmtStat(s.calibration, share)}`,
            s.latencySeconds.n > 0 && `${fmtStat(s.latencySeconds, replySecs)} a call`,
            s.costPerCallUsd.n > 0 && `${fmtStat(s.costPerCallUsd, (v) => `$${v.toFixed(4)}`)} a call`,
          ].filter(Boolean).join(' · ')}
        </Text>
      )}
      {mixed.map((c) => (
        <Text key={`${c.expected}:${c.answered}`} size="xs" ff="monospace" c="orange">
          {c.expected} read as {c.answered} ×{c.count}
        </Text>
      ))}
    </Stack>
  )
}

function Measures({
  s,
}: {
  s: Pick<ReviewEvalComparisonCellDto, 'recall' | 'mustNotPostFailures' | 'noise' | 'costUsd' | 'findings' | 'missedMustFinds' | 'latencySeconds' | 'replyIntent'>
}) {
  const hasFindings = (s.findings?.n ?? 0) > 0
  const hasLatency = (s.latencySeconds?.n ?? 0) > 0
  const showReplies = useSuggestion('evals-reply-intent')
  // A case that only tests the reply classifier runs no review, so it has none of the review's measures.
  if (showReplies && s.replyIntent && s.recall.n === 0 && !hasFindings)
    return (
      <Stack gap={0}>
        <ReplyMeasures s={s.replyIntent} />
        <Text size="xs" ff="monospace" c="dimmed">
          {fmtStat(s.costUsd, fmtCost)}
        </Text>
      </Stack>
    )
  return (
    <Stack gap={0}>
      <Text size="xs" ff="monospace">
        recall {fmtStat(s.recall, pct)}
      </Text>
      <Text size="xs" ff="monospace" c={s.mustNotPostFailures.mean ? 'red' : 'dimmed'}>
        must-not-post ✗ {fmtStat(s.mustNotPostFailures, num)}
      </Text>
      <Text size="xs" ff="monospace" c="dimmed">
        noise {fmtStat(s.noise, num)} · {fmtStat(s.costUsd, fmtCost)}
      </Text>
      {/* GitHub #173: the A/B columns: findings raised, must-finds missed and the reviewers' wall time. */}
      {(hasFindings || hasLatency) && (
        <Text size="xs" ff="monospace" c="dimmed" data-testid="comparison-ab">
          {hasFindings && s.findings && s.missedMustFinds
            ? `findings ${fmtStat(s.findings, num)} · missed ${fmtStat(s.missedMustFinds, num)}`
            : ''}
          {hasFindings && hasLatency ? ' · ' : ''}
          {hasLatency && s.latencySeconds ? `latency ${fmtStat(s.latencySeconds, secs)}` : ''}
        </Text>
      )}
      {showReplies && s.replyIntent && <ReplyMeasures s={s.replyIntent} />}
    </Stack>
  )
}

/**
 * GitHub #172: the context columns of one eval: reviewer Read / Grep calls (on files the pack held, and on files it did not),
 * the reads avoided against the first column, the share of opened files the context plan marked skip, and the packs' and prompt
 * cache's tokens. Nothing when the eval measured none.
 */
function ContextMeasures({ c }: { c: ReviewEvalComparisonColumnDto }) {
  const tokens = (v: number) => (v >= 1000 ? `${(v / 1000).toFixed(1)}k` : `${Math.round(v)}`)
  const hasReads = (c.reads?.n ?? 0) > 0
  const hasTokens = (c.firstRequestTokens?.n ?? 0) > 0
  // GitHub #173 follow-up: the reviewer calls of the CLI-vs-API A/B: turns, tool-loop calls and the split usage.
  const r = c.reviewers
  const hasReviewers = (r?.calls.n ?? 0) > 0
  if (!hasReads && !hasTokens && !hasReviewers) return null
  return (
    <Stack gap={0} mt={4} data-testid="comparison-context">
      {hasReads && c.reads && c.heldReads && c.missedReads && (
        <Text size="xs" ff="monospace" c="dimmed">
          reads {fmtStat(c.reads, num)} (held {fmtStat(c.heldReads, num)}, missed {fmtStat(c.missedReads, num)})
          {c.readsAvoided != null ? ` · avoided ${num(c.readsAvoided)}` : ''}
        </Text>
      )}
      {hasReads && c.planSkipShare && (c.planSkipShare.n ?? 0) > 0 && (
        <Text size="xs" ff="monospace" c="dimmed">
          opened but planned skip {fmtStat(c.planSkipShare, pct)}
        </Text>
      )}
      {hasTokens && c.firstRequestTokens && c.cacheReadTokens && c.cacheWriteTokens && (
        <Text size="xs" ff="monospace" c="dimmed">
          packs {fmtStat(c.firstRequestTokens, tokens)} · cache {fmtStat(c.cacheReadTokens, tokens)} read, {fmtStat(c.cacheWriteTokens, tokens)} written
        </Text>
      )}
      {hasReviewers && r && (
        <Text size="xs" ff="monospace" c="dimmed" data-testid="comparison-reviewers">
          reviewers {fmtStat(r.calls, num)} · turns {fmtStat(r.turns, num)} · tool loop {fmtStat(r.toolLoopCalls, num)} · in{' '}
          {fmtStat(r.uncachedInputTokens, tokens)} uncached, {fmtStat(r.cacheWriteTokens, tokens)} written, {fmtStat(r.cacheReadTokens, tokens)} read · out{' '}
          {fmtStat(r.outputTokens, tokens)} · {fmtStat(r.costUsd, fmtCost)}
        </Text>
      )}
    </Stack>
  )
}

/** One expectation's outcome in one run: a link to the finding it matched and to the run's trace (its transcripts). */
function Hit({ hit, column }: { hit: ReviewEvalComparisonHitDto; column: ReviewEvalComparisonColumnDto }) {
  const linkable = !column.imported && !!hit.runId
  return (
    <Group gap={4} wrap="nowrap" title={hit.detail}>
      <Text size="xs" c={hit.passed ? 'green' : 'red'}>
        {hit.passed ? '✓' : '✗'}
      </Text>
      <Text size="xs" c="dimmed">
        #{hit.repeat}
      </Text>
      {linkable && hit.findingKey ? (
        <Anchor component={Link} to={`/reviews/${hit.runId}?finding=${encodeURIComponent(hit.findingKey)}`} size="xs" ff="monospace">
          {hit.findingKey}
        </Anchor>
      ) : (
        <Text size="xs" ff="monospace" c="dimmed" truncate maw={160}>
          {hit.findingKey ?? hit.detail}
        </Text>
      )}
      {linkable && (
        <Anchor component={Link} to={`/reviews/${hit.runId}?tab=trace`} size="xs" c="dimmed">
          transcript
        </Anchor>
      )}
    </Group>
  )
}

/**
 * GitHub #165: N evals of one suite in one table, variants (columns) by case (rows): recall, must-not-post failures, noise and
 * cost, each as the mean over repeats with the range. A case opens to its expectations, each with every eval's runs: whether
 * it held, the finding it matched and the run's transcripts.
 */
export function EvalComparisonTable({ comparison }: { comparison: ReviewEvalComparisonDto }) {
  const [open, setOpen] = useState<string[]>([])
  const columns = comparison.columns
  const toggle = (name: string) => setOpen((o) => (o.includes(name) ? o.filter((x) => x !== name) : [...o, name]))
  return (
    <Paper withBorder radius="md">
      <Table.ScrollContainer minWidth={260 + 220 * columns.length} type="native">
        <Table verticalSpacing={6} horizontalSpacing="sm" fz="sm" withColumnBorders aria-label="Eval comparison">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Case</Table.Th>
              {columns.map((c) => (
                <Table.Th key={c.evalId}>
                  <Stack gap={0}>
                    <Group gap={4} wrap="nowrap">
                      <Text size="sm" fw={600}>
                        {c.label}
                      </Text>
                      {c.imported && (
                        <Badge size="xs" variant="light" color="grape">
                          imported
                        </Badge>
                      )}
                    </Group>
                    <Anchor component={Link} to={`/reviews/evals/${c.evalId}`} size="xs" ff="monospace" c="dimmed">
                      {c.evalId}
                    </Anchor>
                    <Text size="xs" c="dimmed">
                      {c.passed}/{c.scored} passed{c.repeats > 1 ? ` · ${c.repeats} repeats` : ''}
                    </Text>
                  </Stack>
                </Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            <Table.Tr data-testid="comparison-suite-row">
              <Table.Td>
                <Text size="sm" fw={600}>
                  {comparison.suite} (per repeat)
                </Text>
              </Table.Td>
              {columns.map((c) => (
                <Table.Td key={c.evalId}>
                  <Measures s={c} />
                  <ContextMeasures c={c} />
                </Table.Td>
              ))}
            </Table.Tr>
            {comparison.cases.map((row) => {
              const expanded = open.includes(row.case)
              return (
                <Fragment key={row.case}>
                  <Table.Tr data-testid="comparison-case-row">
                    <Table.Td>
                      <UnstyledButton onClick={() => toggle(row.case)} aria-expanded={expanded} aria-label={`Expectations of ${row.case}`}>
                        <Group gap={4} wrap="nowrap">
                          {expanded ? <TbChevronDown size={12} /> : <TbChevronRight size={12} />}
                          <Text size="sm" ff="monospace">
                            {row.case}
                          </Text>
                        </Group>
                      </UnstyledButton>
                      <EvalCasePull pull={row.pull} />
                    </Table.Td>
                    {row.cells.map((cell) => (
                      <Table.Td key={cell.evalId}>
                        <Measures s={cell} />
                        <Text size="xs" c="dimmed">
                          {cell.passed}/{cell.runs.length} passed
                        </Text>
                      </Table.Td>
                    ))}
                  </Table.Tr>
                  {expanded &&
                    row.expectations.map((expectation) => (
                      <Table.Tr key={`${row.case}:${expectation.expectation}`} data-testid="comparison-expectation-row">
                        <Table.Td pl="lg">
                          <Text size="xs">{expectation.expectation}</Text>
                        </Table.Td>
                        {expectation.outcomes.map((outcome, i) => (
                          <Table.Td key={outcome.evalId}>
                            <Text size="xs" c={outcome.total > 0 && outcome.passed === outcome.total ? 'green' : outcome.passed === 0 ? 'red' : 'orange'}>
                              {outcome.total === 0 ? 'not run' : `${outcome.passed}/${outcome.total}`}
                            </Text>
                            {outcome.hits.map((hit) => (
                              <Hit key={`${hit.runId}:${hit.repeat}`} hit={hit} column={columns[i]} />
                            ))}
                          </Table.Td>
                        ))}
                      </Table.Tr>
                    ))}
                </Fragment>
              )
            })}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </Paper>
  )
}

/** /reviews/evals/compare?evals=a,b,c — GitHub #165: N evals of one suite, variants by case, and their traces aligned. */
export function ReviewEvalComparePage() {
  const [params] = useSearchParams()
  const evals = (params.get('evals') ?? '')
    .split(',')
    .map((e) => e.trim())
    .filter(Boolean)
  const [showTraces, setShowTraces] = useState(false)
  const [showSame, setShowSame] = useState(false)
  const comparison = useQuery({
    queryKey: reviewEvalKeys.compare(evals),
    queryFn: () => compareReviewEvals(evals),
    enabled: evals.length >= 2,
    retry: false,
  })
  const traces = useQuery({
    queryKey: reviewEvalKeys.traceDiffMany(evals),
    queryFn: () => getReviewEvalTraceDiffMany(evals),
    enabled: evals.length >= 2 && showTraces,
    retry: false,
  })
  const labels = comparison.data?.columns.map((c) => c.label) ?? evals

  return (
    <Stack gap="sm" p="md">
      <Anchor component={Link} to="/reviews/evals" size="xs" c="dimmed">
        <Group gap={4}>
          <TbArrowLeft size={12} /> Evals
        </Group>
      </Anchor>
      <Group justify="space-between" align="flex-end">
        <Stack gap={0}>
          <Title order={4}>Compare evals{comparison.data ? `: ${comparison.data.suite}` : ''}</Title>
          <Text size="xs" c="dimmed">
            Means over repeats, with the range in brackets. Open a case for each expectation's finding per eval.
          </Text>
        </Stack>
        <Group gap="xs">
          <Switch size="xs" label="Trace diff" checked={showTraces} onChange={(e) => setShowTraces(e.currentTarget.checked)} />
          {showTraces && <Switch size="xs" label="Show unchanged nodes" checked={showSame} onChange={(e) => setShowSame(e.currentTarget.checked)} />}
        </Group>
      </Group>

      {evals.length < 2 && (
        <Text size="sm" c="dimmed">
          Pick two or more evals of one suite on the eval list.
        </Text>
      )}
      {comparison.isLoading && <Skeleton h={160} />}
      {comparison.error && (
        <QueryErrorAlert title="Could not compare the evals" error={comparison.error} onRetry={() => void comparison.refetch()} retrying={comparison.isFetching} />
      )}
      {comparison.data && <EvalComparisonTable comparison={comparison.data} />}

      {showTraces && traces.isLoading && <Skeleton h={120} />}
      {traces.error && <QueryErrorAlert title="Could not load the trace diff" error={traces.error} onRetry={() => void traces.refetch()} retrying={traces.isFetching} />}
      {showTraces &&
        traces.data?.cases.map((c) => (
          <Paper key={c.case} withBorder p="xs">
            <Text size="sm" fw={600} ff="monospace" mb={4}>
              {c.case}
            </Text>
            <EvalTraceMultiDiffTable diff={c.diff} labels={labels} showSame={showSame} />
          </Paper>
        ))}
    </Stack>
  )
}
