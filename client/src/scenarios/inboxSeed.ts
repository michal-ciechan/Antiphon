import { QueryClient } from '@tanstack/react-query'
import { askKeys, type AskDto, type AskPreferencesDto, type InboxItemDto } from '../api/asks'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts)
// against the real backend.
import asksFixture from '../test/fixtures/contract/asks-open.json'
import inboxFixture from '../test/fixtures/contract/inbox.json'
import preferencesFixture from '../test/fixtures/contract/ask-preferences.json'

/** GitHub #240: a query client holding the Inbox page's data from the contract fixtures (no chat account linked). */
export function inboxClient(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  client.setQueryData(askKeys.list('open'), asksFixture as unknown as AskDto[])
  client.setQueryData(askKeys.inbox, inboxFixture as unknown as InboxItemDto[])
  client.setQueryData(askKeys.preferences, preferencesFixture as unknown as AskPreferencesDto)
  client.setQueryData(askKeys.links, [])
  return client
}
