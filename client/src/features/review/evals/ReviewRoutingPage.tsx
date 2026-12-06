import { useState } from 'react'
import { Anchor, Badge, Button, Group, NumberInput, Paper, Skeleton, Stack, Table, Text, TextInput, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft } from 'react-icons/tb'
import { Link } from 'react-router'
import { planReviewRouting, type ReviewGroupPlanDto, type ReviewGroupPlanRequest } from '../../../api/reviewEvals'
import { QueryErrorAlert } from '../components/ReviewProblem'
import { fmtCostExact } from '../reviewFormat'

function list(text: string): string[] | undefined {
  const items = text
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
  return items.length > 0 ? items : undefined
}

function cost(usd: number | null | undefined): string {
  return usd == null ? 'unknown' : fmtCostExact(usd)
}

/** GitHub #153: one grouping's projected reviewers, models and estimated cost. */
export function GroupPlanTable({ plan }: { plan: ReviewGroupPlanDto }) {
  return (
    <Paper withBorder p="xs" data-testid={`group-plan-${plan.grouping}`}>
      <Group gap={6} mb={4}>
        <Text fw={600} ff="monospace">
          {plan.grouping}
        </Text>
        {plan.effective && (
          <Badge size="xs" variant="light">
            current policy
          </Badge>
        )}
        <Text size="xs" c="dimmed">
          {plan.reviewers} {plan.reviewers === 1 ? 'reviewer' : 'reviewers'} · estimated {cost(plan.estimatedCostUsd)}
          {plan.estimatedCostUsd == null && plan.unpricedGroups > 0
            ? ` (${plan.unpricedGroups} unpriced; priced part ${fmtCostExact(plan.pricedCostUsd)})`
            : ''}
        </Text>
      </Group>
      <Table fz="xs" striped withTableBorder={false}>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>Group</Table.Th>
            <Table.Th>Checks</Table.Th>
            <Table.Th>Routed from</Table.Th>
            <Table.Th>Route</Table.Th>
            <Table.Th>Model</Table.Th>
            <Table.Th ta="right">Estimated cost</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {plan.groups.map((g) => (
            <Table.Tr key={g.key}>
              <Table.Td ff="monospace">{g.key}</Table.Td>
              <Table.Td title={g.checkIds.join(', ')}>{g.checkIds.length}</Table.Td>
              <Table.Td>{g.routedFrom?.join(', ') ?? '—'}</Table.Td>
              <Table.Td>
                {g.route}
                {g.chainFallback ? ` (falls back to tier ${g.chainFallback})` : ''}
              </Table.Td>
              <Table.Td>{[g.provider, g.model].filter(Boolean).join(' ') || '—'}</Table.Td>
              <Table.Td ta="right" title={g.priceSource}>
                {cost(g.estimatedCostUsd)}
              </Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Paper>
  )
}

/**
 * /reviews/routing — GitHub #153: the projected reviewer group plan for a check set under each routed grouping
 * (Review:Policy:RoutedGrouping split, absorb or merge), with each group's model and estimated cost from the price table, so the
 * cost of a routing change (Review:Reviewers) is visible before it is deployed.
 */
export function ReviewRoutingPage() {
  const [repo, setRepo] = useState('')
  const [categories, setCategories] = useState('')
  const [checkIds, setCheckIds] = useState('')
  const [prefixTokens, setPrefixTokens] = useState<number | string>('')
  const [outputTokens, setOutputTokens] = useState<number | string>('')
  const [request, setRequest] = useState<ReviewGroupPlanRequest>({})

  const plan = useQuery({
    queryKey: ['review-routing-plan', request],
    queryFn: () => planReviewRouting(request),
    retry: false,
  })

  const submit = () =>
    setRequest({
      repo: repo.trim() || undefined,
      categories: list(categories),
      checkIds: list(checkIds),
      prefixTokens: typeof prefixTokens === 'number' ? prefixTokens : undefined,
      outputTokens: typeof outputTokens === 'number' ? outputTokens : undefined,
    })

  const data = plan.data
  return (
    <Stack gap="sm" p="md">
      <Anchor component={Link} to="/reviews" size="xs" c="dimmed">
        <Group gap={4}>
          <TbArrowLeft size={12} /> Review runs
        </Group>
      </Anchor>
      <Title order={4}>Reviewer routing plan</Title>
      <Text size="xs" c="dimmed">
        The reviewer groups the instance checks get under each routed grouping, and what they would cost. Routes come from check
        front matter and Review:Reviewers; the grouping is Review:Policy:RoutedGrouping. Nothing is run.
      </Text>
      <Group gap="xs" align="flex-end">
        <TextInput size="xs" label="Repo" placeholder="owner/name (instance policy)" value={repo} onChange={(e) => setRepo(e.currentTarget.value)} />
        <TextInput size="xs" label="Categories" placeholder="security, tests" value={categories} onChange={(e) => setCategories(e.currentTarget.value)} />
        <TextInput size="xs" label="Check ids" placeholder="all active checks" value={checkIds} onChange={(e) => setCheckIds(e.currentTarget.value)} />
        <NumberInput size="xs" w={130} label="Prefix tokens" placeholder="policy budget" min={0} value={prefixTokens} onChange={setPrefixTokens} />
        <NumberInput size="xs" w={130} label="Output tokens" placeholder="2000" min={0} value={outputTokens} onChange={setOutputTokens} />
        <Button size="xs" variant="light" onClick={submit}>
          Plan
        </Button>
      </Group>

      {plan.isLoading && <Skeleton h={120} />}
      {plan.error && <QueryErrorAlert title="Could not plan the reviewer groups" error={plan.error} onRetry={() => void plan.refetch()} retrying={plan.isFetching} />}
      {data && (
        <>
          <Text size="xs" c="dimmed" data-testid="routing-plan-summary">
            {data.checks} checks ({data.routedChecks} routed) · {data.transport} transport · policy {data.policySource}, grouping{' '}
            {data.effectiveGrouping} · estimate assumes {data.prefixTokens.toLocaleString('en-US')} prefix and{' '}
            {data.outputTokens.toLocaleString('en-US')} output tokens per reviewer
          </Text>
          {data.problems.map((p) => (
            <Text key={p} size="xs" c="red">
              {p}
            </Text>
          ))}
          {data.plans.map((p) => (
            <GroupPlanTable key={p.grouping} plan={p} />
          ))}
        </>
      )}
    </Stack>
  )
}
