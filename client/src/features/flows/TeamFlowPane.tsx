import { Badge, Group, Paper, SegmentedControl, Select, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbHandStop, TbRoute } from 'react-icons/tb'
import { useTeamFlow, type TeamFlowFlowDto, type TeamFlowStageDto } from '../../api/flows'
import type { NeedsMeLens } from '../../api/teamHome'
import { BuiltinFlowHint } from '../guides/HomeNextSteps'

const LENSES: { value: NeedsMeLens; label: string }[] = [
  { value: 'me', label: 'Me' },
  { value: 'team', label: 'My team' },
  { value: 'everyone', label: 'Everyone' },
]

/**
 * GitHub #237: the Team flow pane. Active changes counted at the stage each one is at now, per flow, with the ones waiting on a
 * person counted apart (orange) and failed ones in red. The lens picks whose changes; team and repo filter.
 */
export function TeamFlowPane() {
  const [lens, setLens] = useState<NeedsMeLens>('team')
  const [team, setTeam] = useState<string | null>(null)
  const [repo, setRepo] = useState<string | null>(null)
  const flow = useTeamFlow(lens, team, repo)
  const data = flow.data
  return (
    <Stack gap="sm" data-testid="team-flow-pane">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap={6}>
          <TbRoute size={18} />
          <Text fw={700} size="lg">
            Team flow
          </Text>
          {data && data.changes > 0 && (
            <Badge size="sm" variant="light" color="gray">
              {data.changes}
            </Badge>
          )}
          {data && data.waitingOnPerson > 0 && (
            <Badge size="sm" variant="light" color="orange" leftSection={<TbHandStop size={10} />}>
              {data.waitingOnPerson} waiting on a person
            </Badge>
          )}
        </Group>
        <SegmentedControl size="xs" value={lens} onChange={(v) => setLens(v as NeedsMeLens)} data={LENSES} aria-label="Whose changes" />
      </Group>
      {/* GitHub #241: no filters when there is nothing to filter (a first day) */}
      {(team !== null || repo !== null || (data && (data.teams.length > 0 || data.repos.length > 0))) && (
        <Group gap="xs" wrap="wrap">
          <Select
            size="xs"
            placeholder="All teams"
            clearable
            searchable
            data={data?.teams ?? []}
            value={team}
            onChange={setTeam}
            aria-label="Filter by team"
            w={180}
          />
          <Select
            size="xs"
            placeholder="All repos"
            clearable
            searchable
            data={data?.repos ?? []}
            value={repo}
            onChange={setRepo}
            aria-label="Filter by repo"
            w={220}
          />
        </Group>
      )}
      <Paper withBorder radius="md" p="xs">
        {flow.isLoading ? (
          <Stack gap={6}>
            <Skeleton h={18} />
            <Skeleton h={18} />
          </Stack>
        ) : flow.error ? (
          <Text size="sm" c="red">
            Could not load the team flow.
          </Text>
        ) : !data || data.flows.length === 0 ? (
          <Text size="sm" c="dimmed">
            No active changes {lens === 'me' ? 'of yours' : lens === 'team' ? "for your team" : ''} in a flow.
          </Text>
        ) : (
          <Stack gap="sm">
            {data.flows.map((f) => (
              <FlowRow key={f.flow} flow={f} />
            ))}
          </Stack>
        )}
      </Paper>
      <BuiltinFlowHint />
    </Stack>
  )
}

export function FlowRow({ flow }: { flow: TeamFlowFlowDto }) {
  return (
    <Stack gap={4} data-testid={`team-flow-${flow.flow}`}>
      <Group gap={6}>
        <Text size="sm" fw={600}>
          {flow.flow}
        </Text>
        <Text size="xs" c="dimmed">
          {flow.changes} change{flow.changes === 1 ? '' : 's'}
        </Text>
      </Group>
      <Group gap={4} wrap="wrap">
        {flow.stages.map((stage) => (
          <StageCount key={stage.id} stage={stage} />
        ))}
      </Group>
    </Stack>
  )
}

function StageCount({ stage }: { stage: TeamFlowStageDto }) {
  const working = stage.count - stage.waitingOnPerson - stage.failed
  const label = [
    `${stage.label}: ${stage.count} change${stage.count === 1 ? '' : 's'} here`,
    stage.waitingOnPerson > 0 ? `${stage.waitingOnPerson} waiting on a person` : null,
    stage.failed > 0 ? `${stage.failed} failed` : null,
  ]
    .filter(Boolean)
    .join(' · ')
  return (
    <Tooltip label={label}>
      <Paper
        withBorder
        radius="sm"
        px={6}
        py={2}
        data-testid={`team-flow-stage-${stage.id}`}
        aria-label={label}
        style={{ opacity: stage.count === 0 ? 0.55 : 1, minWidth: 64 }}
      >
        <Text size="xs" c="dimmed" truncate>
          {stage.label}
        </Text>
        <Group gap={4} wrap="nowrap">
          <Text size="sm" fw={700}>
            {stage.count}
          </Text>
          {stage.waitingOnPerson > 0 && (
            <Badge size="xs" color="orange" variant="filled" leftSection={<TbHandStop size={9} />}>
              {stage.waitingOnPerson}
            </Badge>
          )}
          {stage.failed > 0 && (
            <Badge size="xs" color="red" variant="filled">
              {stage.failed}
            </Badge>
          )}
          {working > 0 && (stage.waitingOnPerson > 0 || stage.failed > 0) && (
            <Text size="xs" c="dimmed">
              +{working}
            </Text>
          )}
        </Group>
      </Paper>
    </Tooltip>
  )
}
