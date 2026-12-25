import { Anchor, Badge, Group, Paper, Select, Skeleton, Stack, Text, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbArrowRight, TbHeartbeat, TbRocket } from 'react-icons/tb'
import { Link } from 'react-router'
import { releaseName, useEnvironments, type EnvironmentDto } from '../../api/afterMerge'
import { byRepo, environmentColor, environmentSummary } from './environmentVisuals'

function EnvironmentCard({ env }: { env: EnvironmentDto }) {
  const color = environmentColor(env)
  const release = env.current ?? env.latest
  return (
    <Paper withBorder p="xs" radius="sm" miw={170} style={{ borderLeft: `4px solid var(--mantine-color-${color}-6)` }} data-testid={`environment-${env.key}`}>
      <Stack gap={2}>
        <Group gap={6} justify="space-between" wrap="nowrap">
          <Text fw={600} size="sm">
            {env.label}
          </Text>
          <Group gap={4} wrap="nowrap">
            {env.production && (
              <Badge size="xs" variant="light" color="grape">
                prod
              </Badge>
            )}
            <Badge size="xs" variant="outline" color="gray">
              {env.kind === 'lane' ? `lane ${env.profile ?? ''}`.trim() : env.deployer ?? 'deploy'}
            </Badge>
          </Group>
        </Group>
        {release && env.kind === 'deploy' ? (
          <Anchor component={Link} to={`/releases/${release.id}`} size="xs" c={`${color}.7`}>
            {environmentSummary(env)}
          </Anchor>
        ) : (
          <Text size="xs" c="dimmed">
            {environmentSummary(env)}
          </Text>
        )}
        {env.pending && (
          <Tooltip
            multiline
            w={280}
            label={`${env.pending.checks.map((c) => `${c.name}: ${c.state}`).join(', ') || 'no required checks'}${env.pending.notReadyReason ? ` (${env.pending.notReadyReason})` : ''}`}
          >
            <Badge size="xs" variant="light" color={env.pending.state === 'waiting' ? 'orange' : 'active'} data-testid={`promotion-${env.key}`}>
              {env.pending.state === 'waiting'
                ? `${releaseName(env.pending.sha, env.pending.release)} waits for ${env.approvers.join(', ')}`
                : `${releaseName(env.pending.sha, env.pending.release)} ${env.pending.state}`}
            </Badge>
          </Tooltip>
        )}
        {env.health && env.health.state !== 'stopped' && (
          <Group gap={4} wrap="nowrap">
            <TbHeartbeat size={12} color={`var(--mantine-color-${env.health.state === 'regressed' ? 'danger' : 'success'}-6)`} />
            <Text size="xs" c={env.health.state === 'regressed' ? 'danger.7' : 'dimmed'}>
              {env.health.state === 'regressed'
                ? `health regressed${env.health.rollbackState ? `; rollback ${env.health.rollbackState}` : ''}`
                : env.health.state}
            </Text>
          </Group>
        )}
      </Stack>
    </Paper>
  )
}

/**
 * GitHub #239: the environment strip on the team home. A repo's environments in flow order (dev, beta, production, ...), each with
 * what it runs now, a waiting promotion and its health; a release opens its page.
 */
export function EnvironmentsPane() {
  const [repo, setRepo] = useState<string | null>(null)
  const query = useEnvironments(repo)
  const data = query.data
  const shownRepo = repo ?? (data && data.repos.length === 1 ? data.repos[0] : null)
  const environments = (data?.environments ?? []).filter((e) => e.declared && (!shownRepo || e.repo === shownRepo))
  if (data && data.repos.length === 0) return null
  return (
    <Stack gap="sm" data-testid="environments-pane">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Group gap={6}>
          <TbRocket size={18} />
          <Text fw={700} size="lg">
            Environments
          </Text>
        </Group>
        {data && data.repos.length > 1 && (
          <Select size="xs" placeholder="All repos" clearable searchable data={data.repos} value={repo} onChange={setRepo} aria-label="Filter by repo" w={220} />
        )}
      </Group>
      {query.isLoading ? (
        <Skeleton h={70} />
      ) : (
        byRepo(environments).map(([name, list]) => (
          <Stack key={name} gap={4}>
            {!shownRepo && (
              <Text size="xs" c="dimmed">
                {name}
              </Text>
            )}
            <Group gap={6} wrap="wrap" align="stretch">
              {list.map((env, i) => (
                <Group key={env.id} gap={6} wrap="nowrap" align="center">
                  {i > 0 && <TbArrowRight size={14} color="var(--mantine-color-dimmed)" />}
                  <EnvironmentCard env={env} />
                </Group>
              ))}
            </Group>
          </Stack>
        ))
      )}
    </Stack>
  )
}
