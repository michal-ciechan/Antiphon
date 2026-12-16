import { ActionIcon, Alert, Anchor, Badge, Button, Card, Group, Loader, SimpleGrid, Stack, Table, Text, TextInput, Title, Tooltip } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { TbX } from 'react-icons/tb'
import { Link, useParams } from 'react-router'
import { usePersonProfile, useSavePersonProfile, type PersonGateDto, type PersonProfileDto } from '../../api/people'
import { reviewCostsApi } from '../../api/reviewCosts'
import type { GateKind } from '../../api/reviewEngine'
import { PrRef } from '../../shared/PrRef'
import { AVATAR_ICONS, defaultAlias, hashedColor, isServiceLogin, type AvatarLook } from '../../shared/people/avatars'
import { AvatarDisc, UserAvatar } from '../../shared/people/UserAvatar'
import { usePersonLook } from '../../shared/people/usePersonLook'
import { GateKindBadge, RunStatusBadge } from '../review/components/ReviewBadges'
import { RunPrRef } from '../review/components/RunPrRef'
import { fmtCost, fmtWorkingShort } from '../review/reviewFormat'
import { useReviewRuns } from '../review/useReview'
import { aliasError } from './profileForm'

/**
 * GitHub #289: `/people/<login>`: who a person is (identities, teams, local time), the avatar and alias editor (for the person, or an
 * operator for anyone, service accounts included), what waits on them and on their PRs, their open runs, and their review stats and
 * costs over the last 30 days (#276).
 */
export function PersonProfilePage() {
  const { login = '' } = useParams()
  const profile = usePersonProfile(login)
  // Here rather than in the editor: a save remounts the editor (keyed below), and "Saved" must outlive it.
  const save = useSavePersonProfile(login)
  if (profile.isLoading) return <Loader m="xl" />
  if (profile.isError || !profile.data)
    return (
      <Alert color="red" m="md" title="Could not load the profile">
        {profile.error instanceof Error ? profile.error.message : `No profile for @${login}`}
      </Alert>
    )
  const p = profile.data
  return (
    <Stack gap="lg" p="md" maw={1100} data-testid="person-profile">
      <ProfileHeader profile={p} />
      {/* Keyed on the stored values: a save (or another tab's) starts the form from what was stored. */}
      {p.canEdit && <ProfileEditor key={`${p.displayName}|${p.chosenAlias}|${p.avatarIcon}`} profile={p} save={save} />}
      <GateList id="queue" title="Waiting on them" empty="Nothing is assigned to them." gates={p.reviewing} who="author" />
      <GateList id="prs" title="Their PRs waiting" empty="None of their pull requests waits on anyone." gates={p.prsWaiting} who="assignee" />
      <OpenRuns login={p.login} />
      <ReviewStats login={p.login} />
    </Stack>
  )
}

function ProfileHeader({ profile: p }: { profile: PersonProfileDto }) {
  const look = usePersonLook(p.login, p.displayName)
  const localTime = p.timeZone ? localTimeIn(p.timeZone) : null
  return (
    <Group gap="lg" align="flex-start" wrap="nowrap">
      <AvatarDisc look={look} size={72} />
      <Stack gap={4} style={{ minWidth: 0 }}>
        <Group gap="xs">
          <Title order={2}>{p.displayName ?? p.login}</Title>
          {p.isOperator && <Badge variant="light">operator</Badge>}
          {isServiceLogin(p.login) && <Badge variant="light" color="gray">service account</Badge>}
        </Group>
        <Text c="dimmed" size="sm">
          @{p.login} · alias {p.shortAlias}
          {p.lastSeenAt ? ` · last seen ${new Date(p.lastSeenAt).toLocaleString()}` : ''}
        </Text>
        {p.email && <Text size="sm">{p.email}</Text>}
        {localTime && (
          <Text size="sm" c="dimmed">
            Local time {localTime} ({p.timeZone})
          </Text>
        )}
        <Group gap={6} data-testid="person-teams">
          {p.teams.length === 0 ? (
            <Text size="sm" c="dimmed">
              No teams
            </Text>
          ) : (
            p.teams.map((t) => (
              <Badge key={t} variant="outline" color="indigo" tt="none">
                {t}
              </Badge>
            ))
          )}
        </Group>
        <Group gap="md" data-testid="person-identities">
          {p.identities.map((i) =>
            i.url ? (
              <Anchor key={`${i.provider}:${i.handle}`} href={i.url} target="_blank" rel="noopener noreferrer" size="sm">
                {i.provider} {i.handle}
              </Anchor>
            ) : (
              <Text key={`${i.provider}:${i.handle}`} size="sm">
                {i.provider} {i.handle}
              </Text>
            ),
          )}
          {p.identitySource && (
            <Text size="sm" c="dimmed">
              signs in via {p.identitySource}
            </Text>
          )}
        </Group>
      </Stack>
    </Group>
  )
}

