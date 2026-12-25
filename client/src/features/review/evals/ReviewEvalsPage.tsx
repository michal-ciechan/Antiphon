import { useMemo, useState } from 'react'
import { Anchor, Badge, Button, Checkbox, Group, Paper, Select, Skeleton, Stack, Table, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft } from 'react-icons/tb'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { listReviewEvals, listReviewEvalVariants, reviewEvalKeys, type ReviewEvalSummaryDto } from '../../../api/reviewEvals'
import { QueryErrorAlert } from '../components/ReviewProblem'
import { fmtCost } from '../reviewFormat'

function pct(value: number | null): string {
  return value == null ? '—' : `${Math.round(value * 100)}%`
}

const STATUS_COLOR: Record<string, string> = { running: 'blue', done: 'green', imported: 'grape' }

/**
 * GitHub #165: the eval list: id, suite, variant, when it started, its status, case runs done, cost and the headline score
 * (passed cases and recall). A row's checkbox picks it for the N-way comparison.
 */
export function EvalListTable({
  evals,
  selected,
  onToggle,
}: {
  evals: ReviewEvalSummaryDto[]
  selected: string[]
  onToggle: (evalId: string) => void
}) {
  return (
    <Paper withBorder radius="md">
      <Table.ScrollContainer minWidth={900} type="native">
        <Table verticalSpacing={6} horizontalSpacing="sm" fz="sm" highlightOnHover aria-label="Evals">
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={36} />
              <Table.Th>Eval</Table.Th>
              <Table.Th>Suite</Table.Th>
              <Table.Th>Variant</Table.Th>
              <Table.Th>Started</Table.Th>
              <Table.Th>Status</Table.Th>
              <Table.Th ta="right">Cases done</Table.Th>
              <Table.Th ta="right">Cost</Table.Th>
              <Table.Th>Score</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {evals.map((e) => (
              <Table.Tr key={e.evalId} data-testid="eval-row">
                <Table.Td>
                  <Checkbox
                    size="xs"
                    aria-label={`Compare ${e.evalId}`}
                    checked={selected.includes(e.evalId)}
                    onChange={() => onToggle(e.evalId)}
                  />
                </Table.Td>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/evals/${e.evalId}`} size="sm" ff="monospace">
                    {e.evalId}
                  </Anchor>
                </Table.Td>
                <Table.Td>
                  <Text size="sm" ff="monospace">
                    {e.suite}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Text size="sm" c={e.variant ? undefined : 'dimmed'}>
                    {e.variant ?? 'no variant'}
                  </Text>
                  {e.source && (
                    <Text size="xs" c="dimmed">
                      from {e.source}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Text size="xs" c="dimmed" style={{ whiteSpace: 'nowrap' }}>
                    {new Date(e.startedAt).toLocaleString()}
                  </Text>
                </Table.Td>
                <Table.Td>
                  <Badge size="sm" variant="light" color={STATUS_COLOR[e.status] ?? 'gray'}>
                    {e.status}
                  </Badge>
                </Table.Td>
                <Table.Td ta="right">
                  <Text size="sm" ff="monospace">
                    {e.runsDone}/{e.runs}
                    {e.repeats > 1 ? ` (×${e.repeats})` : ''}
                  </Text>
                </Table.Td>
                <Table.Td ta="right">
                  <Text size="sm" ff="monospace">
                    {fmtCost(e.costUsd)}
                  </Text>
                </Table.Td>
                <Table.Td>
                  {e.passed == null ? (
                    <Text size="xs" c="dimmed">
                      —
                    </Text>
                  ) : (
                    <Text size="sm">
                      {e.passed} passed · {e.failed ?? 0} failed · recall {pct(e.recall)}
                    </Text>
                  )}
                  {/* GitHub #206: the score is against the cases as the eval started; these files changed since */}
                  {!!e.casesChanged && (
                    <Text size="xs" c="orange" data-testid="eval-row-cases-changed">
                      {e.casesChanged} {e.casesChanged === 1 ? 'case' : 'cases'} changed since
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>
                  {!e.imported && (
                    <Anchor component={Link} to={`/reviews?eval=${encodeURIComponent(e.evalId)}`} size="xs">
                      runs
                    </Anchor>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
            {evals.length === 0 && (
              <Table.Tr>
                <Table.Td colSpan={10}>
                  <Text size="sm" c="dimmed" ta="center" py="md">
                    No evals match these filters.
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

/** /reviews/evals?suite=&variant= — GitHub #165: every eval, newest first; pick two or more of one suite to compare. */
export function ReviewEvalsPage() {
  const [params, setParams] = useSearchParams()
  const navigate = useNavigate()
  const suite = params.get('suite')?.trim() || null
  const variant = params.get('variant')?.trim() || null
  const [selected, setSelected] = useState<string[]>([])

  const list = useQuery({ queryKey: reviewEvalKeys.list(suite, variant), queryFn: () => listReviewEvals(suite, variant), retry: false })
  const variants = useQuery({ queryKey: reviewEvalKeys.variants, queryFn: listReviewEvalVariants, retry: false })
  const evals = useMemo(() => list.data ?? [], [list.data])
  const suites = useMemo(() => [...new Set([...evals.map((e) => e.suite), ...(suite ? [suite] : [])])].sort(), [evals, suite])
  const variantNames = useMemo(
    () =>
      [
        ...new Set([
          ...(variants.data ?? []).map((v) => v.name),
          ...evals.flatMap((e) => (e.variant ? [e.variant] : [])),
          ...(variant ? [variant] : []),
        ]),
      ].sort(),
    [variants.data, evals, variant],
  )
  const picked = evals.filter((e) => selected.includes(e.evalId))
  const oneSuite = new Set(picked.map((e) => e.suite)).size <= 1

  const setParam = (key: string, value: string | null) =>
    setParams(
      (current) => {
        const updated = new URLSearchParams(current)
        if (value) updated.set(key, value)
        else updated.delete(key)
        return updated
      },
      { replace: true },
    )
  const toggle = (evalId: string) => setSelected((s) => (s.includes(evalId) ? s.filter((x) => x !== evalId) : [...s, evalId]))

  return (
    <Stack gap="sm" p="md">
      <Anchor component={Link} to="/reviews" size="xs" c="dimmed">
        <Group gap={4}>
          <TbArrowLeft size={12} /> Review runs
        </Group>
      </Anchor>
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <Stack gap={0}>
          <Title order={4}>Evals</Title>
          <Text size="xs" c="dimmed">
            Each eval replays a suite as dry runs, under a named variant or none; imported evals were run elsewhere.
          </Text>
        </Stack>
        <Group gap="xs" align="flex-end">
          <Select
            size="xs"
            w={170}
            aria-label="Suite"
            placeholder="Any suite"
            clearable
            data={suites}
            value={suite}
            onChange={(v) => setParam('suite', v)}
          />
          <Select
            size="xs"
            w={170}
            aria-label="Variant"
            placeholder="Any variant"
            clearable
            data={variantNames}
            value={variant}
            onChange={(v) => setParam('variant', v)}
          />
          <Button
            size="xs"
            disabled={picked.length < 2 || !oneSuite}
            title={!oneSuite ? 'Compare evals of one suite' : undefined}
            onClick={() => navigate(`/reviews/evals/compare?evals=${picked.map((e) => encodeURIComponent(e.evalId)).join(',')}`)}
            data-testid="evals-compare"
          >
            Compare {picked.length > 0 ? picked.length : ''}
          </Button>
        </Group>
      </Group>

      {list.isLoading && <Skeleton h={160} />}
      {list.error && <QueryErrorAlert title="Could not load the evals" error={list.error} onRetry={() => void list.refetch()} retrying={list.isFetching} />}
      {list.data && <EvalListTable evals={evals} selected={selected} onToggle={toggle} />}
    </Stack>
  )
}
