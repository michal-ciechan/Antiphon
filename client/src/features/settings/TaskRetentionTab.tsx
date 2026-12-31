import { Alert } from '@mantine/core'
import { getApiErrorMessage } from '../../api/client'
import { useTaskArchives, useTaskRetentionOverview, type TaskArchiveDto, type TaskRetentionOverviewDto } from '../../api/taskRetention'
import { PendingRead } from './PendingRead'
import { TaskRetentionFind } from './TaskRetentionFind'
import { TaskRetentionNumbers } from './TaskRetentionNumbers'
import { TaskRetentionPath } from './TaskRetentionPath'
import type { TaskRetentionVersion } from './taskRetentionModel'

export interface TaskRetentionViewProps {
  overview: TaskRetentionOverviewDto
  archives: TaskArchiveDto[]
}

/**
 * CARD-2896: a Settings tab for task retention, in three versions waiting for a choice (Storybook, Suggestions / Task retention).
 * The app turns no switch on, so the tab does not exist there yet. Once a version is chosen it becomes the tab and the others go.
 */
export function TaskRetentionTab({ version }: { version: TaskRetentionVersion }) {
  const overview = useTaskRetentionOverview()
  const archives = useTaskArchives()
  if (overview.isPending || archives.isPending) return <PendingRead label="Reading task retention" py="xl" />
  if (overview.error || archives.error)
    return <Alert color="red">{getApiErrorMessage(overview.error ?? archives.error, 'Task retention could not be read.')}</Alert>
  const props = { overview: overview.data, archives: archives.data }
  if (version === 'task-retention-path') return <TaskRetentionPath {...props} />
  if (version === 'task-retention-find') return <TaskRetentionFind {...props} />
  return <TaskRetentionNumbers {...props} />
}