function ProfileEditor({ profile: p, save }: { profile: PersonProfileDto; save: ReturnType<typeof useSavePersonProfile> }) {
  const [displayName, setDisplayName] = useState(p.displayName ?? '')
  const [alias, setAlias] = useState(p.chosenAlias ?? '')
  const [icon, setIcon] = useState<string | null>(p.avatarIcon)
  const error = aliasError(alias)
  const preview: AvatarLook = {
    alias: alias.trim().toUpperCase() || defaultAlias(displayName, p.login),
    color: hashedColor(p.login),
    icon: icon ? (AVATAR_ICONS[icon] ?? null) : null,
    displayName: displayName || null,
  }
  return (
    <Card withBorder data-testid="person-profile-editor">
      <Stack gap="sm">
        <Group justify="space-between">
          <Title order={4}>Avatar and name</Title>
          <AvatarDisc look={preview} size={40} />
        </Group>
        <Group align="flex-start" grow>
          <TextInput label="Display name" description="Blank: the name the sign-in reports" value={displayName} maxLength={100}
            onChange={(e) => setDisplayName(e.currentTarget.value)} data-testid="person-display-name" />
          <TextInput label="Short alias" description={`Up to 3 characters; blank: initials (${defaultAlias(displayName, p.login)})`}
            value={alias} onChange={(e) => setAlias(e.currentTarget.value)} error={error} data-testid="person-alias" />
        </Group>
        <Text size="sm" fw={500}>
          Icon
        </Text>
        <SimpleGrid cols={{ base: 8, sm: 13 }} spacing={4} data-testid="person-icon-picker">
          <Tooltip label="No icon: show the alias">
            <ActionIcon variant={icon === null ? 'filled' : 'default'} size="lg" aria-label="No icon" aria-pressed={icon === null}
              onClick={() => setIcon(null)}>
              <TbX />
            </ActionIcon>
          </Tooltip>
          {Object.entries(AVATAR_ICONS).map(([key, Icon]) => (
            <ActionIcon key={key} variant={icon === key ? 'filled' : 'default'} size="lg" aria-label={`Icon ${key}`} aria-pressed={icon === key}
              onClick={() => setIcon(key)}>
              <Icon />
            </ActionIcon>
          ))}
        </SimpleGrid>
        {save.isError && (
          <Alert color="red">{save.error instanceof Error ? save.error.message : 'Could not save the profile'}</Alert>
        )}
        <Group>
          <Button loading={save.isPending} disabled={!!error} data-testid="person-profile-save"
            onClick={() => save.mutate({ displayName: displayName.trim() || null, shortAlias: alias.trim() || null, avatarIcon: icon })}>
            Save
          </Button>
          {save.isSuccess && (
            <Text size="sm" c="dimmed">
              Saved
            </Text>
          )}
        </Group>
      </Stack>
    </Card>
  )
}

