import { Button, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbTool } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { useSendToFix, type SendToFixRequest } from '../../api/changes'

/** GitHub #236: "Send agent to fix" for a run's change; disabled with the reason when it cannot start. */
export function SendToFixButton({
  runId,
  disabledReason,
  request,
  size = 'compact-xs',
}: {
  runId: string
  disabledReason?: string | null
  request?: SendToFixRequest
  size?: 'compact-xs' | 'xs' | 'sm'
}) {
  const send = useSendToFix()
  const button = (
    <Button
      size={size}
      variant="light"
      color="cyan"
      leftSection={<TbTool size={12} />}
      loading={send.isPending}
      disabled={!!disabledReason}
      data-testid={`send-to-fix-${runId}`}
      onClick={() =>
        send.mutate(
          { runId, request },
          {
            onSuccess: (result) =>
              notifications.show({
                color: result.alreadyRunning ? 'yellow' : 'teal',
                message: result.alreadyRunning
                  ? (result.message ?? 'An agent is already fixing this change.')
                  : result.fix.mode === 'resumed'
                    ? 'Sent the agent that built this change to fix it.'
                    : 'Started an agent on the PR branch to fix it.',
              }),
            onError: (error) => notifications.show({ color: 'red', title: 'Could not send an agent', message: getApiErrorMessage(error, 'The fix could not start.') }),
          },
        )
      }
    >
      Send agent to fix
    </Button>
  )
  return disabledReason ? (
    <Tooltip label={disabledReason} multiline w={260}>
      <span>{button}</span>
    </Tooltip>
  ) : (
    button
  )
}
