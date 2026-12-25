import { Alert, SegmentedControl, Stack, Text } from '@mantine/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiPut, getApiErrorMessage } from '../../../api/client'
import { useAvatarConfig } from '../../../api/people'
import { isPeopleDisplay, PEOPLE_DISPLAYS, type PeopleDisplay } from '../../../shared/people/peopleDisplay'
import { reviewPreferencesKey, usePeopleDisplay } from '../../../shared/people/usePeopleDisplay'
import type { ReviewPreferences } from '../deck/deckApi'

/**
 * GitHub #329: how the viewer sees people across the queue, the runs list and the run page: avatars only, avatar and initials, full names
 * where there is room, or Auto (by each place's room). Saving changes every view at once; until the viewer chooses, the instance's
 * `People:Avatars:Display` applies.
 */
export function PeopleDisplaySetting() {
  const client = useQueryClient()
  const current = usePeopleDisplay()
  const instance = useAvatarConfig().data?.display
  const save = useMutation({
    mutationFn: (peopleDisplay: PeopleDisplay) => apiPut<ReviewPreferences>('/review-preferences/people-display', { peopleDisplay }),
    onSuccess: (prefs) => client.setQueryData(reviewPreferencesKey, prefs),
  })
  const instanceLabel = PEOPLE_DISPLAYS.find((d) => d.value === (isPeopleDisplay(instance) ? instance : 'auto'))?.label
  return (
    <Stack gap={4} data-testid="people-display-setting">
      <Text size="sm" fw={600}>People display</Text>
      <SegmentedControl size="xs" data={PEOPLE_DISPLAYS.map((d) => ({ value: d.value, label: d.label }))} value={current}
        onChange={(value) => isPeopleDisplay(value) && save.mutate(value)} disabled={save.isPending} aria-label="People display" />
      <Text size="xs" c="dimmed">
        How people show in the queue, the runs list and the run page. Auto shows full names in wide places, the avatar with initials in
        table columns and bare avatars where space is tight. The instance default is {instanceLabel}.
      </Text>
      {save.error && <Alert color="red">{getApiErrorMessage(save.error, 'Saving the people display failed')}</Alert>}
    </Stack>
  )
}
