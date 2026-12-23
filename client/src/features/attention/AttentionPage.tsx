import { Stack, Title } from '@mantine/core'
import { useAttention } from '../../api/attention'
import { useSuggestion } from '../../shared/suggestions'
import { useNow } from '../review/useNow'
import { NeedsYouPage } from '../teamHome/NeedsYouList'
import { AttentionInspectionDrawer } from './AttentionInspectionDrawer'
import { AttentionPanel } from './AttentionPanel'

/**
 * Dedicated attention surface (CARD-0300). Home is a glance; this page is the list.
 * The panel itself is unchanged — Orchestrator `?tab=attention` still embeds the same component.
 */
export function AttentionPage() {
  return useSuggestion('needs-you-links') ? <AttentionInNeedsYou /> : <AttentionPageToday />
}

/** The drawer stays: links to one session, census or cleanup run open it here. */
function AttentionInNeedsYou() {
  const attention = useAttention(true)
  return (
    <NeedsYouPage category="machines" now={useNow()}>
      <AttentionInspectionDrawer items={attention.data?.items ?? []} />
    </NeedsYouPage>
  )
}

function AttentionPageToday() {
  return (
    <Stack gap="md">
      <Title order={2}>Needs attention</Title>
      <AttentionPanel />
    </Stack>
  )
}
