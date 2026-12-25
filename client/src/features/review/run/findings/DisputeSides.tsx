import { useMutation } from '@tanstack/react-query'
import { Badge, Box, Button, Group, Paper, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbBulb, TbLock, TbLockOpen, TbTool, TbX } from 'react-icons/tb'
import type { FindingEventDto, ReasonCategory, ReviewFindingDto, ReviewSubjectDto } from '../../../../api/reviewEngine'
import { ruleChangesApi } from '../../../../api/ruleChanges'
import { reviewProblem } from '../../reviewErrors'
import { RenderedMarkdown } from '../../../../shared/RenderedMarkdown'
import { CheckLink } from '../../checks/CheckLink'
import { PersonChip } from '../../components/PersonChip'
import { SectionLabel } from '../../components/SectionLabel'
import { REASON_META } from '../../reviewMeta'
import { fmtAgo } from '../../reviewFormat'
import type { Draft } from './drafts'
import { twoSides } from './dispute'
import classes from './Findings.module.css'
import { isBlocker, isBlocking, type RowRuling, type Ruling } from './rulings'

function Side({ label, color, points, first, login, now }: {
  label: string
  color: string
  points: FindingEventDto[]
  first?: string | null
  /** Whose column it is: a point by somebody else names them. */
  login?: string
  now: number
}) {
  return (
    <Paper withBorder p={8} radius="sm" style={{ borderTop: `2px solid var(--mantine-color-${color}-6)` }}>
      <SectionLabel right={points.length > 1 ? <Text size="10px" c="dimmed">said {points.length} times</Text> : undefined}>{label}
      </SectionLabel>
      <Stack gap={6}>
        {!first && points.length === 0 && <Text size="xs" c="dimmed">The finding above. Antiphon has not answered yet.</Text>}
        {first && <Box className={`${classes.prose} ${classes.small}`}><RenderedMarkdown>{first}</RenderedMarkdown></Box>}
        {points.map((e) => (
          <Box key={e.id} className={`${classes.prose} ${classes.small}`} pl={8}
            style={{ borderLeft: '2px solid var(--mantine-color-dark-4)' }}>
            <Text size="10px" c="dimmed">
              {login && e.actorLogin !== login ? `${e.actorDisplayName ?? e.actorLogin} · ` : ''}{fmtAgo(e.createdAt, now)}
              {e.reasonCategory ? ` · ${REASON_META[e.reasonCategory].label.toLowerCase()}` : ''}
            </Text>
            <RenderedMarkdown>{e.text ?? ''}</RenderedMarkdown>
          </Box>
        ))}
      </Stack>
    </Paper>
  )
}

/** After a person wins: the rule that would have kept Antiphon quiet, ready to suggest. */
function SuggestRule({ finding, because }: { finding: ReviewFindingDto; because: string }) {
  const [text, setText] = useState(`Do not raise this when: ${because}`)
  const suggest = useMutation({ mutationFn: () => ruleChangesApi.suggest(finding.id, text.trim()) })
  return (
    <Paper p={8} radius="sm" bg="dark.6" data-testid="suggest-rule" style={{ borderLeft: '3px solid var(--mantine-color-cyan-6)' }}>
      <Group gap={6} mb={4} wrap="wrap">
        <TbBulb size={14} color="var(--mantine-color-cyan-4)" />
        <Text size="xs" fw={600}>Stop Antiphon raising this again?</Text>
        {finding.checkId && <Text size="xs" ff="monospace"><CheckLink checkId={finding.checkId} runId={finding.runId} /></Text>}
      </Group>
      {suggest.isSuccess ? (
        <Text size="xs" c="cyan.3" role="status">Added to Suggested rule changes. Nothing changes until somebody accepts it.</Text>
      ) : (
        <>
          <Textarea size="xs" autosize minRows={2} aria-label="The rule to suggest" value={text}
            onChange={(e) => setText(e.currentTarget.value)} />
          <Group gap={8} mt={6}>
            <Button size="compact-xs" color="cyan" variant="light" disabled={!text.trim()}
              loading={suggest.isPending} onClick={() => suggest.mutate()}>Suggest this rule</Button>
            {suggest.error && <Text size="xs" c="danger.4" role="alert">Not added: {reviewProblem(suggest.error, 'the server refused it.').detail}</Text>}
            <Text size="10px" c="dimmed">You can edit it first. It goes on a list; it does not change the check by itself.</Text>
          </Group>
        </>
      )}
    </Paper>
  )
}

