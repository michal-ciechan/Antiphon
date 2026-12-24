import { Alert, Box, Loader } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { ruleChangesApi } from '../../../api/ruleChanges'
import { notifyReviewError } from '../reviewErrors'
import { RuleChanges } from './RuleChanges'
import type { RuleChange, RuleChangeAction, RuleChangeList } from './ruleChange'

const act = (c: RuleChange, action: RuleChangeAction, text = '') =>
  action === 'edit' ? ruleChangesApi.edit(c.id, text)
    : action === 'pull-request' ? ruleChangesApi.openPullRequest(c.id)
      : ruleChangesApi.decide(c.id, action)

const DONE: Record<RuleChangeAction, string> = {
  approve: 'Approved.', dismiss: 'Dismissed.', 'pull-request': 'Its pull request is open.', edit: 'Saved. It is tested again before it is merged.',
}

/** `/reviews/rule-changes` (`?repo=` for one repository): the changes to checks that disputes suggested, and the merged ones over time. */
export function RuleChangesPage() {
  const repo = useSearchParams()[0].get('repo')
  const queries = useQueryClient()
  const key = ['ruleChanges', repo]
  const list = useQuery({ queryKey: key, queryFn: () => ruleChangesApi.list(repo), refetchInterval: 60_000 })
  const save = useMutation({
    mutationFn: ({ c, action, text }: { c: RuleChange; action: RuleChangeAction; text?: string }) => act(c, action, text),
    onSuccess: ({ change, note }, { action }) => {
      queries.setQueryData<RuleChangeList>(key, (old) => old && { ...old, changes: old.changes.map((c) => (c.id === change.id ? change : c)) })
      const merged = action === 'approve' && change.status === 'merged'
      notifications.show(note ? { color: 'warning', title: action === 'approve' ? 'Not merged yet' : DONE[action], message: note, autoClose: 12_000 }
        : { color: 'success', message: merged ? 'Approved and merged.' : DONE[action] })
    },
    onError: (error) => notifyReviewError('The change was not made', error),
    onSettled: () => queries.invalidateQueries({ queryKey: ['ruleChanges'] }),
  })
  if (list.isLoading) return <Box p="md"><Loader size="sm" /></Box>
  if (!list.data) return <Box p="md"><Alert color="danger">{getApiErrorMessage(list.error, 'Could not load the rule changes.')}</Alert></Box>
  const { changes, total, weeks } = list.data
  return (
    <Box p="md">
      <RuleChanges items={changes} total={total} weeks={weeks} now={list.dataUpdatedAt} busy={save.isPending ? save.variables.c.id : null}
        onAct={(c, action, text) => save.mutate({ c, action, text })} />
    </Box>
  )
}
