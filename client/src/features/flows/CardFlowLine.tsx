import { Anchor, Group, Select, Text, Tooltip } from '@mantine/core'
import { TbRoute } from 'react-icons/tb'
import { Link } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import { changePageLink, useChangeView, useSetChangeFlow } from '../../api/flows'
import { StageStrip } from './StageStrip'

const CLASSIFIER = '__classifier__'

/**
 * GitHub #237: on a card, its change's strip (the PR's once the card has one, so it matches the change page and the review run)
 * and the card's flow field: pick a flow for the card (the PR it builds inherits it) or let the classifier pick.
 */
export function CardFlowLine({ cardId }: { cardId: string }) {
  const view = useChangeView({ card: cardId })
  const setFlow = useSetChangeFlow()
  const data = view.data
  if (!data?.strip) return null
  const flows = data.flow?.flows ?? [data.strip.flow]
  const choose = (value: string | null) => {
    if (!value) return
    setFlow.mutate({ cardId, flow: value === CLASSIFIER ? null : value })
  }
  return (
    <Group gap={6} wrap="wrap" align="center" data-testid="card-flow">
      <StageStrip strip={data.strip} />
      <Tooltip label="The card's flow field: the PR it builds follows it">
        <Select
          size="xs"
          w={170}
          aria-label="Card flow"
          value={data.strip.source === 'card' || data.strip.source === 'inherited' ? data.strip.flow : null}
          placeholder={`${data.strip.flow} (picked)`}
          onChange={choose}
          disabled={setFlow.isPending}
          data={[...flows.map((f) => ({ value: f, label: f })), { value: CLASSIFIER, label: 'Let the classifier pick' }]}
        />
      </Tooltip>
      <Anchor component={Link} to={changePageLink({ repo: data.repo, pr: data.prNumber, card: data.prNumber ? null : cardId })} size="xs">
        <Group gap={2} wrap="nowrap">
          <TbRoute size={12} />
          Change page
        </Group>
      </Anchor>
      {setFlow.error && (
        <Text size="xs" c="red">
          {getApiErrorMessage(setFlow.error, 'The flow could not be changed.')}
        </Text>
      )}
    </Group>
  )
}