/**
 * A disagreement as two columns, what Antiphon says and what the person says, and who may settle it and the two rulings. `ruling` feeds the decision on the left; without it a ruling is drafted as a reply.
 */
export function DisputeSides({ finding: f, claim, subject, draft, onDraft, ruling, isAuthor, now }: {
  finding: ReviewFindingDto
  /** Antiphon's reason, when the page does not already show it just above. */
  claim?: string | null
  subject: ReviewSubjectDto
  draft: Draft | undefined
  onDraft: (draft: Draft | undefined) => void
  ruling?: RowRuling
  isAuthor: boolean
  now: number
}) {
  const sides = twoSides(f)
  if (!sides) return null
  const name = sides.person.name ?? sides.person.login
  const firstName = name.split(' ')[0]
  const last = sides.personSays.at(-1)
  const reason: ReasonCategory = sides.personSays.findLast((e) => e.reasonCategory)?.reasonCategory ?? 'FalsePositive'
  const team = subject.owners.find((o) => o.kind === 'Team')?.name ?? 'the owning team'
  const mayRule = isAuthor ? f.authorMaySettle === true : true
  const drafted = draft?.action === 'Dismiss' || draft?.action === 'NotABlocker' ? 'drop' : draft?.action === 'Reply' ? 'fix' : undefined
  const verdict = ruling ? ruling.value?.verdict : drafted
  const rule = (next: Ruling['verdict']) => {
    const undo = verdict === next
    if (ruling) ruling.set(undo ? undefined : next === 'drop' ? { verdict: 'drop', reason } : { verdict: 'fix' })
    else if (undo) onDraft(undefined)
    else if (next === 'fix') onDraft({ action: 'Reply', text: 'Ruling: the finding stands. Please fix it.' })
    else onDraft(isBlocker(f) ? { action: 'NotABlocker', reasonCategory: reason, text: `Ruling: ${firstName} is right.` }
      : { action: 'Dismiss', reasonCategory: reason, scope: 'Instance', text: `Ruling: ${firstName} is right.` })
  }
  const blocks = isBlocking(f)
  return (
    <Box className={classes.detail} data-testid="dispute-sides">
      <Box className={classes.sides}>
        <Side label="Antiphon says" color="active" first={claim} points={sides.botSays} now={now} />
        <Side label={`${name} says`} color="pink" points={sides.personSays} login={sides.person.login} now={now} />
      </Box>
      {f.status === 'Disputed' && (
        <Paper withBorder p={8} mt={8} radius="sm">
          <Group justify="space-between" gap={8} wrap="wrap">
            <Group gap={6} wrap="wrap">
              <Tooltip multiline w={260} label={blocks ? 'The finding blocks, so its dispute does too.'
                : 'Only a dispute about a finding that blocks stops the merge.'}>
                <Badge size="sm" variant="light" tt="none" color={blocks ? 'danger' : 'gray'}
                  leftSection={blocks ? <TbLock size={11} /> : <TbLockOpen size={11} />}>
                  {blocks ? 'stops the merge' : 'does not stop the merge'}
                </Badge>
              </Tooltip>
              {!mayRule && (
                <Group gap={4} wrap="nowrap">
                  <PersonChip login={sides.person.login} displayName={sides.person.name} size="xs" />
                  <Text size="xs" c="dimmed">Waiting for somebody in {team} to settle this.</Text>
                </Group>
              )}
              {mayRule && isAuthor && <Text size="xs" c="dimmed">You can settle this one yourself.</Text>}
            </Group>
            {mayRule && (
              <Group gap={6} wrap="wrap">
                <Button size="compact-xs" color="danger" variant={verdict === 'fix' ? 'filled' : 'light'}
                  leftSection={<TbTool size={12} />} aria-pressed={verdict === 'fix'}
                  onClick={() => rule('fix')} data-testid="dispute-stands">
                  Antiphon is right: fix it
                </Button>
                <Button size="compact-xs" color="success" variant={verdict === 'drop' ? 'filled' : 'light'} leftSection={<TbX size={12} />}
                  aria-pressed={verdict === 'drop'}
                  onClick={() => rule('drop')} data-testid="dispute-drop">
                  {isAuthor ? 'I am right: drop it' : `${firstName} is right: drop it`}
                </Button>
              </Group>
            )}
          </Group>
          {verdict === 'drop' && <Box mt={8}><SuggestRule finding={f} because={last?.text ?? ''} /></Box>}
          {verdict && !ruling && <Text size="10px" c="dimmed" mt={6}>Goes out with your replies at the bottom of the page.</Text>}
        </Paper>
      )}
    </Box>
  )
}
