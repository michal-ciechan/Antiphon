import { Anchor, Box, Code, Collapse, Divider, Group, HoverCard, Stack, Text, UnstyledButton } from '@mantine/core'
import { useState } from 'react'
import { TbChevronDown, TbChevronRight, TbFileCode, TbPresentation, TbShieldOff } from 'react-icons/tb'
import type { ReviewFindingDto, ReviewSubjectDto } from '../../../../api/reviewEngine'
import { RenderedMarkdown } from '../../../../shared/RenderedMarkdown'
import { checkedPrUrl, linkifyPrRefs } from '../../../../shared/prLinks'
import { CheckLink } from '../../checks/CheckLink'
import { CodeHostThreadLink } from '../../components/CodeHostThreadLink'
import { DiffHunk } from '../../components/DiffHunk'
import { FindingStatusBadge, FlagBadges, SeverityBadge, SyncBadge } from '../../components/ReviewBadges'
import { SectionLabel } from '../../components/SectionLabel'
import { findingDeckUrl } from '../../deck/deckApi'
import { fmtAgo } from '../../reviewFormat'
import type { Draft } from './drafts'
import { twoSides } from './dispute'
import { DisputeSides } from './DisputeSides'
import { EventRow, SyncIssueAlert } from './FindingThread'
import { FindingReactions } from './FindingReactions'
import classes from './Findings.module.css'
import { FixCheckPanel } from './FixCheckPanel'
import { FixProgressLine } from './FixProgress'
import { PlainCode } from './PlainCode'
import { ResponseComposer } from './ResponseComposer'
import type { RowRuling } from './rulings'
import { PlacementScores, VerificationDetails } from './VerificationDetails'

function Sure({ f }: { f: ReviewFindingDto }) {
  return (
    <HoverCard width={340} shadow="md" position="bottom-start" openDelay={200}>
      <HoverCard.Target>
        <Text size="xs" c="gray.4" tabIndex={0}
          style={{ cursor: 'help', whiteSpace: 'nowrap', textDecoration: 'underline dotted', textUnderlineOffset: 3 }}>
          {Math.round(f.confidence * 100)}% sure
        </Text>
      </HoverCard.Target>
      <HoverCard.Dropdown>
        <Stack gap={6}>
          <PlacementScores finding={f} />
          <VerificationDetails verification={f.verification} />
          <Text size="xs" c="dimmed">First raised in round {f.roundRaised}.</Text>
          {f.placementReason && <Text size="xs" c="dimmed">{f.placementReason}</Text>}
          {f.bypassesRoundBar && (
            <Group gap={4} wrap="nowrap"><TbShieldOff size={12} />
              <Text size="xs" c="dimmed">Bypasses the round bar: {f.flags.join(', ')} is always posted.</Text></Group>
          )}
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  )
}

const lineText = (f: ReviewFindingDto) =>
  f.lineStart === null ? '' : f.lineEnd !== null && f.lineEnd !== f.lineStart ? `:${f.lineStart}-${f.lineEnd}` : `:${f.lineStart}`

