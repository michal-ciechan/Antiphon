import { QueryClient } from '@tanstack/react-query'
import { askKeys, type AskDto, type AskPreferencesDto, type InboxItemDto } from '../api/asks'
import { teamHomeKeys, type NeedsMeActionDto, type NeedsMeDto } from '../api/teamHome'
// CONTRACT fixtures: captured (and drift-guarded) by tests/Antiphon.E2E/ContractSnapshotTests (Page_story_contracts)
// against the real backend.
import asksFixture from '../test/fixtures/contract/asks-open.json'
import inboxFixture from '../test/fixtures/contract/inbox.json'
import preferencesFixture from '../test/fixtures/contract/ask-preferences.json'

/** The open asks as the "Needs you" list gets them (NeedsMeService.AskItem). */
function needsOfAsks(asks: AskDto[]): NeedsMeDto {
  const items: NeedsMeDto['items'] = asks.map((ask) => {
    const answer: NeedsMeActionDto = { kind: 'answer-ask', label: 'Answer', method: 'POST', url: `/api/asks/${ask.id}/act`,
      needsText: ask.allowsPrompt, body: { version: ask.version, channel: 'inbox' }, textField: 'reason', choiceField: 'actionId',
      choices: ask.actions.map((a) => ({ id: a.id, label: a.label, needsText: a.needsReason })) }
    return { id: `ask:${ask.id}`, source: 'Ask', kind: ask.kind === 'card-question' ? 'Decision' : 'Question', title: ask.title, detail: ask.body,
      link: ask.subject.link ?? `/inbox?ask=${ask.id}`, since: ask.createdAt, slaState: null, repo: null, team: null, owner: null,
      audience: 'me', primaryAction: answer, actions: [answer] }
  })
  return { login: 'admin', displayName: null, isOperator: false, teams: [], lens: 'me', items, fleet: null, count: items.length,
    generatedAt: new Date().toISOString() }
}

/** GitHub #240: a query client holding the Inbox page's data from the contract fixtures (no chat account linked). */
export function inboxClient(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity, gcTime: Infinity, refetchInterval: false } } })
  const asks = asksFixture as unknown as AskDto[]
  client.setQueryData(askKeys.list('open'), asks)
  client.setQueryData(askKeys.list('history'), [])
  client.setQueryData(teamHomeKeys.needs('me'), needsOfAsks(asks))
  client.setQueryData(teamHomeKeys.push, { enabled: false, publicKey: null })
  client.setQueryData(askKeys.inbox, inboxFixture as unknown as InboxItemDto[])
  client.setQueryData(askKeys.preferences, preferencesFixture as unknown as AskPreferencesDto)
  client.setQueryData(askKeys.links, [])
  return client
}
