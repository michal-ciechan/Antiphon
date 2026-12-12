import { Stack, Text } from '@mantine/core'
import type { GateReasonDto } from '../../../api/reviewEngine'
import { CheckLink } from './CheckLink'
import { splitCheckReason } from './checkPaths'

/**
 * GitHub #227: the reasons to show for a gate or approval: the structured ones when the server sent them, else the text reasons
 * (whose check ids are still found by pattern, without a title).
 */
export function gateReasonsOf(reasons: readonly string[] | undefined, details?: readonly GateReasonDto[] | null): GateReasonDto[] {
  if (details && details.length > 0) return [...details]
  return (reasons ?? []).map((text) => ({ kind: 'text', text }))
}

/** One reason: a check reason links the check id (hover card) and shows its title after it; any other reason is its text. */
export function GateReason({ reason, runId }: { reason: GateReasonDto; runId?: string | null }) {
  // GitHub #228: an escalated dispute reads as its text (key, severity, check, who disputed it and why), then the finding's title.
  if (reason.kind === 'disputed-finding') {
    return (
      <span data-testid={`disputed-finding-${reason.findingKey ?? ''}`}>
        {reason.text}
        {reason.title && (
          <Text component="span" inherit c="dimmed">
            {' · '}
            {reason.title}
          </Text>
        )}
      </span>
    )
  }
  const parts = splitCheckReason(reason.text)
  const checkId = reason.checkId ?? parts.find((p): p is { checkId: string } => 'checkId' in p)?.checkId ?? null
  if (!checkId) return <span>{reason.text}</span>
  // Text before and after the id, from the text when it names the check; else "check <id> ...".
  const named = parts.some((p) => 'checkId' in p && p.checkId === checkId)
  const before = named ? parts.slice(0, parts.findIndex((p) => 'checkId' in p)).map((p) => ('text' in p ? p.text : '')).join('') : 'check '
  const after = named ? parts.slice(parts.findIndex((p) => 'checkId' in p) + 1).map((p) => ('text' in p ? p.text : '')).join('') : ''
  return (
    <span data-testid="gate-reason">
      {before}
      <CheckLink checkId={checkId} runId={runId} />
      {reason.title && (
        <Text component="span" inherit c="dimmed" data-testid={`check-title-${checkId}`}>
          {' · '}
          {reason.title}
        </Text>
      )}
      {after}
    </span>
  )
}

/** The reasons as a bulleted list. */
export function GateReasonList({ reasons, runId, color = 'pink.3' }: { reasons: readonly GateReasonDto[]; runId?: string | null; color?: string }) {
  return (
    <Stack gap={2} data-testid="gate-reason-list">
      {reasons.map((reason, i) => (
        <Text key={`${i}-${reason.text}`} size="xs" c={color}>
          • <GateReason reason={reason} runId={runId} />
        </Text>
      ))}
    </Stack>
  )
}
