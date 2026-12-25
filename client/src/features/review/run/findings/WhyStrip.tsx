import { Box, Collapse, Group, HoverCard, Paper, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Fragment, useState } from 'react'
import { TbChevronDown, TbChevronRight } from 'react-icons/tb'
import type { BlastRadiusDto, GateReasonDto, ReviewGateDto, ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { ExplainBadge } from '../../components/ExplainBadge'
import { GateReason } from '../../checks/GateReasons'
import { gateReasonsOf } from '../../checks/gateReasonsOf'
import { BlastMini } from '../../components/Blast'
import { ChecksDetails } from '../../components/RunHealthBadge'
import { SectionLabel } from '../../components/SectionLabel'
import { BLAST_DIMS, blastColor } from '../../reviewMeta'

/** The server's reasons are written for the engine; the one about bot rounds is the most common. */
const plain = (r: GateReasonDto): GateReasonDto => ({ ...r,
  text: r.text.replace(/^Bot-only rounds (\d+)\/(\d+).*$/, 'All $2 bot rounds are used') })

const SHORT: Record<string, string> = { reach: 'Reach', externalContract: 'Contract', data: 'Data', rollbackAtRelease: 'Roll back',
  reversalAfterMonths: 'Undo later', exposure: 'Exposure' }

function BlastCells({ blast }: { blast: BlastRadiusDto }) {
  return (
    <Box style={{ display: 'grid', gridTemplateColumns: 'repeat(6, minmax(66px, 1fr))', gap: 8 }}>
      {BLAST_DIMS.map((d) => {
        const v = blast[d.key]
        const word = d.levels[v - 1] ?? '?'
        return (
          <Tooltip key={d.key} label={`${d.label}: ${v} of 5, ${word.toLowerCase()}`}>
            <Box miw={0}>
              <Text size="10px" c="dimmed" truncate>{SHORT[d.key]}</Text>
              <Text size="xs" fw={600} truncate>{word}</Text>
              <Box h={3} bg="dark.5" style={{ borderRadius: 2 }}>
                <Box h={3} w={`${(v / 5) * 100}%`} style={{ background: blastColor(v), borderRadius: 2 }} /></Box>
            </Box>
          </Tooltip>
        )
      })}
    </Box>
  )
}

function CheckLine({ run }: { run: ReviewRunDetailDto }) {
  const c = run.checks
  const bad = c?.checks.filter((x) => x.state !== 'passed') ?? []
  return (
    <HoverCard width={320} shadow="md" openDelay={200} position="bottom-start">
      <HoverCard.Target>
        <Box tabIndex={0} style={{ cursor: 'help' }}>
          <Text size="xs" fw={600} c={!c ? 'dimmed' : c.state === 'failed' ? 'danger.4' : c.state === 'passed' ? 'success.4' : 'warning.4'}>
            {c ? `${c.passed} of ${c.total} passed` : 'not read yet'}
          </Text>
          {bad.map((x) => <Text key={x.name} size="10px" c={x.state === 'failed' ? 'danger.4' : 'warning.4'}>{x.name} {x.state}</Text>)}
        </Box>
      </HoverCard.Target>
      <HoverCard.Dropdown><ChecksDetails checks={c ?? null} /></HoverCard.Dropdown>
    </HoverCard>
  )
}

/** Why a person is asked, the required checks and the blast radius, in one row. On a phone it folds to a line. */
export function WhyStrip({ run, gate }: { run: ReviewRunDetailDto; gate?: ReviewGateDto }) {
  const phone = useMediaQuery('(max-width: 48em)', false)
  const [open, setOpen] = useState(false)
  const reasons = gate ? gateReasonsOf(gate.reasons, gate.reasonDetails) : []
  const cell = { borderLeft: phone ? undefined : '1px solid var(--mantine-color-dark-4)', paddingLeft: phone ? 0 : 12,
    marginTop: phone ? 8 : 0 }
  const body = (
    <Box style={{ display: phone ? 'block' : 'grid', gridTemplateColumns: 'minmax(220px, 1fr) auto minmax(460px, 560px)', gap: 12,
      alignItems: 'start' }}>
      <Box>
        <SectionLabel>{gate?.status === 'Done' ? 'Why a person was asked' : 'Why a person is asked'}</SectionLabel>
        <Text size="xs" c="pink.3" component="div">
          {reasons.length === 0 ? 'Nobody is asked.' : reasons.map((r, i) => (
            <Fragment key={`${i}-${r.text}`}>{i > 0 && <Text span inherit c="dimmed"> · </Text>}
              <GateReason reason={plain(r)} runId={run.id} /></Fragment>
          ))}
        </Text>
        {run.needsHumanApproval && gate && gate.kind !== 'DisputedFindings' && gate.kind !== 'MergeGate' && (
          <ExplainBadge
            mt={6}
            size="xs"
            variant="outline"
            color="pink"
            tt="none"
            label="human approval is sticky for the rest of this PR"
            hint="A round on this PR needed a human, so every later round needs one too. The bot won't approve this PR on its own."
            title="Human approval is sticky"
            testId="review-sticky-approval"
          >
            <Text size="xs">
              A round on this PR needed a human to approve it (the reasons are listed here). From now on, every clean round on this PR waits for a
              human as well, even if those reasons no longer apply. The bot won't approve this PR on its own.
            </Text>
            <Text size="xs">
              <b>Comes back to you:</b> after a new push by the author (the push withdraws the approval and starts a new round), or when the base
              branch moves in a way the drift check says could affect this PR.
            </Text>
            <Text size="xs">
              <b>Doesn't need you again:</b> bringing the branch up to date with the base when the drift check says the base changes can't affect
              it. The approval carries forward to the new head.
            </Text>
            <Text size="xs" c="dimmed">
              Why: so the bot can't quietly approve a later version of a change that once needed a person.
            </Text>
          </ExplainBadge>
        )}
      </Box>
      <Box style={cell}><SectionLabel>Checks</SectionLabel><CheckLine run={run} /></Box>
      <Box style={cell}>
        <SectionLabel>Blast radius</SectionLabel>
        {run.blastRadius ? (phone ? <BlastRows blast={run.blastRadius} /> : <BlastCells blast={run.blastRadius} />)
          : <Text size="xs" c="dimmed">Not categorised yet.</Text>}
      </Box>
    </Box>
  )
  return (
    <Paper withBorder px="xs" py={6} radius="md" data-testid="why-strip">
      {phone ? (
        <>
          <UnstyledButton w="100%" onClick={() => setOpen((o) => !o)} aria-expanded={open}>
            <Group gap={6} wrap="nowrap">
              {open ? <TbChevronDown size={12} /> : <TbChevronRight size={12} />}
              <Text size="xs" fw={600} truncate>Why a person is asked · {reasons.length}</Text>
              <Text size="xs" c="dimmed" ml="auto" style={{ whiteSpace: 'nowrap' }}>checks {run.checks
                ? `${run.checks.passed}/${run.checks.total}` : 'not read'}</Text>
              <BlastMini blast={run.blastRadius} height={14} />
            </Group>
          </UnstyledButton>
          <Collapse in={open} pt={6}>{body}</Collapse>
        </>
      ) : body}
    </Paper>
  )
}

function BlastRows({ blast }: { blast: BlastRadiusDto }) {
  return (
    <Box style={{ display: 'grid', gridTemplateColumns: 'repeat(3, minmax(0, 1fr))', gap: 8 }}>
      {BLAST_DIMS.map((d) => (
        <Box key={d.key}>
          <Text size="10px" c="dimmed">{SHORT[d.key]}</Text>
          <Text size="xs" fw={600}>{d.levels[blast[d.key] - 1] ?? '?'}</Text>
          <Box h={3} bg="dark.5" style={{ borderRadius: 2 }}>
            <Box h={3} w={`${(blast[d.key] / 5) * 100}%`} style={{ background: blastColor(blast[d.key]), borderRadius: 2 }} /></Box>
        </Box>
      ))}
    </Box>
  )
}