function GateList({ id, title, empty, gates, who }: { id: string; title: string; empty: string; gates: PersonGateDto[]; who: 'author' | 'assignee' }) {
  return (
    <Stack gap="xs" id={id}>
      <Title order={4}>
        {title} ({gates.length})
      </Title>
      {gates.length === 0 ? (
        <Text size="sm" c="dimmed">
          {empty}
        </Text>
      ) : (
        <Table data-testid={`person-gates-${id}`}>
          <Table.Tbody>
            {gates.map((g) => (
              <Table.Tr key={g.gateId}>
                <Table.Td>
                  <PrRef repo={g.repo} number={g.prNumber} url={g.url} runId={g.runId} />
                </Table.Td>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/${g.runId}`} size="sm">
                    {g.title}
                  </Anchor>
                </Table.Td>
                <Table.Td>
                  <GateKindBadge kind={g.kind as GateKind} />
                </Table.Td>
                <Table.Td>
                  {who === 'assignee' ? (
                    g.assigneeLogin ? <UserAvatar login={g.assigneeLogin} /> : <Text size="xs" c="dimmed">{g.teamKey ?? 'Unassigned'}</Text>
                  ) : (
                    <Text size="xs" c="dimmed">{g.teamKey ?? ''}</Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Text size="xs" c={g.slaState === 'Breached' ? 'red' : 'dimmed'}>
                    {g.slaWorkingMinutes > 0
                      ? `${fmtWorkingShort(g.ageWorkingMinutes)} / ${fmtWorkingShort(g.slaWorkingMinutes)}`
                      : fmtWorkingShort(g.ageWorkingMinutes)}
                  </Text>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

function OpenRuns({ login }: { login: string }) {
  const runs = useReviewRuns({ q: `author:${login}`, active: true })
  const items = (runs.data?.items ?? []).slice(0, 20)
  return (
    <Stack gap="xs">
      <Group justify="space-between">
        <Title order={4}>Open pull requests and runs ({runs.data?.total ?? 0})</Title>
        <Anchor component={Link} to={`/reviews?q=${encodeURIComponent(`author:${login}`)}`} size="sm">
          All their runs
        </Anchor>
      </Group>
      {runs.isLoading ? (
        <Loader size="sm" />
      ) : items.length === 0 ? (
        <Text size="sm" c="dimmed">
          No open runs.
        </Text>
      ) : (
        <Table data-testid="person-open-runs">
          <Table.Tbody>
            {items.map((run) => (
              <Table.Tr key={run.id}>
                <Table.Td>
                  <RunPrRef run={run} />
                </Table.Td>
                <Table.Td>
                  <Anchor component={Link} to={`/reviews/${run.id}`} size="sm">
                    {run.subject.title}
                  </Anchor>
                </Table.Td>
                <Table.Td>
                  <RunStatusBadge status={run.status} size="xs" />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

function ReviewStats({ login }: { login: string }) {
  const report = useQuery({
    queryKey: ['people', 'costs', login.toLowerCase()],
    queryFn: () => reviewCostsApi.report('authors', { days: 30, bots: true, teamBy: 'author' }),
    staleTime: 5 * 60_000,
    retry: false,
  })
  const row = report.data?.rows.find((r) => r.key.replace(/^@/, '').toLowerCase() === login.toLowerCase())
  return (
    <Stack gap="xs" data-testid="person-review-stats">
      <Group justify="space-between">
        <Title order={4}>Reviews of their PRs, last 30 days</Title>
        <Group gap="sm">
          {/* GitHub #298: the person's stats page (the personal stats digest links to it). */}
          <Anchor component={Link} to={`/reviews/stats/people/${encodeURIComponent(login)}`} size="sm">
            Review stats
          </Anchor>
          <Anchor component={Link} to="/reviews/costs" size="sm">
            Costs by author
          </Anchor>
        </Group>
      </Group>
      {report.isLoading ? (
        <Loader size="sm" />
      ) : !row ? (
        <Text size="sm" c="dimmed">
          {report.isError ? 'Review costs are not available.' : 'No reviewed pull requests in the last 30 days.'}
        </Text>
      ) : (
        <SimpleGrid cols={{ base: 2, sm: 5 }}>
          <Stat label="Pull requests" value={String(row.pullRequests)} />
          <Stat label="Rounds" value={`${row.rounds} (median ${row.roundsPerPrMedian}/PR)`} />
          <Stat label="Findings" value={`${row.findingsRaised} raised, ${row.findingsFixed} fixed`} />
          <Stat label="Cost" value={fmtCost(row.costUsd)} />
          <Stat label="Cost per PR" value={fmtCost(row.costPerPr)} />
        </SimpleGrid>
      )}
    </Stack>
  )
}

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <Stack gap={0}>
      <Text size="xs" c="dimmed">
        {label}
      </Text>
      <Text fw={600}>{value}</Text>
    </Stack>
  )
}

function localTimeIn(timeZone: string): string | null {
  try {
    return new Intl.DateTimeFormat([], { hour: '2-digit', minute: '2-digit', timeZone }).format(new Date())
  } catch {
    return null
  }
}
