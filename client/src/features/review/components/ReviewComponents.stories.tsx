import { Group, SimpleGrid, Stack, Text, Title } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import type { ReactNode } from 'react'
import type { BlastRadiusDto, CodeOwnerDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { apiPage, minutesAgo, serveReviewApi, STORY_NOW } from '../apiPageSeed'
import { EVERY_SECTION } from '../queue/queueSeed'
import { BlastMini, BlastPanel } from './Blast'
import { CodeHostThreadLink } from './CodeHostThreadLink'
import { GateAssignment } from './GateAssignment'
import { GatePasses } from './GatePasses'
import { KpiCard } from './KpiCard'
import { OwnerChips } from './OwnerChips'
import { PersonChip } from './PersonChip'
import { QueuePositionBadge } from './QueuePositionBadge'
import { RoundPips } from './RoundPips'

const OWNERS: CodeOwnerDto[] = [
  { kind: 'Team', name: 'lumen/payments-core' }, { kind: 'Team', name: 'lumen/platform-sre' }, { kind: 'User', name: 'hmartin' },
  { kind: 'Team', name: 'lumen/web-experience' },
]
const HIGH: BlastRadiusDto = { reach: 4, externalContract: 5, data: 4, rollbackAtRelease: 3, reversalAfterMonths: 4, exposure: 4 }
const LOW: BlastRadiusDto = { reach: 1, externalContract: 0, data: 1, rollbackAtRelease: 1, reversalAfterMonths: 1, exposure: 1 }
const QUEUED: ReviewRunSummaryDto[] = EVERY_SECTION.filter((r) => r.status === 'Queued')

function Row({ name, what, children }: { name: string; what: string; children: ReactNode }) {
  return (
    <Stack gap={6}>
      <Group gap="xs" align="baseline">
        <Title order={5}>{name}</Title>
        <Text size="xs" c="dimmed">{what}</Text>
      </Group>
      <Group gap="md" align="center">{children}</Group>
    </Stack>
  )
}

function Parts() {
  return (
    <Stack gap="xl" maw={980}>
      <Row name="PersonChip" what="full name, initials, avatar only, a note, and nobody">
        <PersonChip login="asmith" displayName="Alice Smith" room="wide" />
        <PersonChip login="hmartin" displayName="Hugo Martin" room="medium" />
        <PersonChip login="druiz" displayName="Dana Ruiz" room="tight" />
        <PersonChip login="ksato" displayName="Kenji Sato" room="wide" note="commit author" />
        <PersonChip login={null} />
      </Row>
      <Row name="OwnerChips" what="two owners, four cut to two, the team the gate waits on, and none">
        <OwnerChips owners={OWNERS.slice(0, 2)} />
        <OwnerChips owners={OWNERS} max={2} source="CODEOWNERS (.github/CODEOWNERS)" />
        <OwnerChips owners={OWNERS.slice(0, 2)} gateTeam="lumen/payments-core" />
        <OwnerChips owners={[]} />
      </Row>
      <Row name="GateAssignment" what="unassigned, assigned, in progress, done">
        <GateAssignment login={null} displayName={null} status="Unassigned" />
        <GateAssignment login="hmartin" displayName="Hugo Martin" status="Assigned" />
        <GateAssignment login="ksato" displayName="Kenji Sato" status="InProgress" />
        <GateAssignment login="druiz" displayName="Dana Ruiz" status="Done" />
      </Row>
      <Row name="GatePasses" what="who said 'not me', and why">
        <GatePasses now={Date.parse(STORY_NOW)} passes={[
          { login: 'cwei', reason: 'Not familiar with this area: never touched settlement', at: minutesAgo(290) },
          { login: 'lnovak', reason: 'On leave from tomorrow', at: minutesAgo(65) },
        ]} />
      </Row>
      <Row name="QueuePositionBadge" what="first in the queue, and behind a live run">
        {QUEUED.map((r) => <QueuePositionBadge key={r.id} run={r} />)}
      </Row>
      <Row name="RoundPips" what="round 1, round 3 after two bot-only rounds, round 6, compact">
        <RoundPips round={1} botOnly={0} />
        <RoundPips round={3} botOnly={2} />
        <RoundPips round={6} botOnly={3} />
        <RoundPips round={3} botOnly={2} compact />
      </Row>
      <Row name="BlastMini and BlastPanel" what="how far a change reaches: high, low, not measured">
        <BlastMini blast={HIGH} />
        <BlastMini blast={LOW} />
        <BlastMini blast={null} />
        <BlastPanel blast={HIGH} />
      </Row>
      <Row name="CodeHostThreadLink" what="to a finding's thread on GitHub">
        <CodeHostThreadLink url="https://github.com/lumen/payments-api/pull/612#discussion_r4100037" host="GitHub" />
      </Row>
      <Row name="KpiCard" what="plain, a filter, and the filter on">
        <SimpleGrid cols={{ base: 1, xs: 3 }} w="100%">
          <KpiCard label="Average rounds" value="1.8" accent="gray" sub="all runs, incl. finished" />
          <KpiCard label="Waiting on humans" value={10} accent="grape" sub="6 approvals, 3 reviews"
            onToggle={() => {}} hint="runs at a gate" />
          <KpiCard label="In review" value={3} accent="blue" sub="queued or running" selected
            onToggle={() => {}} hint="queued and running runs" />
        </SimpleGrid>
      </Row>
    </Stack>
  )
}

/** The small parts the queue, the runs list and the run page share, in one place. Badges are in the run page's own stories. */
const meta: Meta = { title: 'Review/Shared parts', parameters: { layout: 'padded' }, beforeEach: serveReviewApi() }
export default meta

type Story = StoryObj

/** Every part in its realistic states. */
export const Gallery: Story = { render: () => apiPage('/', '/', <Parts />) }
