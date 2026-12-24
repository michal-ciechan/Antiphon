import { useAttention } from '../../api/attention'
import { useNow } from '../review/useNow'
import { NeedsYouPage } from '../teamHome/NeedsYouList'
import { AttentionInspectionDrawer } from './AttentionInspectionDrawer'

/**
 * `/attention`: the "Needs you" list opened on stuck machines. Links to one session, census or cleanup run open the drawer here. The whole
 * attention list is the panel on the Orchestrator page (`?tab=attention`).
 */
export function AttentionPage() {
  const attention = useAttention(true)
  return (
    <NeedsYouPage category="machines" now={useNow()}>
      <AttentionInspectionDrawer items={attention.data?.items ?? []} />
    </NeedsYouPage>
  )
}
