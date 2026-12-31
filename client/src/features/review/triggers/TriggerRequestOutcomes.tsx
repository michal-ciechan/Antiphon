import { Stack, Text, Title } from '@mantine/core'
import type { TriggerExplanation, TriggerRequestOutcome } from '../../../api/reviewEngine'
import { RequestOutcomeLine } from './RequestOutcomeLine'

const RESULT: Record<string, string> = {
  StartRun: 'Starts a review', NewRound: 'Starts a new round', UpdateRun: 'Updates the run', Refuse: 'Refused, with a reply', Ignore: 'Ignored',
}

/** GitHub #397: what asking for a review of this PR would do now. */
export function TriggerRequestOutcomes({ requests }: { requests: NonNullable<TriggerExplanation['requests']> }) {
  const line = (who: string, { result, reason }: TriggerRequestOutcome) => (
    <RequestOutcomeLine who={who} ok={result !== 'Refuse' && result !== 'Ignore'}>{RESULT[result] ?? result} · {reason}</RequestOutcomeLine>
  )
  return (
    <Stack gap={4} component="section" aria-labelledby="trigger-request-outcomes">
      <Title order={5} id="trigger-request-outcomes">If a review is requested now</Title>
      {line('A person asks the team', requests.teamRequest)}
      {line('GitHub asks the team from CODEOWNERS', requests.codeOwnersRequest)}
      {line('Someone mentions the bot', requests.mention)}
      {requests.startLock && <Text size="sm" c="dimmed">Note: {requests.startLock}.</Text>}
    </Stack>
  )
}
