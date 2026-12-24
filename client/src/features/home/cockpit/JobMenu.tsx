import { ActionIcon, Menu } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbDotsVertical } from 'react-icons/tb'
import { Link } from 'react-router'
import { useCancelAgentTask, useEscalateAgentTask, useRetryAgentTask, type AgentTaskStatus } from '../../../api/agentTasks'
import { useSpawnCard } from '../../../api/boards'
import { getApiErrorMessage } from '../../../api/client'
import { ActionMenu } from '../../../shared/ActionMenu'
import { cardNumber } from '../../../shared/cardIdentifier'
import { isSettled } from '../../delegations/taskVisuals'
import { isSpawnable } from '../tasks/homeTasksModel'
import { readTarget, type Job } from './cockpitModel'

/** What a person can do with a job: the task card's menu, for the new rows. */
export function JobMenu({ job, onOpenFull, className }: { job: Job; onOpenFull: () => void; className?: string }) {
  const { item, taskId } = job
  const spawn = useSpawnCard(item.boardId ?? '')
  const retry = useRetryAgentTask()
  const escalate = useEscalateAgentTask()
  const cancel = useCancelAgentTask()
  const number = item.source === 'Card' ? cardNumber(item.identifier) : null
  const read = readTarget(item)
  const own = item.source === 'Delegation'
  const tell = (message: string, failed: string) => ({
    onSuccess: () => { notifications.show({ color: 'green', message }) },
    onError: (error: unknown) => { notifications.show({ color: 'red', message: getApiErrorMessage(error, failed) }) },
  })
  return (
    <ActionMenu shadow="md" position="bottom-end" withinPortal>
      <Menu.Target>
        <ActionIcon variant="default" size={22} className={className} aria-label={`Task menu ${item.identifier}`}>
          <TbDotsVertical size={14} />
        </ActionIcon>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Item onClick={onOpenFull}>{own ? 'Open all details' : 'Open card'}</Menu.Item>
        {number != null && <Menu.Item component={Link} to={`/thread/card-${number}`}>Open thread</Menu.Item>}
        {item.source === 'Card' && item.boardId && (
          <Menu.Item component={Link} to={`/boards/${item.boardId}?card=${item.id}`}>Open board</Menu.Item>
        )}
        {read && <Menu.Item component={Link} to={read}>Read its document</Menu.Item>}
        {taskId && (
          <Menu.Item component={Link} to={`/orchestrator?tab=${item.group === 'Done' ? 'history' : 'delegations'}&task=${taskId}`}>
            Open delegations
          </Menu.Item>
        )}
        {isSpawnable(item) && (
          <Menu.Item onClick={() => spawn.mutate({ cardId: item.id, request: { cols: 120, rows: 30 } },
            tell(`Started ${item.identifier}`, 'Could not start it'))}>
            Start an agent on it
          </Menu.Item>
        )}
        {own && (
          <>
            <Menu.Divider />
            <Menu.Item disabled={item.state === 'Queued'} onClick={() => retry.mutate(item.id, tell('Started again', 'Retry failed'))}>
              Retry
            </Menu.Item>
            <Menu.Item disabled={item.modelLevel === 'Frontier'}
              onClick={() => escalate.mutate({ id: item.id }, tell('Moved to a stronger model', 'Could not move it to a stronger model'))}>
              Use a stronger model
            </Menu.Item>
            <Menu.Item color="danger" disabled={isSettled(item.state as AgentTaskStatus)}
              onClick={() => cancel.mutate(item.id, tell('Stopped', 'Could not stop it'))}>
              Cancel
            </Menu.Item>
          </>
        )}
      </Menu.Dropdown>
    </ActionMenu>
  )
}
