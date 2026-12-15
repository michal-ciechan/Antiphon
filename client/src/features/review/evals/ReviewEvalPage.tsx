import { EvalCasePull } from './EvalCasePull'
import { useState } from 'react'
import { Anchor, Badge, Button, Group, Paper, Skeleton, Stack, Switch, Text, TextInput, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import {
  getReviewEvalScore,
  getReviewEvalTraceDiff,
  reviewEvalKeys,
  type ReviewEvalCaseDiffDto,
  type ReviewEvalCaseScoreDto,
  type ReviewEvalScoreDto,
  type ReviewEvalTraceDiffCaseDto,
} from '../../../api/reviewEvals'
import { getApiErrorMessage } from '../../../api/client'
import { useByoaPageContext } from '../../byoa/byoaContext'
import { reviewEvalContribution } from '../../byoa/pageContexts'
import { QueryErrorAlert } from '../components/ReviewProblem'
import { fmtCost } from '../reviewFormat'
import { EvalTraceDiffTable } from './EvalTraceDiffTable'

function pct(value: number | null): string {
  return value == null ? '—' : `${Math.round(value * 100)}%`
}

export function CaseScore({ score, diff }: { score: ReviewEvalCaseScoreDto | undefined; diff: ReviewEvalCaseDiffDto | undefined }) {
  if (!score) return <Text size="xs" c="dimmed">Not in this eval's suite</Text>
  return (
    <Stack gap={2}>
      <Group gap={6}>
        <Badge size="sm" color={score.state !== 'scored' ? 'gray' : score.passed ? 'green' : 'red'} variant="light">
          {score.state !== 'scored' ? score.state : score.passed ? 'passed' : 'failed'}
        </Badge>
        <EvalCasePull pull={score.pull} runId={score.runId} />
        <Text size="xs" c="dimmed">
          recall {pct(score.recall)} · noise {score.noise} · {fmtCost(score.costUsd)}
          {score.placement ? ` · placed ${score.placement.correct}/${score.placement.expected} right` : ''}
        </Text>
        {typeof score.latencySeconds === 'number' && (
          <Text size="xs" c="dimmed" data-testid="eval-case-latency">
            {`latency ${score.latencySeconds}s`}
          </Text>
        )}
        {/* GitHub #206: the case file was edited after this eval ran */}
        {score.caseChanged && (
          <Badge
            size="xs"
            color="orange"
            variant="light"
            data-testid="eval-case-changed"
            title={
              score.expectations === 'current'
                ? 'Scored against the current file, which changed since this eval ran'
                : 'Scored against the case as the eval started; the file has changed since'
            }
          >
            case changed since this eval ran
          </Badge>
        )}
      </Group>
      {/* GitHub #212: the head the run reviewed, and the pull request's head when it had moved on from the case's pinned headSha */}
      {score.reviewedHeadSha && (
        <Text size="xs" c={score.headMoved ? 'orange' : 'dimmed'} ff="monospace" data-testid="eval-case-head">
          reviewed {score.reviewedHeadSha.slice(0, 7)}
          {score.headMoved && score.pullRequestHeadSha ? ` · head moved since the case was written: PR now at ${score.pullRequestHeadSha.slice(0, 7)}` : ''}
        </Text>
      )}
      {/* GitHub #206: a dry run or a host that takes no reviews posts nothing, so posting was scored from publish's placement */}
      {score.postedBasis === 'placement' && (
        <Text size="xs" c="dimmed" data-testid="eval-case-posted-basis">
          posted = placement (inline or summary would post)
        </Text>
      )}
      {score.checks
        .filter((c) => !c.passed)
        .map((c) => (
          // GitHub #207: a soft expectation's failure is reported but does not fail the case.
          <Text key={c.expectation} size="xs" c={c.soft ? 'orange' : 'red'} data-testid={c.soft ? 'eval-case-soft-miss' : undefined}>
            ✗ {c.expectation}
            {c.soft ? ' (not counted)' : ''}
          </Text>
        ))}
      {/* GitHub #156: sampled answers whose samples disagreed in this run */}
      {score.flips?.map((f) => (
        <Text key={`f:${f}`} size="xs" c="orange" data-testid="eval-case-flip">
          flipped: {f}
        </Text>
      ))}
      {/* GitHub #164: reviewer calls stopped at a per-call cap */}
      {score.capped?.map((c) => (
        <Text key={`c:${c}`} size="xs" c="orange" data-testid="eval-case-capped">
          capped: {c}
        </Text>
      ))}
      {/* GitHub #152 follow-up: which table priced the run's calls (a Review:Providers table, or the CLI's own by version) */}
      {score.pricedBy && (
        <Text size="xs" c="dimmed" data-testid="eval-case-priced-by" title="Calls by cost source and the table that priced them (GitHub #152)">
          priced: {score.pricedBy}
        </Text>
      )}
      {/* GitHub #197: the named policyPaths entries that applied to this run */}
      {score.pathPolicies?.map((p) => (
        <Text key={`p:${p}`} size="xs" c="dimmed" data-testid="eval-case-path-policy">
          {p}
        </Text>
      ))}
      {diff?.regressions.map((r) => (
        <Text key={`r:${r}`} size="xs" c="red">
          regressed: {r}
        </Text>
      ))}
      {diff?.improvements.map((r) => (
        <Text key={`i:${r}`} size="xs" c="green">
          improved: {r}
        </Text>
      ))}
      {/* GitHub #153: each reviewer group, its routed-from categories, model and cost */}
      {score.groups && score.groups.length > 0 && (
        <Stack gap={0} data-testid="eval-case-groups">
          <Text size="xs" c="dimmed">
            {score.groups.length} {score.groups.length === 1 ? 'reviewer' : 'reviewers'}
          </Text>
          {score.groups.map((g) => (
            <Text key={g.key} size="xs" c="dimmed" ff="monospace" title={g.route}>
              {g.key} · {g.usedModel ?? g.resolvedModel ?? '—'} · {fmtCost(g.costUsd)}
              {g.routedFrom && g.routedFrom.length > 0 ? ` · routed from ${g.routedFrom.join('+')}` : ''}
              {g.chainFallback ? ` · fell back to ${g.chainFallback}` : ''}
              {g.capped ? ` · capped: ${g.capped}` : ''}
            </Text>
          ))}
        </Stack>
      )}
    </Stack>
  )
}

function CaseTrace({ item, loading, showSame }: { item: ReviewEvalTraceDiffCaseDto | undefined; loading: boolean; showSame: boolean }) {
  if (!item) return loading ? <Text size="xs" c="dimmed">Loading the trace diff…</Text> : null
  if (item.state === 'run-missing') return <Text size="xs" c="dimmed">This eval has no run for the case.</Text>
  if (item.state === 'baseline-missing' || !item.diff) return <Text size="xs" c="dimmed">The baseline eval has no run for the case.</Text>
  return <EvalTraceDiffTable diff={item.diff} showSame={showSame} />
}

/** GitHub #94: the eval header (passed, failed, pending, and the skipped tally when it is above zero). */
export function EvalSummary({ score }: { score: ReviewEvalScoreDto }) {
  return (
    <Text size="xs" c="dimmed">
      {score.suite}: {score.passed} passed · {score.failed} failed · {score.pending} pending
      {score.skipped != null && score.skipped > 0 && (
        <span data-testid="eval-skipped-tally">{` · ${score.skipped} skipped`}</span>
      )}
      {` · recall ${pct(score.recall)} · noise ${score.noise} · ${fmtCost(score.costUsd)}`}
      {score.reviewersPerCase != null ? ` · ${score.reviewersPerCase.toFixed(1)} reviewers per case` : ''}
      {score.placement
        ? ` · placement ${pct(score.placementAccuracy ?? null)} (${score.placement.correct}/${score.placement.expected}, ${score.placement.byFacts} by facts)`
        : ''}
      {score.flips ? ` · ${score.flips} score ${score.flips === 1 ? 'flip' : 'flips'}` : ''}
      {score.cappedCalls ? ` · ${score.cappedCalls} capped ${score.cappedCalls === 1 ? 'call' : 'calls'}` : ''}
    </Text>
  )
}

/**
 * /reviews/evals/:evalId?baseline=<evalId> — GitHub #94's eval score, and with a baseline eval GitHub #130's trace diff
 * beside each case: the case's run against the baseline eval's run, node by node.
 */
export function ReviewEvalPage() {
  const { evalId = '' } = useParams<{ evalId: string }>()
  const [params, setParams] = useSearchParams()
  const baseline = params.get('baseline')?.trim() || null
  // GitHub #206: scored against the cases as the eval started, unless re-scored against the current files.
  const expectations = params.get('expectations') === 'current' ? 'current' : null
  const [draft, setDraft] = useState(baseline ?? '')
  const [showSame, setShowSame] = useState(false)

  const score = useQuery({
    queryKey: reviewEvalKeys.score(evalId, baseline, expectations),
    queryFn: () => getReviewEvalScore(evalId, baseline, expectations),
    enabled: !!evalId,
    retry: false,
  })
  const setExpectations = (current: boolean) =>
    setParams(
      (p) => {
        if (current) p.set('expectations', 'current')
        else p.delete('expectations')
        return p
      },
      { replace: true },
    )
  const traceDiff = useQuery({
    queryKey: reviewEvalKeys.traceDiff(evalId, baseline ?? ''),
    queryFn: () => getReviewEvalTraceDiff(evalId, baseline!),
    enabled: !!evalId && !!baseline,
    retry: false,
  })

  const applyBaseline = () =>
    setParams(
      (p) => {
        const value = draft.trim()
        if (value) p.set('baseline', value)
        else p.delete('baseline')
        return p
      },
      { replace: true },
    )

  const data = score.data
  // GitHub #167: the eval page tells a BYOA agent its score, cases and the score, trace-diff and artifact routes.
  const byoaErrors = [
    ...(score.error ? [`Could not load the eval: ${getApiErrorMessage(score.error, 'request failed')}`] : []),
    ...(traceDiff.error ? [`Could not load the trace diff: ${getApiErrorMessage(traceDiff.error, 'request failed')}`] : []),
  ]
  useByoaPageContext(evalId ? reviewEvalContribution(evalId, baseline, data ?? null, byoaErrors) : null)
  const caseNames = [
    ...new Set([...(data?.cases.map((c) => c.case) ?? []), ...(traceDiff.data?.cases.map((c) => c.case) ?? [])]),
  ]

  return (
    <Stack gap="sm" p="md">
      <Anchor component={Link} to="/reviews/evals" size="xs" c="dimmed">
        <Group gap={4}>
          <TbArrowLeft size={12} /> Evals
        </Group>
      </Anchor>
      <Group justify="space-between" align="flex-end">
        <Stack gap={0}>
          <Title order={4}>Eval {evalId}</Title>
          {data && <EvalSummary score={data} />}
          {/* GitHub #206: cases edited since the eval ran, and the option to re-score against the current files */}
          {data && (data.casesChanged || expectations) && (
            <Group gap={6} data-testid="eval-cases-changed">
              <Text size="xs" c={data.casesChanged ? 'orange' : 'dimmed'}>
                {data.casesChanged
                  ? `${data.casesChanged} ${data.casesChanged === 1 ? 'case' : 'cases'} changed since this eval ran · `
                  : ''}
                scored against {data.expectations === 'current' ? 'the current case files' : 'the cases as the eval started'}
              </Text>
              <Switch
                size="xs"
                label="Re-score against the current files"
                checked={expectations === 'current'}
                onChange={(e) => setExpectations(e.currentTarget.checked)}
              />
            </Group>
          )}
          {data?.pricedBy && (
            <Text size="xs" c="dimmed" data-testid="eval-priced-by" title="The eval's calls by cost source and the table that priced them (GitHub #152)">
              priced: {data.pricedBy}
            </Text>
          )}
          {data?.cacheMisses && data.cacheMisses.misses > 0 && (
            <Text size="xs" c="dimmed" data-testid="eval-cache-misses" title="Model-call cache misses by the key component that differed from the nearest earlier entry (GitHub #136)">
              cache {data.cacheMisses.summary}
            </Text>
          )}
          {traceDiff.data?.baselineCacheMisses && traceDiff.data.baselineCacheMisses.misses > 0 && (
            <Text size="xs" c="dimmed" data-testid="eval-baseline-cache-misses">
              baseline cache {traceDiff.data.baselineCacheMisses.summary}
            </Text>
          )}
        </Stack>
        <Group gap="xs" align="flex-end">
          <TextInput
            size="xs"
            label="Baseline eval"
            placeholder="eval id"
            value={draft}
            onChange={(e) => setDraft(e.currentTarget.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') applyBaseline()
            }}
          />
          <Button size="xs" variant="light" onClick={applyBaseline}>
            Compare
          </Button>
          {baseline && (
            <Switch size="xs" label="Show unchanged nodes" checked={showSame} onChange={(e) => setShowSame(e.currentTarget.checked)} />
          )}
        </Group>
      </Group>

      {score.isLoading && <Skeleton h={120} />}
      {score.error && <QueryErrorAlert title="Could not load the eval" error={score.error} onRetry={() => void score.refetch()} retrying={score.isFetching} />}
      {traceDiff.error && (
        <QueryErrorAlert title="Could not load the trace diff" error={traceDiff.error} onRetry={() => void traceDiff.refetch()} retrying={traceDiff.isFetching} />
      )}

      {data &&
        caseNames.map((name) => (
          <Paper key={name} withBorder p="xs">
            <Group align="flex-start" wrap="nowrap" gap="md">
              <Stack gap={4} miw={220} maw={300}>
                <Text size="sm" fw={600} ff="monospace">
                  {name}
                </Text>
                <CaseScore score={data.cases.find((c) => c.case === name)} diff={data.diff?.find((d) => d.case === name)} />
              </Stack>
              {baseline && (
                <div style={{ flex: 1, minWidth: 0 }}>
                  <CaseTrace item={traceDiff.data?.cases.find((c) => c.case === name)} loading={traceDiff.isLoading} showSame={showSame} />
                </div>
              )}
            </Group>
          </Paper>
        ))}
    </Stack>
  )
}
