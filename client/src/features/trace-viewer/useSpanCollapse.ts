import { useMemo, useState } from 'react'

/** Both run trace formats use the same span ids. Other transcript viewers keep their own local set. */
export type SpanCollapse = {
  value: string
  onChange: (value: string) => void
}

export function useSpanCollapse(parentIds: readonly string[], control?: SpanCollapse) {
  const [local, setLocal] = useState<ReadonlySet<string>>(() => new Set())
  const value = control?.value
  // After Collapse all, list the reopened parents instead of putting thousands of ids in the address.
  const fromAll = value?.split(',', 1)[0] === 'all'
  const collapsed = useMemo(() => {
    if (value === undefined) return local
    if (!value) return new Set<string>()
    const ids = new Set(value.split(','))
    return new Set(parentIds.filter((id) => fromAll ? !ids.has(id) : ids.has(id)))
  }, [value, fromAll, parentIds, local])

  function update(next: ReadonlySet<string>, all: boolean) {
    if (!control) return setLocal(next)
    const ids = all && next.size > 0 ? ['all', ...parentIds.filter((id) => !next.has(id))] : [...next]
    control.onChange(ids.join(','))
  }

  function toggle(id: string) {
    const next = new Set(collapsed)
    if (!next.delete(id)) next.add(id)
    update(next, fromAll)
  }

  return {
    collapsed,
    toggle,
    expandAll: () => update(new Set(), false),
    collapseAll: () => update(new Set(parentIds), true),
  }
}