/** What Antiphon found, why it matters, the code and the change. A disagreement shows as two sides; the whole thread is folded. */
export function FindingDetail({ finding: f, subject, draft, onDraft, actorName, isAuthor, now, ruling }: {
  finding: ReviewFindingDto
  subject: ReviewSubjectDto
  draft: Draft | undefined
  onDraft: (draft: Draft | undefined) => void
  actorName: string
  isAuthor: boolean
  now: number
  ruling?: RowRuling
}) {
  const [thread, setThread] = useState(false)
  const md = (text: string) => (
    <Box className={classes.prose}>
      <RenderedMarkdown>{linkifyPrRefs(text, checkedPrUrl(subject.repo, subject.prNumber, subject.url))}</RenderedMarkdown></Box>
  )
  const last = f.events.at(-1)
  const kept = subject.host === 'Local' ? 'kept in Antiphon (no PR)' : f.posted ? null : 'not posted inline'
  const sides = twoSides(f)
  return (
    <Stack gap="sm" data-testid="review-finding-detail" className={classes.detail}>
      <Box>
        <Group justify="space-between" gap={6} wrap="wrap">
          <Group gap={6} wrap="wrap">
            <SeverityBadge severity={f.severity} />
            <FlagBadges flags={f.flags} />
            <Sure f={f} />
            {f.status !== 'Open' && <FindingStatusBadge status={f.status} />}
            <SyncBadge state={f.syncState} issue={f.syncIssue} />
            {kept && <Text size="xs" c="dimmed" fs="italic">{kept}</Text>}
          </Group>
          <Group gap={8} wrap="nowrap">
            <FindingReactions reactions={f.reactions} testId={`finding-${f.key}-reactions`} />
            <Anchor href={findingDeckUrl(f.runId, f.key)} target="_blank" rel="noreferrer" size="xs" data-testid={`finding-${f.key}-deck`}>
              <Group gap={2} wrap="nowrap"><TbPresentation size={11} /> Explain in a deck</Group>
            </Anchor>
            <CodeHostThreadLink url={f.externalThreadUrl} host={subject.host} testId={`finding-${f.key}-thread`} />
          </Group>
        </Group>
        <Text fw={700} size="md" mt={4} lh={1.3}>{f.key} · <PlainCode>{f.title}</PlainCode></Text>
        <FixProgressLine finding={f} now={now} />
      </Box>

      <SyncIssueAlert finding={f} />

      <Box className={classes.pair}>
        <Box>
          <SectionLabel>What goes wrong</SectionLabel>
          {md(f.harm ?? f.body)}
        </Box>
        {(f.checkWhy || f.checkId) && (
          <Box>
            <SectionLabel right={f.checkId ? <Text size="xs" ff="monospace"><CheckLink checkId={f.checkId} runId={f.runId} /></Text>
              : undefined}>
              Why Antiphon looks for this
            </SectionLabel>
            <Text size="xs" c="gray.4">{f.checkWhy ?? 'The check gives no reason.'}</Text>
          </Box>
        )}
      </Box>

      {sides && <DisputeSides finding={f} claim={f.fault} subject={subject} draft={draft} onDraft={onDraft} ruling={ruling}
        isAuthor={isAuthor} now={now} />}

      <Box className={classes.pair}>
        <Box>
          <SectionLabel>What is wrong in the code</SectionLabel>
          {f.fault && !sides && <Box mb={6}>{md(f.fault)}</Box>}
          <Group gap={6} mb={4} wrap="nowrap">
            <TbFileCode size={12} style={{ flex: 'none' }} />
            <Text size="xs" ff="monospace" c="dimmed" truncate title={f.filePath}>{f.filePath}{lineText(f)}</Text>
          </Group>
          {f.hunk ? <DiffHunk hunk={f.hunk} highlight={{ start: f.lineStart, end: f.lineEnd }} /> : f.anchor && (
            <Code block fz={11}>{f.lineStart !== null ? `${f.lineStart}  ` : ''}{f.anchor}</Code>
          )}
        </Box>
        <Stack gap="sm">
          {f.suggestion && (
            <Box>
              <SectionLabel>Suggested change</SectionLabel>
              <Code block fz={11} style={{ borderLeft: '3px solid var(--mantine-color-success-7)', whiteSpace: 'pre-wrap',
                overflowWrap: 'anywhere' }}>{f.suggestion}</Code>
            </Box>
          )}
          <FixCheckPanel finding={f} now={now} />
        </Stack>
      </Box>

      {f.events.length > 0 && (
        <Box>
          <UnstyledButton onClick={() => setThread((o) => !o)} aria-expanded={thread} w="100%" data-testid="review-finding-thread-toggle">
            <Group gap={6} wrap="nowrap">
              {thread ? <TbChevronDown size={12} /> : <TbChevronRight size={12} />}
              <Text size="xs" fw={600} style={{ whiteSpace: 'nowrap' }}>Full thread · {f.events.length}</Text>
              {!thread && last && (
                <Text size="xs" c="dimmed" truncate>
                  last: {last.actorDisplayName ?? last.actorLogin}, {fmtAgo(last.createdAt, now)}{last.text
                    ? ` · ${last.text.replace(/`/g, '')}` : ''}
                </Text>
              )}
            </Group>
          </UnstyledButton>
          <Collapse in={thread}>
            <Box data-testid="review-finding-thread" mt={4}>
              {f.events.map((e) => <EventRow key={e.id} e={e} now={now} finding={f} />)}
            </Box>
          </Collapse>
        </Box>
      )}

      <Divider label={<Text size="xs">Your reply</Text>} labelPosition="left" />
      <ResponseComposer key={f.id} finding={f} subject={subject} draft={draft} onChange={onDraft} actorName={actorName}
        isAuthor={isAuthor} />
    </Stack>
  )
}
