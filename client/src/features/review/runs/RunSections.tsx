import { Anchor, Badge, Box, Button, Collapse, Group, Paper, Stack, Table, Text, Tooltip, UnstyledButton } from '@mantine/core'
import type { ReactNode } from 'react'
import { TbChevronDown, TbChevronRight } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { OwnerChips } from '../components/OwnerChips'
import { GateKindBadge, RunStatusBadge } from '../components/ReviewBadges'
import { prRef } from '../reviewFormat'
import { useAssignGate } from '../useReview'
import { claimedBy, type RunSections } from './runSectionModel'

/**
 * GitHub #226: the runs list in sections: "Waiting for me", one "Waiting for <team>" per team of the viewer's (with Pick up),
 * "Waiting for anyone", and "Everything else" (the grid, collapsed by default). Each section shows its count; collapsing is kept per
 * person by the page.
 */
export function RunSectionsView({
  sections,
  login,
  collapsed,
  onCollapse,
  rest,
}: {
  sections: RunSections
  login: string
  collapsed: Record<string, boolean>
  onCollapse: (key: string, collapsed: boolean) => void
  /** The "Everything else" body: the runs grid (table or board) over `sections.rest`. */
  rest: ReactNode
}) {
  return (
    <Stack gap="sm" data-testid="review-run-sections">
      <Section id="me" title="Waiting for me" count={sections.me.length} collapsed={collapsed} onCollapse={onCollapse} color="pink">
        <SectionRows runs={sections.me} login={login} empty="Nothing waits on you." />
      </Section>
      {sections.teams.map((team) => (
        <Section key={team.team} id={`team:${team.team.toLowerCase()}`} title={`Waiting for ${team.team}`} count={team.runs.length} collapsed={collapsed}
          onCollapse={onCollapse} color="orange" testId="review-run-section-team">
          <SectionRows runs={team.runs} login={login} pickUp empty="" />
        </Section>
      ))}
      <Section id="anyone" title="Waiting for anyone" count={sections.anyone.length} collapsed={collapsed} onCollapse={onCollapse} color="yellow">
        <SectionRows runs={sections.anyone} login={login} pickUp empty="No run waits on a person outside your teams." />
      </Section>
      <Section id="rest" title="Everything else" count={sections.rest.length} collapsed={collapsed} onCollapse={onCollapse} color="gray"
        hint="Waiting on the bot or an author, running, or finished">
        {rest}
      </Section>
    </Stack>
  )
}

function Section({
  id,
  title,
  count,
  collapsed,
  onCollapse,
  color,
  hint,
  testId,
  children,
}: {
  id: string
  title: string
  count: number
  collapsed: Record<string, boolean>
  onCollapse: (key: string, collapsed: boolean) => void
  color: string
  hint?: string
  testId?: string
  children: ReactNode
}) {
  const closed = collapsed[id] ?? false
  return (
    <Paper withBorder radius="md" p="xs" data-testid={testId ?? `review-run-section-${id}`}>
      <UnstyledButton onClick={() => onCollapse(id, !closed)} w="100%" aria-expanded={!closed}>
        <Group gap="xs">
          {closed ? <TbChevronRight size={14} /> : <TbChevronDown size={14} />}
          <Text fw={600} size="sm">
            {title}
          </Text>
          <Badge size="sm" variant="light" color={color} data-testid="review-run-section-count">
            {count}
          </Badge>
          {hint && (
            <Text size="xs" c="dimmed">
              {hint}
            </Text>
          )}
        </Group>
      </UnstyledButton>
      <Collapse in={!closed}>
        <Box mt="xs">{children}</Box>
      </Collapse>
    </Paper>
  )
}

function SectionRows({ runs, login, pickUp = false, empty }: { runs: ReviewRunSummaryDto[]; login: string; pickUp?: boolean; empty: string }) {
  const assign = useAssignGate()
  if (runs.length === 0)
    return empty ? (
      <Text size="xs" c="dimmed">
        {empty}
      </Text>
    ) : null
  return (
    <Table verticalSpacing={4} highlightOnHover>
      <Table.Tbody>
        {runs.map((run) => {
          const claimer = claimedBy(run)
          const gate = run.openGate
          return (
            <Table.Tr key={run.id} data-testid="review-run-section-row" data-run={run.id} style={claimer && pickUp ? { opacity: 0.7 } : undefined}>
              <Table.Td w={140}>
                <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}`} size="sm" ff="monospace">
                  {prRef(run.subject)}
                </Anchor>
              </Table.Td>
              <Table.Td>
                <Text size="sm" lineClamp={1}>
                  {run.subject.title}
                </Text>
              </Table.Td>
              <Table.Td w={170}>{gate ? <GateKindBadge kind={gate.kind} title={gate.title} /> : <RunStatusBadge status={run.status} size="xs" />}</Table.Td>
              <Table.Td w={200}>
                <OwnerChips owners={run.subject.owners} max={2} />
              </Table.Td>
              <Table.Td w={150} style={{ textAlign: 'right' }}>
                {claimer ? (
                  <Badge size="sm" variant="light" color={claimer.toLowerCase() === login.toLowerCase() ? 'teal' : 'gray'} tt="none"
                    data-testid="review-run-claimed">
                    {claimer.toLowerCase() === login.toLowerCase() ? 'claimed by you' : `claimed by ${claimer}`}
                  </Badge>
                ) : (
                  pickUp &&
                  gate && (
                    <Tooltip label="Take this run: it moves to your Waiting for me, and the team sees who has it.">
                      <Button size="compact-xs" variant="light" loading={assign.isPending && assign.variables?.gateId === gate.id}
                        onClick={() => assign.mutate({ gateId: gate.id, login })} data-testid="review-run-pick-up">
                        Pick up
                      </Button>
                    </Tooltip>
                  )
                )}
              </Table.Td>
            </Table.Tr>
          )
        })}
      </Table.Tbody>
    </Table>
  )
}
