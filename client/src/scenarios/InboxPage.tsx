import { AsksPage, ChatAccounts } from '../features/asks/AsksPage'
import { inboxClient } from './inboxSeed'
import { Page } from './ScenarioPage'

/** GitHub #240: the Inbox page (`/inbox`) from the contract fixtures, or only its delivery settings (chat accounts, finding asks, quiet hours, digest). */
export function InboxPage({ only }: { only?: 'delivery' }) {
  return <Page client={inboxClient()} path="/inbox">{only === 'delivery' ? <ChatAccounts /> : <AsksPage />}</Page>
}
